using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using NovelTranslator.Core.Models;

namespace NovelTranslator.Core.Data;

public class NovelRepository
{
    private static readonly SemaphoreSlim GlossaryWriteLock = new(1, 1);
    private readonly NovelDatabase _database;

    public NovelRepository(NovelDatabase database)
    {
        _database = database;
    }

    // ================= Stories =================

    public async Task<List<Story>> GetAllStoriesAsync()
    {
        using var conn = _database.CreateConnection();
        var stories = await conn.QueryAsync<Story>("SELECT * FROM Stories ORDER BY Id DESC");
        return stories.ToList();
    }

    public async Task<Story?> GetStoryByIdAsync(long id)
    {
        using var conn = _database.CreateConnection();
        return await conn.QuerySingleOrDefaultAsync<Story>("SELECT * FROM Stories WHERE Id = @Id", new { Id = id });
    }

    public async Task<long> InsertStoryAsync(Story story)
    {
        using var conn = _database.CreateConnection();
        const string sql = @"
            INSERT INTO Stories (Title, SourceLang, TargetLang, StyleNotes, CreatedAt)
            VALUES (@Title, @SourceLang, @TargetLang, @StyleNotes, @CreatedAt);
            SELECT last_insert_rowid();";
        story.Id = await conn.ExecuteScalarAsync<long>(sql, story);
        return story.Id;
    }

    public async Task UpdateStoryAsync(Story story)
    {
        using var conn = _database.CreateConnection();
        const string sql = @"
            UPDATE Stories
            SET Title = @Title, SourceLang = @SourceLang, TargetLang = @TargetLang, StyleNotes = @StyleNotes
            WHERE Id = @Id";
        await conn.ExecuteAsync(sql, story);
    }

    public async Task DeleteStoryAsync(long id)
    {
        using var conn = _database.CreateConnection();
        await conn.ExecuteAsync("DELETE FROM Stories WHERE Id = @Id", new { Id = id });
    }

    // ================= Chapters =================

    public async Task<List<Chapter>> GetChaptersByStoryAsync(long storyId)
    {
        using var conn = _database.CreateConnection();
        var chapters = await conn.QueryAsync<Chapter>(
            "SELECT * FROM Chapters WHERE StoryId = @StoryId ORDER BY Ordinal ASC",
            new { StoryId = storyId });
        return chapters.ToList();
    }

    public async Task<Chapter?> GetChapterByIdAsync(long id)
    {
        using var conn = _database.CreateConnection();
        return await conn.QuerySingleOrDefaultAsync<Chapter>("SELECT * FROM Chapters WHERE Id = @Id", new { Id = id });
    }

    public async Task<Chapter?> GetPreviousTranslatedChapterAsync(long storyId, int currentOrdinal)
    {
        using var conn = _database.CreateConnection();
        const string sql = @"
            SELECT * FROM Chapters
            WHERE StoryId = @StoryId 
              AND Ordinal = @CurrentOrdinal - 1 
              AND Status IN (2, 3)
              AND TranslatedText IS NOT NULL 
              AND TRIM(TranslatedText) != ''
            LIMIT 1";
        return await conn.QueryFirstOrDefaultAsync<Chapter>(sql, new { StoryId = storyId, CurrentOrdinal = currentOrdinal });
    }

    public async Task<long> InsertChapterAsync(Chapter chapter)
    {
        using var conn = _database.CreateConnection();
        const string sql = @"
            INSERT INTO Chapters (StoryId, Ordinal, Title, OriginalText, TranslatedText, Status, UpdatedAt)
            VALUES (@StoryId, @Ordinal, @Title, @OriginalText, @TranslatedText, @Status, @UpdatedAt);
            SELECT last_insert_rowid();";
        chapter.Id = await conn.ExecuteScalarAsync<long>(sql, chapter);
        return chapter.Id;
    }

    public async Task UpdateChapterAsync(Chapter chapter)
    {
        using var conn = _database.CreateConnection();
        chapter.UpdatedAt = DateTime.UtcNow;
        const string sql = @"
            UPDATE Chapters
            SET Title = @Title, Ordinal = @Ordinal, OriginalText = @OriginalText,
                TranslatedText = @TranslatedText, Status = @Status, UpdatedAt = @UpdatedAt
            WHERE Id = @Id";
        await conn.ExecuteAsync(sql, chapter);
    }

    public async Task UpdateChapterTitleAsync(long chapterId, string title)
    {
        using var conn = _database.CreateConnection();
        await conn.ExecuteAsync(
            "UPDATE Chapters SET Title = @Title, UpdatedAt = @UpdatedAt WHERE Id = @Id",
            new { Id = chapterId, Title = title, UpdatedAt = DateTime.UtcNow });
    }

    public async Task UpdateChapterOrdinalsAsync(IEnumerable<(long Id, int Ordinal)> ordinals)
    {
        using var conn = _database.CreateConnection();
        using var transaction = conn.BeginTransaction(deferred: false);
        foreach (var (id, ord) in ordinals)
        {
            await conn.ExecuteAsync(
                "UPDATE Chapters SET Ordinal = @Ordinal WHERE Id = @Id",
                new { Id = id, Ordinal = ord },
                transaction);
        }
        transaction.Commit();
    }

    public async Task DeleteChapterAsync(long id)
    {
        using var conn = _database.CreateConnection();
        await conn.ExecuteAsync("DELETE FROM Chapters WHERE Id = @Id", new { Id = id });
    }

    public async Task<long> RestoreChapterWithChunksAsync(Chapter chapter, IEnumerable<ChapterChunk> chunks)
    {
        using var conn = _database.CreateConnection();
        using var transaction = conn.BeginTransaction(deferred: false);

        const string insertChapterSql = @"
            INSERT INTO Chapters (StoryId, Ordinal, Title, OriginalText, TranslatedText, Status, UpdatedAt)
            VALUES (@StoryId, @Ordinal, @Title, @OriginalText, @TranslatedText, @Status, @UpdatedAt);
            SELECT last_insert_rowid();";
        chapter.Id = await conn.ExecuteScalarAsync<long>(insertChapterSql, chapter, transaction);

        const string insertChunkSql = @"
            INSERT INTO ChapterChunks (ChapterId, ChunkIndex, SourceText, TranslatedText, IsCompleted, HasWarning, WarningMessage)
            VALUES (@ChapterId, @ChunkIndex, @SourceText, @TranslatedText, @IsCompleted, @HasWarning, @WarningMessage)";
        foreach (var chunk in chunks)
        {
            chunk.ChapterId = chapter.Id;
            await conn.ExecuteAsync(insertChunkSql, new
            {
                ChapterId = chapter.Id,
                chunk.ChunkIndex,
                chunk.SourceText,
                chunk.TranslatedText,
                IsCompleted = chunk.IsCompleted ? 1 : 0,
                HasWarning = chunk.HasWarning ? 1 : 0,
                chunk.WarningMessage
            }, transaction);
        }

        transaction.Commit();
        return chapter.Id;
    }

    // ================= Chapter Chunks (สำหรับการ Optimize แปลต่อจากจุดค้าง) =================

    public async Task<List<ChapterChunk>> GetChunksByChapterAsync(long chapterId)
    {
        using var conn = _database.CreateConnection();
        var chunks = await conn.QueryAsync<ChapterChunk>(
            "SELECT * FROM ChapterChunks WHERE ChapterId = @ChapterId ORDER BY ChunkIndex ASC",
            new { ChapterId = chapterId });
        return chunks.ToList();
    }

    public async Task SaveChunksAsync(long chapterId, List<string> chunkTexts, bool forceReset = false)
    {
        using var conn = _database.CreateConnection();
        using var transaction = conn.BeginTransaction(deferred: false);

        // ดึง chunks เดิมของตอนนี้มาตรวจสอบว่ามีส่วนใดที่แปลเสร็จแล้วบ้าง
        var existingChunks = (await conn.QueryAsync<ChapterChunk>(
            "SELECT * FROM ChapterChunks WHERE ChapterId = @ChapterId ORDER BY ChunkIndex ASC",
            new { ChapterId = chapterId },
            transaction)).ToList();

        // ล้าง chunks เก่าของตอนนี้ออกก่อนสร้างใหม่
        await conn.ExecuteAsync(
            "DELETE FROM ChapterChunks WHERE ChapterId = @ChapterId",
            new { ChapterId = chapterId },
            transaction);

        const string sql = @"
            INSERT INTO ChapterChunks (ChapterId, ChunkIndex, SourceText, TranslatedText, IsCompleted, HasWarning, WarningMessage)
            VALUES (@ChapterId, @ChunkIndex, @SourceText, @TranslatedText, @IsCompleted, @HasWarning, @WarningMessage)";

        for (int i = 0; i < chunkTexts.Count; i++)
        {
            string source = chunkTexts[i];
            string translated = string.Empty;
            bool isCompleted = false;
            bool hasWarning = false;
            string warningMessage = string.Empty;

            if (!forceReset)
            {
                // ตรวจสอบว่ามี chunk เดิมที่ข้อความต้นฉบับตรงกันและแปลเสร็จแล้วหรือไม่ (เน้น chunk ลำดับตรงกันก่อน หรือหาตามเนื้อหา)
                var matched = existingChunks.FirstOrDefault(c => c.ChunkIndex == i && c.SourceText == source && c.IsCompleted)
                              ?? existingChunks.FirstOrDefault(c => c.SourceText == source && c.IsCompleted);

                if (matched != null)
                {
                    translated = matched.TranslatedText;
                    isCompleted = true;
                    hasWarning = matched.HasWarning;
                    warningMessage = matched.WarningMessage;
                }
            }

            await conn.ExecuteAsync(sql, new
            {
                ChapterId = chapterId,
                ChunkIndex = i,
                SourceText = source,
                TranslatedText = translated,
                IsCompleted = isCompleted ? 1 : 0,
                HasWarning = hasWarning ? 1 : 0,
                WarningMessage = warningMessage
            }, transaction);
        }

        transaction.Commit();
    }

    public async Task UpdateChunkAsync(ChapterChunk chunk)
    {
        using var conn = _database.CreateConnection();
        const string sql = @"
            UPDATE ChapterChunks
            SET TranslatedText = @TranslatedText, IsCompleted = @IsCompleted,
                HasWarning = @HasWarning, WarningMessage = @WarningMessage
            WHERE Id = @Id";
        await conn.ExecuteAsync(sql, chunk);
    }

    public async Task SaveChunkProgressAsync(
        long chunkId,
        string chunkTranslatedText,
        bool isCompleted,
        bool hasWarning,
        string warningMessage,
        long chapterId,
        string chapterTranslatedText,
        ChapterStatus chapterStatus)
    {
        using var conn = _database.CreateConnection();
        using var transaction = conn.BeginTransaction(deferred: false);

        const string chunkSql = @"
            UPDATE ChapterChunks
            SET TranslatedText = @TranslatedText, IsCompleted = @IsCompleted,
                HasWarning = @HasWarning, WarningMessage = @WarningMessage
            WHERE Id = @Id";
        await conn.ExecuteAsync(chunkSql, new
        {
            Id = chunkId,
            TranslatedText = chunkTranslatedText,
            IsCompleted = isCompleted ? 1 : 0,
            HasWarning = hasWarning ? 1 : 0,
            WarningMessage = warningMessage
        }, transaction);

        const string chapterSql = @"
            UPDATE Chapters
            SET TranslatedText = @TranslatedText, Status = @Status, UpdatedAt = @UpdatedAt
            WHERE Id = @Id";
        await conn.ExecuteAsync(chapterSql, new
        {
            Id = chapterId,
            TranslatedText = chapterTranslatedText,
            Status = (int)chapterStatus,
            UpdatedAt = DateTime.UtcNow
        }, transaction);

        transaction.Commit();
    }

    // ================= Glossary =================

    public async Task<List<GlossaryEntry>> GetGlossaryByStoryAsync(long storyId)
    {
        using var conn = _database.CreateConnection();
        var entries = await conn.QueryAsync<GlossaryEntry>(
            "SELECT * FROM GlossaryEntries WHERE StoryId = @StoryId ORDER BY Id DESC",
            new { StoryId = storyId });
        return entries.ToList();
    }

    public async Task<long> InsertGlossaryEntryAsync(GlossaryEntry entry)
    {
        using var conn = _database.CreateConnection();
        const string sql = @"
            INSERT INTO GlossaryEntries (StoryId, SourceTerm, TargetTerm, Category, Notes)
            VALUES (@StoryId, @SourceTerm, @TargetTerm, @Category, @Notes);
            SELECT last_insert_rowid();";
        entry.Id = await conn.ExecuteScalarAsync<long>(sql, entry);
        return entry.Id;
    }

    public async Task UpdateGlossaryEntryAsync(GlossaryEntry entry)
    {
        using var conn = _database.CreateConnection();
        const string sql = @"
            UPDATE GlossaryEntries
            SET SourceTerm = @SourceTerm, TargetTerm = @TargetTerm, Category = @Category, Notes = @Notes
            WHERE Id = @Id";
        await conn.ExecuteAsync(sql, entry);
    }

    public async Task DeleteGlossaryEntryAsync(long id)
    {
        using var conn = _database.CreateConnection();
        await conn.ExecuteAsync("DELETE FROM GlossaryEntries WHERE Id = @Id", new { Id = id });
    }

    public async Task DeleteGlossaryEntriesAsync(IEnumerable<long> ids)
    {
        var idList = ids.Distinct().ToList();
        if (idList.Count == 0) return;

        using var conn = _database.CreateConnection();
        using var transaction = conn.BeginTransaction(deferred: false);
        await conn.ExecuteAsync(
            "DELETE FROM GlossaryEntries WHERE Id = @Id",
            idList.Select(id => new { Id = id }),
            transaction);
        transaction.Commit();
    }

    public Task BulkInsertGlossaryEntriesAsync(IEnumerable<GlossaryEntry> entries)
        => BulkInsertUniqueGlossaryEntriesAsync(entries);

    public async Task<List<GlossaryEntry>> BulkInsertUniqueGlossaryEntriesAsync(IEnumerable<GlossaryEntry> entries)
    {
        var entryList = entries.ToList();
        var inserted = new List<GlossaryEntry>();
        if (entryList.Count == 0) return inserted;

        await GlossaryWriteLock.WaitAsync();
        try
        {
            using var conn = _database.CreateConnection();
            using var transaction = conn.BeginTransaction(deferred: false);

            var existingByStory = new Dictionary<long, HashSet<string>>();
            foreach (var storyId in entryList.Select(e => e.StoryId).Distinct())
            {
                var terms = await conn.QueryAsync<string>(
                    "SELECT SourceTerm FROM GlossaryEntries WHERE StoryId = @StoryId",
                    new { StoryId = storyId },
                    transaction);
                existingByStory[storyId] = new HashSet<string>(
                    terms.Select(t => t.Trim()).Where(t => !string.IsNullOrEmpty(t)),
                    StringComparer.OrdinalIgnoreCase);
            }

            const string sql = @"
                INSERT INTO GlossaryEntries (StoryId, SourceTerm, TargetTerm, Category, Notes)
                VALUES (@StoryId, @SourceTerm, @TargetTerm, @Category, @Notes);
                SELECT last_insert_rowid();";

            foreach (var entry in entryList)
            {
                string key = entry.SourceTerm?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(key)) continue;

                if (!existingByStory.TryGetValue(entry.StoryId, out var seen))
                {
                    seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    existingByStory[entry.StoryId] = seen;
                }
                if (!seen.Add(key)) continue;

                entry.SourceTerm = key;
                entry.Id = await conn.ExecuteScalarAsync<long>(sql, entry, transaction);
                inserted.Add(entry);
            }

            transaction.Commit();
            return inserted;
        }
        finally
        {
            GlossaryWriteLock.Release();
        }
    }

    public async Task ReplaceTranslatedTextInChapterAndChunksAsync(Chapter chapter, string searchText, string replaceText)
    {
        using var conn = _database.CreateConnection();
        using var transaction = conn.BeginTransaction(deferred: false);

        chapter.UpdatedAt = DateTime.UtcNow;
        const string updateChapterSql = @"
            UPDATE Chapters
            SET Title = @Title, Ordinal = @Ordinal, OriginalText = @OriginalText,
                TranslatedText = @TranslatedText, Status = @Status, UpdatedAt = @UpdatedAt
            WHERE Id = @Id";
        await conn.ExecuteAsync(updateChapterSql, chapter, transaction);

        if (!string.IsNullOrEmpty(searchText))
        {
            var chunks = (await conn.QueryAsync<ChapterChunk>(
                "SELECT * FROM ChapterChunks WHERE ChapterId = @ChapterId ORDER BY ChunkIndex ASC",
                new { ChapterId = chapter.Id },
                transaction)).ToList();

            string escaped = Regex.Escape(searchText);
            const string updateChunkSql = "UPDATE ChapterChunks SET TranslatedText = @TranslatedText WHERE Id = @Id";
            foreach (var chunk in chunks)
            {
                if (string.IsNullOrEmpty(chunk.TranslatedText) ||
                    !chunk.TranslatedText.Contains(searchText, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string updatedText = Regex.Replace(
                    chunk.TranslatedText,
                    escaped,
                    _ => replaceText,
                    RegexOptions.IgnoreCase);
                await conn.ExecuteAsync(updateChunkSql, new { chunk.Id, TranslatedText = updatedText }, transaction);
            }
        }

        transaction.Commit();
    }

    public async Task SyncParagraphTranslationAsync(Chapter chapter, string oldParagraph, string newParagraph)
    {
        using var conn = _database.CreateConnection();
        using var transaction = conn.BeginTransaction(deferred: false);

        chapter.UpdatedAt = DateTime.UtcNow;
        const string updateChapterSql = @"
            UPDATE Chapters
            SET Title = @Title, Ordinal = @Ordinal, OriginalText = @OriginalText,
                TranslatedText = @TranslatedText, Status = @Status, UpdatedAt = @UpdatedAt
            WHERE Id = @Id";
        await conn.ExecuteAsync(updateChapterSql, chapter, transaction);

        var chunks = (await conn.QueryAsync<ChapterChunk>(
            "SELECT * FROM ChapterChunks WHERE ChapterId = @ChapterId ORDER BY ChunkIndex ASC",
            new { ChapterId = chapter.Id },
            transaction)).ToList();

        if (chunks.Count == 1)
        {
            await conn.ExecuteAsync(
                "UPDATE ChapterChunks SET TranslatedText = @TranslatedText WHERE Id = @Id",
                new { chunks[0].Id, chapter.TranslatedText },
                transaction);
        }
        else if (chunks.Count > 1 && !string.IsNullOrEmpty(oldParagraph))
        {
            foreach (var chunk in chunks)
            {
                int idx = chunk.TranslatedText.IndexOf(oldParagraph, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    string updated = chunk.TranslatedText.Remove(idx, oldParagraph.Length).Insert(idx, newParagraph);
                    await conn.ExecuteAsync(
                        "UPDATE ChapterChunks SET TranslatedText = @TranslatedText WHERE Id = @Id",
                        new { chunk.Id, TranslatedText = updated },
                        transaction);
                    break;
                }
            }
        }

        transaction.Commit();
    }

    // ================= FTS5 & Translation Memory =================

    public async Task<List<FtsSearchResult>> SearchFtsAsync(long storyId, string queryText, bool searchTranslated = true, int limit = 50)
    {
        if (string.IsNullOrWhiteSpace(queryText)) return new();

        using var conn = _database.CreateConnection();
        string cleanQuery = queryText.Replace("\"", "").Trim();
        string safeQuery = $"\"{cleanQuery}\"*";
        string columnTarget = searchTranslated ? "TranslatedText" : "OriginalText";

        string sql = $@"
            SELECT ChapterId, StoryId, Title,
                   snippet(Chapters_Fts, {(searchTranslated ? 4 : 3)}, '<b>', '</b>', '...', 15) AS Snippet,
                   rank AS Score
            FROM Chapters_Fts
            WHERE StoryId = @StoryId AND Chapters_Fts MATCH @FtsQuery
            ORDER BY rank
            LIMIT @Limit";

        try
        {
            var results = await conn.QueryAsync<FtsSearchResult>(sql, new
            {
                StoryId = storyId,
                FtsQuery = $"{columnTarget}:{safeQuery}",
                Limit = limit
            });

            var list = results.ToList();
            if (list.Count >= limit) return list;

            // เสริมด้วย LIKE เสมอเมื่อยังไม่เต็ม limit เพื่อให้คำภาษาไทยกลางประโยค (ไม่มีช่องว่างคั่น) ไม่ตกหล่น
            var fallback = await SearchFallbackLikeAsync(conn, storyId, cleanQuery, columnTarget, limit);
            if (list.Count == 0) return fallback;

            var seenIds = list.Select(r => r.ChapterId).ToHashSet();
            foreach (var item in fallback)
            {
                if (seenIds.Add(item.ChapterId))
                {
                    list.Add(item);
                    if (list.Count >= limit) break;
                }
            }
            return list;
        }
        catch
        {
            return await SearchFallbackLikeAsync(conn, storyId, cleanQuery, columnTarget, limit);
        }
    }

    private static async Task<List<FtsSearchResult>> SearchFallbackLikeAsync(System.Data.IDbConnection conn, long storyId, string queryText, string columnTarget, int limit)
    {
        string likePattern = $"%{queryText}%";
        string fallbackSql = $@"
            SELECT Id AS ChapterId, StoryId, Title,
                   SUBSTR({columnTarget}, MAX(1, INSTR({columnTarget}, @RawQuery) - 30), 100) AS Snippet,
                   0.0 AS Score
            FROM Chapters
            WHERE StoryId = @StoryId AND {columnTarget} LIKE @LikePattern
            LIMIT @Limit";

        var fallback = await conn.QueryAsync<FtsSearchResult>(fallbackSql, new
        {
            StoryId = storyId,
            RawQuery = queryText,
            LikePattern = likePattern,
            Limit = limit
        });
        return fallback.ToList();
    }
}

public class FtsSearchResult
{
    public long ChapterId { get; set; }
    public long StoryId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Snippet { get; set; } = string.Empty;
    public double Score { get; set; }
}
