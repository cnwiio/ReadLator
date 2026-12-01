using System;
using NovelTranslator.Core.Models;

namespace NovelTranslator.App.ViewModels;

public sealed class StoryCardViewModel
{
    public Story Story { get; }
    public long StoryId => Story.Id;
    public string Title => string.IsNullOrWhiteSpace(Story.Title) ? "ไม่มีชื่อเรื่อง" : Story.Title;
    public string StyleNotes => Story.StyleNotes;
    public int TotalChapters { get; }
    public int TranslatedChapters { get; }
    public int SummarizedChapters { get; }
    public DateTime? LastUpdatedAt { get; }

    public double TranslatePercent => TotalChapters <= 0 ? 0 : Math.Round((double)TranslatedChapters / TotalChapters * 100, 0);
    public double SummaryPercent => TotalChapters <= 0 ? 0 : Math.Round((double)SummarizedChapters / TotalChapters * 100, 0);

    public string TranslateProgressText => $"แปลแล้ว {TranslatedChapters} / {TotalChapters} ตอน ({TranslatePercent:0}%)";
    public string SummaryProgressText => $"สรุปแล้ว {SummarizedChapters} / {TotalChapters} ตอน ({SummaryPercent:0}%)";
    public string MetaStatsText => TotalChapters == 0
        ? "ยังไม่มีตอน"
        : $"แปล {TranslatedChapters}/{TotalChapters} ตอน · สรุป {SummarizedChapters}/{TotalChapters} ตอน";

    public string LastUpdatedDisplay => LastUpdatedAt.HasValue
        ? $"อัปเดตล่าสุด {LastUpdatedAt.Value.ToLocalTime():dd/MM/yyyy HH:mm}"
        : (TotalChapters == 0 ? "ยังไม่มีตอน" : $"สร้างเมื่อ {Story.CreatedAt.ToLocalTime():dd/MM/yyyy}");

    public StoryCardViewModel(Story story, StoryCardStats? stats)
    {
        Story = story;
        TotalChapters = stats?.TotalChapters ?? 0;
        TranslatedChapters = stats?.TranslatedChapters ?? 0;
        SummarizedChapters = stats?.SummarizedChapters ?? 0;
        LastUpdatedAt = stats?.LastUpdatedAt;
    }
}
