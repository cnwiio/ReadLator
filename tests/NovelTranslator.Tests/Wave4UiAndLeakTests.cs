using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using Microsoft.Data.Sqlite;
using NovelTranslator.App.ViewModels;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;
using Xunit;

namespace NovelTranslator.Tests;

/// <summary>
/// Reusable Before/After verification suite covering Wave 4 UI Virtualization, Smoothness, Streaming &amp; Leaks
/// (#14, #15, #48, #52, #53, #56-#60, #62-#70, #72-#74, #104-#109, #111-#124).
/// Uses reflection for newly introduced Wave 4 members so the suite compiles cleanly against v7.21 Before baseline.
/// </summary>
[Trait("Category", "Wave4")]
public class Wave4UiAndLeakTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly NovelDatabase _database;
    private readonly NovelRepository _repository;

    public Wave4UiAndLeakTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"test_wave4_{Path.GetRandomFileName()}.db");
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

    [Fact]
    public void Wave4_01_ParagraphMode_UsesVirtualizingListBoxAndMinimalParentBindings()
    {
        string axaml = File.ReadAllText(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "MainWindow.axaml"));

        // #14: Must NOT wrap ItemsControl in a ScrollViewer (breaks UI virtualization)
        Assert.DoesNotContain("<ItemsControl ItemsSource=\"{Binding Editor.ParagraphPairs}\">", axaml, StringComparison.Ordinal);
        Assert.Contains("ItemsSource=\"{Binding Editor.ParagraphPairs}\"", axaml, StringComparison.Ordinal);
        Assert.Contains("<ListBox x:Name=\"ParagraphListBox\"", axaml, StringComparison.Ordinal);

        // Must inherit FontFamily/FontSize at the ListBox level rather than duplicating $parent[Window] font bindings per row
        int listBoxStart = axaml.IndexOf("<ListBox x:Name=\"ParagraphListBox\"", StringComparison.Ordinal);
        int listBoxEnd = axaml.IndexOf("</ListBox>", listBoxStart, StringComparison.Ordinal);
        Assert.True(listBoxStart > 0 && listBoxEnd > listBoxStart);
        string listBoxSlice = axaml.Substring(listBoxStart, listBoxEnd - listBoxStart);

        Assert.Contains("FontFamily=\"{Binding EditorFontFamilyObject}\"", listBoxSlice, StringComparison.Ordinal);
        int itemTemplateStart = listBoxSlice.IndexOf("<ListBox.ItemTemplate>", StringComparison.Ordinal);
        Assert.True(itemTemplateStart > 0);
        string templateSlice = listBoxSlice.Substring(itemTemplateStart);
        Assert.DoesNotContain("$parent[Window].((vm:MainViewModel)DataContext).EditorFontFamily", templateSlice, StringComparison.Ordinal);
        Assert.DoesNotContain("$parent[Window].((vm:MainViewModel)DataContext).EditorFontSize", templateSlice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave4_02_SearchReplace_PreviewRunsOffThreadWithCapBatchAndSingleTransactionReplace()
    {
        // #15 & #57: Preview off-thread with cap <= 500, batch collection reset, IsBusy, single-tx replace without marking unchanged chapters Edited
        var story = new Story { Title = "Wave4 SearchReplace Story" };
        story.Id = await _repository.InsertStoryAsync(story);

        var chapters = new List<Chapter>();
        string repeatedLine = string.Join(" ", Enumerable.Repeat("hero_token", 50));
        for (int i = 1; i <= 20; i++)
        {
            var ch = new Chapter
            {
                StoryId = story.Id,
                Ordinal = i,
                Title = $"Ch {i}",
                OriginalText = $"Src {i}",
                TranslatedText = i <= 19 ? repeatedLine : "unchanged prose without target",
                Status = ChapterStatus.Translated,
                IsContentLoaded = true
            };
            ch.Id = await _repository.InsertChapterAsync(ch);
            await _repository.SaveChunksAsync(ch.Id, new List<string> { ch.OriginalText });
            var chunks = await _repository.GetChunksByChapterAsync(ch.Id);
            chunks[0].TranslatedText = ch.TranslatedText;
            chunks[0].IsCompleted = true;
            await _repository.UpdateChunkAsync(chunks[0]);
            chapters.Add(ch);
        }

        // Batch repository method must exist (#57)
        var batchReplaceMethod = typeof(NovelRepository).GetMethod("ReplaceTranslatedTextInChaptersBatchAsync");
        Assert.NotNull(batchReplaceMethod);

        // IsBusy property must exist (#57)
        var isBusyProp = typeof(SearchReplaceViewModel).GetProperty("IsBusy");
        Assert.NotNull(isBusyProp);

        var srVm = new SearchReplaceViewModel(_repository, story, chapters[0])
        {
            SearchText = "hero_token",
            ReplaceText = "protagonist",
            ScopeIndex = 1
        };

        int previewCollectionEvents = 0;
        ((INotifyCollectionChanged)srVm.Previews).CollectionChanged += (_, _) => previewCollectionEvents++;

        await srVm.PreviewMatchesAsync();

        // Total real matches = 19 * 50 = 950 -> capped at <= 500 items & batched CollectionChanged
        Assert.True(srVm.Previews.Count <= 500, $"Expected Previews.Count <= 500, got {srVm.Previews.Count}");
        Assert.Contains("950", srVm.StatusMessage, StringComparison.Ordinal);
        Assert.True(previewCollectionEvents <= 2, $"Expected batched Preview collection update (<=2 events), got {previewCollectionEvents}");

        // Apply replace across whole story while _currentChapter is chapters[0]
        await srVm.ApplyReplaceAsync();

        Assert.DoesNotContain("hero_token", chapters[0].TranslatedText, StringComparison.Ordinal);
        Assert.Contains("protagonist", chapters[0].TranslatedText, StringComparison.Ordinal);

        var untouchedInDb = await _repository.GetChapterByIdAsync(chapters[19].Id);
        Assert.NotNull(untouchedInDb);
        Assert.Equal(ChapterStatus.Translated, untouchedInDb!.Status);

        var modifiedInDb = await _repository.GetChapterByIdAsync(chapters[5].Id);
        Assert.NotNull(modifiedInDb);
        Assert.Equal(ChapterStatus.Edited, modifiedInDb!.Status);
        Assert.DoesNotContain("hero_token", modifiedInDb.TranslatedText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave4_03_OpenSearchReplace_GuardsIsTranslatingSkipsReloadOnCancelAndRefreshesFilter()
    {
        // #56: Guard IsTranslating, RequestOpenSearchReplace returns Task<bool>, skips reload when false, refreshes filter when true
        var reqProp = typeof(MainViewModel).GetProperty(nameof(MainViewModel.RequestOpenSearchReplace));
        Assert.NotNull(reqProp);
        Assert.Equal(typeof(Func<Story, Chapter?, Task<bool>>), reqProp!.PropertyType);

        var story = new Story { Title = "Wave4 OpenSR Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var ch1 = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "Hello",
            TranslatedText = "สวัสดีโลกเก่า",
            Status = ChapterStatus.Translated,
            IsContentLoaded = true
        };
        var ch2 = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 2,
            Title = "Ch 2",
            OriginalText = "World",
            TranslatedText = "ตอนที่สองโลกเก่า",
            Status = ChapterStatus.Translated,
            IsContentLoaded = true
        };
        ch1.Id = await _repository.InsertChapterAsync(ch1);
        ch2.Id = await _repository.InsertChapterAsync(ch2);

        using var syncCtx = new DedicatedSingleThreadSyncContext();
        await syncCtx.RunAsync(async () =>
        {
            var vm = new MainViewModel(new AppSettings(), _database, deferInitialLoad: true);
            await vm.LoadInitialDataAsync();

            // 1) Block opening SearchReplace while translating
            vm.IsTranslating = true;
            bool openedWhileTranslating = false;
            Func<Story, Chapter?, Task<bool>> cancelHandler = (_, _) =>
            {
                openedWhileTranslating = true;
                return Task.FromResult(false);
            };
            reqProp.SetValue(vm, cancelHandler);

            await vm.OpenSearchReplaceAsync();
            Assert.False(openedWhileTranslating);
            vm.IsTranslating = false;

            // 2) Cancel (didReplace == false) -> must NOT needlessly drop other chapters or query summaries again
            await vm.EnsureChapterContentLoadedAsync(vm.Chapters[1]);
            Assert.True(vm.Chapters[1].IsContentLoaded);

            await vm.OpenSearchReplaceAsync();
            Assert.True(vm.Chapters[1].IsContentLoaded, "Canceling Search & Replace should not reload/evict loaded chapters.");

            // 3) Replace completed (didReplace == true) while filtering "Translated" -> Edited chapter leaves Translated filter
            vm.ChapterStatusFilterIndex = 2; // Translated only
            Assert.Equal(2, vm.FilteredChapters.Count);

            Func<Story, Chapter?, Task<bool>> replaceHandler = async (s, c) =>
            {
                var sr = new SearchReplaceViewModel(_repository, s, c)
                {
                    SearchText = "ตอนที่สองโลกเก่า",
                    ReplaceText = "ตอนที่สองโลกใหม่",
                    ScopeIndex = 1
                };
                await sr.ApplyReplaceAsync();
                return true;
            };
            reqProp.SetValue(vm, replaceHandler);

            await vm.OpenSearchReplaceAsync();
            Assert.Equal(ChapterStatus.Edited, vm.Chapters[1].Status);
            Assert.DoesNotContain(vm.Chapters[1], vm.FilteredChapters);
        });
    }

    [Fact]
    public async Task Wave4_04_WordCountsAndStreaming_DebouncesCountersCachesDoneCountAndThrottlesUi()
    {
        // #48 & #111: WordCountDebounceDelay exists, edits debounce before recounting, zero-alloc CountParagraphs,
        // cached _selectedChaptersCount/_readingChapterPositionText, and streaming UI throttle
        var debounceProp = typeof(MainViewModel).GetProperty("WordCountDebounceDelay", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(debounceProp);

        var countParaMethod = typeof(MainViewModel).GetMethod("CountParagraphs", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(countParaMethod);
        Assert.Equal(0, (int)countParaMethod!.Invoke(null, new object?[] { "   \r\n  " })!);
        Assert.Equal(3, (int)countParaMethod.Invoke(null, new object?[] { "One\n\nTwo\r\n\r\nThree\r\n" })!);

        var story = new Story { Title = "Wave4 Debounce Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var ch = new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "one two",
            TranslatedText = "หนึ่ง",
            Status = ChapterStatus.Translated
        };
        await _repository.InsertChapterAsync(ch);

        using var syncCtx = new DedicatedSingleThreadSyncContext();
        await syncCtx.RunAsync(async () =>
        {
            var vm = new MainViewModel(new AppSettings(), _database, deferInitialLoad: true);
            debounceProp!.SetValue(vm, TimeSpan.FromMilliseconds(40));
            await vm.LoadInitialDataAsync();

            Assert.Equal(2, vm.OriginalWordCount);
            Assert.Equal(1, vm.OriginalParagraphCount);

            // Rapid user keystrokes should not recompute word/paragraph counts synchronously on every keystroke
            vm.OriginalText = "alpha beta gamma delta\n\nepsilon zeta eta theta";
            Assert.Equal(2, vm.OriginalWordCount);

            bool settled = await PollUntilAsync(() => vm.OriginalWordCount == 8 && vm.OriginalParagraphCount == 2, timeoutMs: 2000);
            Assert.True(settled, $"Expected debounced word/paragraph counts (8, 2) but got ({vm.OriginalWordCount}, {vm.OriginalParagraphCount})");
            await vm.FlushPendingSaveAsync();
        });

        // #48/#111 structural & throttle checks
        string mainVmSrc = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "ViewModels", "MainViewModel.cs"));
        Assert.Contains("_selectedChaptersCount", mainVmSrc, StringComparison.Ordinal);
        Assert.Contains("_readingChapterPositionText", mainVmSrc, StringComparison.Ordinal);
        Assert.Contains("lastUiStreamTimestamp", mainVmSrc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave4_05_SettingsSaveDebounceAndReloadCompleteness_PreventsUiDiskSpamAndCopiesAllFields()
    {
        // #52 & #53: ReloadSettings copies ReasoningEffort/PolishReasoningEffort/OllamaKeepAlive, notifies MmbScrollSensitivity,
        // does NOT write settings.json during ReloadSettings, and debounces slider drags into a single save.
        string isolatedDir = Path.Combine(Path.GetTempPath(), $"wave4_settings_{Path.GetRandomFileName()}");
        Directory.CreateDirectory(isolatedDir);
        string settingsPath = Path.Combine(isolatedDir, "settings.json");
        string? prevOverride = AppSettings.SettingsFilePathOverride;

        try
        {
            AppSettings.SettingsFilePathOverride = settingsPath;
            var initial = new AppSettings
            {
                ModelName = "init-model",
                ReasoningEffort = ReasoningEffortMode.Off,
                PolishReasoningEffort = ReasoningEffortMode.Off,
                OllamaKeepAlive = "5m",
                MmbScrollSensitivity = 1.0
            };
            initial.Save(settingsPath);

            var story = new Story { Title = "Settings Debounce Story" };
            story.Id = await _repository.InsertStoryAsync(story);
            await _repository.InsertChapterAsync(new Chapter { StoryId = story.Id, Ordinal = 1, Title = "Ch 1", OriginalText = "Hi" });

            var vmSettings = AppSettings.Load(settingsPath);
            using var syncCtx = new DedicatedSingleThreadSyncContext();
            await syncCtx.RunAsync(async () =>
            {
                var vm = new MainViewModel(vmSettings, _database, deferInitialLoad: true);
                var debounceSaveProp = typeof(MainViewModel).GetProperty("SettingsSaveDebounceDelay", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                Assert.NotNull(debounceSaveProp);
                debounceSaveProp!.SetValue(vm, TimeSpan.FromMilliseconds(80));

                await vm.LoadInitialDataAsync();
                await vm.PrepareForCloseAsync();

                // Simulate another window (SettingsWindow) writing updated settings to disk
                var updatedOnDisk = new AppSettings
                {
                    ModelName = "updated-model",
                    ReasoningEffort = ReasoningEffortMode.Low,
                    PolishReasoningEffort = ReasoningEffortMode.Medium,
                    OllamaKeepAlive = "30m",
                    MmbScrollSensitivity = 2.5,
                    ThemeMode = "Dark",
                    BrightnessLevel = 85.0,
                    EditorFontSize = 24
                };
                updatedOnDisk.Save(settingsPath);

                DateTime beforeReloadWriteUtc = File.GetLastWriteTimeUtc(settingsPath);
                var notifiedProps = new List<string>();
                vm.PropertyChanged += (_, e) => { if (e.PropertyName != null) notifiedProps.Add(e.PropertyName); };

                vm.ReloadSettings();

                // #53 checks
                Assert.Equal(ReasoningEffortMode.Low, vm.Settings.ReasoningEffort);
                Assert.Equal(ReasoningEffortMode.Medium, vm.Settings.PolishReasoningEffort);
                Assert.Equal("30m", vm.Settings.OllamaKeepAlive);
                Assert.Contains(nameof(MainViewModel.MmbScrollSensitivity), notifiedProps);

                // #52 check: ReloadSettings must NOT rewrite settings.json synchronously back over disk
                await Task.Delay(120);
                Assert.Equal(beforeReloadWriteUtc, File.GetLastWriteTimeUtc(settingsPath));

                // #52 slider drag burst must debounce instead of writing 6 times
                vm.BrightnessLevel = 80;
                vm.BrightnessLevel = 75;
                vm.BrightnessLevel = 70;
                vm.BrightnessLevel = 65;
                vm.BrightnessLevel = 60;
                await vm.PrepareForCloseAsync();

                var persisted = AppSettings.Load(settingsPath);
                Assert.Equal(60.0, persisted.BrightnessLevel);
            });
        }
        finally
        {
            AppSettings.SettingsFilePathOverride = prevOverride;
            if (Directory.Exists(isolatedDir))
            {
                try { Directory.Delete(isolatedDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task Wave4_06_EditorParagraphCombine_PreservesSymmetricEmptySlotsAndAllowsIntentionalClear()
    {
        // #60: Middle empty slots stay aligned on both sides, intentional clear to empty persists, source edits only rebuild source
        var editor = new EditorViewModel(_repository);

        // Middle empty slot on source side must remain at index 1 instead of shifting S3 to index 1
        editor.SyncParagraphPairs("S1\n\n\n\nS3", "T1\n\n\n\nT3");
        Assert.Equal(3, editor.ParagraphPairs.Count);
        Assert.Equal("S1", editor.ParagraphPairs[0].SourceText);
        Assert.Equal(string.Empty, editor.ParagraphPairs[1].SourceText);
        Assert.Equal("S3", editor.ParagraphPairs[2].SourceText);

        // Clearing middle paragraph preserves symmetry when combined & re-synced
        editor.ParagraphPairs[1].SourceText = "S2";
        Assert.Equal("S1\n\nS2\n\nS3", editor.CombineSourceParagraphs());
        editor.ParagraphPairs[1].SourceText = string.Empty;
        string combinedSource = editor.CombineSourceParagraphs();
        Assert.Equal("S1\n\n\n\nS3", combinedSource);

        // ParagraphPairViewModel.OnContentChanged / source vs translated signal
        var onContentDetailedProp = typeof(ParagraphPairViewModel).GetProperty("OnContentFieldChanged");
        Assert.NotNull(onContentDetailedProp);

        // Exiting Paragraph Mode after clearing everything must actually clear OriginalText and TranslatedText
        var story = new Story { Title = "Clear Paragraph Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        await _repository.InsertChapterAsync(new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch 1",
            OriginalText = "Para 1",
            TranslatedText = "แปล 1",
            IsContentLoaded = true
        });

        using var syncCtx = new DedicatedSingleThreadSyncContext();
        await syncCtx.RunAsync(async () =>
        {
            var vm = new MainViewModel(new AppSettings(), _database, deferInitialLoad: true);
            await vm.LoadInitialDataAsync();
            vm.SetParagraphMode(true);
            Assert.Single(vm.Editor.ParagraphPairs);

            vm.Editor.ParagraphPairs[0].SourceText = string.Empty;
            vm.Editor.ParagraphPairs[0].TranslatedText = string.Empty;
            vm.SetParagraphMode(false);

            Assert.Equal(string.Empty, vm.OriginalText);
            Assert.Equal(string.Empty, vm.TranslatedText);
            await vm.FlushPendingSaveAsync();
        });
    }

    [Fact]
    public async Task Wave4_07_SettingsViewModel_CancelsStaleBackendRefreshUsesFactoryClampsAndBlocksBadApiKey()
    {
        // #58 & #112: RefreshModelsSilentAsync uses LlmClientFactory + cancels stale backend fetch,
        // clamps Temperature & AutoSaveDelaySeconds, blocks SaveAndClose when HasApiKeyError
        var slowFirstGate = new TaskCompletionSource();
        var fastSecondDone = new TaskCompletionSource();

        var draftSettings = new AppSettings { Backend = BackendType.Ollama };
        var vm = new SettingsViewModel(draftSettings);
        vm.LlmClientFactory = s => new StubSwitchingLlmClient(s, slowFirstGate, fastSecondDone);

        // Start slow Ollama fetch, then rapidly switch to LM Studio
        var firstRefresh = vm.RefreshModelsSilentAsync();
        vm.BackendIndex = 1; // triggers Cancel + LM Studio refresh returning ["lm-studio-fast"]

        await fastSecondDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        slowFirstGate.TrySetResult(); // Release slow first fetch; its stale models MUST be discarded
        await firstRefresh;
        await Task.Delay(30);

        Assert.Contains("lm-studio-fast", vm.AvailableModels);
        Assert.DoesNotContain("stale-ollama-slow", vm.AvailableModels);

        // #112: Clamp Temperature & AutoSaveDelaySeconds
        vm.Temperature = 9.5f;
        vm.AutoSaveDelaySeconds = 999.0;
        vm.ApplyToSettings();
        Assert.InRange(draftSettings.Temperature, 0.0f, 2.0f);
        Assert.InRange(draftSettings.AutoSaveDelaySeconds, 0.2, 60.0);

        // #112: Block saving corrupted non-ASCII API key
        vm.ApiKey = "sk-คีย์ไทยผิดรูป";
        Assert.True(vm.HasApiKeyError);
        bool closed = false;
        vm.RequestClose = () => closed = true;
        vm.SaveAndClose();
        Assert.False(vm.IsSaved);
        Assert.False(closed);

        // SettingsWindow close cleanup check
        string settingsWinSrc = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "SettingsWindow.axaml.cs"));
        Assert.Contains("CancelPendingModelRefresh", settingsWinSrc, StringComparison.Ordinal);
        Assert.Contains("RequestClose = null", settingsWinSrc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave4_08_SettingsWindow_LazyTabTemplatesNumericControlsAndShortcutModifierGuard()
    {
        // #73 & #119: SettingsWindow uses lazy ContentControl + DataTemplate tabs, NumericUpDown for numeric params,
        // and BuildKeyGestureString requires modifiers unless F1..F12
        string axaml = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "SettingsWindow.axaml"));
        Assert.DoesNotContain("IsVisible=\"{Binding IsAiCategorySelected}\"", axaml, StringComparison.Ordinal);
        Assert.Contains("<ContentControl", axaml, StringComparison.Ordinal);
        Assert.Contains("CategoryTemplate0", axaml, StringComparison.Ordinal);
        Assert.Contains("CategoryTemplate3", axaml, StringComparison.Ordinal);
        Assert.Contains("<NumericUpDown", axaml, StringComparison.Ordinal);

        var settingsWinType = typeof(NovelTranslator.App.App).Assembly.GetType("NovelTranslator.App.Views.SettingsWindow");
        Assert.NotNull(settingsWinType);
        var buildGesture = settingsWinType!.GetMethod("BuildKeyGestureString", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(buildGesture);

        Assert.Equal(string.Empty, (string)buildGesture!.Invoke(null, new object[] { KeyModifiers.None, Key.A })!);
        Assert.Equal(string.Empty, (string)buildGesture.Invoke(null, new object[] { KeyModifiers.None, Key.Space })!);
        Assert.Equal("F11", (string)buildGesture.Invoke(null, new object[] { KeyModifiers.None, Key.F11 })!);
        Assert.Equal("Ctrl+A", (string)buildGesture.Invoke(null, new object[] { KeyModifiers.Control, Key.A })!);
    }

    [Fact]
    public async Task Wave4_09_Glossary_BatchesCollectionSingleTxCsvNullSafeAndWindowCleanup()
    {
        // #59, #113, #121: BulkUpsertGlossaryEntriesAsync, ExportCsvAsync, batched Entries.ReplaceAll,
        // null-safe filter, valid enum clamping, single-row edit in RAM, GlossaryWindow x:DataType & OnClosed cleanup
        Assert.NotNull(typeof(NovelRepository).GetMethod("BulkUpsertGlossaryEntriesAsync"));
        Assert.NotNull(typeof(GlossaryViewModel).GetMethod("ExportCsvAsync"));

        var story = new Story { Title = "Wave4 Glossary Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        var bulk = Enumerable.Range(1, 300).Select(i => new GlossaryEntry
        {
            StoryId = story.Id,
            SourceTerm = $"Hero_{i:000}",
            TargetTerm = $"ผู้กล้า_{i:000}",
            Category = GlossaryCategory.Person,
            Notes = string.Empty
        });
        await _repository.BulkInsertGlossaryEntriesAsync(bulk);

        var vm = new GlossaryViewModel(_repository, story);
        await vm.LoadEntriesAsync();

        // Inject entry with null columns to verify NRE immunity (#113)
        var nullEntry = new GlossaryEntry { StoryId = story.Id, SourceTerm = "ValidKey", TargetTerm = null!, Notes = null! };
        nullEntry.Id = await _repository.InsertGlossaryEntryAsync(nullEntry);
        await vm.LoadEntriesAsync();

        int events = 0;
        ((INotifyCollectionChanged)vm.Entries).CollectionChanged += (_, _) => events++;
        vm.SearchFilter = "Hero_";
        Assert.True(events <= 2, $"Expected batched filter collection reset (<=2 events), got {events}");
        Assert.Equal(300, vm.Entries.Count);

        // Search all with null-column row present must not throw
        vm.SearchFilter = "Valid";
        Assert.Single(vm.Entries);

        // Invalid CategoryIndex = -1 must clamp instead of inserting invalid enum into SQLite (#113)
        vm.SourceTerm = "ClampTest";
        vm.TargetTerm = "ทดสอบ";
        vm.CategoryIndex = -1;
        await vm.SaveEntryCommand.ExecuteAsync(null);
        var savedClamp = (await _repository.GetGlossaryByStoryAsync(story.Id)).First(e => e.SourceTerm == "ClampTest");
        Assert.True(Enum.IsDefined(savedClamp.Category));

        string glAxaml = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "GlossaryWindow.axaml"));
        Assert.Contains("x:DataType=\"models:GlossaryEntry\"", glAxaml, StringComparison.Ordinal);

        string glCs = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "GlossaryWindow.axaml.cs"));
        Assert.Contains("OnClosed", glCs, StringComparison.Ordinal);
        Assert.Contains("SelectionChanged -=", glCs, StringComparison.Ordinal);
        Assert.Contains("ExportCsvAsync", glCs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave4_10_WebView2_SafeCopyUnlockEventUnsubscribeTempCleanupAndAsyncHtmlParse()
    {
        // #62, #63, #64, #72: No mousedown/mouseup capture trap, no duplicate NavigationCompleted unlock,
        // unsubscribe + local Snapshot in BrowserImportWindow, ScalingChanged/ProcessFailed + CleanupStaleTempUserDataFolders, Task.Run HTML parse
        var hostType = typeof(NovelTranslator.App.App).Assembly.GetType("NovelTranslator.App.Controls.WebView2Host");
        Assert.NotNull(hostType);

        string unlockScript = (string)hostType!.GetField("UnlockCopyProtectionScript", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        Assert.DoesNotContain("'mousedown'", unlockScript, StringComparison.Ordinal);
        Assert.DoesNotContain("'mouseup'", unlockScript, StringComparison.Ordinal);

        // Stale temp directory cleanup method (#64)
        var cleanupMethod = hostType.GetMethod("CleanupStaleTempUserDataFolders", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(cleanupMethod);
        string fakeTempRoot = Path.Combine(Path.GetTempPath(), $"wv2_root_{Path.GetRandomFileName()}");
        string staleDir = Path.Combine(fakeTempRoot, "NovelTranslator_WebView2_stale123");
        Directory.CreateDirectory(staleDir);
        File.WriteAllText(Path.Combine(staleDir, "lockfile"), "stale");
        try
        {
            cleanupMethod!.Invoke(null, new object?[] { fakeTempRoot, TimeSpan.Zero });
            Assert.False(Directory.Exists(staleDir));
        }
        finally
        {
            if (Directory.Exists(fakeTempRoot)) Directory.Delete(fakeTempRoot, recursive: true);
        }

        string hostSrc = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Controls", "WebView2Host.cs"));
        Assert.Contains("ProcessFailed", hostSrc, StringComparison.Ordinal);
        Assert.Contains("ScalingChanged", hostSrc, StringComparison.Ordinal);

        string browserSrc = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "BrowserImportWindow.axaml.cs"));
        Assert.DoesNotContain("UnlockCopyProtectionAsync", browserSrc, StringComparison.Ordinal);
        Assert.Contains("SourceChanged -=", browserSrc, StringComparison.Ordinal);
        Assert.Contains("NavigationCompleted -=", browserSrc, StringComparison.Ordinal);
        Assert.Contains("Task.Run(() => WebChapterImportService.ExtractFromHtml", browserSrc, StringComparison.Ordinal);
        Assert.Contains("Task.Run(() => WebChapterImportService.TryAnalyzePageForBatchImport", browserSrc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave4_11_MainWindow_ScrollSyncSmartAutoScrollTunnelOnlyAndResourceDispose()
    {
        // #65, #66, #67, #68: Cached ScrollViewers + Loaded release, smart bottom auto-scroll + ReadingTranslatedText,
        // Tunnel-only pointer events, single PropertyChanged + OnClosed cleanup + cursor Dispose
        var vm = new MainViewModel(new AppSettings(), _database, deferInitialLoad: true);
        var readingProp = typeof(MainViewModel).GetProperty("ReadingTranslatedText");
        Assert.NotNull(readingProp);

        vm.TranslatedText = "บทแปลทดสอบ";
        Assert.Equal(string.Empty, (string)readingProp!.GetValue(vm)!);
        vm.IsFocusMode = true;
        Assert.Equal("บทแปลทดสอบ", (string)readingProp.GetValue(vm)!);
        vm.IsFocusMode = false;
        Assert.Equal(string.Empty, (string)readingProp.GetValue(vm)!);

        string mainCs = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "MainWindow.axaml.cs"));
        string mainAxaml = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "MainWindow.axaml"));

        Assert.Contains("_originalScrollViewer", mainCs, StringComparison.Ordinal);
        Assert.Contains("DispatcherPriority.Loaded", mainCs, StringComparison.Ordinal);
        Assert.Contains("_autoScrollQueued", mainCs, StringComparison.Ordinal);
        Assert.Contains("ReadingTranslatedText", mainAxaml, StringComparison.Ordinal);
        Assert.DoesNotContain("RoutingStrategies.Tunnel | RoutingStrategies.Bubble", mainCs, StringComparison.Ordinal);
        Assert.Contains("OnClosed(EventArgs e)", mainCs, StringComparison.Ordinal);
        Assert.Contains("_mmbCursorIdle?.Dispose()", mainCs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave4_12_DragDropMmbAndGlossaryPopup_CaptureEdgeScrollCursorRestoreAndFastPath()
    {
        // #74, #115, #116, #117: Drag capture + edge scroll timer + ClearValue(CursorProperty),
        // MMB ReadLocalValue + cached brushes + Stopwatch delta, GlossaryPopup fast-path, lazy inline rename TextBox
        string mainCs = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "MainWindow.axaml.cs"));
        string mainAxaml = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "MainWindow.axaml"));

        Assert.Contains("_dragCapturedPointer", mainCs, StringComparison.Ordinal);
        Assert.Contains("_dragEdgeScrollTimer", mainCs, StringComparison.Ordinal);
        Assert.DoesNotContain("Cursor = Cursor.Default", mainCs, StringComparison.Ordinal);
        Assert.Contains("GetBaseValue(CursorProperty)", mainCs, StringComparison.Ordinal);
        Assert.Contains("_mmbStopwatch", mainCs, StringComparison.Ordinal);
        Assert.Contains("tb.SelectionStart == tb.SelectionEnd", mainCs, StringComparison.Ordinal);
        Assert.DoesNotContain("startTopPoint", mainCs, StringComparison.Ordinal);
        Assert.DoesNotContain("<TextBox Grid.Column=\"1\" Text=\"{Binding EditingTitle, Mode=TwoWay}\"", mainAxaml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave4_13_StartupFontsAndLifecycle_SingleFontScanNoInterFontAndSafeSplash()
    {
        // #69, #70, #114, #120: Splash first + single font scan, splashClosed guard, SyncListBoxSelectionFromViewModel on Loaded,
        // no Avalonia.Fonts.Inter / WithInterFont, deduped CustomFontRegistry, async batch font upload
        string csproj = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "NovelTranslator.App.csproj"));
        string programCs = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Program.cs"));
        string appCs = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "App.axaml.cs"));
        string registryCs = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "CustomFontRegistry.cs"));
        string mainCs = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "MainWindow.axaml.cs"));

        Assert.DoesNotContain("Avalonia.Fonts.Inter", csproj, StringComparison.Ordinal);
        Assert.DoesNotContain("WithInterFont", programCs, StringComparison.Ordinal);
        Assert.DoesNotContain("Task.Delay(20)", appCs, StringComparison.Ordinal);
        Assert.Contains("splashClosed", appCs, StringComparison.Ordinal);
        Assert.Contains("SyncListBoxSelectionFromViewModel();", mainCs, StringComparison.Ordinal);
        Assert.Contains("RegisteredFontPaths", registryCs, StringComparison.Ordinal);
        Assert.NotNull(typeof(SettingsViewModel).GetMethod("AddCustomFontsFromFilesAsync"));

        // Verify constructor of MainViewModel accepts preloaded custom fonts without extra disk rescan (#69)
        var ctorWithPreloaded = typeof(MainViewModel).GetConstructor(new[]
        {
            typeof(AppSettings),
            typeof(NovelDatabase),
            typeof(bool),
            typeof(IReadOnlyList<CustomFontInfo>)
        });
        Assert.NotNull(ctorWithPreloaded);
    }

    [Fact]
    public async Task Wave4_14_ChapterOpsAndParallelBatch_GuardsBatchDbUndoCleanupAndNullReset()
    {
        // #104-#108: Duplicate IDs in ParallelBatchContext & failed not counted as Finished, SelectedChapter=null clears Editor,
        // InsertChapter guards IsTranslating, ReorderChapters preserves filter-only IsSelected & Notifies count, batch Delete & Import
        Assert.NotNull(typeof(NovelRepository).GetMethod("DeleteChaptersAsync"));
        Assert.NotNull(typeof(NovelRepository).GetMethod("InsertChaptersBatchAsync"));

        var parallelBatchType = typeof(MainViewModel).GetNestedType("ParallelBatchContext", BindingFlags.NonPublic);
        Assert.NotNull(parallelBatchType);
        var dupChapters = new List<Chapter>
        {
            new() { Id = 42, Title = "A" },
            new() { Id = 42, Title = "A dup" },
            new() { Id = 43, Title = "B" }
        };
        object batchCtx = Activator.CreateInstance(parallelBatchType!, dupChapters)!;
        var markFinishedMethod = parallelBatchType!.GetMethod("MarkFinished")!;
        var failedSnap = ((int Active, int Finished, int Total, double OverallPercent))markFinishedMethod.Invoke(batchCtx, new object[] { 42L, false })!;
        Assert.Equal(0, failedSnap.Finished);
        Assert.Equal(2, failedSnap.Total);

        var story = new Story { Title = "Wave4 Ops Story" };
        story.Id = await _repository.InsertStoryAsync(story);
        for (int i = 1; i <= 3; i++)
        {
            await _repository.InsertChapterAsync(new Chapter
            {
                StoryId = story.Id,
                Ordinal = i,
                Title = $"Ch {i}",
                OriginalText = $"Source {i}",
                TranslatedText = $"Translated {i}",
                Status = i == 3 ? ChapterStatus.NotTranslated : ChapterStatus.Translated,
                IsContentLoaded = true
            });
        }
        await _repository.InsertGlossaryEntryAsync(new GlossaryEntry
        {
            StoryId = story.Id,
            SourceTerm = "Source",
            TargetTerm = "ต้นฉบับ"
        });

        using var syncCtx = new DedicatedSingleThreadSyncContext();
        await syncCtx.RunAsync(async () =>
        {
            var vm = new MainViewModel(new AppSettings(), _database, deferInitialLoad: true);
            await vm.LoadInitialDataAsync();
            await vm.EnsureChapterContentLoadedAsync(vm.Chapters[0]);
            await vm.EnsureChapterContentLoadedAsync(vm.Chapters[1]);
            await vm.EnsureChapterContentLoadedAsync(vm.Chapters[2]);

            vm.SetParagraphMode(true);
            await vm.Editor.RefreshActiveGlossaryAsync(story.Id, vm.OriginalText);
            Assert.NotEmpty(vm.Editor.ParagraphPairs);
            Assert.NotEmpty(vm.Editor.ActiveGlossary);

            // #105: Setting SelectedChapter = null must clear Editor collections
            vm.SelectedChapter = null;
            Assert.Empty(vm.Editor.ParagraphPairs);
            Assert.Empty(vm.Editor.ActiveGlossary);

            // #106: InsertChapterBeforeAsync blocked while IsTranslating
            vm.SelectedChapter = vm.Chapters[0];
            vm.IsTranslating = true;
            await vm.InsertChapterBeforeAsync(vm.Chapters[0]);
            Assert.Equal(3, vm.Chapters.Count);
            vm.IsTranslating = false;

            // #107: ReorderChaptersAsync must NOT select filtered-out chapters and MUST fire SelectedChaptersCount
            vm.Chapters[0].IsSelected = true;
            vm.Chapters[2].IsSelected = true;
            vm.ChapterStatusFilterIndex = 2; // Translated only -> hides Ch 3
            bool countNotified = false;
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.SelectedChaptersCount)) countNotified = true; };
            await vm.ReorderChaptersAsync(new List<Chapter> { vm.Chapters[2] }, vm.Chapters[0], dropAfter: false);
            Assert.True(countNotified);
            Assert.False(vm.Chapters.First(c => c.Title == "Ch 3").IsSelected);

            await vm.FlushPendingSaveAsync();
        });
    }

    [Fact]
    public async Task Wave4_15_ExportRestoreSafetyAndStoragePickers_TryCatchSanitizeDisposeAndCloseCancel()
    {
        // #109 & #122: ExportCurrentChapter/ExportStory sanitize filenames & catch IO errors,
        // PrepareForCloseAsync cancels _webImportCts, RestoreDatabaseAsync stops WiFi & clears Undo/Editor, pickers use TryGetLocalPath + Dispose
        var story = new Story { Title = "Bad/Story:Title*Name" };
        story.Id = await _repository.InsertStoryAsync(story);
        await _repository.InsertChapterAsync(new Chapter
        {
            StoryId = story.Id,
            Ordinal = 1,
            Title = "Ch:1/Invalid*Name",
            OriginalText = "Src",
            TranslatedText = "แปล"
        });

        string? requestedChapterFile = null;
        string? requestedStoryFile = null;

        using var syncCtx = new DedicatedSingleThreadSyncContext();
        await syncCtx.RunAsync(async () =>
        {
            var vm = new MainViewModel(new AppSettings(), _database, deferInitialLoad: true);
            await vm.LoadInitialDataAsync();

            vm.RequestSaveFileDialog = suggested =>
            {
                if (requestedChapterFile == null) requestedChapterFile = suggested;
                else requestedStoryFile = suggested;
                return Task.FromResult<string?>(null);
            };

            await vm.ExportCurrentChapterAsync();
            await vm.ExportStoryAsync();

            Assert.DoesNotContain(":", requestedChapterFile!, StringComparison.Ordinal);
            Assert.DoesNotContain("/", requestedChapterFile!, StringComparison.Ordinal);
            Assert.DoesNotContain("*", requestedChapterFile!, StringComparison.Ordinal);
            Assert.DoesNotContain(":", requestedStoryFile!, StringComparison.Ordinal);
            Assert.DoesNotContain("/", requestedStoryFile!, StringComparison.Ordinal);

            // Error inside export must be caught without throwing
            vm.RequestSaveFileDialog = _ => Task.FromResult<string?>(Path.Combine(Path.GetTempPath(), "nonexistent_dir_wave4_xyz", "out.txt"));
            await vm.ExportCurrentChapterAsync();
            Assert.Contains("ล้มเหลว", vm.SaveStatusText, StringComparison.Ordinal);

            // Restore cleans Editor + stops WiFi + cancels _webImportCts cleanly
            var webCts = new CancellationTokenSource();
            typeof(MainViewModel).GetField("_webImportCts", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, webCts);
            await vm.PrepareForCloseAsync();
            Assert.True(webCts.IsCancellationRequested);
        });

        string mainWinCs = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "MainWindow.axaml.cs"));
        string glCs = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "GlossaryWindow.axaml.cs"));
        string settingsWinCs = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "SettingsWindow.axaml.cs"));
        Assert.DoesNotContain(".Path.LocalPath", mainWinCs, StringComparison.Ordinal);
        Assert.Contains("using var file", mainWinCs, StringComparison.Ordinal);
        Assert.Contains("f.Dispose()", mainWinCs, StringComparison.Ordinal);
        Assert.Contains("using var file", glCs, StringComparison.Ordinal);
        Assert.Contains("file.Dispose()", settingsWinCs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave4_16_LayoutDialogsAndFirstRun_UnifiedHeaderFontBindingLeftClickDragAndUrlValidation()
    {
        // #118, #123, #124: Bound EditorFontFamilyObject, unified header+editor grid, SidebarWidth persistence,
        // IsLeftButtonPressed guard in all 4 windows, and FirstRunWindow.IsValidBaseUrl + Esc/Enter + Save try/catch
        string mainCs = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "MainWindow.axaml.cs"));
        string mainAxaml = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "MainWindow.axaml"));
        string srCs = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "SearchReplaceWindow.axaml.cs"));
        string settingsWinCs = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "SettingsWindow.axaml.cs"));
        string glCs = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "GlossaryWindow.axaml.cs"));
        string firstRunCs = await File.ReadAllTextAsync(FindRepoRelativeFile("src", "NovelTranslator.App", "Views", "FirstRunWindow.axaml.cs"));

        Assert.DoesNotContain("void ApplyEditorFont", mainCs, StringComparison.Ordinal);
        Assert.Contains("EditorFontFamilyObject", mainAxaml, StringComparison.Ordinal);
        Assert.Contains("_lastSidebarWidth", mainCs, StringComparison.Ordinal);
        Assert.Contains("RowDefinitions=\"Auto, *\"", mainAxaml, StringComparison.Ordinal);

        Assert.Contains("IsLeftButtonPressed", mainCs, StringComparison.Ordinal);
        Assert.Contains("IsLeftButtonPressed", srCs, StringComparison.Ordinal);
        Assert.Contains("IsLeftButtonPressed", settingsWinCs, StringComparison.Ordinal);
        Assert.Contains("IsLeftButtonPressed", glCs, StringComparison.Ordinal);

        var firstRunType = typeof(NovelTranslator.App.App).Assembly.GetType("NovelTranslator.App.Views.FirstRunWindow");
        Assert.NotNull(firstRunType);
        var isValidUrl = firstRunType!.GetMethod("IsValidBaseUrl", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(isValidUrl);
        Assert.True((bool)isValidUrl!.Invoke(null, new object?[] { "http://localhost:11434/v1" })!);
        Assert.True((bool)isValidUrl.Invoke(null, new object?[] { "https://api.openai.com/v1" })!);
        Assert.False((bool)isValidUrl.Invoke(null, new object?[] { "not a url" })!);
        Assert.False((bool)isValidUrl.Invoke(null, new object?[] { "ftp://example.com" })!);
        Assert.Contains("Key.Escape", firstRunCs, StringComparison.Ordinal);
        Assert.Contains("catch (Exception ex)", firstRunCs, StringComparison.Ordinal);
    }

    private static async Task<bool> PollUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        int elapsed = 0;
        while (elapsed < timeoutMs)
        {
            if (predicate()) return true;
            await Task.Delay(20);
            elapsed += 20;
        }
        return predicate();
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

    private sealed class StubSwitchingLlmClient : ILlmClient
    {
        private readonly AppSettings _settings;
        private readonly TaskCompletionSource _slowGate;
        private readonly TaskCompletionSource _fastDone;

        public StubSwitchingLlmClient(AppSettings settings, TaskCompletionSource slowGate, TaskCompletionSource fastDone)
        {
            _settings = settings;
            _slowGate = slowGate;
            _fastDone = fastDone;
        }

        public async Task<List<ModelInfo>> GetModelsAsync(CancellationToken cancellationToken = default)
        {
            if (_settings.Backend == BackendType.Ollama)
            {
                await _slowGate.Task.WaitAsync(cancellationToken);
                return new List<ModelInfo> { new() { Id = "stale-ollama-slow" } };
            }

            _fastDone.TrySetResult();
            return new List<ModelInfo> { new() { Id = "lm-studio-fast" } };
        }

        public async IAsyncEnumerable<string> StreamChatAsync(
            IEnumerable<ChatMessage> messages,
            float temperature,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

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
