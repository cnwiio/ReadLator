using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace NovelTranslator.Core.Data;

public class NovelDatabase
{
    private readonly string _dbPath;
    private readonly string _connectionString;

    public NovelDatabase(string? dbPath = null)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string folder = Path.Combine(appData, "NovelTranslator");
            if (!Directory.Exists(folder))
            {
                Directory.CreateDirectory(folder);
            }
            dbPath = Path.Combine(folder, "novels.db");
        }
        _dbPath = dbPath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            ForeignKeys = true
        }.ToString();
    }

    public SqliteConnection CreateConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragmaCmd = conn.CreateCommand();
        pragmaCmd.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL;";
        pragmaCmd.ExecuteNonQuery();
        return conn;
    }

    public void Initialize()
    {
        using var conn = CreateConnection();

        // เปิดโหมด WAL นอก Transaction (SQLite ไม่อนุญาตเปลี่ยน journal_mode ใน Transaction)
        using (var walCmd = conn.CreateCommand())
        {
            walCmd.CommandText = "PRAGMA journal_mode = WAL;";
            walCmd.ExecuteNonQuery();
        }

        using var tx = conn.BeginTransaction(deferred: false);
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS Stories (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Title TEXT NOT NULL,
                    SourceLang TEXT NOT NULL DEFAULT 'English',
                    TargetLang TEXT NOT NULL DEFAULT 'Thai',
                    StyleNotes TEXT NOT NULL DEFAULT '',
                    CreatedAt TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS Chapters (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    StoryId INTEGER NOT NULL,
                    Ordinal INTEGER NOT NULL,
                    Title TEXT NOT NULL,
                    OriginalText TEXT NOT NULL DEFAULT '',
                    TranslatedText TEXT NOT NULL DEFAULT '',
                    Status INTEGER NOT NULL DEFAULT 0,
                    SummaryText TEXT NOT NULL DEFAULT '',
                    SummaryStatus INTEGER NOT NULL DEFAULT 0,
                    UpdatedAt TEXT NOT NULL,
                    FOREIGN KEY (StoryId) REFERENCES Stories(Id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS ChapterChunks (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    ChapterId INTEGER NOT NULL,
                    ChunkIndex INTEGER NOT NULL,
                    SourceText TEXT NOT NULL,
                    TranslatedText TEXT NOT NULL DEFAULT '',
                    IsCompleted INTEGER NOT NULL DEFAULT 0,
                    HasWarning INTEGER NOT NULL DEFAULT 0,
                    WarningMessage TEXT NOT NULL DEFAULT '',
                    FOREIGN KEY (ChapterId) REFERENCES Chapters(Id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS GlossaryEntries (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    StoryId INTEGER NOT NULL,
                    SourceTerm TEXT NOT NULL,
                    TargetTerm TEXT NOT NULL,
                    Category INTEGER NOT NULL DEFAULT 2,
                    Notes TEXT NOT NULL DEFAULT '',
                    FOREIGN KEY (StoryId) REFERENCES Stories(Id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS idx_chapters_story ON Chapters(StoryId, Ordinal);
                CREATE INDEX IF NOT EXISTS idx_chunks_chapter ON ChapterChunks(ChapterId, ChunkIndex);
                CREATE INDEX IF NOT EXISTS idx_glossary_story ON GlossaryEntries(StoryId);";
            cmd.ExecuteNonQuery();
        }

        // ตรวจสอบและเพิ่มคอลัมน์ SummaryText / SummaryStatus สำหรับฐานข้อมูลรุ่นเดิม (Idempotent Migration)
        var chapterColumns = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var colCmd = conn.CreateCommand())
        {
            colCmd.Transaction = tx;
            colCmd.CommandText = "PRAGMA table_info(Chapters);";
            using var reader = colCmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(1))
                {
                    chapterColumns.Add(reader.GetString(1));
                }
            }
        }

        if (!chapterColumns.Contains("SummaryText"))
        {
            using var alterCmd = conn.CreateCommand();
            alterCmd.Transaction = tx;
            alterCmd.CommandText = "ALTER TABLE Chapters ADD COLUMN SummaryText TEXT NOT NULL DEFAULT '';";
            alterCmd.ExecuteNonQuery();
        }

        if (!chapterColumns.Contains("SummaryStatus"))
        {
            using var alterCmd = conn.CreateCommand();
            alterCmd.Transaction = tx;
            alterCmd.CommandText = "ALTER TABLE Chapters ADD COLUMN SummaryStatus INTEGER NOT NULL DEFAULT 0;";
            alterCmd.ExecuteNonQuery();
        }

        // ตรวจสอบว่าตาราง Chapters_Fts ใช้ External Content (content='Chapters', content_rowid='Id') แล้วหรือยัง
        bool needsRecreateFts;
        using (var checkFtsCmd = conn.CreateCommand())
        {
            checkFtsCmd.Transaction = tx;
            checkFtsCmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'Chapters_Fts';";
            string ftsSql = checkFtsCmd.ExecuteScalar()?.ToString() ?? string.Empty;
            needsRecreateFts = string.IsNullOrEmpty(ftsSql)
                || !ftsSql.Contains("content='Chapters'", StringComparison.OrdinalIgnoreCase);
        }

        if (needsRecreateFts)
        {
            using var migrateFtsCmd = conn.CreateCommand();
            migrateFtsCmd.Transaction = tx;
            migrateFtsCmd.CommandText = @"
                DROP TRIGGER IF EXISTS trg_chapters_ai;
                DROP TRIGGER IF EXISTS trg_chapters_au;
                DROP TRIGGER IF EXISTS trg_chapters_ad;
                DROP TABLE IF EXISTS Chapters_Fts;

                CREATE VIRTUAL TABLE Chapters_Fts USING fts5(
                    Title,
                    OriginalText,
                    TranslatedText,
                    content='Chapters',
                    content_rowid='Id',
                    tokenize = 'unicode61'
                );";
            migrateFtsCmd.ExecuteNonQuery();
        }

        // สร้าง Triggers แบบ External-Content ภายใน Transaction เดียวกัน
        using (var trigCmd = conn.CreateCommand())
        {
            trigCmd.Transaction = tx;
            trigCmd.CommandText = @"
                DROP TRIGGER IF EXISTS trg_chapters_ai;
                CREATE TRIGGER trg_chapters_ai AFTER INSERT ON Chapters BEGIN
                    INSERT INTO Chapters_Fts(rowid, Title, OriginalText, TranslatedText)
                    VALUES (new.Id, new.Title, new.OriginalText, new.TranslatedText);
                END;

                DROP TRIGGER IF EXISTS trg_chapters_au;
                CREATE TRIGGER trg_chapters_au AFTER UPDATE OF Title, OriginalText, TranslatedText ON Chapters
                WHEN old.Title IS NOT new.Title
                  OR old.OriginalText IS NOT new.OriginalText
                  OR old.TranslatedText IS NOT new.TranslatedText
                BEGIN
                    INSERT INTO Chapters_Fts(Chapters_Fts, rowid, Title, OriginalText, TranslatedText)
                    VALUES ('delete', old.Id, old.Title, old.OriginalText, old.TranslatedText);
                    INSERT INTO Chapters_Fts(rowid, Title, OriginalText, TranslatedText)
                    VALUES (new.Id, new.Title, new.OriginalText, new.TranslatedText);
                END;

                DROP TRIGGER IF EXISTS trg_chapters_ad;
                CREATE TRIGGER trg_chapters_ad AFTER DELETE ON Chapters BEGIN
                    INSERT INTO Chapters_Fts(Chapters_Fts, rowid, Title, OriginalText, TranslatedText)
                    VALUES ('delete', old.Id, old.Title, old.OriginalText, old.TranslatedText);
                END;";
            trigCmd.ExecuteNonQuery();
        }

        // ซ่อม Drift หรือสร้าง Index ใหม่เมื่อย้ายจากตาราง FTS แบบเก่า
        bool hasDrift = needsRecreateFts;
        if (!hasDrift)
        {
            using var driftCmd = conn.CreateCommand();
            driftCmd.Transaction = tx;
            driftCmd.CommandText = @"
                SELECT EXISTS (
                    SELECT 1 FROM Chapters c LEFT JOIN Chapters_Fts_docsize d ON d.id = c.Id WHERE d.id IS NULL
                ) OR EXISTS (
                    SELECT 1 FROM Chapters_Fts_docsize d LEFT JOIN Chapters c ON c.Id = d.id WHERE c.Id IS NULL
                );";
            hasDrift = Convert.ToInt64(driftCmd.ExecuteScalar() ?? 0L) != 0L;
        }

        if (hasDrift)
        {
            using var rebuildCmd = conn.CreateCommand();
            rebuildCmd.Transaction = tx;
            rebuildCmd.CommandText = "INSERT INTO Chapters_Fts(Chapters_Fts) VALUES ('rebuild');";
            rebuildCmd.ExecuteNonQuery();
        }

        // #131: ล้างคำศัพท์ซ้ำซ้อนและสร้าง Unique Index แบบไม่สนตัวพิมพ์เล็ก-ใหญ่
        using (var glossaryIdxCmd = conn.CreateCommand())
        {
            glossaryIdxCmd.Transaction = tx;
            glossaryIdxCmd.CommandText = @"
                UPDATE GlossaryEntries
                SET SourceTerm = TRIM(SourceTerm)
                WHERE SourceTerm != TRIM(SourceTerm);

                DELETE FROM GlossaryEntries
                WHERE Id NOT IN (
                    SELECT MIN(Id)
                    FROM GlossaryEntries
                    GROUP BY StoryId, LOWER(SourceTerm)
                );

                CREATE UNIQUE INDEX IF NOT EXISTS idx_glossary_unique
                ON GlossaryEntries(StoryId, SourceTerm COLLATE NOCASE);";
            glossaryIdxCmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public bool CheckIntegrity()
    {
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA integrity_check;";
            var result = cmd.ExecuteScalar()?.ToString();
            return string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public void BackupTo(string destinationPath)
    {
        string destConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = destinationPath,
            Pooling = false
        }.ToString();
        using var sourceConn = CreateConnection();
        using var destConn = new SqliteConnection(destConnStr);
        destConn.Open();
        sourceConn.BackupDatabase(destConn);
    }

    public void RestoreFrom(string sourceBackupPath)
    {
        if (string.IsNullOrWhiteSpace(sourceBackupPath) || !File.Exists(sourceBackupPath))
        {
            throw new FileNotFoundException("ไม่พบไฟล์ฐานข้อมูลสำรองที่ระบุ", sourceBackupPath);
        }

        string sourceConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = sourceBackupPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        using (var sourceConn = new SqliteConnection(sourceConnStr))
        {
            sourceConn.Open();

            using (var integrityCmd = sourceConn.CreateCommand())
            {
                integrityCmd.CommandText = "PRAGMA integrity_check;";
                var integrityResult = integrityCmd.ExecuteScalar()?.ToString();
                if (!string.Equals(integrityResult, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("ไฟล์สำรองเสียหาย (PRAGMA integrity_check ไม่ผ่าน)");
                }
            }

            using (var schemaCmd = sourceConn.CreateCommand())
            {
                schemaCmd.CommandText = @"
                    SELECT COUNT(*) FROM sqlite_master
                    WHERE type = 'table' AND name IN ('Stories', 'Chapters', 'ChapterChunks', 'GlossaryEntries');";
                long tableCount = Convert.ToInt64(schemaCmd.ExecuteScalar() ?? 0L);
                if (tableCount < 4)
                {
                    throw new InvalidDataException("ไฟล์สำรองไม่ใช่ฐานข้อมูล ReadLator ที่สมบูรณ์");
                }
            }

            // สำรองไฟล์ปัจจุบันแบบปลอดภัยก่อนเขียนทับ
            if (File.Exists(_dbPath))
            {
                try
                {
                    string safetyPath = _dbPath + ".pre-restore.bak";
                    BackupTo(safetyPath);
                }
                catch
                {
                    // best-effort pre-restore safety snapshot
                }
            }

            using var destConn = CreateConnection();
            sourceConn.BackupDatabase(destConn);
        }

        SqliteConnection.ClearAllPools();
        Initialize();
    }

    public Task BackupToAsync(string destinationPath) => Task.Run(() => BackupTo(destinationPath));

    public Task RestoreFromAsync(string sourceBackupPath) => Task.Run(() => RestoreFrom(sourceBackupPath));
}
