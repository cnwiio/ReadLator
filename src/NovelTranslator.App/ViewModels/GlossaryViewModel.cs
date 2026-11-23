using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Glossary;
using NovelTranslator.Core.Models;

namespace NovelTranslator.App.ViewModels;

public partial class GlossaryViewModel : ObservableObject
{
    private readonly NovelRepository _repository;
    private readonly Story _story;
    private readonly List<GlossaryEntry> _allEntries = new();

    public BatchObservableCollection<GlossaryEntry> Entries { get; } = new();
    public ObservableCollection<GlossaryEntry> SelectedEntries { get; } = new();

    [ObservableProperty]
    private string _searchFilter = string.Empty;

    [ObservableProperty]
    private int _selectedFilterCategoryIndex = 0; // 0: All, 1: Person, 2: Location, 3: Term

    [ObservableProperty]
    private GlossaryEntry? _selectedEntry;

    [ObservableProperty]
    private string _sourceTerm = string.Empty;

    [ObservableProperty]
    private string _targetTerm = string.Empty;

    [ObservableProperty]
    private int _categoryIndex = 0; // 0: Person, 1: Location, 2: Term

    [ObservableProperty]
    private string _notes = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public bool CanDeleteSelected => SelectedEntries.Count > 0 || SelectedEntry != null;
    public string DeleteButtonText => SelectedEntries.Count > 1
        ? $"ลบที่เลือก ({SelectedEntries.Count} คำ)"
        : "ลบคำนี้";

    public Action? RequestClose { get; set; }
    public Func<string, Task<bool>>? RequestConfirmDialog { get; set; }
    public Action? RequestClearGridSelection { get; set; }
    public GlossaryViewModel(NovelRepository repository, Story story, string? initialSource = null, string? initialTarget = null)
    {
        _repository = repository;
        _story = story;
        if (!string.IsNullOrEmpty(initialSource)) SourceTerm = initialSource;
        if (!string.IsNullOrEmpty(initialTarget)) TargetTerm = initialTarget;
    }

    public async Task LoadEntriesAsync()
    {
        try
        {
            var list = await _repository.GetGlossaryByStoryAsync(_story.Id);
            _allEntries.Clear();
            _allEntries.AddRange(list);
            ApplyFilter();
        }
        catch (Exception ex)
        {
            StatusMessage = $"โหลดคำศัพท์ไม่สำเร็จ · {ex.Message}";
        }
    }

    partial void OnSearchFilterChanged(string value) => ApplyFilter();
    partial void OnSelectedFilterCategoryIndexChanged(int value) => ApplyFilter();

    private void ApplyFilter()
    {
        string q = SearchFilter?.Trim() ?? string.Empty;
        IEnumerable<GlossaryEntry> filtered = _allEntries;

        if (SelectedFilterCategoryIndex is >= 1 and <= 3)
        {
            var targetCategory = (GlossaryCategory)(SelectedFilterCategoryIndex - 1);
            filtered = filtered.Where(e => e.Category == targetCategory);
        }

        if (!string.IsNullOrEmpty(q))
        {
            filtered = filtered.Where(e =>
                (e.SourceTerm ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (e.TargetTerm ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (e.Notes ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        var filteredList = filtered.ToList();
        Entries.ReplaceAll(filteredList);

        if (SelectedEntries.Count > 0)
        {
            var visibleSet = new HashSet<GlossaryEntry>(filteredList);
            for (int i = SelectedEntries.Count - 1; i >= 0; i--)
            {
                if (!visibleSet.Contains(SelectedEntries[i]))
                {
                    SelectedEntries.RemoveAt(i);
                }
            }
        }
        NotifySelectionChanged();
    }

    public void SetSelectedEntries(IEnumerable<GlossaryEntry> items)
    {
        SelectedEntries.Clear();
        foreach (var item in items.Where(e => e != null).DistinctBy(e => e.Id))
        {
            SelectedEntries.Add(item);
        }

        if (SelectedEntries.Count == 1)
        {
            SelectedEntry = SelectedEntries[0];
        }
        else
        {
            bool wasMultiSelect = SelectedEntries.Count > 1;
            SelectedEntry = null;
            if (wasMultiSelect)
            {
                SourceTerm = string.Empty;
                TargetTerm = string.Empty;
                CategoryIndex = 0;
                Notes = string.Empty;
            }
        }

        NotifySelectionChanged();
    }

    partial void OnSelectedEntryChanged(GlossaryEntry? value)
    {
        if (value != null)
        {
            SourceTerm = value.SourceTerm ?? string.Empty;
            TargetTerm = value.TargetTerm ?? string.Empty;
            CategoryIndex = Enum.IsDefined(typeof(GlossaryCategory), value.Category)
                ? (int)value.Category
                : (int)GlossaryCategory.Person;
            Notes = value.Notes ?? string.Empty;
        }
        NotifySelectionChanged();
    }

    private void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(CanDeleteSelected));
        OnPropertyChanged(nameof(DeleteButtonText));
    }

    private static GlossaryCategory ClampCategory(int categoryIndex)
        => Enum.IsDefined(typeof(GlossaryCategory), categoryIndex)
            ? (GlossaryCategory)categoryIndex
            : GlossaryCategory.Person;

    [RelayCommand]
    public async Task SaveEntryAsync()
    {
        if (string.IsNullOrWhiteSpace(SourceTerm))
        {
            StatusMessage = "กรุณากรอกคำต้นฉบับ";
            return;
        }

        var cat = ClampCategory(CategoryIndex);
        string trimmedSource = SourceTerm.Trim();
        string trimmedTarget = (TargetTerm ?? string.Empty).Trim();
        string trimmedNotes = (Notes ?? string.Empty).Trim();

        try
        {
            if (SelectedEntry == null)
            {
                var existing = _allEntries.FirstOrDefault(e =>
                    string.Equals(e.SourceTerm?.Trim(), trimmedSource, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.SourceTerm = trimmedSource;
                    existing.TargetTerm = trimmedTarget;
                    existing.Category = cat;
                    existing.Notes = trimmedNotes;
                    await _repository.UpdateGlossaryEntryAsync(existing);
                    ApplyFilter();
                    StatusMessage = $"อัปเดตคำว่า \"{existing.SourceTerm}\" สำเร็จ";
                }
                else
                {
                    var entry = new GlossaryEntry
                    {
                        StoryId = _story.Id,
                        SourceTerm = trimmedSource,
                        TargetTerm = trimmedTarget,
                        Category = cat,
                        Notes = trimmedNotes
                    };
                    entry.Id = await _repository.InsertGlossaryEntryAsync(entry);
                    _allEntries.Insert(0, entry);
                    ApplyFilter();
                    StatusMessage = $"เพิ่มคำว่า \"{entry.SourceTerm}\" สำเร็จ";
                }
            }
            else
            {
                var currentSelected = SelectedEntry;
                var duplicate = _allEntries.FirstOrDefault(e =>
                    e.Id != currentSelected.Id &&
                    string.Equals(e.SourceTerm?.Trim(), trimmedSource, StringComparison.OrdinalIgnoreCase));
                if (duplicate != null)
                {
                    duplicate.SourceTerm = trimmedSource;
                    duplicate.TargetTerm = trimmedTarget;
                    duplicate.Category = cat;
                    duplicate.Notes = trimmedNotes;
                    await _repository.UpdateGlossaryEntryAsync(duplicate);
                    await _repository.DeleteGlossaryEntryAsync(currentSelected.Id);
                    _allEntries.RemoveAll(e => e.Id == currentSelected.Id);
                    ApplyFilter();
                    StatusMessage = $"รวมคำซ้ำและอัปเดต \"{duplicate.SourceTerm}\" สำเร็จ";
                }
                else
                {
                    currentSelected.SourceTerm = trimmedSource;
                    currentSelected.TargetTerm = trimmedTarget;
                    currentSelected.Category = cat;
                    currentSelected.Notes = trimmedNotes;
                    await _repository.UpdateGlossaryEntryAsync(currentSelected);
                    ApplyFilter();
                    StatusMessage = $"แก้ไขคำว่า \"{currentSelected.SourceTerm}\" สำเร็จ";
                }
            }

            ClearInputs();
        }
        catch (Exception ex)
        {
            StatusMessage = $"บันทึกคำศัพท์ไม่สำเร็จ · {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task DeleteEntryAsync()
    {
        var targets = GetDeleteTargets();
        if (targets.Count == 0) return;

        try
        {
            if (targets.Count > 1 && RequestConfirmDialog != null)
            {
                bool ok = await RequestConfirmDialog($"ต้องการลบคำศัพท์ที่เลือกทั้งหมด {targets.Count} คำ ใช่หรือไม่?");
                if (!ok) return;
            }

            if (targets.Count == 1)
            {
                await _repository.DeleteGlossaryEntryAsync(targets[0].Id);
                StatusMessage = $"ลบคำว่า \"{targets[0].SourceTerm}\" แล้ว";
            }
            else
            {
                await _repository.DeleteGlossaryEntriesAsync(targets.Select(e => e.Id));
                StatusMessage = $"ลบคำศัพท์ที่เลือก {targets.Count} คำแล้ว";
            }

            var deletedIds = targets.Select(e => e.Id).ToHashSet();
            _allEntries.RemoveAll(e => deletedIds.Contains(e.Id));
            ApplyFilter();
            ClearInputs();
        }
        catch (Exception ex)
        {
            StatusMessage = $"ลบคำศัพท์ไม่สำเร็จ · {ex.Message}";
        }
    }

    private List<GlossaryEntry> GetDeleteTargets()
    {
        if (SelectedEntries.Count > 0)
        {
            return SelectedEntries.DistinctBy(e => e.Id).ToList();
        }
        if (SelectedEntry != null)
        {
            return new List<GlossaryEntry> { SelectedEntry };
        }
        return new List<GlossaryEntry>();
    }

    [RelayCommand]
    public void ClearInputs()
    {
        SelectedEntries.Clear();
        SelectedEntry = null;
        RequestClearGridSelection?.Invoke();
        SourceTerm = string.Empty;
        TargetTerm = string.Empty;
        CategoryIndex = 0;
        Notes = string.Empty;
        NotifySelectionChanged();
    }

    public async Task ImportCsvAsync(string filePath)
    {
        try
        {
            var existingBySource = new Dictionary<string, GlossaryEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var existing in _allEntries)
            {
                string key = existing.SourceTerm?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(key) && !existingBySource.ContainsKey(key))
                {
                    existingBySource[key] = existing;
                }
            }

            var (updatePairs, toInsert) = await Task.Run(() =>
            {
                var rawImported = GlossaryService.ImportFromCsv(filePath, _story.Id);
                var deduped = new Dictionary<string, GlossaryEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in rawImported)
                {
                    string key = item.SourceTerm?.Trim() ?? string.Empty;
                    if (!string.IsNullOrEmpty(key))
                    {
                        deduped[key] = item;
                    }
                }

                var updates = new List<(GlossaryEntry Target, string Source, string Translated, GlossaryCategory Cat, string Notes)>();
                var inserts = new List<GlossaryEntry>();

                foreach (var entry in deduped.Values)
                {
                    string source = entry.SourceTerm?.Trim() ?? string.Empty;
                    string target = entry.TargetTerm?.Trim() ?? string.Empty;
                    string notes = entry.Notes?.Trim() ?? string.Empty;
                    var cat = Enum.IsDefined(typeof(GlossaryCategory), entry.Category)
                        ? entry.Category
                        : GlossaryCategory.Term;

                    if (existingBySource.TryGetValue(source, out var existing))
                    {
                        updates.Add((existing, source, target, cat, notes));
                    }
                    else
                    {
                        entry.SourceTerm = source;
                        entry.TargetTerm = target;
                        entry.Category = cat;
                        entry.Notes = notes;
                        inserts.Add(entry);
                    }
                }

                return (updates, inserts);
            });

            var toUpdate = new List<GlossaryEntry>(updatePairs.Count);
            foreach (var (target, source, translated, cat, notes) in updatePairs)
            {
                target.SourceTerm = source;
                target.TargetTerm = translated;
                target.Category = cat;
                target.Notes = notes;
                toUpdate.Add(target);
            }

            var (updatedCount, inserted) = await _repository.BulkUpsertGlossaryEntriesAsync(toUpdate, toInsert);
            await LoadEntriesAsync();
            StatusMessage = $"นำเข้าจาก CSV สำเร็จ (เพิ่ม {inserted.Count} คำ, อัปเดต {updatedCount} คำ)";
        }
        catch (Exception ex)
        {
            StatusMessage = $"นำเข้าจาก CSV ไม่สำเร็จ · {ex.Message}";
        }
    }

    public async Task ExportCsvAsync(string filePath)
    {
        try
        {
            var snapshot = _allEntries.ToList();
            await Task.Run(() => GlossaryService.ExportToCsv(filePath, snapshot));
            StatusMessage = "ส่งออกไฟล์ CSV สำเร็จ";
        }
        catch (Exception ex)
        {
            StatusMessage = $"ส่งออก CSV ไม่สำเร็จ · {ex.Message}";
        }
    }

    public void ExportCsv(string filePath)
    {
        GlossaryService.ExportToCsv(filePath, _allEntries);
        StatusMessage = "ส่งออกไฟล์ CSV สำเร็จ";
    }
}
