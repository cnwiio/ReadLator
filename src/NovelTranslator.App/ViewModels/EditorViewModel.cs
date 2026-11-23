using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Glossary;
using NovelTranslator.Core.Models;

namespace NovelTranslator.App.ViewModels;

public partial class EditorViewModel : ObservableObject
{
    private readonly NovelRepository _repository;
    private readonly object _activeGlossaryLock = new();
    private int _glossaryRefreshVersion;
    private bool _isSyncingParagraphs;
    public bool IsUpdatingFromParagraph { get; private set; }

    [ObservableProperty]
    private bool _isParagraphMode;

    public string ParagraphModeButtonText => IsParagraphMode ? "ข้อความปกติ" : "จับคู่รายย่อหน้า";

    public BatchObservableCollection<ParagraphPairViewModel> ParagraphPairs { get; } = new();
    public ObservableCollection<GlossaryEntry> ActiveGlossary { get; } = new();

    public Action? OnParagraphContentChanged { get; set; }
    public Action<bool>? OnParagraphFieldChanged { get; set; }
    public Func<ParagraphPairViewModel, Task>? OnRetranslateParagraphAction { get; set; }

    public EditorViewModel(NovelRepository repository)
    {
        _repository = repository;
    }

    partial void OnIsParagraphModeChanged(bool value)
    {
        OnPropertyChanged(nameof(ParagraphModeButtonText));
    }

    public void SyncParagraphPairs(string sourceText, string translatedText, IEnumerable<GlossaryEntry>? glossary = null)
    {
        if (_isSyncingParagraphs) return;
        _isSyncingParagraphs = true;
        try
        {
            var sParagraphs = SplitParagraphs(sourceText, preserveEmptySlots: true);
            var tParagraphs = SplitParagraphs(translatedText, preserveEmptySlots: true);

            int maxCount = Math.Max(sParagraphs.Count, tParagraphs.Count);
            List<GlossaryEntry> glossaryList;
            if (glossary != null)
            {
                glossaryList = glossary.ToList();
            }
            else
            {
                lock (_activeGlossaryLock)
                {
                    glossaryList = ActiveGlossary.ToList();
                }
            }

            var newPairs = new List<ParagraphPairViewModel>(maxCount);
            for (int i = 0; i < maxCount; i++)
            {
                string sText = i < sParagraphs.Count ? sParagraphs[i] : string.Empty;
                string tText = i < tParagraphs.Count ? tParagraphs[i] : string.Empty;

                var pair = new ParagraphPairViewModel
                {
                    Index = i + 1,
                    SourceText = sText,
                    TranslatedText = tText,
                    OnRetranslateRequested = async (p) =>
                    {
                        if (OnRetranslateParagraphAction != null)
                        {
                            await OnRetranslateParagraphAction(p);
                        }
                    },
                    OnContentFieldChanged = (_, isSource) =>
                    {
                        if (!_isSyncingParagraphs)
                        {
                            IsUpdatingFromParagraph = true;
                            try
                            {
                                OnParagraphFieldChanged?.Invoke(isSource);
                                OnParagraphContentChanged?.Invoke();
                            }
                            finally
                            {
                                IsUpdatingFromParagraph = false;
                            }
                        }
                    }
                };

                // จับคู่ glossary ที่มีในย่อหน้านี้
                if (glossaryList.Count > 0 && !string.IsNullOrWhiteSpace(sText))
                {
                    var matched = GlossaryService.FindMatchingEntries(sText, glossaryList);
                    foreach (var g in matched)
                    {
                        pair.MatchedGlossary.Add(g);
                    }
                }

                newPairs.Add(pair);
            }
            ParagraphPairs.ReplaceAll(newPairs);
        }
        finally
        {
            _isSyncingParagraphs = false;
        }
    }

    public string CombineTranslatedParagraphs()
    {
        var list = ParagraphPairs.Select(p => p.TranslatedText?.Trim() ?? string.Empty).ToList();
        int lastNonEmpty = list.FindLastIndex(t => !string.IsNullOrEmpty(t));
        if (lastNonEmpty < 0) return string.Empty;
        return string.Join("\n\n", list.Take(lastNonEmpty + 1));
    }

    public string CombineSourceParagraphs()
    {
        var list = ParagraphPairs.Select(p => p.SourceText?.Trim() ?? string.Empty).ToList();
        int lastNonEmpty = list.FindLastIndex(s => !string.IsNullOrEmpty(s));
        if (lastNonEmpty < 0) return string.Empty;
        return string.Join("\n\n", list.Take(lastNonEmpty + 1));
    }

    public void ClearChapterState()
    {
        Interlocked.Increment(ref _glossaryRefreshVersion);
        if (ParagraphPairs.Count > 0) ParagraphPairs.Clear();
        lock (_activeGlossaryLock)
        {
            if (ActiveGlossary.Count > 0) ActiveGlossary.Clear();
        }
    }

    public static List<string> SplitParagraphs(string text, bool preserveEmptySlots = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return new List<string>();
        var parts = text.Replace("\r\n", "\n")
                        .Replace('\r', '\n')
                        .Split(new[] { "\n\n" }, preserveEmptySlots ? StringSplitOptions.None : StringSplitOptions.RemoveEmptyEntries)
                        .Select(p => p.Trim());

        if (!preserveEmptySlots)
        {
            return parts.Where(p => !string.IsNullOrEmpty(p)).ToList();
        }

        var list = parts.ToList();
        while (list.Count > 0 && string.IsNullOrEmpty(list[^1]))
        {
            list.RemoveAt(list.Count - 1);
        }
        return list;
    }

    public async Task RefreshActiveGlossaryAsync(long storyId, string sourceText)
    {
        int version = Interlocked.Increment(ref _glossaryRefreshVersion);
        try
        {
            var all = await _repository.GetGlossaryByStoryAsync(storyId);
            var matched = await Task.Run(() => GlossaryService.FindMatchingEntries(sourceText, all));
            if (version != Volatile.Read(ref _glossaryRefreshVersion)) return;

            void ApplyGlossaryOnUi()
            {
                if (version != Volatile.Read(ref _glossaryRefreshVersion)) return;
                lock (_activeGlossaryLock)
                {
                    ActiveGlossary.Clear();
                    foreach (var m in matched)
                    {
                        ActiveGlossary.Add(m);
                    }
                }

                if (IsParagraphMode && ParagraphPairs.Count > 0)
                {
                    foreach (var pair in ParagraphPairs)
                    {
                        pair.MatchedGlossary.Clear();
                        if (matched.Count > 0 && !string.IsNullOrWhiteSpace(pair.SourceText))
                        {
                            foreach (var g in GlossaryService.FindMatchingEntries(pair.SourceText, matched))
                            {
                                pair.MatchedGlossary.Add(g);
                            }
                        }
                    }
                }
            }

            if (Avalonia.Application.Current != null && !Dispatcher.UIThread.CheckAccess())
            {
                await Dispatcher.UIThread.InvokeAsync(ApplyGlossaryOnUi);
            }
            else
            {
                ApplyGlossaryOnUi();
            }
        }
        catch
        {
            // Best-effort glossary panel refresh; never crash background ticks or story switches.
        }
    }
}
