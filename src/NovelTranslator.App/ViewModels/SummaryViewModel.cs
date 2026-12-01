using System;
using CommunityToolkit.Mvvm.ComponentModel;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Translation;

namespace NovelTranslator.App.ViewModels;

public sealed class SummaryTimelineItemViewModel
{
    public long ChapterId { get; init; }
    public int Ordinal { get; init; }
    public string Title { get; init; } = string.Empty;
    public string SummaryText { get; init; } = string.Empty;
    public SummaryStatus SummaryStatus { get; init; }
    public bool HasSummary => !string.IsNullOrWhiteSpace(SummaryText);
    public string DisplaySummaryText => HasSummary ? SummaryText.Trim() : "ยังไม่มีบทสรุปสำหรับตอนนี้";
    public string StatusBadgeText => Chapter.GetSummaryStatusBadgeText(SummaryStatus);
    public string StatusBadgeColor => Chapter.GetSummaryStatusBadgeColor(SummaryStatus);
}

public partial class SummaryViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedSummaryStyleIndex))]
    private SummaryStyle _selectedSummaryStyle = SummaryStyle.ConciseBullet;

    public int SelectedSummaryStyleIndex
    {
        get => (int)SelectedSummaryStyle;
        set
        {
            var next = Enum.IsDefined(typeof(SummaryStyle), value)
                ? (SummaryStyle)value
                : SummaryStyle.ConciseBullet;
            if (SelectedSummaryStyle != next)
            {
                SelectedSummaryStyle = next;
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUsingTranslatedSource))]
    [NotifyPropertyChangedFor(nameof(SourcePaneHeaderText))]
    private int _selectedSummarySourceIndex; // 0: OriginalText, 1: TranslatedText

    [ObservableProperty]
    private bool _canUseTranslatedSource;

    public bool IsUsingTranslatedSource => SelectedSummarySourceIndex == 1 && CanUseTranslatedSource;

    public string SourcePaneHeaderText => IsUsingTranslatedSource
        ? "เนื้อหาคำแปล (ใช้สำหรับสรุป · อ่านอย่างเดียว)"
        : "เนื้อหาต้นฉบับที่แปะไว้ (รองรับทุกภาษา)";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSingleChapterReadingMode))]
    private bool _isContinuousReadingMode;

    public bool IsSingleChapterReadingMode => !IsContinuousReadingMode;

    [ObservableProperty]
    private bool _hideUnsummarizedInTimeline;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryWordCount))]
    [NotifyPropertyChangedFor(nameof(HasSummaryContent))]
    private string _summaryText = string.Empty;

    public int SummaryWordCount => Chunker.EstimateWordCount(SummaryText);
    public bool HasSummaryContent => !string.IsNullOrWhiteSpace(SummaryText);

    [ObservableProperty]
    private bool _isSummarizing;

    [ObservableProperty]
    private string _progressText = string.Empty;

    [ObservableProperty]
    private double _progressPercentage;

    [ObservableProperty]
    private bool _isProgressIndeterminate;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _lastErrorDetails = string.Empty;

    [ObservableProperty]
    private int _selectedChaptersCount;

    public string SummarizeButtonText => SelectedChaptersCount > 1
        ? $"สรุปที่เลือก ({SelectedChaptersCount} ตอน)"
        : "สรุปตอนนี้";

    public string ResummarizeMenuText => SelectedChaptersCount > 1
        ? $"สรุปใหม่ที่เลือก ({SelectedChaptersCount} ตอน)"
        : "สรุปใหม่ (แทนที่บทสรุปเดิม)";

    public BatchObservableCollection<SummaryTimelineItemViewModel> TimelineItems { get; } = new();

    public Action<SummaryStyle>? OnStyleChanged { get; set; }
    public Action<string>? OnSummaryTextEdited { get; set; }
    public Action? OnTimelineFilterChanged { get; set; }
    public Action? OnReadingModeChanged { get; set; }

    internal bool SuppressNotifications { get; set; }

    partial void OnIsContinuousReadingModeChanged(bool value)
    {
        if (!SuppressNotifications)
        {
            OnReadingModeChanged?.Invoke();
        }
    }

    partial void OnSelectedSummaryStyleChanged(SummaryStyle value)
    {
        if (!SuppressNotifications)
        {
            OnStyleChanged?.Invoke(value);
        }
    }

    partial void OnSummaryTextChanged(string value)
    {
        if (!SuppressNotifications)
        {
            OnSummaryTextEdited?.Invoke(value);
        }
    }

    partial void OnHideUnsummarizedInTimelineChanged(bool value)
    {
        if (!SuppressNotifications)
        {
            OnTimelineFilterChanged?.Invoke();
        }
    }

    partial void OnSelectedChaptersCountChanged(int value)
    {
        OnPropertyChanged(nameof(SummarizeButtonText));
        OnPropertyChanged(nameof(ResummarizeMenuText));
    }

    public void SetSummaryTextSilently(string text)
    {
        SuppressNotifications = true;
        try
        {
            SummaryText = text ?? string.Empty;
        }
        finally
        {
            SuppressNotifications = false;
        }
    }
}
