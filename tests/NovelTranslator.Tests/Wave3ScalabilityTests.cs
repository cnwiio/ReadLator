using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using NovelTranslator.App.ViewModels;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Export;
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;
using Xunit;

namespace NovelTranslator.Tests;

/// <summary>
/// Reusable Before/After verification suite covering Wave 3 SQLite Performance &amp; Large-Novel Scalability
/// (#2, #36, #37, #38, #47, #61, #89, #91, #93, #94, #103, #110).
/// </summary>
[Trait("Category", "Wave3")]
public class Wave3ScalabilityTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly NovelDatabase _database;
    private readonly NovelRepository _repository;

    public Wave3ScalabilityTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"test_wave3_{Path.GetRandomFileName()}.db");
        _database = new NovelDatabase(_tempDbPath);
        _database.Initialize();
        _repository = new NovelRepository(_database);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        CleanupDbFiles(_tempDbPath);
    }

    private static void CleanupDbFiles(string dbPath)
    {
        foreach (var path in new[] { dbPath, dbPath + "-wal", dbPath + "-shm", dbPath + ".pre-restore.bak" })
        {
            if (File.Exists(path))
            {
                try { File.Delete(path); } catch { }
            }
        }
    }

    [Fact]
    public async Task Wave3_01_Fts5ExternalContent_EliminatesDuplicateStorageAndFullTableScanOnDelete()
    {
        var story = new Story { Title = "FTS External Content Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        for (int i = 1; i <= 100; i++)
        {
            await _repository.InsertChapterAsync(new Chapter
            {
                StoryId = story.Id,
                Ordinal = i,
                Title = $"Chapter {i}",
                OriginalText = $"Hero swordplay number {i}",
                TranslatedText = $"ผู้กล้าฝึกเพลงดาบครั้งที่ {i}",
                Status = ChapterStatus.Translated
            });
        }

        using (var conn = _database.CreateConnection())
        {
            using var ftsSqlCmd = conn.CreateCommand();
            ftsSqlCmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'Chapters_Fts';";
            string ftsSql = ftsSqlCmd.ExecuteScalar()?.ToString() ?? string.Empty;
            Assert.Contains("content='Chapters'", ftsSql, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("content_rowid='Id'", ftsSql, StringComparison.OrdinalIgnoreCase);

            using var shadowCmd = conn.CreateCommand();
            shadowCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Chapters_Fts_content';";
            long shadowContentExists = Convert.ToInt64(shadowCmd.ExecuteScalar() ?? 0L);
            Assert.Equal(0L, shadowContentExists);

            using var trigCmd = conn.CreateCommand();
            trigCmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = 'trg_chapters_ad';";
            string delTriggerSql = trigCmd.ExecuteScalar()?.ToString() ?? string.Empty;
            Assert.Contains("'delete'", delTriggerSql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("WHERE ChapterId = old.Id", delTriggerSql, StringComparison.OrdinalIgnoreCase);
        }

        // Delete story cascading 100 chapters cleanly
        await _repository.DeleteStoryAsync(story.Id);
        var afterDelete = await _repository.SearchFtsAsync(story.Id, "swordplay", searchTranslated: false);
        Assert.Empty(afterDelete);

        // Migrate legacy standalone Chapters_Fts database to external-content cleanly
        string legacyDbPath = Path.Combine(Path.GetTempPath(), $"wave3_legacy_{Path.GetRandomFileName()}.db");
        try
        {
            using (var rawConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = legacyDbPath, Pooling = false }.ToString()))
            {
                rawConn.Open();
                using var cmd = rawConn.CreateCommand();
                cmd.CommandText = @"
                    CREATE TABLE Stories (Id INTEGER PRIMARY KEY AUTOINCREMENT, Title TEXT NOT NULL, SourceLang TEXT NOT NULL DEFAULT 'English', TargetLang TEXT NOT NULL DEFAULT 'Thai', StyleNotes TEXT NOT NULL DEFAULT '', CreatedAt TEXT NOT NULL);
                    CREATE TABLE Chapters (Id INTEGER PRIMARY KEY AUTOINCREMENT, StoryId INTEGER NOT NULL, Ordinal INTEGER NOT NULL, Title TEXT NOT NULL, OriginalText TEXT NOT NULL DEFAULT '', TranslatedText TEXT NOT NULL DEFAULT '', Status INTEGER NOT NULL DEFAULT 0, UpdatedAt TEXT NOT NULL);
                    CREATE TABLE ChapterChunks (Id INTEGER PRIMARY KEY AUTOINCREMENT, ChapterId INTEGER NOT NULL, ChunkIndex INTEGER NOT NULL, SourceText TEXT NOT NULL, TranslatedText TEXT NOT NULL DEFAULT '', IsCompleted INTEGER NOT NULL DEFAULT 0, HasWarning INTEGER NOT NULL DEFAULT 0, WarningMessage TEXT NOT NULL DEFAULT '');
                    CREATE TABLE GlossaryEntries (Id INTEGER PRIMARY KEY AUTOINCREMENT, StoryId INTEGER NOT NULL, SourceTerm TEXT NOT NULL, TargetTerm TEXT NOT NULL, Category INTEGER NOT NULL DEFAULT 2, Notes TEXT NOT NULL DEFAULT '');
                    CREATE VIRTUAL TABLE Chapters_Fts USING fts5(ChapterId UNINDEXED, StoryId UNINDEXED, Title, OriginalText, TranslatedText, tokenize = 'unicode61');
                    INSERT INTO Stories (Title, CreatedAt) VALUES ('Legacy Novel', '2026-01-01T00:00:00Z');
                    INSERT INTO Chapters (StoryId, Ordinal, Title, OriginalText, TranslatedText, Status, UpdatedAt) VALUES (1, 1, 'Ch1', 'Ancient phoenix rises', 'หงส์เพลิงโบราณ', 2, '2026-01-01T00:00:00Z');
                    INSERT INTO Chapters (StoryId, Ordinal, Title, OriginalText, TranslatedText, Status, UpdatedAt) VALUES (1, 2, 'Ch2', 'Azure lotus blooms', 'บัวครามผลิบาน', 2, '2026-01-01T00:00:00Z');
                    INSERT INTO Chapters_Fts (ChapterId, StoryId, Title, OriginalText, TranslatedText)
                    SELECT Id, StoryId, Title, OriginalText, TranslatedText FROM Chapters;";
                cmd.ExecuteNonQuery();
            }

            var migratedDb = new NovelDatabase(legacyDbPath);
            migratedDb.Initialize();
            var migratedRepo = new NovelRepository(migratedDb);

            var r1 = await migratedRepo.SearchFtsAsync(1, "phoenix", searchTranslated: false);
            var r2 = await migratedRepo.SearchFtsAsync(1, "lotus", searchTranslated: false);
            Assert.Single(r1);
            Assert.Single(r2);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            CleanupDbFiles(legacyDbPath);
        }
    }

    [Fact]
    public async Task Wave3_02_Initialize_WrapsDdlInTransactionAndRepairsFtsDrift()
    {
        var story = new Story { Title = "Drift Repair Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var ch1 = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "Alpha dragon awakened.",
            TranslatedText = "มังกรอัลฟาตื่นขึ้น",
            Status = ChapterStatus.Translated
        };
        await _repository.InsertChapterAsync(ch1);

        // Simulate missing trigger / interrupted update causing FTS drift while Chapters_Fts is non-empty
        using (var conn = _database.CreateConnection())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                DROP TRIGGER IF EXISTS trg_chapters_ai;
                INSERT INTO Chapters (StoryId, Ordinal, Title, OriginalText, TranslatedText, Status, UpdatedAt)
                VALUES (@StoryId, 2, 'Ch 2', 'Beta phoenix arrived.', 'หงส์เบต้ามาถึง', 2, '2026-01-01T00:00:00Z');";
            cmd.Parameters.AddWithValue("@StoryId", story.Id);
            cmd.ExecuteNonQuery();
        }

        // Before Initialize repairs drift, FTS does NOT find phoenix
        var beforeRepair = await _repository.SearchFtsAsync(story.Id, "phoenix", searchTranslated: false);
        Assert.Empty(beforeRepair);

        _database.Initialize();

        var alphaResults = await _repository.SearchFtsAsync(story.Id, "dragon", searchTranslated: false);
        var phoenixResults = await _repository.SearchFtsAsync(story.Id, "phoenix", searchTranslated: false);
        Assert.Single(alphaResults);
        Assert.Single(phoenixResults);

        string dbSource = File.ReadAllText(FindRepoRelativeFile("src", "NovelTranslator.Core", "Data", "NovelDatabase.cs"));
        Assert.Contains("BeginTransaction", dbSource, StringComparison.Ordinal);
    }

    [Fact]
    public void Wave3_03_CreateConnection_EnforcesSynchronousNormalPerConnection()
    {
        SqliteConnection.ClearAllPools();
        using var conn1 = _database.CreateConnection();
        using var conn2 = _database.CreateConnection();
        foreach (var conn in new[] { conn1, conn2 })
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA synchronous;";
            long syncMode = Convert.ToInt64(cmd.ExecuteScalar() ?? -1L);
            Assert.Equal(1L, syncMode); // 1 == NORMAL
        }
    }

    [Fact]
    public async Task Wave3_04_SearchFtsAsync_FixesEmptyQuotesWildcardsCaseSnippetAndSkipsLikeForLatin()
    {
        var story = new Story { Title = "Search Edge Cases" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chDragon = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "D1", OriginalText = "The DRAGON roared loudly over the peaks." };
        var chPercent = new Chapter { StoryId = story.Id, Ordinal = 2, Title = "P1", OriginalText = "Discount 50% off today only." };
        var chFiveHundred = new Chapter { StoryId = story.Id, Ordinal = 3, Title = "P2", OriginalText = "Discount 500 coins off today." };
        var chLongUpper = new Chapter { StoryId = story.Id, Ordinal = 4, Title = "L1", OriginalText = new string('A', 200) + " DRAGON_TEST tail." };
        var chThaiSpace = new Chapter { StoryId = story.Id, Ordinal = 5, Title = "T1", OriginalText = "s", TranslatedText = "เขาหยิบ กระบี่ เล่มนี้ขึ้นมา" };
        var chThaiMid = new Chapter { StoryId = story.Id, Ordinal = 6, Title = "T2", OriginalText = "s2", TranslatedText = "ศิษย์แห่งสำนักกระบี่เดินทางมาถึง" };

        chDragon.Id = await _repository.InsertChapterAsync(chDragon);
        chPercent.Id = await _repository.InsertChapterAsync(chPercent);
        chFiveHundred.Id = await _repository.InsertChapterAsync(chFiveHundred);
        chLongUpper.Id = await _repository.InsertChapterAsync(chLongUpper);
        chThaiSpace.Id = await _repository.InsertChapterAsync(chThaiSpace);
        chThaiMid.Id = await _repository.InsertChapterAsync(chThaiMid);

        // 1. Quotes-only query must return empty (not match everything via LIKE %%)
        var emptyQuotes = await _repository.SearchFtsAsync(story.Id, "\"\"\"\"", searchTranslated: false);
        Assert.Empty(emptyQuotes);

        // 2. Wildcard '%' must match literal '50%' and NOT '500'
        var percentResults = await _repository.SearchFtsAsync(story.Id, "50%", searchTranslated: false);
        Assert.Single(percentResults);
        Assert.Equal(chPercent.Id, percentResults[0].ChapterId);

        // 3. Underscore wildcard '_' + case-insensitive LIKE snippet extraction (> char 200)
        var underscoreResults = await _repository.SearchFtsAsync(story.Id, "dragon_test", searchTranslated: false);
        Assert.Single(underscoreResults);
        Assert.Equal(chLongUpper.Id, underscoreResults[0].ChapterId);
        Assert.Contains("DRAGON_TEST", underscoreResults[0].Snippet, StringComparison.OrdinalIgnoreCase);

        // 4. Thai mid-sentence search still uses substring fallback and finds both chapters
        var thaiResults = await _repository.SearchFtsAsync(story.Id, "กระบี่", searchTranslated: true);
        Assert.Equal(2, thaiResults.Count);

        // 5. Pure Latin search must NOT trigger unconditional SearchFallbackLikeAsync
        string repoSource = File.ReadAllText(FindRepoRelativeFile("src", "NovelTranslator.Core", "Data", "NovelRepository.cs"));
        Assert.Contains("NeedsSubstringLikeFallback", repoSource, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave3_05_LazyChapterLoading_LoadsMetadataOnlyAndHydratesOnDemandWithoutDataLoss()
    {
        var story = new Story { Title = "Lazy Load Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        for (int i = 1; i <= 30; i++)
        {
            await _repository.InsertChapterAsync(new Chapter
            {
                StoryId = story.Id,
                Ordinal = i,
                Title = $"ตอนที่ {i}",
                OriginalText = $"Original body for chapter {i}.",
                TranslatedText = $"คำแปลเนื้อหาตอนที่ {i}",
                Status = ChapterStatus.Translated
            });
        }

        // Verify metadata-only query exists and populates flags without loading full body text
        var summaryMethod = typeof(NovelRepository).GetMethod("GetChapterSummariesByStoryAsync", BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(summaryMethod);
        var isLoadedProp = typeof(Chapter).GetProperty("IsContentLoaded", BindingFlags.Instance | BindingFlags.Public);
        var hasOrigProp = typeof(Chapter).GetProperty("HasOriginalContentSummary", BindingFlags.Instance | BindingFlags.Public);
        var hasTransProp = typeof(Chapter).GetProperty("HasTranslatedContentSummary", BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(isLoadedProp);
        Assert.NotNull(hasOrigProp);
        Assert.NotNull(hasTransProp);

        var summaryTask = (Task<List<Chapter>>)summaryMethod!.Invoke(_repository, new object?[] { story.Id, null })!;
        var summaries = await summaryTask;
        Assert.Equal(30, summaries.Count);
        Assert.All(summaries, c =>
        {
            Assert.False((bool)isLoadedProp!.GetValue(c)!);
            Assert.True((bool)hasOrigProp!.GetValue(c)!);
            Assert.True((bool)hasTransProp!.GetValue(c)!);
            Assert.Equal(string.Empty, c.OriginalText);
            Assert.Equal(string.Empty, c.TranslatedText);
        });

        // Verify MainViewModel loads only SelectedChapter into RAM and hydrates on selection switch
        using var syncCtx = new DedicatedSingleThreadSyncContext();
        await syncCtx.RunAsync(async () =>
        {
            var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = false }, _database, deferInitialLoad: true)
            {
                LlmClientFactory = _ => new DummyLlmClient()
            };
            await vm.LoadInitialDataAsync();

            Assert.Equal(30, vm.Chapters.Count);
            Assert.NotNull(vm.SelectedChapter);
            Assert.True((bool)isLoadedProp!.GetValue(vm.SelectedChapter!)!);
            Assert.Equal("Original body for chapter 1.", vm.OriginalText);
            Assert.Equal("คำแปลเนื้อหาตอนที่ 1", vm.TranslatedText);

            // Unselected chapters must still be metadata-only in RAM
            Assert.False((bool)isLoadedProp.GetValue(vm.Chapters[15])!);
            Assert.Equal(string.Empty, vm.Chapters[15].OriginalText);

            // Switching to chapter 16 hydrates its content on demand
            vm.SelectedChapter = vm.Chapters[15];
            for (int i = 0; i < 120 && !(bool)isLoadedProp.GetValue(vm.Chapters[15])!; i++)
            {
                await Task.Delay(20);
            }
            Assert.True((bool)isLoadedProp.GetValue(vm.Chapters[15])!);
            Assert.Equal("Original body for chapter 16.", vm.OriginalText);
            Assert.Equal("คำแปลเนื้อหาตอนที่ 16", vm.TranslatedText);

            await vm.PrepareForCloseAsync();
        });

        Assert.Null(syncCtx.CapturedUnhandledException);

        // Verify unselected chapter 25 in DB was never wiped/overwritten
        var allFull = await _repository.GetChaptersByStoryAsync(story.Id);
        Assert.Equal("Original body for chapter 25.", allFull[24].OriginalText);
        Assert.Equal("คำแปลเนื้อหาตอนที่ 25", allFull[24].TranslatedText);
    }

    [Fact]
    public async Task Wave3_06_RefreshFilteredChapters_BatchesEventsDebouncesSearchAndPreservesSelection()
    {
        var story = new Story { Title = "Filter Batch Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        for (int i = 1; i <= 200; i++)
        {
            await _repository.InsertChapterAsync(new Chapter
            {
                StoryId = story.Id,
                Ordinal = i,
                Title = $"ตอนที่ {i}",
                OriginalText = $"Text {i}",
                TranslatedText = i % 2 == 0 ? $"แปล {i}" : string.Empty,
                Status = i % 2 == 0 ? ChapterStatus.Translated : ChapterStatus.NotTranslated
            });
        }

        var debounceProp = typeof(MainViewModel).GetProperty("FilterDebounceDelay", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(debounceProp);

        using var syncCtx = new DedicatedSingleThreadSyncContext();
        await syncCtx.RunAsync(async () =>
        {
            var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = false }, _database, deferInitialLoad: true)
            {
                LlmClientFactory = _ => new DummyLlmClient()
            };
            debounceProp!.SetValue(vm, TimeSpan.FromMilliseconds(80));
            await vm.LoadInitialDataAsync();

            var ch10 = vm.Chapters[9];   // even -> Translated
            var ch20 = vm.Chapters[19];  // even -> Translated
            vm.SelectedChapter = ch10;
            ch10.IsSelected = true;
            ch20.IsSelected = true;

            int filteredEvents = 0;
            bool selectedFlickeredToNull = false;
            vm.FilteredChapters.CollectionChanged += (_, _) => filteredEvents++;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.SelectedChapter) && vm.SelectedChapter == null)
                {
                    selectedFlickeredToNull = true;
                }
            };

            // Status filter must batch-replace FilteredChapters (<= 2 events, not 100+) and preserve SelectedChapter & IsSelected
            vm.ChapterStatusFilterIndex = 2; // Translated (100 chapters)
            Assert.True(filteredEvents <= 2, $"Expected <= 2 batched events on FilteredChapters, got {filteredEvents}");
            Assert.False(selectedFlickeredToNull);
            Assert.Same(ch10, vm.SelectedChapter);
            Assert.True(ch10.IsSelected);
            Assert.True(ch20.IsSelected);

            // Rapid typing in ChapterSearchFilter must debounce into a single refresh
            vm.ChapterStatusFilterIndex = 0;
            filteredEvents = 0;
            vm.ChapterSearchFilter = "ตอนที่ 1";
            vm.ChapterSearchFilter = "ตอนที่ 10";
            vm.ChapterSearchFilter = "ตอนที่ 100";
            Assert.Equal(0, filteredEvents); // still debouncing

            await Task.Delay(250);
            Assert.Equal(1, filteredEvents);
            Assert.Single(vm.FilteredChapters);
            Assert.Equal("ตอนที่ 100", vm.FilteredChapters[0].Title);
        });

        Assert.Null(syncCtx.CapturedUnhandledException);
    }

    [Fact]
    public async Task Wave3_07_LoadInitialDataAsync_CatchesDbErrorsAndBatchesCollectionNotifications()
    {
        var story = new Story { Title = "Batch Startup Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        for (int i = 1; i <= 200; i++)
        {
            await _repository.InsertChapterAsync(new Chapter
            {
                StoryId = story.Id,
                Ordinal = i,
                Title = $"Batch {i}",
                OriginalText = $"Source {i}"
            });
        }

        using var syncCtx = new DedicatedSingleThreadSyncContext();
        await syncCtx.RunAsync(async () =>
        {
            var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = false }, _database, deferInitialLoad: true)
            {
                LlmClientFactory = _ => new DummyLlmClient()
            };

            int chapterEvents = 0;
            int filteredEvents = 0;
            vm.Chapters.CollectionChanged += (_, _) => chapterEvents++;
            vm.FilteredChapters.CollectionChanged += (_, _) => filteredEvents++;

            await vm.LoadInitialDataAsync();
            Assert.Equal(200, vm.Chapters.Count);
            Assert.True(chapterEvents + filteredEvents <= 6, $"Expected batched notifications <= 6, got {chapterEvents + filteredEvents}");
        });
        Assert.Null(syncCtx.CapturedUnhandledException);

        // Invalid DB path (points to an existing directory) must NOT throw uncaught in LoadInitialDataAsync
        string badDirPath = Path.Combine(Path.GetTempPath(), $"wave3_baddir_{Guid.NewGuid():N}");
        Directory.CreateDirectory(badDirPath);
        try
        {
            var brokenDb = new NovelDatabase(badDirPath);
            var brokenVm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = false }, brokenDb, deferInitialLoad: true)
            {
                LlmClientFactory = _ => new DummyLlmClient()
            };

            await brokenVm.LoadInitialDataAsync();
            Assert.True(brokenVm.HasError);
            Assert.False(string.IsNullOrWhiteSpace(brokenVm.LastErrorDetails));
        }
        finally
        {
            if (Directory.Exists(badDirPath)) Directory.Delete(badDirPath, recursive: true);
        }
    }

    [Fact]
    public async Task Wave3_08_ImportWebChapter_UsesMaxOrdinalQuerySingleSyncAndIncrementalFilter()
    {
        var maxOrdMethod = typeof(NovelRepository).GetMethod("GetMaxChapterOrdinalAsync", BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(maxOrdMethod);

        var storyActive = new Story { Title = "Active Story" };
        storyActive.Id = await _repository.InsertStoryAsync(storyActive);
        var storyBg = new Story { Title = "Background Story" };
        storyBg.Id = await _repository.InsertStoryAsync(storyBg);

        await _repository.InsertChapterAsync(new Chapter { StoryId = storyBg.Id, Ordinal = 7, Title = "Bg 7", OriginalText = "Bg" });
        int bgMax = await (Task<int>)maxOrdMethod!.Invoke(_repository, new object[] { storyBg.Id })!;
        Assert.Equal(7, bgMax);

        var debounceProp = typeof(MainViewModel).GetProperty("FilterDebounceDelay", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(debounceProp);

        using var syncCtx = new DedicatedSingleThreadSyncContext();
        await syncCtx.RunAsync(async () =>
        {
            var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = false }, _database, deferInitialLoad: true)
            {
                LlmClientFactory = _ => new DummyLlmClient()
            };
            debounceProp!.SetValue(vm, TimeSpan.FromMilliseconds(20));
            await vm.LoadInitialDataAsync();

            // Select active story (auto-created starter Chapter 1 is empty)
            vm.SelectedStory = vm.Stories.First(s => s.Id == storyActive.Id);
            for (int i = 0; i < 60 && (vm.SelectedChapter == null || vm.SelectedChapter.StoryId != storyActive.Id); i++) await Task.Delay(15);

            // 1. Import into background story -> ordinal becomes 8 without loading full chapters
            await vm.ImportWebChapterAsync(new WebChapterResult(
                Title: "Bg 8",
                Content: "Imported background text.",
                SourceUrl: "https://novel.example/bg/8"
            ), storyBg);
            int afterBgMax = await (Task<int>)maxOrdMethod.Invoke(_repository, new object[] { storyBg.Id })!;
            Assert.Equal(8, afterBgMax);

            // 2. Replace starter chapter in Paragraph Mode -> must not arm dirty auto-save timer
            vm.SetParagraphMode(true);
            await vm.ImportWebChapterAsync(new WebChapterResult(
                Title: "ตอนที่ 1 ปฐมบท",
                Content: "First line of web chapter.\n\nSecond line.",
                SourceUrl: "https://novel.example/act/1"
            ));
            Assert.Equal("First line of web chapter.\n\nSecond line.", vm.OriginalText);
            Assert.False(vm.HasPendingAutoSave);

            // 3. With search filter active ("ตอน"), importing a matching chapter must add incrementally (NO Reset event!)
            vm.ChapterSearchFilter = "ตอน";
            await Task.Delay(80);
            var actions = new List<NotifyCollectionChangedAction>();
            vm.FilteredChapters.CollectionChanged += (_, e) => actions.Add(e.Action);

            await vm.ImportWebChapterAsync(new WebChapterResult(
                Title: "ตอนที่ 2 เดินทาง",
                Content: "Chapter 2 content.",
                SourceUrl: "https://novel.example/act/2"
            ));

            Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
            Assert.Contains(NotifyCollectionChangedAction.Add, actions);
            Assert.Equal(2, vm.FilteredChapters.Count);
        });
        Assert.Null(syncCtx.CapturedUnhandledException);
    }

    [Fact]
    public async Task Wave3_09_BackupReleasesFileLockAndRepositoryRunsOffCallingThread()
    {
        var backupAsyncMethod = typeof(NovelDatabase).GetMethod("BackupToAsync", BindingFlags.Instance | BindingFlags.Public);
        var restoreAsyncMethod = typeof(NovelDatabase).GetMethod("RestoreFromAsync", BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(backupAsyncMethod);
        Assert.NotNull(restoreAsyncMethod);

        var story = new Story { Title = "Backup & Async DB Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var ch = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "Initial", OriginalText = "Hello" };
        ch.Id = await _repository.InsertChapterAsync(ch);

        string backupPath = Path.Combine(Path.GetTempPath(), $"wave3_bak_{Guid.NewGuid():N}.db");
        try
        {
            await (Task)backupAsyncMethod!.Invoke(_database, new object[] { backupPath })!;
            Assert.True(File.Exists(backupPath));

            // Backup file must NOT stay locked by pooling
            using (var exclusiveOpen = File.Open(backupPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True(exclusiveOpen.Length > 0);
            }
            File.Delete(backupPath);
        }
        finally
        {
            if (File.Exists(backupPath)) try { File.Delete(backupPath); } catch { }
        }

        // Hold an exclusive SQLite write transaction for 350ms; calling UpdateChapterTitleAsync must NOT block the calling thread
        var lockHeld = new ManualResetEventSlim(false);
        var lockerTask = Task.Run(async () =>
        {
            using var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _tempDbPath, Pooling = false }.ToString());
            raw.Open();
            using var beginCmd = raw.CreateCommand();
            beginCmd.CommandText = "BEGIN EXCLUSIVE; INSERT INTO Stories (Title, CreatedAt) VALUES ('ExclusiveLock', '2026-01-01T00:00:00Z');";
            beginCmd.ExecuteNonQuery();
            lockHeld.Set();
            await Task.Delay(350);
            using var commitCmd = raw.CreateCommand();
            commitCmd.CommandText = "COMMIT;";
            commitCmd.ExecuteNonQuery();
        });

        Assert.True(lockHeld.Wait(TimeSpan.FromSeconds(3)));
        var sw = Stopwatch.StartNew();
        Task writeTask = _repository.UpdateChapterTitleAsync(ch.Id, "AfterLockTitle");
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 150, $"Calling thread was blocked synchronously for {sw.ElapsedMilliseconds} ms while SQLite lock was held");
        await Task.WhenAll(lockerTask, writeTask);

        var updated = await _repository.GetChapterByIdAsync(ch.Id);
        Assert.Equal("AfterLockTitle", updated!.Title);
    }

    [Fact]
    public async Task Wave3_10_SyncParagraphTargetsExactChunkAndSaveChunksReplaceAreLinear()
    {
        var story = new Story { Title = "Chunk & Replace Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "s0\n\ns1\n\ns2\n\ns3",
            TranslatedText = "เขาพยักหน้า\n\nเปิดประตู\n\nเขาพยักหน้า\n\nเดินออกไป"
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        // Save 150 chunks including repeated source texts with distinct translations
        var chunkSources = new List<string> { "dup_src", "other_src", "dup_src" };
        for (int i = 3; i < 150; i++) chunkSources.Add($"unique_src_{i}");
        await _repository.SaveChunksAsync(chapter.Id, chunkSources);

        var chunks = await _repository.GetChunksByChapterAsync(chapter.Id);
        Assert.Equal(150, chunks.Count);
        chunks[0].TranslatedText = "คำแปลหนึ่ง (ซ้ำแต่คนละที่)";
        chunks[0].IsCompleted = true;
        chunks[1].TranslatedText = "คำแปลสอง";
        chunks[1].IsCompleted = true;
        chunks[2].TranslatedText = "คำแปลสาม (ซ้ำแต่คนละที่)";
        chunks[2].IsCompleted = true;
        await _repository.UpdateChunkAsync(chunks[0]);
        await _repository.UpdateChunkAsync(chunks[1]);
        await _repository.UpdateChunkAsync(chunks[2]);

        // Re-save preserving existing completed translations for duplicate source chunks
        await _repository.SaveChunksAsync(chapter.Id, chunkSources, forceReset: false);
        var preserved = await _repository.GetChunksByChapterAsync(chapter.Id);
        Assert.Equal("คำแปลหนึ่ง (ซ้ำแต่คนละที่)", preserved[0].TranslatedText);
        Assert.Equal("คำแปลสาม (ซ้ำแต่คนละที่)", preserved[2].TranslatedText);

        // Now set 2 multi-paragraph chunks having an identical first paragraph ("เขาพยักหน้า")
        await _repository.SaveChunksAsync(chapter.Id, new List<string> { "srcA", "srcB" }, forceReset: true);
        var twoChunks = await _repository.GetChunksByChapterAsync(chapter.Id);
        twoChunks[0].TranslatedText = "เขาพยักหน้า\n\nเปิดประตู";
        twoChunks[0].IsCompleted = true;
        twoChunks[1].TranslatedText = "เขาพยักหน้า\n\nเดินออกไป";
        twoChunks[1].IsCompleted = true;
        await _repository.UpdateChunkAsync(twoChunks[0]);
        await _repository.UpdateChunkAsync(twoChunks[1]);

        var syncMethod = typeof(NovelRepository).GetMethod(
            "SyncParagraphTranslationAsync",
            BindingFlags.Instance | BindingFlags.Public,
            null,
            new[] { typeof(Chapter), typeof(string), typeof(string), typeof(int) },
            null);
        Assert.NotNull(syncMethod);

        // Edit paragraph index 2 (chunk 1's first paragraph) using \r\n newlines
        chapter.TranslatedText = "เขาพยักหน้า\n\nเปิดประตู\n\nเขารีบพยักหน้ารับ\n\nเดินออกไป";
        await (Task)syncMethod!.Invoke(_repository, new object[] { chapter, "เขาพยักหน้า\r\n", "เขารีบพยักหน้ารับ", 2 })!;

        var syncedChunks = await _repository.GetChunksByChapterAsync(chapter.Id);
        Assert.Equal("เขาพยักหน้า\n\nเปิดประตู", syncedChunks[0].TranslatedText); // Chunk 0 untouched!
        Assert.Equal("เขารีบพยักหน้ารับ\n\nเดินออกไป", syncedChunks[1].TranslatedText); // Chunk 1 updated!

        // Test ReplaceTranslatedTextInChapterAndChunksAsync with literal "$1 (a+b)" and case-sensitive StringComparison.Ordinal
        var replaceMethod = typeof(NovelRepository).GetMethod(
            "ReplaceTranslatedTextInChapterAndChunksAsync",
            BindingFlags.Instance | BindingFlags.Public,
            null,
            new[] { typeof(Chapter), typeof(string), typeof(string), typeof(StringComparison) },
            null);
        Assert.NotNull(replaceMethod);

        syncedChunks[0].TranslatedText = "Arthur said $1 (old)";
        syncedChunks[1].TranslatedText = "arthur left the room";
        await _repository.UpdateChunkAsync(syncedChunks[0]);
        await _repository.UpdateChunkAsync(syncedChunks[1]);
        chapter.TranslatedText = "Arthur said $1 (old)\n\narthur left the room";

        await (Task)replaceMethod!.Invoke(_repository, new object[] { chapter, "Arthur", "$1 (a+b)", StringComparison.Ordinal })!;
        var replacedChunks = await _repository.GetChunksByChapterAsync(chapter.Id);
        Assert.Equal("$1 (a+b) said $1 (old)", replacedChunks[0].TranslatedText); // literal $1 preserved
        Assert.Equal("arthur left the room", replacedChunks[1].TranslatedText);     // lowercase untouched
    }

    private static string FindRepoRelativeFile(params string[] segments)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(new[] { dir.FullName }.Concat(segments).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not locate repo file: " + Path.Combine(segments));
    }

    private sealed class DummyLlmClient : ILlmClient
    {
        public async IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            cancellationToken.ThrowIfCancellationRequested();
            yield break;
        }

        public IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature,
            string? modelOverride,
            CancellationToken cancellationToken = default)
            => StreamChatAsync(messages, temperature, cancellationToken);

        public IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature,
            string? modelOverride,
            ReasoningEffortMode? reasoningEffortOverride,
            CancellationToken cancellationToken = default)
            => StreamChatAsync(messages, temperature, cancellationToken);

        public Task<List<ModelInfo>> GetModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<ModelInfo>());

        public Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult((true, "OK"));
    }

    private sealed class DedicatedSingleThreadSyncContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        private readonly Thread _thread;
        private volatile bool _disposed;
        public Exception? CapturedUnhandledException { get; private set; }

        public DedicatedSingleThreadSyncContext()
        {
            using var ready = new ManualResetEventSlim(false);
            _thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                ready.Set();
                foreach (var (cb, st) in _queue.GetConsumingEnumerable())
                {
                    try
                    {
                        cb(st);
                    }
                    catch (Exception ex) when (CapturedUnhandledException == null)
                    {
                        CapturedUnhandledException = ex;
                    }
                }
            })
            { IsBackground = true };
            _thread.Start();
            ready.Wait();
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (!_disposed)
            {
                try
                {
                    if (!_queue.IsAddingCompleted)
                    {
                        _queue.Add((d, state));
                        return;
                    }
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            }
            ThreadPool.QueueUserWorkItem(_ => d(state));
        }

        public Task RunAsync(Func<Task> body)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(async _ =>
            {
                try
                {
                    await body();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }, null);
            return tcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }

        public void Dispose()
        {
            _disposed = true;
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(2));
            _queue.Dispose();
        }
    }
}
