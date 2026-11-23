using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Models;

namespace NovelTranslator.App.ViewModels;

public class ReplacePreviewItem
{
    public long ChapterId { get; set; }
    public string ChapterTitle { get; set; } = string.Empty;
    public string MatchSnippet { get; set; } = string.Empty;
}

public partial class SearchReplaceViewModel : ObservableObject
{
    public const int MaxPreviewItems = 500;

    private readonly NovelRepository _repository;
    private readonly Story _story;
    private readonly Chapter? _currentChapter;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _replaceText = string.Empty;

    [ObservableProperty]
    private int _scopeIndex = 0; // 0: ตอนนี้, 1: ทั้งเรื่อง

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    public bool DidReplace { get; private set; }

    public BatchObservableCollection<ReplacePreviewItem> Previews { get; } = new();

    public Action? RequestClose { get; set; }
    public Action? OnReplaceCompleted { get; set; }

    public SearchReplaceViewModel(NovelRepository repository, Story story, Chapter? currentChapter, string? initialSearch = null)
    {
        _repository = repository;
        _story = story;
        _currentChapter = currentChapter;
        if (!string.IsNullOrEmpty(initialSearch)) SearchText = initialSearch;
    }

    [RelayCommand]
    public async Task PreviewMatchesAsync()
    {
        if (IsBusy) return;
        Previews.Clear();
        if (string.IsNullOrEmpty(SearchText))
        {
            StatusMessage = "กรุณากรอกคำที่ต้องการค้นหา";
            return;
        }

        if (ScopeIndex == 0 && _currentChapter == null)
        {
            StatusMessage = "ไม่พบตอนที่กำลังเปิดอยู่";
            return;
        }

        string needle = SearchText;
        bool singleScope = ScopeIndex == 0;
        var currentChapterSnapshot = _currentChapter;

        IsBusy = true;
        StatusMessage = "กำลังค้นหาตัวอย่าง...";
        try
        {
            var (items, totalCount, matchedChapters) = await Task.Run(async () =>
            {
                List<Chapter> chapters = singleScope
                    ? new List<Chapter> { currentChapterSnapshot! }
                    : await _repository.GetChaptersByStoryAsync(_story.Id);

                var previewList = new List<ReplacePreviewItem>(Math.Min(MaxPreviewItems, 64));
                int total = 0;
                int chaptersWithMatches = 0;

                foreach (var chap in chapters)
                {
                    string text = chap.TranslatedText;
                    if (string.IsNullOrEmpty(text)) continue;

                    int index = 0;
                    bool chapMatched = false;
                    while ((index = text.IndexOf(needle, index, StringComparison.OrdinalIgnoreCase)) >= 0)
                    {
                        total++;
                        if (!chapMatched)
                        {
                            chapMatched = true;
                            chaptersWithMatches++;
                        }

                        if (previewList.Count < MaxPreviewItems)
                        {
                            int start = Math.Max(0, index - 25);
                            int length = Math.Min(text.Length - start, needle.Length + 50);
                            string snippet = text.Substring(start, length).Replace("\r", "").Replace("\n", " ");

                            previewList.Add(new ReplacePreviewItem
                            {
                                ChapterId = chap.Id,
                                ChapterTitle = chap.Title,
                                MatchSnippet = $"...{snippet}..."
                            });
                        }

                        index += needle.Length;
                    }
                }

                return (previewList, total, chaptersWithMatches);
            });

            Previews.ReplaceAll(items);
            StatusMessage = totalCount > MaxPreviewItems
                ? $"พบทั้งหมด {totalCount} จุดใน {matchedChapters} ตอน (แสดงตัวอย่าง {items.Count} รายการแรก)"
                : $"พบทั้งหมด {totalCount} จุดใน {matchedChapters} ตอน";
        }
        catch (Exception ex)
        {
            StatusMessage = $"ค้นหาตัวอย่างไม่สำเร็จ · {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ApplyReplaceAsync()
    {
        if (IsBusy || string.IsNullOrEmpty(SearchText)) return;

        if (ScopeIndex == 0 && _currentChapter == null)
        {
            StatusMessage = "ไม่พบตอนที่กำลังเปิดอยู่";
            return;
        }

        string needle = SearchText;
        string replacement = ReplaceText ?? string.Empty;
        bool singleScope = ScopeIndex == 0;
        var currentChapter = _currentChapter;

        IsBusy = true;
        StatusMessage = "กำลังแทนที่คำแปล...";
        try
        {
            var modified = await Task.Run(async () =>
            {
                List<Chapter> chapters = singleScope
                    ? new List<Chapter> { currentChapter! }
                    : await _repository.GetChaptersByStoryAsync(_story.Id);

                var changed = new List<Chapter>();
                foreach (var chap in chapters)
                {
                    if (string.IsNullOrEmpty(chap.TranslatedText) ||
                        !chap.TranslatedText.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string updated = chap.TranslatedText.Replace(needle, replacement, StringComparison.OrdinalIgnoreCase);
                    if (!string.Equals(updated, chap.TranslatedText, StringComparison.Ordinal))
                    {
                        chap.TranslatedText = updated;
                        chap.Status = ChapterStatus.Edited;
                        chap.HasTranslatedContentSummary = !string.IsNullOrWhiteSpace(updated);
                        changed.Add(chap);
                    }
                }

                if (changed.Count > 0)
                {
                    await _repository.ReplaceTranslatedTextInChaptersBatchAsync(changed, needle, replacement);
                }

                return changed;
            });

            if (currentChapter != null)
            {
                var updatedCurrent = modified.FirstOrDefault(c => c.Id == currentChapter.Id);
                if (updatedCurrent != null && !ReferenceEquals(updatedCurrent, currentChapter))
                {
                    currentChapter.TranslatedText = updatedCurrent.TranslatedText;
                    currentChapter.Status = updatedCurrent.Status;
                    currentChapter.UpdatedAt = updatedCurrent.UpdatedAt;
                    currentChapter.HasTranslatedContentSummary = updatedCurrent.HasTranslatedContentSummary;
                }
            }

            if (modified.Count > 0)
            {
                DidReplace = true;
                StatusMessage = $"แทนที่สำเร็จใน {modified.Count} ตอน!";
                Previews.Clear();
                OnReplaceCompleted?.Invoke();
            }
            else
            {
                StatusMessage = "ไม่พบข้อความที่ต้องแทนที่";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"แทนที่ไม่สำเร็จ · {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
