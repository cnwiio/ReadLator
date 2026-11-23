using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using NovelTranslator.Core.Models;

namespace NovelTranslator.App.ViewModels;

public class BatchObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items)
        {
            Items.Add(item);
        }
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

public partial class StoryListViewModel : ObservableObject
{
    public BatchObservableCollection<Story> Stories { get; } = new();
    public BatchObservableCollection<Chapter> Chapters { get; } = new();
    public BatchObservableCollection<Chapter> FilteredChapters { get; } = new();

    [ObservableProperty]
    private string _chapterSearchFilter = string.Empty;

    [ObservableProperty]
    private int _chapterStatusFilterIndex; // 0: All, 1: NotTranslated, 2: Translated, 3: Edited

    [ObservableProperty]
    private string _storyProgressText = "0 / 0 ตอน (0%)";

    [ObservableProperty]
    private double _storyProgressPercentage;

    private int _cachedTotalCount;
    private int _cachedDoneCount;

    public bool MatchesCurrentFilter(Chapter c)
    {
        if (c == null) return false;
        string q = ChapterSearchFilter?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(q) &&
            !(c.Title ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return ChapterStatusFilterIndex switch
        {
            1 => c.Status == ChapterStatus.NotTranslated,
            2 => c.Status == ChapterStatus.Translated,
            3 => c.Status == ChapterStatus.Edited,
            _ => true
        };
    }

    public void RefreshFiltered(Chapter? selectedChapter)
    {
        string q = ChapterSearchFilter?.Trim() ?? string.Empty;
        IEnumerable<Chapter> matches = Chapters;

        if (!string.IsNullOrEmpty(q))
        {
            matches = matches.Where(c => (c.Title ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        matches = ChapterStatusFilterIndex switch
        {
            1 => matches.Where(c => c.Status == ChapterStatus.NotTranslated),
            2 => matches.Where(c => c.Status == ChapterStatus.Translated),
            3 => matches.Where(c => c.Status == ChapterStatus.Edited),
            _ => matches
        };

        FilteredChapters.ReplaceAll(matches.ToList());
        UpdateStoryProgress();
    }

    public void UpdateStoryProgress()
    {
        int total = Chapters.Count;
        _cachedTotalCount = total;
        if (total == 0)
        {
            _cachedDoneCount = 0;
            StoryProgressText = "0 / 0 ตอน (0%)";
            StoryProgressPercentage = 0;
            return;
        }

        _cachedDoneCount = Chapters.Count(c => c.Status is ChapterStatus.Translated or ChapterStatus.Edited);
        ApplyStoryProgressValues(_cachedDoneCount, total);
    }

    public void UpdateStoryProgressForStatusTransition(ChapterStatus previousStatus, ChapterStatus newStatus)
    {
        int total = Chapters.Count;
        if (_cachedTotalCount != total || total == 0)
        {
            UpdateStoryProgress();
            return;
        }

        bool wasDone = previousStatus is ChapterStatus.Translated or ChapterStatus.Edited;
        bool isDone = newStatus is ChapterStatus.Translated or ChapterStatus.Edited;
        if (wasDone == isDone)
        {
            return;
        }

        _cachedDoneCount = Math.Clamp(_cachedDoneCount + (isDone ? 1 : -1), 0, total);
        ApplyStoryProgressValues(_cachedDoneCount, total);
    }

    private void ApplyStoryProgressValues(int done, int total)
    {
        double pct = Math.Round((double)done / total * 100, 0);
        StoryProgressPercentage = pct;
        StoryProgressText = $"แปลแล้ว {done} / {total} ตอน ({pct:0}%)";
    }
}
