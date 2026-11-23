using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using NovelTranslator.App.ViewModels;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;
using NovelTranslator.Core.Translation;
using Xunit;

namespace NovelTranslator.Tests;

/// <summary>
/// Reusable Before/After verification suite covering Wave 1 Crash Immunity &amp; Data-Loss Prevention (#1, #3, #4, #9, #10, #11, #12, #13, #16, #49, #50, #51, #54, #55, #71).
/// </summary>
[Trait("Category", "Wave1")]
public class Wave1CrashAndDataLossTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly NovelDatabase _database;
    private readonly NovelRepository _repository;

    public Wave1CrashAndDataLossTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"test_wave1_{Path.GetRandomFileName()}.db");
        _database = new NovelDatabase(_tempDbPath);
        _database.Initialize();
        _repository = new NovelRepository(_database);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_tempDbPath))
        {
            try { File.Delete(_tempDbPath); } catch { }
        }
        string wal = _tempDbPath + "-wal";
        string shm = _tempDbPath + "-shm";
        string bak = _tempDbPath + ".pre-restore.bak";
        foreach (var extra in new[] { wal, shm, bak })
        {
            if (File.Exists(extra))
            {
                try { File.Delete(extra); } catch { }
            }
        }
    }

    [Fact]
    public async Task Wave1_01_TwoPassPolishResume_NoDuplicationAndReusesDrafts()
    {
        var story = new Story { Title = "Wave1 TwoPass Resume Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "Chunk one here.\n\nChunk two here.\n\nChunk three here."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        var settings = new AppSettings
        {
            Backend = BackendType.LmStudio,
            EnablePolishMode = true,
            MaxChunkWords = 3,
            MaxRetryAttempts = 0
        };

        // Call 1..3: Pass 1 drafts ("ร่างหนึ่ง", "ร่างสอง", "ร่างสาม")
        // Call 4: Pass 2 chunk 0 polished ("เกลาหนึ่ง")
        // Call 5: simulates cancellation right when Pass 2 chunk 1 starts
        using var cts = new CancellationTokenSource();
        var firstRunLlm = new ScriptedLlmClient(callIdx =>
        {
            return callIdx switch
            {
                1 => "ร่างหนึ่ง",
                2 => "ร่างสอง",
                3 => "ร่างสาม",
                4 => "เกลาหนึ่ง",
                5 => throw new OperationCanceledException(cts.Token),
                _ => string.Empty
            };
        });

        var firstPipeline = new TranslationPipeline(_repository, firstRunLlm, settings);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await firstPipeline.TranslateChapterAsync(story, chapter, new Progress<TranslationProgressInfo>(), cancellationToken: cts.Token));

        // Resume with Two-Pass Polish: only chunk 1 and chunk 2 still need Pass 2 polish ("เกลาสอง", "เกลาสาม").
        // Drafts from Pass 1 ("ร่างสอง", "ร่างสาม") must be reused without re-running Pass 1 or duplicating text!
        var resumeLlm = new ScriptedLlmClient(callIdx => callIdx switch
        {
            1 => "เกลาสอง",
            2 => "เกลาสาม",
            _ => "ไม่ควรถูกเรียก"
        });

        var reloadedChapter = await _repository.GetChapterByIdAsync(chapter.Id);
        Assert.NotNull(reloadedChapter);

        var resumePipeline = new TranslationPipeline(_repository, resumeLlm, settings);
        await resumePipeline.TranslateChapterAsync(story, reloadedChapter!, new Progress<TranslationProgressInfo>());

        Assert.Equal("เกลาหนึ่ง\n\nเกลาสอง\n\nเกลาสาม", reloadedChapter!.TranslatedText);
        Assert.Equal(ChapterStatus.Translated, reloadedChapter.Status);
        Assert.Equal(2, resumeLlm.CallCount);
    }

    [Fact]
    public async Task Wave1_02_ParallelSqliteTransactions_UseBeginImmediateWithoutSqliteBusy()
    {
        string repoPath = FindRepoRelativeFile("src", "NovelTranslator.Core", "Data", "NovelRepository.cs");
        string repoSource = await File.ReadAllTextAsync(repoPath);

        // Every write transaction in NovelRepository.cs must start immediately (BeginTransaction(deferred: false))
        // so WAL read-then-write upgrades cannot throw SQLITE_BUSY bypassing busy_timeout.
        var matches = Regex.Matches(repoSource, @"\bBeginTransaction\(([^)]*)\)");
        Assert.True(matches.Count >= 7, $"Expected at least 7 transactions in NovelRepository.cs, found {matches.Count}");
        foreach (Match m in matches)
        {
            Assert.Contains("deferred: false", m.Value, StringComparison.Ordinal);
        }

        // Stress-test 8 parallel workers performing overlapping transactions on the same SQLite DB
        var story = new Story { Title = "Concurrency Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapters = new List<Chapter>();
        for (int i = 0; i < 8; i++)
        {
            var ch = new Chapter
            {
                StoryId = story.Id,
                Ordinal = i + 1,
                Title = $"Ch {i + 1}",
                OriginalText = $"Alpha {i}.\n\nBeta {i}."
            };
            ch.Id = await _repository.InsertChapterAsync(ch);
            chapters.Add(ch);
        }

        var workers = chapters.Select((ch, idx) => Task.Run(async () =>
        {
            for (int r = 0; r < 10; r++)
            {
                await _repository.SaveChunksAsync(ch.Id, new List<string> { $"Alpha {idx}.", $"Beta {idx}." });
                var chunks = await _repository.GetChunksByChapterAsync(ch.Id);
                await _repository.SaveChunkProgressAsync(
                    chunks[0].Id,
                    $"แปล {idx}-{r}",
                    isCompleted: true,
                    hasWarning: false,
                    warningMessage: "",
                    ch.Id,
                    $"แปล {idx}-{r}",
                    ChapterStatus.Translating);
                await _repository.BulkInsertUniqueGlossaryEntriesAsync(new[]
                {
                    new GlossaryEntry
                    {
                        StoryId = story.Id,
                        SourceTerm = $"Term_{idx}_{r}",
                        TargetTerm = $"คำ_{idx}_{r}",
                        Category = GlossaryCategory.Term
                    }
                });
            }
        }));

        await Task.WhenAll(workers);
    }

    [Fact]
    public async Task Wave1_03_RestoreFrom_RejectsMissingOrCorruptBackupWithoutWipingLiveDb()
    {
        var story = new Story { Title = "Live Protected Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var chapter = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Do Not Wipe",
            OriginalText = "Important chapter text."
        };
        chapter.Id = await _repository.InsertChapterAsync(chapter);

        string tempDir = Path.Combine(Path.GetTempPath(), $"wave1_restore_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1. Missing file must throw and must NOT create a blank file or wipe live DB
            string missingPath = Path.Combine(tempDir, "does-not-exist.db");
            Assert.ThrowsAny<Exception>(() => _database.RestoreFrom(missingPath));
            Assert.False(File.Exists(missingPath));

            // 2. Empty valid SQLite file (missing NovelTranslator tables) must be rejected
            string emptySqlitePath = Path.Combine(tempDir, "empty-sqlite.db");
            using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = emptySqlitePath, Pooling = false }.ToString()))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "CREATE TABLE Dummy (X INT);";
                cmd.ExecuteNonQuery();
            }
            Assert.ThrowsAny<Exception>(() => _database.RestoreFrom(emptySqlitePath));

            // 3. Corrupt non-SQLite file must be rejected
            string corruptPath = Path.Combine(tempDir, "corrupt.db");
            await File.WriteAllTextAsync(corruptPath, "not a sqlite database at all");
            Assert.ThrowsAny<Exception>(() => _database.RestoreFrom(corruptPath));

            // Verify live data is completely intact
            var stories = await _repository.GetAllStoriesAsync();
            Assert.Single(stories);
            Assert.Equal("Live Protected Story", stories[0].Title);
            var chs = await _repository.GetChaptersByStoryAsync(story.Id);
            Assert.Single(chs);
            Assert.Equal("Important chapter text.", chs[0].OriginalText);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task Wave1_04_MainWindowClosing_GuardsDoubleClickWhileFlushingAndHandlesException()
    {
        var mainWindowType = typeof(NovelTranslator.App.App).Assembly.GetType("NovelTranslator.App.Views.MainWindow");
        Assert.NotNull(mainWindowType);

        var coordinatorType = mainWindowType!.GetNestedType("CloseFlushCoordinator", BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(coordinatorType);

        var coord = Activator.CreateInstance(coordinatorType!, nonPublic: true);
        Assert.NotNull(coord);

        var handleMethod = coordinatorType!.GetMethod("HandleClosingAsync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(handleMethod);

        // Case 1: Flushing in progress blocks a second close request until flush completes cleanly
        var flushStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flushRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int closeInvokeCount = 0;
        int stopWifiCount = 0;

        Task<bool> CallHandle(bool hasPending, Func<Task> prepare) =>
            (Task<bool>)handleMethod!.Invoke(coord, new object[]
            {
                hasPending,
                prepare,
                new Action(() => closeInvokeCount++),
                new Action(() => stopWifiCount++)
            })!;

        var firstCloseTask = CallHandle(true, async () =>
        {
            flushStarted.TrySetResult();
            await flushRelease.Task;
        });

        await flushStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Second click while Flushing must ALSO cancel (return true = cancel) and NOT bypass flush
        bool secondShouldCancel = await CallHandle(true, () => Task.CompletedTask);
        Assert.True(secondShouldCancel);
        Assert.Equal(0, stopWifiCount);

        flushRelease.TrySetResult();
        bool firstShouldCancel = await firstCloseTask;
        Assert.True(firstShouldCancel);
        Assert.Equal(1, closeInvokeCount);

        // Final close once ReadyToClose must proceed without canceling (return false) and stop Wi-Fi server
        bool finalShouldCancel = await CallHandle(false, () => Task.CompletedTask);
        Assert.False(finalShouldCancel);
        Assert.Equal(1, stopWifiCount);

        // Case 2: Exception in PrepareForCloseAsync must NOT crash and must recover to ReadyToClose
        var coordErr = Activator.CreateInstance(coordinatorType, nonPublic: true)!;
        bool errShouldCancel = await (Task<bool>)handleMethod.Invoke(coordErr, new object[]
        {
            true,
            new Func<Task>(() => throw new IOException("simulated disk flush failure")),
            new Action(() => closeInvokeCount++),
            new Action(() => stopWifiCount++)
        })!;
        Assert.True(errShouldCancel);
        bool afterErrShouldCancel = await (Task<bool>)handleMethod.Invoke(coordErr, new object[]
        {
            false,
            new Func<Task>(() => Task.CompletedTask),
            new Action(() => closeInvokeCount++),
            new Action(() => stopWifiCount++)
        })!;
        Assert.False(afterErrShouldCancel);
    }

    [Fact]
    public async Task Wave1_05_RapidStorySwitch_HandlesDbErrorSafelyAndPreventsCrossStoryMixing()
    {
        var storyA = new Story { Title = "Story A" };
        var storyB = new Story { Title = "Story B" };
        storyA.Id = await _repository.InsertStoryAsync(storyA);
        storyB.Id = await _repository.InsertStoryAsync(storyB);

        // Mark Ch A1 as Translating so switching to Story A triggers UpdateChapterAsync recovery
        var chA1 = new Chapter { StoryId = storyA.Id, Ordinal = 1, Title = "A1", OriginalText = "A1 text", Status = ChapterStatus.Translating };
        var chB1 = new Chapter { StoryId = storyB.Id, Ordinal = 1, Title = "B1", OriginalText = "B1 text", Status = ChapterStatus.NotTranslated };
        chA1.Id = await _repository.InsertChapterAsync(chA1);
        chB1.Id = await _repository.InsertChapterAsync(chB1);

        // Verify cancellation/version guard exists on MainViewModel
        Assert.NotNull(typeof(MainViewModel).GetField("_storyLoadVersion", BindingFlags.Instance | BindingFlags.NonPublic));

        // Fail DB update ONLY for Story A's chapter via SQLite trigger
        using (var conn = _database.CreateConnection())
        {
            await conn.ExecuteAsync($@"
                CREATE TRIGGER trg_fail_story_a BEFORE UPDATE ON Chapters
                WHEN NEW.Id = {chA1.Id}
                BEGIN
                    SELECT RAISE(ABORT, 'simulated story A load failure');
                END;");
        }

        using var syncCtx = new DedicatedSingleThreadSyncContext();
        await syncCtx.RunAsync(async () =>
        {
            var vm = new MainViewModel(new AppSettings(), _database, deferInitialLoad: true);
            vm.Stories.Add(storyA);
            vm.Stories.Add(storyB);

            // Switch to Story A (will hit SQLite error during async void OnSelectedStoryChanged),
            // then switch to Story B immediately.
            vm.SelectedStory = storyA;
            vm.SelectedStory = storyB;
            for (int i = 0; i < 60 && vm.Chapters.Count == 0; i++) await Task.Delay(15);
            await Task.Delay(100);

            Assert.Same(storyB, vm.SelectedStory);
            Assert.Single(vm.Chapters);
            Assert.Equal(storyB.Id, vm.Chapters[0].StoryId);
        });

        Assert.Null(syncCtx.CapturedUnhandledException);
    }

    [Fact]
    public async Task Wave1_06_AutoSaveAndInFlightSaves_TrackedForCloseAndFlushed()
    {
        // Verify SaveCurrentChapterAsync / _activeSaveTasks tracking exists on MainViewModel
        Assert.NotNull(typeof(MainViewModel).GetProperty("HasInFlightSaves", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));

        var story = new Story { Title = "AutoSave Close Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "Ch 1", OriginalText = "Initial text" };
        ch1.Id = await _repository.InsertChapterAsync(ch1);

        using var syncCtx = new DedicatedSingleThreadSyncContext();
        await syncCtx.RunAsync(async () =>
        {
            var vm = new MainViewModel(new AppSettings(), _database, deferInitialLoad: true);
            vm.Stories.Add(story);
            vm.SelectedStory = story;
            for (int i = 0; i < 60 && vm.SelectedChapter == null; i++)
            {
                await Task.Delay(15);
            }

            vm.OriginalText = "Unsaved focus-mode edit";
            Assert.True(vm.HasPendingAutoSave);

            // ToggleFocusMode stops _autoSaveTimer and starts background save
            vm.ToggleFocusMode();
            await vm.PrepareForCloseAsync();
        });

        Assert.Null(syncCtx.CapturedUnhandledException);
        var saved = await _repository.GetChapterByIdAsync(ch1.Id);
        Assert.NotNull(saved);
        Assert.Equal("Unsaved focus-mode edit", saved!.OriginalText);
    }

    [Fact]
    public async Task Wave1_07_TranslationInTaskRun_DoesNotMutateUiChapterOffCallingThread()
    {
        var story = new Story { Title = "Thread Affinity Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "Ch 1", OriginalText = "Hello UI thread safety." };
        ch1.Id = await _repository.InsertChapterAsync(ch1);

        using var uiThreadCtx = new DedicatedSingleThreadSyncContext();
        int uiThreadId = uiThreadCtx.ThreadId;
        var propertyChangedThreads = new ConcurrentBag<int>();

        await uiThreadCtx.RunAsync(async () =>
        {
            var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = false }, _database, deferInitialLoad: true)
            {
                LlmClientFactory = _ => new ScriptedLlmClient(async (_, _) =>
                {
                    await Task.Yield();
                    return "สวัสดีความปลอดภัยเธรด";
                })
            };
            vm.Stories.Add(story);
            vm.SelectedStory = story;
            for (int i = 0; i < 60 && vm.SelectedChapter == null; i++) await Task.Delay(15);

            var uiChapter = vm.SelectedChapter!;
            uiChapter.PropertyChanged += (_, _) => propertyChangedThreads.Add(Environment.CurrentManagedThreadId);

            await vm.StartTranslationAsync();
            Assert.Equal(ChapterStatus.Translated, uiChapter.Status);
            Assert.Equal("สวัสดีความปลอดภัยเธรด", uiChapter.TranslatedText);
        });

        Assert.NotEmpty(propertyChangedThreads);
        Assert.All(propertyChangedThreads, tid => Assert.Equal(uiThreadId, tid));
    }

    [Fact]
    public async Task Wave1_08_RefreshActiveGlossary_ThreadSafeVersionedAndUpdatesParagraphBadges()
    {
        var story = new Story { Title = "Glossary Sync Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        await _repository.InsertGlossaryEntryAsync(new GlossaryEntry { StoryId = story.Id, SourceTerm = "Dragon", TargetTerm = "มังกร" });
        await _repository.InsertGlossaryEntryAsync(new GlossaryEntry { StoryId = story.Id, SourceTerm = "Phoenix", TargetTerm = "ฟีนิกซ์" });

        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "Ch 1", OriginalText = "The Dragon flies over the mountain." };
        var ch2 = new Chapter { StoryId = story.Id, Ordinal = 2, Title = "Ch 2", OriginalText = "The Phoenix rises from the ashes." };
        ch1.Id = await _repository.InsertChapterAsync(ch1);
        ch2.Id = await _repository.InsertChapterAsync(ch2);

        using var syncCtx = new DedicatedSingleThreadSyncContext();
        await syncCtx.RunAsync(async () =>
        {
            var vm = new MainViewModel(new AppSettings(), _database, deferInitialLoad: true);
            vm.Stories.Add(story);
            vm.SelectedStory = story;
            for (int i = 0; i < 60 && (vm.Chapters.Count < 2 || vm.SelectedChapter == null || string.IsNullOrEmpty(vm.OriginalText)); i++) await Task.Delay(15);

            vm.SelectedChapter = vm.Chapters[0];
            vm.SetParagraphMode(true);
            await vm.Editor.RefreshActiveGlossaryAsync(story.Id, vm.OriginalText);
            Assert.Contains(vm.Editor.ActiveGlossary, g => g.SourceTerm == "Dragon");

            // Switch to Chapter 2 and wait for lazy chapter load + glossary refresh
            vm.SelectedChapter = vm.Chapters[1];
            for (int i = 0; i < 120 && (!vm.Chapters[1].IsContentLoaded || string.IsNullOrEmpty(vm.OriginalText)); i++) await Task.Delay(15);
            await vm.Editor.RefreshActiveGlossaryAsync(story.Id, vm.OriginalText);

            Assert.Single(vm.Editor.ActiveGlossary);
            Assert.Equal("Phoenix", vm.Editor.ActiveGlossary[0].SourceTerm);
            Assert.Single(vm.Editor.ParagraphPairs);
            Assert.Contains(vm.Editor.ParagraphPairs[0].MatchedGlossary, g => g.SourceTerm == "Phoenix");
            Assert.DoesNotContain(vm.Editor.ParagraphPairs[0].MatchedGlossary, g => g.SourceTerm == "Dragon");
        });
        Assert.Null(syncCtx.CapturedUnhandledException);
    }

    [Fact]
    public async Task Wave1_09_CancelBackgroundGlossaryAndStopTranslation_NoObjectDisposedException()
    {
        var story = new Story { Title = "CTS Safe Dispose Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "Ch 1", OriginalText = "Arthur drew his sword." };
        ch1.Id = await _repository.InsertChapterAsync(ch1);

        var glossaryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var glossaryRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int call = 0;

        var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = true }, _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => new ScriptedLlmClient(async (_, _) =>
            {
                call++;
                if (call == 1) return "อาเธอร์ชักดาบออกมา";
                glossaryEntered.TrySetResult();
                await glossaryRelease.Task;
                return "[]";
            })
        };
        vm.Stories.Add(story);
        vm.SelectedStory = story;
        for (int i = 0; i < 60 && vm.SelectedChapter == null; i++) await Task.Delay(15);

        await vm.StartTranslationAsync();
        await glossaryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var ctsField = typeof(MainViewModel).GetField("_backgroundGlossaryCts", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(ctsField);
        var capturedCts = ctsField!.GetValue(vm) as CancellationTokenSource;
        Assert.NotNull(capturedCts);

        // StopTranslation cancels background scan without disposing the CTS while the background task still owns it
        vm.StopTranslation();
        vm.StopTranslation();

        bool disposedEarly = false;
        try
        {
            _ = capturedCts!.Token;
        }
        catch (ObjectDisposedException)
        {
            disposedEarly = true;
        }
        Assert.False(disposedEarly);

        glossaryRelease.TrySetResult();
        if (vm.LastBackgroundGlossaryTask != null)
        {
            await vm.LastBackgroundGlossaryTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        // After owning task completes, it should cleanly dispose capturedCts
        Assert.Throws<ObjectDisposedException>(() => _ = capturedCts!.Token);
    }

    [Fact]
    public async Task Wave1_10_ChapterTitleEditedDuringTranslation_PersistedToDatabase()
    {
        var story = new Story { Title = "Title Edit Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "ชื่อเดิม", OriginalText = "Sword light flashed." };
        ch1.Id = await _repository.InsertChapterAsync(ch1);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = false }, _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => new ScriptedLlmClient(async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
                return "แสงกระบี่วาบผ่าน";
            })
        };
        vm.Stories.Add(story);
        vm.SelectedStory = story;
        for (int i = 0; i < 60 && vm.SelectedChapter == null; i++) await Task.Delay(15);

        var translateTask = vm.StartTranslationAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        vm.ChapterTitleEdit = "ชื่อตอนใหม่ระหว่างแปล";
        await vm.SaveCurrentChapterAsync();

        release.TrySetResult();
        await translateTask;

        var dbCh = await _repository.GetChapterByIdAsync(ch1.Id);
        Assert.NotNull(dbCh);
        Assert.Equal("ชื่อตอนใหม่ระหว่างแปล", dbCh!.Title);
        Assert.Equal("แสงกระบี่วาบผ่าน", dbCh.TranslatedText);
    }

    [Fact]
    public async Task Wave1_11_BatchTranslateOtherChapter_FlushesUnsavedEditsOnSelectedChapter()
    {
        var story = new Story { Title = "Flush Before Batch Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "Ch 1", OriginalText = "Original saved on Ch1" };
        var ch2 = new Chapter { StoryId = story.Id, Ordinal = 2, Title = "Ch 2", OriginalText = "Translate Ch2 only." };
        ch1.Id = await _repository.InsertChapterAsync(ch1);
        ch2.Id = await _repository.InsertChapterAsync(ch2);

        var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = false }, _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => new ScriptedLlmClient(_ => "แปลตอนที่สองแล้ว")
        };
        vm.Stories.Add(story);
        vm.SelectedStory = story;
        for (int i = 0; i < 60 && vm.Chapters.Count < 2; i++) await Task.Delay(15);

        // Select Ch 1 and make unsaved edits
        vm.SelectedChapter = vm.Chapters[0];
        vm.OriginalText = "Unsaved edit on Ch1";
        Assert.True(vm.HasPendingAutoSave);

        // Check ONLY Ch 2 for translation while Ch 1 has pending unsaved edits
        vm.Chapters[0].IsSelected = false;
        vm.Chapters[1].IsSelected = true;

        await vm.StartTranslationAsync();

        var reloadedCh1 = await _repository.GetChapterByIdAsync(ch1.Id);
        Assert.NotNull(reloadedCh1);
        Assert.Equal("Unsaved edit on Ch1", reloadedCh1!.OriginalText);
    }

    [Fact]
    public async Task Wave1_12_PersistInterruptedChapterStatus_SwallowsDbErrorInsideCatchBlock()
    {
        var story = new Story { Title = "Catch DB Error Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "Ch 1", OriginalText = "Cancel me cleanly." };
        ch1.Id = await _repository.InsertChapterAsync(ch1);

        // Fail ONLY non-Translating updates (so initial Translating update succeeds, but PersistInterruptedChapterStatusAsync hits SqliteException)
        using (var conn = _database.CreateConnection())
        {
            await conn.ExecuteAsync(@"
                CREATE TRIGGER trg_fail_interrupted_update BEFORE UPDATE ON Chapters
                WHEN NEW.Status != 1
                BEGIN
                    SELECT RAISE(ABORT, 'simulated db lock during cancel recovery');
                END;");
        }

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = new MainViewModel(new AppSettings { EnableAutoGlossaryScan = false }, _database, deferInitialLoad: true);
        vm.LlmClientFactory = _ => new ScriptedLlmClient(async (_, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(5000, ct);
            return "never";
        });
        vm.Stories.Add(story);
        vm.SelectedStory = story;
        for (int i = 0; i < 60 && vm.SelectedChapter == null; i++) await Task.Delay(15);

        var translateTask = vm.StartTranslationAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.StopTranslation();

        // Must NOT throw unhandled SqliteException out of catch block!
        await translateTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.IsTranslating);
    }

    [Fact]
    public async Task Wave1_13_UndoDeleteChapter_PreservesBufferAcrossStoriesAndResetsIsSelected()
    {
        var storyA = new Story { Title = "Story A" };
        var storyB = new Story { Title = "Story B" };
        storyA.Id = await _repository.InsertStoryAsync(storyA);
        storyB.Id = await _repository.InsertStoryAsync(storyB);

        var chA1 = new Chapter { StoryId = storyA.Id, Ordinal = 1, Title = "Ch A1", OriginalText = "Keep A1 safe." };
        var chA2 = new Chapter { StoryId = storyA.Id, Ordinal = 2, Title = "Ch A2", OriginalText = "A2 text." };
        var chB1 = new Chapter { StoryId = storyB.Id, Ordinal = 1, Title = "Ch B1", OriginalText = "B1 text." };
        chA1.Id = await _repository.InsertChapterAsync(chA1);
        chA2.Id = await _repository.InsertChapterAsync(chA2);
        chB1.Id = await _repository.InsertChapterAsync(chB1);

        var vm = new MainViewModel(new AppSettings(), _database, deferInitialLoad: true)
        {
            RequestConfirmDialog = _ => Task.FromResult(true)
        };
        vm.Stories.Add(storyA);
        vm.Stories.Add(storyB);
        vm.SelectedStory = storyA;
        for (int i = 0; i < 60 && vm.Chapters.Count < 2; i++) await Task.Delay(15);

        // Mark Ch A1 selected and delete it
        vm.Chapters[0].IsSelected = true;
        await vm.DeleteChapterAsync();
        Assert.Single(vm.Chapters);
        Assert.True(vm.CanUndoDeleteChapter);

        // Switch to Story B: Undo must NOT show enabled and calling Undo must NOT wipe Story A's buffer!
        vm.SelectedStory = storyB;
        for (int i = 0; i < 60 && vm.Chapters.Count != 1; i++) await Task.Delay(15);
        Assert.False(vm.CanUndoDeleteChapter);
        await vm.UndoDeleteChapterAsync();

        // Switch back to Story A: Ch A1 undo buffer must still work, and restored IsSelected must be false
        vm.SelectedStory = storyA;
        for (int i = 0; i < 60 && vm.Chapters.Count != 1; i++) await Task.Delay(15);
        Assert.True(vm.CanUndoDeleteChapter);

        await vm.UndoDeleteChapterAsync();
        Assert.Equal(2, vm.Chapters.Count);
        var restored = vm.Chapters.FirstOrDefault(c => c.Title == "Ch A1");
        Assert.NotNull(restored);
        Assert.False(restored!.IsSelected);
    }

    [Fact]
    public async Task Wave1_14_RetranslateParagraphAndScanNewTerms_TrackCloseWorkLockChapterAndMarkSaved()
    {
        var story = new Story { Title = "Track Close Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var ch1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "Ch 1", OriginalText = "Hero entered the hall." };
        ch1.Id = await _repository.InsertChapterAsync(ch1);

        var paraEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paraRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int call = 0;

        var vm = new MainViewModel(new AppSettings(), _database, deferInitialLoad: true)
        {
            LlmClientFactory = _ => new ScriptedLlmClient(async (_, _) =>
            {
                call++;
                if (call == 1)
                {
                    paraEntered.TrySetResult();
                    await paraRelease.Task;
                    return "วีรบุรุษเดินเข้าสู่โถง";
                }
                scanEntered.TrySetResult();
                await scanRelease.Task;
                return "[]";
            })
        };
        vm.Stories.Add(story);
        vm.SelectedStory = story;
        for (int i = 0; i < 60 && vm.SelectedChapter == null; i++) await Task.Delay(15);

        vm.SetParagraphMode(true);
        var pair = vm.Editor.ParagraphPairs[0];

        var paraTask = vm.RetranslateParagraphInPlaceAsync(pair);
        await paraEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var activeTaskField = typeof(MainViewModel).GetField("_activeTranslationTask", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(activeTaskField);
        Assert.NotNull(activeTaskField!.GetValue(vm));
        Assert.True(vm.HasPendingCloseWork);

        paraRelease.TrySetResult();
        await paraTask;
        Assert.False(vm.HasPendingAutoSave);

        var scanTask = vm.ScanNewTermsAsync();
        await scanEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(activeTaskField.GetValue(vm));
        Assert.True(vm.HasPendingCloseWork);

        scanRelease.TrySetResult();
        await scanTask;
        Assert.Null(activeTaskField.GetValue(vm));
    }

    [Fact]
    public async Task Wave1_15_GlobalExceptionHandlers_LogToCrashFileWithoutCrashing()
    {
        var appType = typeof(NovelTranslator.App.App);
        var registerMethod = appType.GetMethod("RegisterGlobalExceptionHandlers", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        var logMethod = appType.GetMethod("LogUnhandledException", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

        Assert.NotNull(registerMethod);
        Assert.NotNull(logMethod);

        registerMethod!.Invoke(null, null);

        string tempDir = Path.Combine(Path.GetTempPath(), $"wave1_crashlog_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string logPath = Path.Combine(tempDir, "crash.log");
            logMethod!.Invoke(null, new object?[] { "Wave1TestSource", new InvalidOperationException("wave1-boom"), logPath });

            Assert.True(File.Exists(logPath));
            string content = await File.ReadAllTextAsync(logPath);
            Assert.Contains("Wave1TestSource", content);
            Assert.Contains("wave1-boom", content);

            // Logging to an invalid directory/path must never throw
            string badPath = Path.Combine(tempDir, "missing\\con\\nul\\bad.log");
            logMethod.Invoke(null, new object?[] { "BadPath", new Exception("ignore"), badPath });
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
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

    private sealed class ScriptedLlmClient : ILlmClient
    {
        private readonly Func<int, CancellationToken, Task<string>> _handler;
        public int CallCount { get; private set; }

        public ScriptedLlmClient(Func<int, string> syncHandler)
            => _handler = (idx, _) => Task.FromResult(syncHandler(idx));

        public ScriptedLlmClient(Func<int, CancellationToken, Task<string>> handler)
            => _handler = handler;

        public IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature,
            CancellationToken cancellationToken = default)
            => StreamChatAsync(messages, temperature, null, null, cancellationToken);

        public IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature,
            string? modelOverride,
            CancellationToken cancellationToken = default)
            => StreamChatAsync(messages, temperature, modelOverride, null, cancellationToken);

        public async IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature,
            string? modelOverride,
            ReasoningEffortMode? reasoningEffortOverride,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            int idx = ++CallCount;
            string reply = await _handler(idx, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            yield return reply;
        }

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
        public int ThreadId { get; private set; }
        public Exception? CapturedUnhandledException { get; private set; }

        public DedicatedSingleThreadSyncContext()
        {
            using var ready = new ManualResetEventSlim(false);
            _thread = new Thread(() =>
            {
                ThreadId = Environment.CurrentManagedThreadId;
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
            return tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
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
