using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovelTranslator.Core.Export;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Summary;

namespace NovelTranslator.App.ViewModels;

public enum AppScreenMode
{
    MainMenu = 0,
    Translate = 1,
    Summary = 2
}

public partial class MainViewModel
{
    private readonly HashSet<Chapter> _summarizingChapters = new();
    private readonly object _summarizingChaptersLock = new();
    private CancellationTokenSource? _summaryCts;
    private Task? _activeSummaryTask;

    public SummaryViewModel Summary { get; } = new();

    public BatchObservableCollection<StoryCardViewModel> StoryCards { get; } = new();
    public BatchObservableCollection<StoryCardViewModel> FilteredStoryCards { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMainMenuVisible))]
    [NotifyPropertyChangedFor(nameof(IsTranslateModeVisible))]
    [NotifyPropertyChangedFor(nameof(IsSummaryModeVisible))]
    [NotifyPropertyChangedFor(nameof(IsWorkspaceVisible))]
    [NotifyPropertyChangedFor(nameof(StatusFilterOption1Text))]
    [NotifyPropertyChangedFor(nameof(StatusFilterOption2Text))]
    [NotifyPropertyChangedFor(nameof(IsReadingSingleChapter))]
    [NotifyPropertyChangedFor(nameof(IsReadingContinuousSummary))]
    [NotifyPropertyChangedFor(nameof(ShowReadingChapterNav))]
    [NotifyPropertyChangedFor(nameof(HasActiveReadingContent))]
    [NotifyPropertyChangedFor(nameof(ReadingTranslatedText))]
    [NotifyPropertyChangedFor(nameof(ActiveReadingBodyText))]
    [NotifyPropertyChangedFor(nameof(ReadingEmptyTitle))]
    [NotifyPropertyChangedFor(nameof(ReadingEmptySubtitle))]
    [NotifyPropertyChangedFor(nameof(ReadingEmptyActionText))]
    [NotifyPropertyChangedFor(nameof(ContinuousReadingHeaderMeta))]
    private AppScreenMode _currentScreenMode = AppScreenMode.Translate;

    [ObservableProperty]
    private string _storySearchFilter = string.Empty;

    public bool IsMainMenuVisible => CurrentScreenMode == AppScreenMode.MainMenu;
    public bool IsTranslateModeVisible => CurrentScreenMode == AppScreenMode.Translate;
    public bool IsSummaryModeVisible => CurrentScreenMode == AppScreenMode.Summary;
    public bool IsWorkspaceVisible => CurrentScreenMode != AppScreenMode.MainMenu && !IsFocusMode;

    // Unified E-Reader (FocusMode) properties shared by Translate and Summary modes
    public bool IsReadingSingleChapter => IsFocusMode && (!IsSummaryModeVisible || !Summary.IsContinuousReadingMode);
    public bool IsReadingContinuousSummary => IsFocusMode && IsSummaryModeVisible && Summary.IsContinuousReadingMode;
    public bool ShowReadingChapterNav => IsReadingSingleChapter;
    public bool HasActiveReadingContent => IsSummaryModeVisible ? Summary.HasSummaryContent : HasTranslatedContent;
    public string ActiveReadingBodyText => ReadingTranslatedText;
    public string ReadingEmptyTitle => IsSummaryModeVisible ? "ยังไม่มีบทสรุปสำหรับตอนนี้" : "ยังไม่มีคำแปลสำหรับตอนนี้";
    public string ReadingEmptySubtitle => IsSummaryModeVisible
        ? "กลับไปหน้าสรุปเพื่อให้ AI สรุปเนื้อหาตอนนี้ได้ทันที"
        : "กลับไปหน้าแปลเพื่อแปลเนื้อหาตอนนี้ด้วย AI ได้ทันที";
    public string ReadingEmptyActionText => IsSummaryModeVisible ? "กลับไปหน้าสรุป" : "กลับไปหน้าแปล";
    public string ContinuousReadingHeaderMeta => $"บทสรุปเนื้อหา · {StoryProgressText}";

    public string StatusFilterOption1Text => IsSummaryModeVisible ? "ยังไม่สรุป" : "ยังไม่แปล";
    public string StatusFilterOption2Text => IsSummaryModeVisible ? "สรุปแล้ว" : "แปลแล้ว";
    public string StatusFilterOption3Text => "แก้ไขแล้ว";

    public bool IsAnyAiBusy => IsTranslating || Summary.IsSummarizing;

    public bool HasAnyStories => StoryCards.Count > 0;
    public bool IsMainMenuEmpty => FilteredStoryCards.Count == 0;
    public string MainMenuStoryCountText => StoryCards.Count == 0 ? "ยังไม่มีเรื่อง" : $"{StoryCards.Count} เรื่อง";
    public string MainMenuEmptyMessage => StoryCards.Count == 0
        ? "ยังไม่มีนิยายในคลัง เริ่มสร้างเรื่องแรกของคุณได้เลย"
        : "ไม่พบเรื่องนิยายที่ตรงกับคำค้นหา";

    private void NotifyReadingModePropertiesChanged()
    {
        OnPropertyChanged(nameof(IsReadingSingleChapter));
        OnPropertyChanged(nameof(IsReadingContinuousSummary));
        OnPropertyChanged(nameof(ShowReadingChapterNav));
        OnPropertyChanged(nameof(HasActiveReadingContent));
        OnPropertyChanged(nameof(ReadingTranslatedText));
        OnPropertyChanged(nameof(ActiveReadingBodyText));
        OnPropertyChanged(nameof(ReadingEmptyTitle));
        OnPropertyChanged(nameof(ReadingEmptySubtitle));
        OnPropertyChanged(nameof(ReadingEmptyActionText));
        OnPropertyChanged(nameof(ContinuousReadingHeaderMeta));
    }

    private void InitializeSummaryViewModel()
    {
        Summary.SuppressNotifications = true;
        try
        {
            Summary.SelectedSummaryStyle = _settings.DefaultSummaryStyle;
        }
        finally
        {
            Summary.SuppressNotifications = false;
        }

        Summary.OnStyleChanged = style =>
        {
            if (!_isReloadingSettings)
            {
                _settings.DefaultSummaryStyle = style;
                ScheduleSettingsSave();
            }
        };

        Summary.OnSummaryTextEdited = text =>
        {
            if (_isLoadingChapter || SelectedChapter == null || !SelectedChapter.IsContentLoaded) return;
            if (IsChapterSummarizing(SelectedChapter)) return;
            if (SelectedChapter.SummaryText == text) return;

            SelectedChapter.SummaryText = text;
            SelectedChapter.HasSummaryContentSummary = !string.IsNullOrWhiteSpace(text);

            var prev = SelectedChapter.SummaryStatus;
            var next = string.IsNullOrWhiteSpace(text)
                ? SummaryStatus.NotSummarized
                : (prev is SummaryStatus.Summarized or SummaryStatus.Edited or SummaryStatus.NotSummarized
                    ? SummaryStatus.Edited
                    : prev);

            if (prev != next)
            {
                SelectedChapter.SummaryStatus = next;
                if (IsSummaryModeVisible)
                {
                    RefreshCurrentChapterStatusDisplay();
                    UpdateStoryProgress();
                }
            }

            MarkUnsavedChanges();
            if (IsFocusMode && IsSummaryModeVisible)
            {
                OnPropertyChanged(nameof(HasActiveReadingContent));
                OnPropertyChanged(nameof(ReadingTranslatedText));
                OnPropertyChanged(nameof(ActiveReadingBodyText));
            }
        };

        Summary.OnTimelineFilterChanged = () => _ = RefreshSummaryTimelineAsync();
        Summary.OnReadingModeChanged = NotifyReadingModePropertiesChanged;
    }

    partial void OnStorySearchFilterChanged(string value)
    {
        RefreshFilteredStoryCards();
    }

    private bool IsChapterSummarizing(Chapter? chapter)
    {
        if (chapter == null) return false;
        lock (_summarizingChaptersLock) return _summarizingChapters.Contains(chapter);
    }

    private void MarkChapterSummarizing(Chapter chapter, bool isSummarizing)
    {
        lock (_summarizingChaptersLock)
        {
            if (isSummarizing) _summarizingChapters.Add(chapter);
            else _summarizingChapters.Remove(chapter);
        }
    }

    private bool IsChapterBusyWithAi(Chapter? chapter) => IsChapterTranslating(chapter) || IsChapterSummarizing(chapter);

    private void RefreshCurrentChapterStatusDisplay()
    {
        if (SelectedChapter == null)
        {
            ChapterStatusText = string.Empty;
            return;
        }

        if (IsSummaryModeVisible)
        {
            ChapterStatusText = Chapter.GetSummaryStatusBadgeText(SelectedChapter.SummaryStatus);
            ChapterStatusColor = Chapter.GetSummaryStatusBadgeColor(SelectedChapter.SummaryStatus);
        }
        else
        {
            UpdateChapterStatusDisplay(SelectedChapter.Status);
        }
    }

    private void ApplyChapterSummaryToViewModel(Chapter value)
    {
        Summary.SetSummaryTextSilently(value.SummaryText ?? string.Empty);
        Summary.CanUseTranslatedSource = !string.IsNullOrWhiteSpace(value.TranslatedText);
        if (!Summary.CanUseTranslatedSource && Summary.SelectedSummarySourceIndex != 0)
        {
            Summary.SelectedSummarySourceIndex = 0;
        }
        if (IsFocusMode && IsSummaryModeVisible)
        {
            OnPropertyChanged(nameof(HasActiveReadingContent));
            OnPropertyChanged(nameof(ReadingTranslatedText));
            OnPropertyChanged(nameof(ActiveReadingBodyText));
        }
    }

    public async Task RefreshStoryCardsAsync()
    {
        var stories = await _repository.GetAllStoriesAsync();
        var statsList = await _repository.GetAllStoryCardStatsAsync();
        var statsByStoryId = statsList.ToDictionary(s => s.StoryId);

        StoryList.Stories.ReplaceAll(stories);
        var cards = stories
            .Select(s => new StoryCardViewModel(s, statsByStoryId.TryGetValue(s.Id, out var st) ? st : null))
            .ToList();

        StoryCards.ReplaceAll(cards);
        RefreshFilteredStoryCards();
    }

    private void RefreshFilteredStoryCards()
    {
        string q = StorySearchFilter?.Trim() ?? string.Empty;
        IEnumerable<StoryCardViewModel> matches = StoryCards;
        if (!string.IsNullOrEmpty(q))
        {
            matches = matches.Where(c => c.Title.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        FilteredStoryCards.ReplaceAll(matches.ToList());
        OnPropertyChanged(nameof(HasAnyStories));
        OnPropertyChanged(nameof(IsMainMenuEmpty));
        OnPropertyChanged(nameof(MainMenuEmptyMessage));
        OnPropertyChanged(nameof(MainMenuStoryCountText));
    }

    [RelayCommand]
    public async Task GoToMainMenuAsync()
    {
        if (IsAnyAiBusy)
        {
            string msg = "กรุณาหยุดการทำงานของ AI ก่อนกลับหน้าหลัก";
            SaveStatusText = msg;
            if (IsSummaryModeVisible) Summary.ProgressText = msg;
            return;
        }

        if (IsFocusMode)
        {
            IsFocusMode = false;
        }

        await FlushPendingSaveAsync();
        CurrentScreenMode = AppScreenMode.MainMenu;
        await RefreshStoryCardsAsync();
    }

    [RelayCommand]
    public Task OpenStoryInTranslateModeAsync(StoryCardViewModel? card)
        => OpenStoryInModeAsync(card?.Story, AppScreenMode.Translate);

    [RelayCommand]
    public Task OpenStoryInSummaryModeAsync(StoryCardViewModel? card)
        => OpenStoryInModeAsync(card?.Story, AppScreenMode.Summary);

    [RelayCommand]
    public Task SwitchToTranslateModeAsync()
        => SwitchWorkspaceModeAsync(AppScreenMode.Translate);

    [RelayCommand]
    public Task SwitchToSummaryModeAsync()
        => SwitchWorkspaceModeAsync(AppScreenMode.Summary);

    private async Task OpenStoryInModeAsync(Story? story, AppScreenMode targetMode)
    {
        if (story == null || targetMode == AppScreenMode.MainMenu) return;
        if (IsAnyAiBusy)
        {
            SaveStatusText = "กรุณาหยุดการทำงานของ AI ก่อนเปลี่ยนเรื่องหรือโหมด";
            return;
        }

        await FlushPendingSaveAsync();

        var targetInList = Stories.FirstOrDefault(s => s.Id == story.Id) ?? story;
        StoryList.IsSummaryMode = targetMode == AppScreenMode.Summary;
        CurrentScreenMode = targetMode;
        PersistWorkspaceModeSetting(targetMode);

        if (!ReferenceEquals(SelectedStory, targetInList))
        {
            SelectedStory = targetInList;
            if (_activeStoryLoadTask is { IsCompleted: false } loadTask)
            {
                await loadTask;
            }
        }
        else
        {
            RefreshFilteredChapters();
            RefreshCurrentChapterStatusDisplay();
            if (SelectedChapter != null && SelectedChapter.IsContentLoaded)
            {
                ApplyChapterSummaryToViewModel(SelectedChapter);
            }
        }

        if (targetMode == AppScreenMode.Summary && IsFocusMode && Summary.IsContinuousReadingMode)
        {
            await RefreshSummaryTimelineAsync();
        }
    }

    private async Task SwitchWorkspaceModeAsync(AppScreenMode targetMode)
    {
        if (targetMode == AppScreenMode.MainMenu || CurrentScreenMode == targetMode) return;
        if (IsAnyAiBusy)
        {
            string msg = "กรุณาหยุดการทำงานของ AI ก่อนสลับโหมด";
            SaveStatusText = msg;
            if (IsSummaryModeVisible) Summary.ProgressText = msg;
            else ProgressText = msg;
            return;
        }

        await FlushPendingSaveAsync();
        if (IsFocusMode)
        {
            IsFocusMode = false;
        }

        StoryList.IsSummaryMode = targetMode == AppScreenMode.Summary;
        CurrentScreenMode = targetMode;
        PersistWorkspaceModeSetting(targetMode);

        RefreshFilteredChapters();
        RefreshCurrentChapterStatusDisplay();

        if (SelectedChapter != null && SelectedChapter.IsContentLoaded)
        {
            ApplyChapterSummaryToViewModel(SelectedChapter);
        }

        if (targetMode == AppScreenMode.Summary && IsFocusMode && Summary.IsContinuousReadingMode)
        {
            await RefreshSummaryTimelineAsync();
        }
    }

    private void PersistWorkspaceModeSetting(AppScreenMode mode)
    {
        if (_isReloadingSettings || mode == AppScreenMode.MainMenu) return;
        _settings.LastWorkspaceMode = mode == AppScreenMode.Summary ? "Summary" : "Translate";
        ScheduleSettingsSave();
    }

    [RelayCommand]
    public async Task CreateStoryFromMenuAsync()
    {
        if (RequestPromptDialog == null) return;
        string? title = await RequestPromptDialog("สร้างเรื่องใหม่", "กรุณาระบุชื่อเรื่อง:");
        if (string.IsNullOrWhiteSpace(title)) return;

        var story = new Story
        {
            Title = title.Trim(),
            SourceLang = "English",
            TargetLang = "Thai",
            StyleNotes = "น้ำเสียงเป็นกันเอง ใช้ ฉัน/เธอ กับตัวเอก"
        };
        story.Id = await _repository.InsertStoryAsync(story);
        await RefreshStoryCardsAsync();
    }

    [RelayCommand]
    public async Task RenameStoryFromMenuAsync(StoryCardViewModel? card)
    {
        if (card == null || RequestPromptDialog == null) return;
        string? newTitle = await RequestPromptDialog("เปลี่ยนชื่อเรื่อง", $"ระบุชื่อใหม่สำหรับ \"{card.Title}\":");
        if (string.IsNullOrWhiteSpace(newTitle)) return;

        card.Story.Title = newTitle.Trim();
        await _repository.UpdateStoryAsync(card.Story);
        if (SelectedStory?.Id == card.StoryId)
        {
            SelectedStory.Title = card.Story.Title;
            StoryTitleEdit = card.Story.Title;
        }
        await RefreshStoryCardsAsync();
    }

    [RelayCommand]
    public async Task DeleteStoryFromMenuAsync(StoryCardViewModel? card)
    {
        if (card == null || RequestConfirmDialog == null) return;
        if (IsAnyAiBusy)
        {
            SaveStatusText = "กรุณาหยุดการทำงานของ AI ก่อนลบเรื่อง";
            return;
        }

        bool ok = await RequestConfirmDialog($"คุณแน่ใจหรือไม่ว่าต้องการลบเรื่อง \"{card.Title}\" รวมทั้งทุกตอนในเรื่องนี้?");
        if (!ok) return;

        if (SelectedStory?.Id == card.StoryId)
        {
            _autoSaveTimer.Stop();
            CancelBackgroundGlossaryScan();
            _lastDeletedChapters.Clear();
            OnPropertyChanged(nameof(CanUndoDeleteChapter));
            OnPropertyChanged(nameof(UndoDeleteButtonText));
            Editor.ParagraphPairs.Clear();
            Editor.ActiveGlossary.Clear();
            SelectedStory = null;
        }

        await _repository.DeleteStoryAsync(card.StoryId);
        await RefreshStoryCardsAsync();
    }

    [RelayCommand]
    public void SetSingleChapterSummaryReading()
    {
        Summary.IsContinuousReadingMode = false;
    }

    [RelayCommand]
    public async Task SetContinuousSummaryReadingAsync()
    {
        Summary.IsContinuousReadingMode = true;
        await RefreshSummaryTimelineAsync();
    }

    [RelayCommand]
    public async Task RefreshSummaryTimelineAsync()
    {
        var story = SelectedStory;
        if (story == null)
        {
            Summary.TimelineItems.ReplaceAll(Array.Empty<SummaryTimelineItemViewModel>());
            return;
        }

        var rows = await _repository.GetChapterSummariesForTimelineAsync(story.Id);
        if (!ReferenceEquals(SelectedStory, story)) return;

        IEnumerable<Chapter> filtered = rows;
        if (Summary.HideUnsummarizedInTimeline)
        {
            filtered = filtered.Where(c => !string.IsNullOrWhiteSpace(c.SummaryText));
        }

        var items = filtered.Select(c => new SummaryTimelineItemViewModel
        {
            ChapterId = c.Id,
            Ordinal = c.Ordinal,
            Title = string.IsNullOrWhiteSpace(c.Title) ? $"ตอนที่ {c.Ordinal}" : c.Title,
            SummaryText = c.SummaryText ?? string.Empty,
            SummaryStatus = c.SummaryStatus
        }).ToList();

        Summary.TimelineItems.ReplaceAll(items);
        OnPropertyChanged(nameof(ContinuousReadingHeaderMeta));
    }

    [RelayCommand]
    public void JumpToTimelineChapter(SummaryTimelineItemViewModel? item)
    {
        if (item == null) return;
        var match = Chapters.FirstOrDefault(c => c.Id == item.ChapterId);
        if (match != null)
        {
            SelectedChapter = match;
        }
        if (IsFocusMode)
        {
            ToggleFocusMode();
        }
    }

    private bool HasSummarizableContent(Chapter? chapter, bool useTranslatedSource)
    {
        if (chapter == null) return false;
        if (chapter.IsContentLoaded)
        {
            if (useTranslatedSource)
            {
                return !string.IsNullOrWhiteSpace(chapter.TranslatedText) || HasTranslatableContent(chapter);
            }
            return HasTranslatableContent(chapter);
        }
        return useTranslatedSource
            ? (chapter.HasTranslatedContentSummary || chapter.HasOriginalContentSummary)
            : chapter.HasOriginalContentSummary;
    }

    private string ResolveSummaryInputText(Chapter chapter, bool preferTranslated)
    {
        if (preferTranslated && !string.IsNullOrWhiteSpace(chapter.TranslatedText))
        {
            return chapter.TranslatedText;
        }
        return !string.IsNullOrWhiteSpace(chapter.OriginalText) && chapter.OriginalText.Trim() != DefaultPlaceholderText
            ? chapter.OriginalText
            : string.Empty;
    }

    [RelayCommand]
    public async Task StartSummarizationAsync()
    {
        if (IsAnyAiBusy || SelectedStory == null) return;

        var selected = FilteredChapters.Where(c => c.IsSelected).ToList();
        if (selected.Count > 1)
        {
            if (SelectedChapter != null && SelectedChapter.IsContentLoaded)
            {
                SelectedChapter.OriginalText = OriginalText;
            }
            await SummarizeBatchChaptersAsync(selected, forceResummarize: false);
            return;
        }

        var target = selected.FirstOrDefault() ?? SelectedChapter;
        if (target == null) return;

        if (ReferenceEquals(SelectedChapter, target) && target.IsContentLoaded)
        {
            target.OriginalText = OriginalText;
            target.TranslatedText = TranslatedText;
        }

        await SummarizeBatchChaptersAsync(new List<Chapter> { target }, forceResummarize: true);
    }

    [RelayCommand]
    public async Task SummarizeAllRemainingAsync()
    {
        if (IsAnyAiBusy || SelectedStory == null) return;

        bool preferTranslated = Summary.IsUsingTranslatedSource;
        var pending = Chapters
            .Where(c => c.SummaryStatus == SummaryStatus.NotSummarized && HasSummarizableContent(c, preferTranslated))
            .OrderBy(c => c.Ordinal)
            .ToList();

        if (pending.Count == 0)
        {
            Summary.ProgressText = "สรุปครบทุกตอนแล้ว";
            return;
        }

        if (RequestConfirmDialog != null)
        {
            bool ok = await RequestConfirmDialog($"ต้องการให้ AI สรุปต่อเนื่องทุกตอนที่ยังไม่สรุป จำนวน {pending.Count} ตอน ใช่หรือไม่?");
            if (!ok) return;
        }

        await SummarizeBatchChaptersAsync(pending, forceResummarize: false);
    }

    [RelayCommand]
    public async Task ResummarizeAsync()
    {
        if (IsAnyAiBusy || SelectedStory == null) return;

        bool preferTranslated = Summary.IsUsingTranslatedSource;
        var selected = FilteredChapters.Where(c => c.IsSelected).ToList();
        if (selected.Count > 1)
        {
            if (SelectedChapter != null && SelectedChapter.IsContentLoaded)
            {
                SelectedChapter.OriginalText = OriginalText;
                SelectedChapter.TranslatedText = TranslatedText;
            }

            var validTargets = selected.Where(c => HasSummarizableContent(c, preferTranslated)).ToList();
            if (validTargets.Count == 0)
            {
                Summary.ProgressText = "ตอนที่เลือกไม่มีเนื้อหาสำหรับสรุป";
                return;
            }

            if (RequestConfirmDialog != null)
            {
                bool ok = await RequestConfirmDialog($"ต้องการสรุปเนื้อหาใหม่สำหรับ {validTargets.Count} ตอนที่เลือกใช่หรือไม่?");
                if (!ok) return;
            }

            await SummarizeBatchChaptersAsync(validTargets, forceResummarize: true);
            return;
        }

        var target = selected.FirstOrDefault() ?? SelectedChapter;
        if (target == null) return;
        if (ReferenceEquals(SelectedChapter, target) && target.IsContentLoaded)
        {
            target.OriginalText = OriginalText;
            target.TranslatedText = TranslatedText;
        }

        if (!HasSummarizableContent(target, preferTranslated))
        {
            Summary.ProgressText = "ยังไม่มีเนื้อหาในตอนนี้สำหรับสรุป";
            return;
        }

        if (RequestConfirmDialog != null && !string.IsNullOrWhiteSpace(target.SummaryText))
        {
            bool ok = await RequestConfirmDialog("ต้องการให้ AI สรุปตอนนี้ใหม่และแทนที่บทสรุปเดิมใช่หรือไม่?");
            if (!ok) return;
        }

        await SummarizeBatchChaptersAsync(new List<Chapter> { target }, forceResummarize: true);
    }

    [RelayCommand]
    public void StopSummarization()
    {
        try { _summaryCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task SummarizeBatchChaptersAsync(List<Chapter> rawTargets, bool forceResummarize)
    {
        var story = SelectedStory;
        if (story == null || rawTargets.Count == 0) return;

        bool preferTranslated = Summary.IsUsingTranslatedSource;
        var ordered = rawTargets
            .DistinctBy(c => c.Id)
            .OrderBy(c => c.Ordinal)
            .ToList();

        var targets = forceResummarize
            ? ordered
            : ordered.Where(c => c.SummaryStatus == SummaryStatus.NotSummarized).ToList();

        if (targets.Count == 0)
        {
            Summary.ProgressText = "ตอนที่เลือกสรุปครบแล้ว (ใช้ 'สรุปใหม่' หากต้องการสรุปซ้ำ)";
            return;
        }

        await FlushPendingSaveAsync();
        if (!ReferenceEquals(SelectedStory, story)) return;

        var uiSync = SynchronizationContext.Current;
        void PostUi(Action action)
        {
            if (uiSync != null) uiSync.Post(_ => action(), null);
            else action();
        }

        _summaryCts?.Dispose();
        _summaryCts = new CancellationTokenSource();
        var ct = _summaryCts.Token;

        Summary.HasError = false;
        Summary.LastErrorDetails = string.Empty;
        Summary.IsSummarizing = true;
        Summary.IsProgressIndeterminate = false;
        Summary.ProgressPercentage = 0;

        var style = Summary.SelectedSummaryStyle;

        async Task RunBatchAsync()
        {
            try
            {
                var client = CreateLlmClient();
                var pipeline = new SummaryPipeline(client, _settings);
                var allGlossary = await _repository.GetGlossaryByStoryAsync(story.Id);

                int completed = 0;
                int skippedEmpty = 0;

                for (int i = 0; i < targets.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var chapter = targets[i];

                    await EnsureChapterContentLoadedAsync(chapter);
                    if (ReferenceEquals(SelectedChapter, chapter))
                    {
                        if (!string.IsNullOrWhiteSpace(OriginalText) && OriginalText.Trim() != DefaultPlaceholderText)
                        {
                            chapter.OriginalText = OriginalText;
                        }
                        if (!string.IsNullOrWhiteSpace(TranslatedText))
                        {
                            chapter.TranslatedText = TranslatedText;
                        }
                    }

                    string content = ResolveSummaryInputText(chapter, preferTranslated);
                    if (string.IsNullOrWhiteSpace(content))
                    {
                        skippedEmpty++;
                        continue;
                    }

                    var previousStatus = chapter.SummaryStatus;
                    MarkChapterSummarizing(chapter, true);
                    chapter.SummaryStatus = SummaryStatus.Summarizing;
                    await _repository.UpdateChapterSummaryStatusAsync(chapter.Id, SummaryStatus.Summarizing);
                    if (ReferenceEquals(SelectedChapter, chapter))
                    {
                        RefreshCurrentChapterStatusDisplay();
                    }

                    var previousSummaries = await _repository.GetPreviousSummarizedChaptersAsync(story.Id, chapter.Ordinal, 2);

                    int chapterIndex = i;
                    var progress = new Progress<(int Percent, string Status)>(p =>
                    {
                        double overallPct = ((chapterIndex + (p.Percent / 100.0)) / targets.Count) * 100.0;
                        Summary.ProgressPercentage = Math.Clamp(overallPct, 0, 100);
                        Summary.ProgressText = targets.Count > 1
                            ? $"[{chapterIndex + 1}/{targets.Count}] {p.Status}"
                            : p.Status;
                    });

                    try
                    {
                        string result = await pipeline.SummarizeChapterAsync(
                            chapter,
                            content,
                            story,
                            allGlossary,
                            previousSummaries,
                            style,
                            progress,
                            streamText => PostUi(() =>
                            {
                                if (ReferenceEquals(SelectedChapter, chapter))
                                {
                                    Summary.SetSummaryTextSilently(streamText);
                                }
                            }),
                            ct);

                        chapter.SummaryText = result;
                        chapter.SummaryStatus = SummaryStatus.Summarized;
                        chapter.HasSummaryContentSummary = true;
                        await _repository.UpdateChapterSummaryAsync(chapter.Id, result, SummaryStatus.Summarized);

                        if (ReferenceEquals(SelectedChapter, chapter))
                        {
                            Summary.SetSummaryTextSilently(result);
                            RefreshCurrentChapterStatusDisplay();
                            if (IsFocusMode && IsSummaryModeVisible)
                            {
                                OnPropertyChanged(nameof(HasActiveReadingContent));
                                OnPropertyChanged(nameof(ReadingTranslatedText));
                                OnPropertyChanged(nameof(ActiveReadingBodyText));
                            }
                            SaveStatusText = $"สรุปและบันทึกแล้ว {DateTime.Now:HH:mm:ss}";
                            SaveStateColor = "#4CC38A";
                        }

                        UpdateStoryProgress();
                        completed++;
                    }
                    catch
                    {
                        var restoredStatus = !string.IsNullOrWhiteSpace(chapter.SummaryText)
                            ? (previousStatus == SummaryStatus.Summarizing ? SummaryStatus.Edited : previousStatus)
                            : SummaryStatus.NotSummarized;
                        chapter.SummaryStatus = restoredStatus;
                        await _repository.UpdateChapterSummaryStatusAsync(chapter.Id, restoredStatus);
                        if (ReferenceEquals(SelectedChapter, chapter))
                        {
                            RefreshCurrentChapterStatusDisplay();
                        }
                        throw;
                    }
                    finally
                    {
                        MarkChapterSummarizing(chapter, false);
                    }
                }

                if (IsFocusMode && IsSummaryModeVisible && Summary.IsContinuousReadingMode)
                {
                    await RefreshSummaryTimelineAsync();
                }

                Summary.ProgressPercentage = 100;
                Summary.ProgressText = completed == 0 && skippedEmpty > 0
                    ? "ไม่พบเนื้อหาสำหรับสรุปในตอนที่เลือก"
                    : (targets.Count == 1
                        ? "สรุปเนื้อหาเสร็จสิ้น"
                        : $"สรุปเสร็จสิ้น {completed} ตอน");
            }
            catch (OperationCanceledException)
            {
                Summary.ProgressText = "หยุดการสรุปเนื้อหาแล้ว";
            }
            catch (Exception ex)
            {
                Summary.HasError = true;
                Summary.LastErrorDetails = ex.ToString();
                Summary.ProgressText = $"สรุปเนื้อหาไม่สำเร็จ · {ex.Message}";
            }
            finally
            {
                Summary.IsSummarizing = false;
                Summary.IsProgressIndeterminate = false;
            }
        }

        _activeSummaryTask = RunBatchAsync();
        await _activeSummaryTask;
    }

    [RelayCommand]
    public async Task CopySummaryErrorDetailsAsync()
    {
        if (string.IsNullOrWhiteSpace(Summary.LastErrorDetails) || RequestCopyToClipboard == null) return;
        await RequestCopyToClipboard(Summary.LastErrorDetails);
        Summary.ProgressText = "คัดลอกรายละเอียดข้อผิดพลาดแล้ว";
    }

    [RelayCommand]
    public void ShowSummaryErrorDialog()
    {
        if (string.IsNullOrWhiteSpace(Summary.LastErrorDetails)) return;
        RequestShowErrorDialog?.Invoke(Summary.LastErrorDetails);
    }

    [RelayCommand]
    public async Task ExportCurrentSummaryAsync(string? format)
    {
        if (SelectedChapter == null || RequestSaveFileDialog == null) return;
        bool asMarkdown = string.Equals(format, "md", StringComparison.OrdinalIgnoreCase);
        string ext = asMarkdown ? "md" : "txt";

        try
        {
            await FlushPendingSaveAsync();
            await EnsureChapterContentLoadedAsync(SelectedChapter);
            string? path = await RequestSaveFileDialog($"{SanitizeFileName(SelectedChapter.Title)}_summary.{ext}");
            if (string.IsNullOrEmpty(path)) return;

            await TextExportImportService.ExportChapterSummaryAsync(path, SelectedChapter, asMarkdown);
            SaveStatusText = $"ส่งออกบทสรุป (.{ext}) แล้ว";
            SaveStateColor = "#4CC38A";
        }
        catch (Exception ex)
        {
            SaveStatusText = $"ส่งออกบทสรุปล้มเหลว · {ex.Message}";
            SaveStateColor = "#E5484D";
        }
    }

    [RelayCommand]
    public async Task ExportStorySummariesAsync(string? format)
    {
        var story = SelectedStory;
        if (story == null || RequestSaveFileDialog == null) return;
        bool asMarkdown = string.Equals(format, "md", StringComparison.OrdinalIgnoreCase);
        string ext = asMarkdown ? "md" : "txt";

        try
        {
            await FlushPendingSaveAsync();
            string? path = await RequestSaveFileDialog($"{SanitizeFileName(story.Title)}_summaries.{ext}");
            if (string.IsNullOrEmpty(path)) return;

            var chapters = await _repository.GetChapterSummariesForTimelineAsync(story.Id);
            await TextExportImportService.ExportStorySummariesAsync(path, story, chapters, asMarkdown);
            SaveStatusText = $"ส่งออกบทสรุปทั้งเรื่อง (.{ext}) แล้ว";
            SaveStateColor = "#4CC38A";
        }
        catch (Exception ex)
        {
            SaveStatusText = $"ส่งออกบทสรุปทั้งเรื่องล้มเหลว · {ex.Message}";
            SaveStateColor = "#E5484D";
        }
    }
}
