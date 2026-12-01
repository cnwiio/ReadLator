using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
using NovelTranslator.Core.Summary;
using Xunit;

namespace NovelTranslator.Tests;

public class MainMenuAndSummaryTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly NovelDatabase _database;
    private readonly NovelRepository _repository;

    public MainMenuAndSummaryTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"test_summary_{Path.GetRandomFileName()}.db");
        _database = new NovelDatabase(_tempDbPath);
        _database.Initialize();
        _repository = new NovelRepository(_database);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var path in new[] { _tempDbPath, _tempDbPath + "-wal", _tempDbPath + "-shm", _tempDbPath + ".pre-restore.bak" })
        {
            if (File.Exists(path))
            {
                try { File.Delete(path); } catch { }
            }
        }
    }

    private sealed class MockSummaryLlmClient : ILlmClient
    {
        private readonly Func<int, IReadOnlyList<ChatMessage>, string?, string> _responder;
        private int _callCount;

        public List<(IReadOnlyList<ChatMessage> Messages, string? ModelOverride)> Calls { get; } = new();

        public MockSummaryLlmClient(Func<int, IReadOnlyList<ChatMessage>, string?, string> responder)
        {
            _responder = responder;
        }

        public async IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature,
            string? modelOverride,
            ReasoningEffortMode? reasoningEffortOverride,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var msgList = messages.ToList();
            Calls.Add((msgList, modelOverride));
            int idx = Interlocked.Increment(ref _callCount);
            string response = _responder(idx, msgList, modelOverride);

            foreach (char ch in response)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return ch.ToString();
                await Task.Yield();
            }
        }

        public IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature,
            CancellationToken cancellationToken = default)
            => StreamChatAsync(messages, temperature, null, null, cancellationToken);

        public Task<List<ModelInfo>> GetModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<ModelInfo>());

        public Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult((true, "OK"));
    }

    [Fact]
    public async Task LegacyDatabaseMigration_AddsSummaryColumnsAndPreservesRows()
    {
        string legacyDbPath = Path.Combine(Path.GetTempPath(), $"test_legacy_{Path.GetRandomFileName()}.db");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={legacyDbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    CREATE TABLE Stories (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Title TEXT NOT NULL,
                        SourceLang TEXT NOT NULL DEFAULT 'English',
                        TargetLang TEXT NOT NULL DEFAULT 'Thai',
                        StyleNotes TEXT NOT NULL DEFAULT '',
                        CreatedAt TEXT NOT NULL
                    );
                    CREATE TABLE Chapters (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        StoryId INTEGER NOT NULL,
                        Ordinal INTEGER NOT NULL,
                        Title TEXT NOT NULL,
                        OriginalText TEXT NOT NULL DEFAULT '',
                        TranslatedText TEXT NOT NULL DEFAULT '',
                        Status INTEGER NOT NULL DEFAULT 0,
                        UpdatedAt TEXT NOT NULL
                    );
                    INSERT INTO Stories (Id, Title, CreatedAt) VALUES (1, 'Legacy Story', '2026-01-01T00:00:00Z');
                    INSERT INTO Chapters (Id, StoryId, Ordinal, Title, OriginalText, TranslatedText, Status, UpdatedAt)
                    VALUES (1, 1, 1, 'Ch 1', 'Hello world', 'สวัสดีโลก', 2, '2026-01-01T00:00:00Z');";
                cmd.ExecuteNonQuery();
            }

            var migratedDb = new NovelDatabase(legacyDbPath);
            migratedDb.Initialize();
            var repo = new NovelRepository(migratedDb);

            var chapter = await repo.GetChapterByIdAsync(1);
            Assert.NotNull(chapter);
            Assert.Equal("Hello world", chapter!.OriginalText);
            Assert.Equal("สวัสดีโลก", chapter.TranslatedText);
            Assert.Equal(ChapterStatus.Translated, chapter.Status);
            Assert.Equal(string.Empty, chapter.SummaryText);
            Assert.Equal(SummaryStatus.NotSummarized, chapter.SummaryStatus);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var f in new[] { legacyDbPath, legacyDbPath + "-wal", legacyDbPath + "-shm" })
            {
                if (File.Exists(f)) try { File.Delete(f); } catch { }
            }
        }
    }

    [Fact]
    public async Task Repository_StatsPreviousSummariesAndTimeline_WorkAsExpected()
    {
        var story = new Story { Title = "Repo Stats Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var c1 = new Chapter { StoryId = story.Id, Ordinal = 1, Title = "Ch 1", OriginalText = "A", TranslatedText = "ก", Status = ChapterStatus.Translated };
        var c2 = new Chapter { StoryId = story.Id, Ordinal = 2, Title = "Ch 2", OriginalText = "B", Status = ChapterStatus.NotTranslated };
        var c3 = new Chapter { StoryId = story.Id, Ordinal = 3, Title = "Ch 3", OriginalText = "C", Status = ChapterStatus.NotTranslated };
        var c4 = new Chapter { StoryId = story.Id, Ordinal = 4, Title = "Ch 4", OriginalText = "D", Status = ChapterStatus.NotTranslated };
        c1.Id = await _repository.InsertChapterAsync(c1);
        c2.Id = await _repository.InsertChapterAsync(c2);
        c3.Id = await _repository.InsertChapterAsync(c3);
        c4.Id = await _repository.InsertChapterAsync(c4);

        await _repository.UpdateChapterSummaryAsync(c1.Id, "สรุปตอน 1", SummaryStatus.Summarized);
        await _repository.UpdateChapterSummaryAsync(c2.Id, "สรุปตอน 2", SummaryStatus.Edited);
        await _repository.UpdateChapterSummaryAsync(c4.Id, "สรุปตอน 4", SummaryStatus.Summarized);

        var stats = (await _repository.GetAllStoryCardStatsAsync()).Single(s => s.StoryId == story.Id);
        Assert.Equal(4, stats.TotalChapters);
        Assert.Equal(1, stats.TranslatedChapters);
        Assert.Equal(3, stats.SummarizedChapters);
        Assert.NotNull(stats.LastUpdatedAt);

        var prevForC4 = await _repository.GetPreviousSummarizedChaptersAsync(story.Id, 4, 2);
        Assert.Equal(2, prevForC4.Count);
        Assert.Equal(new[] { 1, 2 }, prevForC4.Select(c => c.Ordinal).ToArray());

        var timeline = await _repository.GetChapterSummariesForTimelineAsync(story.Id);
        Assert.Equal(new[] { 1, 2, 3, 4 }, timeline.Select(c => c.Ordinal).ToArray());
        Assert.Equal("สรุปตอน 2", timeline[1].SummaryText);
        Assert.Equal(SummaryStatus.Edited, timeline[1].SummaryStatus);
    }

    [Fact]
    public void SummaryPromptBuilder_IncludesStyleCustomPromptGlossaryAndTruncatedContext()
    {
        foreach (SummaryStyle style in Enum.GetValues<SummaryStyle>())
        {
            string sys = SummaryPromptBuilder.BuildSystemPrompt(style, "สำนวนจีนโบราณ", "จงสรุปอย่างเป็นกลาง");
            Assert.Contains("จงสรุปอย่างเป็นกลาง", sys);
            Assert.Contains("สำนวนจีนโบราณ", sys);
            Assert.Contains(SummaryPromptBuilder.GetStyleInstruction(style).Trim(), sys);
        }

        string longPrev = new string('ก', 700);
        var prev = new List<Chapter>
        {
            new() { Ordinal = 1, Title = "ตอนที่ 1", SummaryText = longPrev }
        };
        var glossary = new List<GlossaryEntry>
        {
            new() { SourceTerm = "Lin Feng", TargetTerm = "หลินเฟิง", Notes = "พระเอก" }
        };

        string user = SummaryPromptBuilder.BuildUserPrompt("ตอนที่ 2", "Lin Feng enters the sect.", glossary, prev, SummaryStyle.Detailed);
        Assert.Contains("Lin Feng = หลินเฟิง (พระเอก)", user);
        Assert.Contains("ตอนที่ 1:", user);
        Assert.Contains("...", user);
        Assert.DoesNotContain(longPrev, user);
    }

    [Fact]
    public async Task SummaryPipeline_SinglePassStripsThinkAndUsesSummaryModelOverride()
    {
        var settings = new AppSettings
        {
            ModelName = "main-model",
            SummaryModelName = "summary-fast-model",
            StripThinkTags = true,
            MaxRetryAttempts = 0
        };
        var llm = new MockSummaryLlmClient((_, _, _) => "<think>internal thought</think>\nภาพรวม: พระเอกฝึกวิชาสำเร็จ");
        var pipeline = new SummaryPipeline(llm, settings);

        var story = new Story { Id = 1, Title = "Test" };
        var chapter = new Chapter { Id = 1, StoryId = 1, Ordinal = 1, Title = "ตอนที่ 1" };
        var glossary = new List<GlossaryEntry> { new() { SourceTerm = "Arthur", TargetTerm = "อาเธอร์" } };
        var streamedSnapshots = new List<string>();

        string result = await pipeline.SummarizeChapterAsync(
            chapter,
            "Arthur trained all night.",
            story,
            glossary,
            Array.Empty<Chapter>(),
            SummaryStyle.ConciseBullet,
            onStreamUpdate: s => streamedSnapshots.Add(s));

        Assert.Equal("ภาพรวม: พระเอกฝึกวิชาสำเร็จ", result);
        Assert.Single(llm.Calls);
        Assert.Equal("summary-fast-model", llm.Calls[0].ModelOverride);
        Assert.Contains("Arthur = อาเธอร์", llm.Calls[0].Messages[1].Content);
        Assert.NotEmpty(streamedSnapshots);
    }

    [Fact]
    public async Task SummaryPipeline_MapReduceAndCancellationWork()
    {
        var settings = new AppSettings { MaxRetryAttempts = 0, StripThinkTags = true };
        var llm = new MockSummaryLlmClient((callIdx, msgs, _) =>
            msgs[1].Content.Contains("รวมสรุปย่อยทุกช่วง") ? "บทสรุปรวมสมบูรณ์" : $"สรุปย่อย {callIdx}");

        var pipeline = new SummaryPipeline(llm, settings)
        {
            SinglePassMaxWords = 15,
            MapChunkMaxWords = 8
        };

        string longText = "Paragraph one has several distinct words for testing map reduce chunking.\n\n" +
                          "Paragraph two continues the story with more words for another chunk.\n\n" +
                          "Paragraph three concludes the scene clearly with final words.";

        var story = new Story { Id = 1, Title = "Long Story" };
        var chapter = new Chapter { Id = 1, StoryId = 1, Ordinal = 1, Title = "ตอนยาว" };

        string reduced = await pipeline.SummarizeChapterAsync(
            chapter,
            longText,
            story,
            Array.Empty<GlossaryEntry>(),
            Array.Empty<Chapter>(),
            SummaryStyle.Narrative);

        Assert.Equal("บทสรุปรวมสมบูรณ์", reduced);
        Assert.True(llm.Calls.Count >= 3, $"Expected >= 2 map calls + 1 reduce call, got {llm.Calls.Count}");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pipeline.SummarizeChapterAsync(
                chapter,
                "Short content",
                story,
                Array.Empty<GlossaryEntry>(),
                Array.Empty<Chapter>(),
                SummaryStyle.ConciseBullet,
                cancellationToken: cts.Token));
    }

    [Fact]
    public async Task TextExportImportService_ExportsChapterAndStorySummariesInTxtAndMd()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"export_summary_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var story = new Story { Title = "นิยายทดสอบ" };
            var ch1 = new Chapter { Ordinal = 1, Title = "ตอนที่ 1", SummaryText = "สรุปที่หนึ่ง" };
            var ch2 = new Chapter { Ordinal = 2, Title = "ตอนที่ 2", SummaryText = "" };

            string singleMd = Path.Combine(dir, "ch1.md");
            string singleTxt = Path.Combine(dir, "ch1.txt");
            string storyMd = Path.Combine(dir, "all.md");
            string storyTxt = Path.Combine(dir, "all.txt");

            await TextExportImportService.ExportChapterSummaryAsync(singleMd, ch1, asMarkdown: true);
            await TextExportImportService.ExportChapterSummaryAsync(singleTxt, ch1, asMarkdown: false);
            await TextExportImportService.ExportStorySummariesAsync(storyMd, story, new[] { ch1, ch2 }, asMarkdown: true);
            await TextExportImportService.ExportStorySummariesAsync(storyTxt, story, new[] { ch1, ch2 }, asMarkdown: false);

            Assert.Contains("# ตอนที่ 1", await File.ReadAllTextAsync(singleMd));
            Assert.Contains("สรุปที่หนึ่ง", await File.ReadAllTextAsync(singleTxt));
            string allMd = await File.ReadAllTextAsync(storyMd);
            Assert.Contains("# นิยายทดสอบ — บทสรุปเนื้อหา", allMd);
            Assert.Contains("## ตอนที่ 1", allMd);
            Assert.Contains("*(ยังไม่มีบทสรุป)*", allMd);
            string allTxt = await File.ReadAllTextAsync(storyTxt);
            Assert.Contains("--- ตอนที่ 1 ---", allTxt);
            Assert.Contains("(ยังไม่มีบทสรุป)", allTxt);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task MainViewModel_StartupNavigationSummaryAndTimelineFlow()
    {
        using var syncCtx = new DedicatedSingleThreadSyncContext();
        await syncCtx.RunAsync(async () =>
        {
            // 1. Empty DB -> lands on MainMenu without creating dummy story, FocusMode blocked on MainMenu
            var settings1 = new AppSettings { EnableAutoGlossaryScan = false };
            var vmEmpty = new MainViewModel(settings1, _database, deferInitialLoad: true);
            await vmEmpty.LoadInitialDataAsync();
            Assert.Equal(AppScreenMode.MainMenu, vmEmpty.CurrentScreenMode);
            Assert.True(vmEmpty.IsMainMenuVisible);
            Assert.Empty(vmEmpty.Stories);
            Assert.True(vmEmpty.IsMainMenuEmpty);
            vmEmpty.ToggleFocusMode();
            Assert.False(vmEmpty.IsFocusMode);

            // 2. Seed story with 2 chapters and restore LastWorkspaceMode = Summary
            var story = new Story { Title = "Chronicles of Test" };
            story.Id = await _repository.InsertStoryAsync(story);
            var ch1 = new Chapter
            {
                StoryId = story.Id,
                Ordinal = 1,
                Title = "ตอนที่ 1",
                OriginalText = "Hero leaves village."
            };
            var ch2 = new Chapter
            {
                StoryId = story.Id,
                Ordinal = 2,
                Title = "ตอนที่ 2",
                OriginalText = "Hero meets mentor."
            };
            ch1.Id = await _repository.InsertChapterAsync(ch1);
            ch2.Id = await _repository.InsertChapterAsync(ch2);

            var settings2 = new AppSettings
            {
                EnableAutoGlossaryScan = false,
                LastSelectedStoryId = story.Id,
                LastWorkspaceMode = "Summary",
                MaxRetryAttempts = 0
            };

            int llmCall = 0;
            var vm = new MainViewModel(settings2, _database, deferInitialLoad: true)
            {
                LlmClientFactory = _ => new MockSummaryLlmClient((_, msgs, _) =>
                {
                    llmCall++;
                    return llmCall == 1 ? "สรุปตอนที่ 1 จาก AI" : "สรุปตอนที่ 2 จาก AI";
                })
            };

            await vm.LoadInitialDataAsync();
            Assert.Equal(AppScreenMode.Summary, vm.CurrentScreenMode);
            Assert.True(vm.IsSummaryModeVisible);
            Assert.True(vm.StoryList.IsSummaryMode);
            Assert.Equal("สรุปแล้ว 0 / 2 ตอน (0%)", vm.StoryProgressText);

            // Summarize remaining chapters sequentially
            await vm.SummarizeAllRemainingAsync();
            Assert.Equal(2, llmCall);
            Assert.Equal(SummaryStatus.Summarized, vm.Chapters[0].SummaryStatus);
            Assert.Equal(SummaryStatus.Summarized, vm.Chapters[1].SummaryStatus);
            Assert.Equal("สรุปแล้ว 2 / 2 ตอน (100%)", vm.StoryProgressText);

            // Enter Unified Reading Mode (F10) from Summary Mode: Single chapter -> Continuous -> Jump back
            vm.ToggleFocusMode();
            Assert.True(vm.IsFocusMode);
            Assert.True(vm.IsReadingSingleChapter);
            Assert.False(vm.IsReadingContinuousSummary);
            Assert.Equal("สรุปตอนที่ 1 จาก AI", vm.ActiveReadingBodyText);

            await vm.SetContinuousSummaryReadingAsync();
            Assert.True(vm.Summary.IsContinuousReadingMode);
            Assert.True(vm.IsReadingContinuousSummary);
            Assert.False(vm.IsReadingSingleChapter);
            Assert.Equal(2, vm.Summary.TimelineItems.Count);
            Assert.Equal("สรุปตอนที่ 1 จาก AI", vm.Summary.TimelineItems[0].SummaryText);

            // Jump to chapter exits FocusMode and lands in Summary editor, manual edit marks Edited
            vm.JumpToTimelineChapter(vm.Summary.TimelineItems[0]);
            Assert.False(vm.IsFocusMode);
            vm.Summary.SummaryText = "สรุปตอนที่ 1 แก้ไขเอง";
            Assert.Equal(SummaryStatus.Edited, vm.Chapters[0].SummaryStatus);
            await vm.FlushPendingSaveAsync();

            // Re-enter single-chapter reading in Summary Mode shows edited summary
            vm.SetSingleChapterSummaryReading();
            vm.ToggleFocusMode();
            Assert.True(vm.IsReadingSingleChapter);
            Assert.Equal("สรุปตอนที่ 1 แก้ไขเอง", vm.ActiveReadingBodyText);
            vm.ToggleFocusMode();

            var reloadedCh1 = await _repository.GetChapterByIdAsync(ch1.Id);
            Assert.Equal("สรุปตอนที่ 1 แก้ไขเอง", reloadedCh1!.SummaryText);
            Assert.Equal(SummaryStatus.Edited, reloadedCh1.SummaryStatus);

            // Mode switching Summary -> Translate -> MainMenu
            await vm.SwitchToTranslateModeAsync();
            Assert.Equal(AppScreenMode.Translate, vm.CurrentScreenMode);
            Assert.False(vm.StoryList.IsSummaryMode);
            Assert.Equal("แปลแล้ว 0 / 2 ตอน (0%)", vm.StoryProgressText);

            // FocusMode in Translate Mode reads TranslatedText
            vm.TranslatedText = "คำแปลทดสอบตอน 1";
            vm.ToggleFocusMode();
            Assert.True(vm.IsReadingSingleChapter);
            Assert.False(vm.IsReadingContinuousSummary);
            Assert.Equal("คำแปลทดสอบตอน 1", vm.ActiveReadingBodyText);
            vm.ToggleFocusMode();

            await vm.GoToMainMenuAsync();
            Assert.Equal(AppScreenMode.MainMenu, vm.CurrentScreenMode);
            Assert.Single(vm.FilteredStoryCards);
            Assert.Equal(2, vm.FilteredStoryCards[0].SummarizedChapters);
            Assert.Equal("แปล 1/2 ตอน · สรุป 2/2 ตอน", vm.FilteredStoryCards[0].MetaStatsText);

            await vm.OpenStoryInSummaryModeAsync(vm.FilteredStoryCards[0]);
            Assert.Equal(AppScreenMode.Summary, vm.CurrentScreenMode);
            Assert.True(vm.StoryList.IsSummaryMode);

            await vm.PrepareForCloseAsync();
        });

        Assert.Null(syncCtx.CapturedUnhandledException);
    }

    [Fact]
    public void UnslopAndMenuLayout_InvariantsHold()
    {
        string repoRoot = FindRepoRoot();
        string mainMenuAxaml = File.ReadAllText(Path.Combine(repoRoot, "src", "NovelTranslator.App", "Views", "MainMenuView.axaml"));
        string summaryAxaml = File.ReadAllText(Path.Combine(repoRoot, "src", "NovelTranslator.App", "Views", "SummaryWorkspaceView.axaml"));
        string mainWindowAxaml = File.ReadAllText(Path.Combine(repoRoot, "src", "NovelTranslator.App", "Views", "MainWindow.axaml"));

        // 1. MainMenuView: no ProgressBar, no Classes="primary" inside card ItemTemplate
        Assert.DoesNotContain("<ProgressBar", mainMenuAxaml, StringComparison.Ordinal);
        int cardTemplateStart = mainMenuAxaml.IndexOf("<ItemsControl.ItemTemplate>", StringComparison.Ordinal);
        Assert.True(cardTemplateStart > 0);
        Assert.DoesNotContain("Classes=\"primary\"", mainMenuAxaml.Substring(cardTemplateStart), StringComparison.Ordinal);
        Assert.Contains("MetaStatsText", mainMenuAxaml, StringComparison.Ordinal);

        // 2. SummaryWorkspaceView: no Timeline, no Export buttons, no Copy button, no green #10B981, has FocusMode & pane split
        Assert.DoesNotContain("ExportCurrentSummaryCommand", summaryAxaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ExportStorySummariesCommand", summaryAxaml, StringComparison.Ordinal);
        Assert.DoesNotContain("CopyCurrentSummaryCommand", summaryAxaml, StringComparison.Ordinal);
        Assert.DoesNotContain("#10B981", summaryAxaml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ToggleFocusModeCommand", summaryAxaml, StringComparison.Ordinal);
        Assert.Contains("ToggleOriginalPaneCommand", summaryAxaml, StringComparison.Ordinal);
        Assert.Contains("ToggleTranslatedPaneCommand", summaryAxaml, StringComparison.Ordinal);

        // 3. MainWindow: quiet seg-item header switcher, 3-line menu exports for Summary mode, Unified E-Reader bindings
        Assert.Contains("Classes=\"seg-item\"", mainWindowAxaml, StringComparison.Ordinal);
        Assert.Contains("ExportCurrentSummaryCommand", mainWindowAxaml, StringComparison.Ordinal);
        Assert.Contains("ExportStorySummariesCommand", mainWindowAxaml, StringComparison.Ordinal);
        Assert.Contains("IsReadingContinuousSummary", mainWindowAxaml, StringComparison.Ordinal);
        Assert.Contains("ReadingTranslatedText", mainWindowAxaml, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "NovelTranslator.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate NovelTranslator.sln");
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
                    try { cb(st); }
                    catch (Exception ex) when (CapturedUnhandledException == null) { CapturedUnhandledException = ex; }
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
