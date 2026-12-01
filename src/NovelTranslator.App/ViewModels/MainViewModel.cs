using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Export;
using NovelTranslator.Core.Glossary;
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;
using NovelTranslator.Core.Translation;

namespace NovelTranslator.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly NovelDatabase _database;
    private readonly NovelRepository _repository;
    private readonly AppSettings _settings;
    public AppSettings Settings => _settings;
    public NovelRepository Repository => _repository;
    private CancellationTokenSource? _translationCts;
    private CancellationTokenSource? _backgroundGlossaryCts;
    private CancellationTokenSource? _webImportCts;
    private LocalWifiServer? _wifiServer;
    private readonly DispatcherTimer _autoSaveTimer;
    private DispatcherTimer? _fakeProgressTimer;
    private double _fakeProgressBase;
    private double _fakeProgressSpan;
    private double _fakeProgressSub;
    private long _wifiPreferredStoryId;
    private volatile string _wifiPreferredFontFamily = "Tahoma";
    private readonly HashSet<Chapter> _translatingChapters = new();
    private readonly object _translatingChaptersLock = new();
    private readonly object _activeSavesLock = new();
    private readonly HashSet<Task> _activeSaveTasks = new();
    private int _storyLoadVersion;
    private int _chapterLoadVersion;
    private Task? _activeStoryLoadTask;
    private CancellationTokenSource? _filterDebounceCts;
    private CancellationTokenSource? _wordCountDebounceCts;
    private CancellationTokenSource? _settingsSaveDebounceCts;
    private readonly object _settingsSaveLock = new();
    private volatile bool _hasPendingSettingsSave;
    private bool _isReloadingSettings;
    private bool _isBatchSwitchingChapter;
    private bool _userNavigatedDuringBatch;
    private bool _isRevertingStorySelection;
    private Task? _activeTranslationTask;
    internal Func<AppSettings, ILlmClient>? LlmClientFactory { get; set; }
    internal Task? LastBackgroundGlossaryTask { get; private set; }
    internal TimeSpan FilterDebounceDelay { get; set; } = TimeSpan.FromMilliseconds(150);
    internal TimeSpan WordCountDebounceDelay { get; set; } = TimeSpan.FromMilliseconds(180);
    internal TimeSpan SettingsSaveDebounceDelay { get; set; } = TimeSpan.FromMilliseconds(350);
    public bool IsRefreshingFilteredChapters { get; private set; }
    public Action? OnFilteredChaptersRefreshed { get; set; }

    public bool HasInFlightSaves
    {
        get { lock (_activeSavesLock) return _activeSaveTasks.Count > 0; }
    }

    public bool HasPendingCloseWork =>
        HasPendingAutoSave ||
        HasInFlightSaves ||
        _hasPendingSettingsSave ||
        IsTranslating ||
        Summary.IsSummarizing ||
        _backgroundGlossaryCts != null ||
        _activeTranslationTask is { IsCompleted: false } ||
        _activeSummaryTask is { IsCompleted: false };

    private Task TrackSaveTask(Task saveTask)
    {
        if (saveTask.IsCompleted) return saveTask;
        lock (_activeSavesLock) _activeSaveTasks.Add(saveTask);
        _ = saveTask.ContinueWith(t =>
        {
            lock (_activeSavesLock) _activeSaveTasks.Remove(t);
        }, TaskScheduler.Default);
        return saveTask;
    }

    private bool IsChapterTranslating(Chapter? chapter)
    {
        if (chapter == null) return false;
        lock (_translatingChaptersLock) return _translatingChapters.Contains(chapter);
    }

    private void MarkChapterTranslating(Chapter chapter, bool isTranslating)
    {
        lock (_translatingChaptersLock)
        {
            if (isTranslating) _translatingChapters.Add(chapter);
            else _translatingChapters.Remove(chapter);
        }
    }

    private void ClearTranslatingChapters()
    {
        lock (_translatingChaptersLock) _translatingChapters.Clear();
    }

    private ILlmClient CreateLlmClient(AppSettings? settingsOverride = null)
    {
        var effective = settingsOverride ?? _settings;
        return LlmClientFactory?.Invoke(effective) ?? new LlmClient(effective);
    }

    private void PrewarmLlmConnection()
    {
        if (LlmClientFactory != null) return;
        _ = new LlmClient(_settings).PrewarmConnectionAsync();
    }

    // Sub-ViewModels สำหรับลดภาระ God Node
    public StoryListViewModel StoryList { get; } = new();
    public EditorViewModel Editor { get; }

    private const string DefaultPlaceholderText = "Paste your English story here...\n\nThen click the 'แปล' button!";

    // รายการเรื่องและตอน
    public ObservableCollection<Story> Stories => StoryList.Stories;
    public ObservableCollection<Chapter> Chapters => StoryList.Chapters;
    public ObservableCollection<Chapter> FilteredChapters => StoryList.FilteredChapters;

    [ObservableProperty]
    private Story? _selectedStory;

    [ObservableProperty]
    private Chapter? _selectedChapter;

    public string ChapterSearchFilter
    {
        get => StoryList.ChapterSearchFilter;
        set
        {
            if (StoryList.ChapterSearchFilter != value)
            {
                StoryList.ChapterSearchFilter = value;
                OnPropertyChanged();
                ScheduleFilterRefresh();
            }
        }
    }

    public int ChapterStatusFilterIndex
    {
        get => StoryList.ChapterStatusFilterIndex;
        set
        {
            if (StoryList.ChapterStatusFilterIndex != value)
            {
                StoryList.ChapterStatusFilterIndex = value;
                OnPropertyChanged();
                CancelPendingFilterDebounce();
                RefreshFilteredChapters();
            }
        }
    }

    private void CancelPendingFilterDebounce()
    {
        var cts = Interlocked.Exchange(ref _filterDebounceCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private async void ScheduleFilterRefresh()
    {
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _filterDebounceCts, cts);
        if (prev != null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
        }

        try
        {
            await Task.Delay(FilterDebounceDelay, cts.Token);
            if (!cts.IsCancellationRequested)
            {
                RefreshFilteredChapters();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SaveStatusText = $"กรองรายชื่อตอนผิดพลาด · {ex.Message}";
        }
        finally
        {
            Interlocked.CompareExchange(ref _filterDebounceCts, null, cts);
            cts.Dispose();
        }
    }

    public string StoryProgressText => StoryList.StoryProgressText;
    public double StoryProgressPercentage => StoryList.StoryProgressPercentage;

    [ObservableProperty]
    private string _chapterTitleEdit = string.Empty;

    [ObservableProperty]
    private bool _isStoryDetailsExpanded;

    [ObservableProperty]
    private string _storyTitleEdit = string.Empty;

    [ObservableProperty]
    private string _storyStyleNotesEdit = string.Empty;

    // UI State & Theme
    [ObservableProperty]
    private bool _isSidebarVisible = true;

    public string SidebarToggleText => IsSidebarVisible ? $"ซ่อนแถบข้าง ({_settings.Shortkeys.ToggleSidebarKey})" : $"แสดงแถบข้าง ({_settings.Shortkeys.ToggleSidebarKey})";
    partial void OnIsSidebarVisibleChanged(bool value) => OnPropertyChanged(nameof(SidebarToggleText));

    public string TranslateKeyText => _settings.Shortkeys.TranslateKey;
    public string AddToGlossaryKeyText => _settings.Shortkeys.AddToGlossaryKey;
    public string GlossaryMenuText => $"พจนานุกรมคำศัพท์ (Glossary) ({_settings.Shortkeys.AddToGlossaryKey})";
    public string FocusModeKeyText => _settings.Shortkeys.FocusModeKey;
    public string SearchReplaceMenuText => $"ค้นหาและแทนที่คำแปล ({_settings.Shortkeys.SearchReplaceKey})";
    public string PrevChapterTooltipText => $"ตอนก่อนหน้า ({_settings.Shortkeys.PrevChapterKey})";
    public string NextChapterTooltipText => $"ตอนถัดไป ({_settings.Shortkeys.NextChapterKey})";
    public string TranslateTooltipText => $"แปลเฉพาะส่วนที่เพิ่มเข้ามาใหม่หรือยังไม่ได้แปล ({_settings.Shortkeys.TranslateKey})";
    public string TranslateAllTooltipText => $"แปลต่อเนื่องทุกตอนที่ยังไม่ได้แปลในเรื่องนี้ ({_settings.Shortkeys.TranslateAllKey})";
    public string SaveTooltipText => $"บันทึกตอนนี้ ({_settings.Shortkeys.SaveKey})";
    public string FocusModeTooltipText => $"โหมดอ่านหนังสือ ({_settings.Shortkeys.FocusModeKey})";

    private int _selectedChaptersCount;
    public int SelectedChaptersCount => _selectedChaptersCount;
    public string TranslateButtonText => _selectedChaptersCount > 1
        ? $"แปลที่เลือก ({_selectedChaptersCount} ตอน)"
        : "แปลตอนนี้";
    public string RetranslateMenuText => _selectedChaptersCount > 1
        ? $"แปลซ้ำที่เลือก ({_selectedChaptersCount} ตอน)"
        : "แปลใหม่ (ล้างคำแปลเดิม)";
    public string RetranslateTooltipText => _selectedChaptersCount > 1
        ? "ล้างคำแปลเดิมของทุกตอนที่เลือกแล้วแปลใหม่ตั้งแต่ต้น"
        : "ล้างคำแปลเดิมของตอนนี้แล้วแปลใหม่ตั้งแต่ต้น";

    public void NotifyChapterSelectionChanged()
    {
        _selectedChaptersCount = FilteredChapters.Count(c => c.IsSelected);
        Summary.SelectedChaptersCount = _selectedChaptersCount;
        OnPropertyChanged(nameof(SelectedChaptersCount));
        OnPropertyChanged(nameof(TranslateButtonText));
        OnPropertyChanged(nameof(RetranslateMenuText));
        OnPropertyChanged(nameof(RetranslateTooltipText));
    }

    [ObservableProperty]
    private bool _isFocusMode;

    private bool _sidebarBeforeFocusMode = true;
    private string _readingChapterPositionText = string.Empty;
    public string FocusModeButtonText => IsFocusMode ? "ออกโหมดอ่าน" : "โหมดอ่าน";
    public string ReadingChapterPositionText => _readingChapterPositionText;
    public string ReadingTranslatedText => IsFocusMode
        ? (IsSummaryModeVisible ? Summary.SummaryText : TranslatedText)
        : string.Empty;

    private void UpdateReadingChapterPosition()
    {
        string next = (SelectedChapter == null || Chapters.Count == 0)
            ? string.Empty
            : $"ตอนที่ {Chapters.IndexOf(SelectedChapter) + 1} จาก {Chapters.Count}";
        if (!string.Equals(_readingChapterPositionText, next, StringComparison.Ordinal))
        {
            _readingChapterPositionText = next;
            OnPropertyChanged(nameof(ReadingChapterPositionText));
        }
    }

    public double ReadingLineHeight => Math.Round(EditorFontSize * 1.75);
    public double EditorLineHeight => Math.Round(EditorFontSize * 1.6);
    public bool HasTranslatedContent => !string.IsNullOrWhiteSpace(TranslatedText);

    partial void OnIsFocusModeChanged(bool value)
    {
        OnPropertyChanged(nameof(FocusModeButtonText));
        OnPropertyChanged(nameof(ReadingTranslatedText));
        OnPropertyChanged(nameof(IsWorkspaceVisible));
        UpdateReadingChapterPosition();
        NotifyReadingModePropertiesChanged();
    }

    [ObservableProperty]
    private bool _isOriginalPaneVisible = true;

    [ObservableProperty]
    private bool _isTranslatedPaneVisible = true;

    public bool IsBothPanesVisible => IsOriginalPaneVisible && IsTranslatedPaneVisible;
    public double OriginalPaneToggleOpacity => IsOriginalPaneVisible ? 1.0 : 0.4;
    public double TranslatedPaneToggleOpacity => IsTranslatedPaneVisible ? 1.0 : 0.4;

    public GridLength OriginalColumnWidth => IsOriginalPaneVisible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    public GridLength SplitterColumnWidth => IsBothPanesVisible ? new GridLength(12) : new GridLength(0);
    public GridLength TranslatedColumnWidth => IsTranslatedPaneVisible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);

    partial void OnIsOriginalPaneVisibleChanged(bool value) => NotifyPaneSplitChanged();
    partial void OnIsTranslatedPaneVisibleChanged(bool value) => NotifyPaneSplitChanged();

    private void NotifyPaneSplitChanged()
    {
        OnPropertyChanged(nameof(IsBothPanesVisible));
        OnPropertyChanged(nameof(OriginalPaneToggleOpacity));
        OnPropertyChanged(nameof(TranslatedPaneToggleOpacity));
        OnPropertyChanged(nameof(OriginalColumnWidth));
        OnPropertyChanged(nameof(SplitterColumnWidth));
        OnPropertyChanged(nameof(TranslatedColumnWidth));
    }

    [ObservableProperty]
    private bool _isSyncScrollEnabled = true;

    [ObservableProperty]
    private int _editorFontSize = 20;

    partial void OnEditorFontSizeChanged(int value)
    {
        int clamped = Math.Clamp(value, AppSettings.MinEditorFontSize, AppSettings.MaxEditorFontSize);
        if (clamped != value)
        {
            EditorFontSize = clamped;
            return;
        }
        OnPropertyChanged(nameof(ReadingLineHeight));
        OnPropertyChanged(nameof(EditorLineHeight));
        if (!_isReloadingSettings && _settings != null)
        {
            _settings.EditorFontSize = clamped;
            ScheduleSettingsSave();
        }
    }

    public ObservableCollection<string> AvailableEditorFonts { get; } = new();

    public void RefreshAvailableFonts(string? fontsDirectory = null)
    {
        var updated = AppSettings.GetAllEditorFonts(fontsDirectory);
        string current = string.IsNullOrWhiteSpace(EditorFontFamily) ? "Tahoma" : EditorFontFamily;
        if (!updated.Contains(current, StringComparer.OrdinalIgnoreCase))
        {
            EditorFontFamily = "Tahoma";
        }
        CustomFontService.SyncFontList(AvailableEditorFonts, updated);
    }

    [ObservableProperty]
    private string _editorFontFamily = "Tahoma";

    [ObservableProperty]
    private FontFamily _editorFontFamilyObject = CreateFontFamilySafe("Tahoma");

    private static FontFamily CreateFontFamilySafe(string? fontName)
    {
        string resolved = string.IsNullOrWhiteSpace(fontName) ? "Tahoma" : fontName;
        try
        {
            return new FontFamily(resolved);
        }
        catch
        {
            return new FontFamily("Tahoma");
        }
    }

    partial void OnEditorFontFamilyChanged(string value)
    {
        _wifiPreferredFontFamily = string.IsNullOrWhiteSpace(value) ? "Tahoma" : value;
        EditorFontFamilyObject = CreateFontFamilySafe(value);
        if (!_isReloadingSettings && !string.IsNullOrWhiteSpace(value) && _settings != null)
        {
            _settings.EditorFontFamily = value;
            ScheduleSettingsSave();
        }
    }

    [ObservableProperty]
    private string _themeMode = "Light";

    public string ThemeButtonText => ThemeMode switch
    {
        "Dark" => "โหมดมืด",
        "Sepia" => "ถนอมสายตา",
        _ => "โหมดสว่าง"
    };

    public bool IsLightTheme => ThemeMode != "Dark" && ThemeMode != "Sepia";
    public bool IsDarkTheme => ThemeMode == "Dark";
    public bool IsSepiaTheme => ThemeMode == "Sepia";
    public string ThemeButtonTooltip => $"สลับโหมดสี: สว่าง / มืด / ถนอมสายตา (ปัจจุบัน: {ThemeButtonText})";

    public int ThemeModeIndex
    {
        get => ThemeMode switch
        {
            "Dark" => 1,
            "Sepia" => 2,
            _ => 0
        };
        set
        {
            string mode = value switch
            {
                1 => "Dark",
                2 => "Sepia",
                _ => "Light"
            };
            if (ThemeMode != mode)
            {
                ThemeMode = mode;
                if (!_isReloadingSettings)
                {
                    _settings.ThemeMode = mode;
                    ScheduleSettingsSave();
                    App.ApplyTheme(mode);
                }
            }
        }
    }

    partial void OnThemeModeChanged(string value)
    {
        OnPropertyChanged(nameof(ThemeButtonText));
        OnPropertyChanged(nameof(ThemeButtonTooltip));
        OnPropertyChanged(nameof(ThemeModeIndex));
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(IsSepiaTheme));
    }

    [ObservableProperty]
    private double _brightnessLevel = 100.0;

    public double DimOverlayOpacity => Math.Clamp((100.0 - BrightnessLevel) / 100.0, 0.0, 0.70);
    public string BrightnessDisplayText => $"{Math.Round(BrightnessLevel):0}%";
    public double MmbScrollSensitivity => _settings.MmbScrollSensitivity is >= 0.2 and <= 5.0 ? _settings.MmbScrollSensitivity : 1.0;

    partial void OnBrightnessLevelChanged(double value)
    {
        double clamped = Math.Clamp(value, 30.0, 100.0);
        if (Math.Abs(clamped - value) > 0.01)
        {
            BrightnessLevel = clamped;
            return;
        }
        OnPropertyChanged(nameof(DimOverlayOpacity));
        OnPropertyChanged(nameof(BrightnessDisplayText));
        if (!_isReloadingSettings && _settings != null)
        {
            _settings.BrightnessLevel = clamped;
            ScheduleSettingsSave();
        }
    }

    [ObservableProperty]
    private string _activeModelDisplay = "ยังไม่ได้ตั้งค่าโมเดล";

    // ช่องข้อความหลัก
    [ObservableProperty]
    private string _originalText = string.Empty;

    [ObservableProperty]
    private string _translatedText = string.Empty;

    // สถิติและสถานะ
    [ObservableProperty]
    private int _originalWordCount;

    [ObservableProperty]
    private int _originalParagraphCount;

    [ObservableProperty]
    private int _translatedWordCount;

    [ObservableProperty]
    private string _chapterStatusText = "ยังไม่แปล";

    [ObservableProperty]
    private string _chapterStatusColor = "#737373";

    [ObservableProperty]
    private string _progressText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusyWithProgress))]
    private bool _isTranslating;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusyWithProgress))]
    private bool _isImportingFromWeb;

    public bool IsBusyWithProgress => IsTranslating || IsImportingFromWeb;

    [ObservableProperty]
    private string _saveStatusText = string.Empty;

    [ObservableProperty]
    private string _saveStateColor = "#16A34A";

    private bool _isLoadingChapter;

    // Error Debug Details
    [ObservableProperty]
    private string _lastErrorDetails = string.Empty;

    [ObservableProperty]
    private bool _hasError;

    // ความคืบหน้าการแปล
    [ObservableProperty]
    private double _translationProgressPercentage;

    [ObservableProperty]
    private bool _isTranslatingIndeterminate;

    // Auto-Glossary Notification Banner
    [ObservableProperty]
    private bool _hasAutoGlossaryNotification;

    [ObservableProperty]
    private string _autoGlossaryNotificationText = string.Empty;

    // Actions สำหรับเปิดหน้าต่างย่อย
    public Func<Story, Task>? RequestOpenGlossary { get; set; }
    public Func<Task>? RequestAddSelectedOrOpenGlossary { get; set; }
    public Func<Task>? RequestOpenSettings { get; set; }
    public Func<Story, Chapter?, Task<bool>>? RequestOpenSearchReplace { get; set; }
    public Func<string, Task<string?>>? RequestSaveFileDialog { get; set; }
    public Func<string, Task<string[]?>>? RequestOpenFilesDialog { get; set; }
    public Func<string, string, Task<string?>>? RequestPromptDialog { get; set; }
    public Func<string, Task<bool>>? RequestConfirmDialog { get; set; }
    public Func<string, Task>? RequestCopyToClipboard { get; set; }
    public Action<string>? RequestShowErrorDialog { get; set; }
    public Func<string?, Task>? RequestOpenBrowserImport { get; set; }
    public Func<Task<WebMultiImportOptions?>>? RequestWebImportDialog { get; set; }
    public Func<WebMultiImportOptions?, Task>? RequestOpenBrowserMultiImport { get; set; }
    public Func<string, Task<ExportContentMode?>>? RequestExportContentModeDialog { get; set; }
    public Func<LocalWifiServer, Task>? RequestShowWifiServerDialog { get; set; }
    public Action? RequestSelectAllChapters { get; set; }

    public bool IsWifiServerRunning => _wifiServer?.IsRunning == true;
    public string WifiServerMenuText => IsWifiServerRunning
        ? $"เซิร์ฟเวอร์อ่านบนมือถือ ({_wifiServer!.LanUrl})"
        : "เปิดเซิร์ฟเวอร์อ่านบนมือถือ (Wi-Fi)...";
    public Action? RequestClearChapterSelection { get; set; }
    public Action? RequestToggleFullScreen { get; set; }

    [RelayCommand]
    public void ToggleFullScreen() => RequestToggleFullScreen?.Invoke();

    public MainViewModel() : this(AppSettings.Load(), CreateInitializedDatabase(), deferInitialLoad: false, preloadedCustomFonts: null) { }

    public MainViewModel(AppSettings settings, NovelDatabase database, bool deferInitialLoad = true)
        : this(settings, database, deferInitialLoad, null) { }

    public MainViewModel(
        AppSettings settings,
        NovelDatabase database,
        bool deferInitialLoad,
        IReadOnlyList<CustomFontInfo>? preloadedCustomFonts)
    {
        _settings = settings;
        _isReloadingSettings = true;
        try
        {
            var fontList = preloadedCustomFonts != null
                ? AppSettings.GetAllEditorFonts(preloadedCustomFonts)
                : AppSettings.GetAllEditorFonts();
            CustomFontService.SyncFontList(AvailableEditorFonts, fontList);

            _editorFontSize = Math.Clamp(
                _settings.EditorFontSize > 0 ? _settings.EditorFontSize : 20,
                AppSettings.MinEditorFontSize,
                AppSettings.MaxEditorFontSize);
            if (!string.IsNullOrWhiteSpace(_settings.EditorFontFamily) &&
                AvailableEditorFonts.Contains(_settings.EditorFontFamily, StringComparer.OrdinalIgnoreCase))
            {
                _editorFontFamily = _settings.EditorFontFamily;
            }
            _editorFontFamilyObject = CreateFontFamilySafe(_editorFontFamily);
            _wifiPreferredFontFamily = _editorFontFamily;
            _themeMode = string.IsNullOrWhiteSpace(_settings.ThemeMode) ? "Light" : _settings.ThemeMode;
            _brightnessLevel = _settings.BrightnessLevel is >= 30.0 and <= 100.0 ? _settings.BrightnessLevel : 100.0;
            UpdateActiveModelDisplay();
        }
        finally
        {
            _isReloadingSettings = false;
        }
        _database = database;
        _repository = new NovelRepository(_database);
        InitializeSummaryViewModel();
        Editor = new EditorViewModel(_repository);
        Editor.OnParagraphFieldChanged = isSource =>
        {
            if (isSource)
            {
                OriginalText = Editor.CombineSourceParagraphs();
            }
            else
            {
                TranslatedText = Editor.CombineTranslatedParagraphs();
            }
        };
        Editor.OnRetranslateParagraphAction = async (pair) =>
        {
            await RetranslateParagraphInPlaceAsync(pair);
        };

        // ตั้งค่า Auto-save Debounce
        double autoSaveSeconds = _settings.AutoSaveDelaySeconds > 0 ? _settings.AutoSaveDelaySeconds : 1.5;
        _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(autoSaveSeconds) };
        _autoSaveTimer.Tick += async (_, _) =>
        {
            _autoSaveTimer.Stop();
            try
            {
                await TrackSaveTask(SaveCurrentChapterInternalAsync(isAutoSave: true));
                if (SelectedStory != null)
                {
                    await Editor.RefreshActiveGlossaryAsync(SelectedStory.Id, OriginalText);
                }
            }
            catch (Exception ex)
            {
                SaveStatusText = $"บันทึกอัตโนมัติล้มเหลว · {ex.Message}";
            }
        };

        if (!deferInitialLoad)
        {
            _ = LoadInitialDataAsync();
        }
    }

    public bool HasPendingAutoSave => _autoSaveTimer.IsEnabled;

    private void CancelPendingWordCountDebounce()
    {
        var cts = Interlocked.Exchange(ref _wordCountDebounceCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void ScheduleWordCountUpdate()
    {
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _wordCountDebounceCts, cts);
        if (prev != null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
        }
        _ = RunDebouncedWordCountUpdateAsync(cts);
    }

    private async Task RunDebouncedWordCountUpdateAsync(CancellationTokenSource cts)
    {
        try
        {
            if (WordCountDebounceDelay > TimeSpan.Zero)
            {
                await Task.Delay(WordCountDebounceDelay, cts.Token);
            }
            if (cts.IsCancellationRequested || !ReferenceEquals(Volatile.Read(ref _wordCountDebounceCts), cts))
            {
                return;
            }
            UpdateWordAndParagraphCounts(OriginalText);
            TranslatedWordCount = Chunker.EstimateWordCount(TranslatedText);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            Interlocked.CompareExchange(ref _wordCountDebounceCts, null, cts);
            cts.Dispose();
        }
    }

    internal void ScheduleSettingsSave()
    {
        if (_isReloadingSettings || _settings == null) return;
        _hasPendingSettingsSave = true;

        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _settingsSaveDebounceCts, cts);
        if (prev != null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
        }
        _ = RunDebouncedSettingsSaveAsync(cts);
    }

    private async Task RunDebouncedSettingsSaveAsync(CancellationTokenSource cts)
    {
        try
        {
            if (SettingsSaveDebounceDelay > TimeSpan.Zero)
            {
                await Task.Delay(SettingsSaveDebounceDelay, cts.Token);
            }
            if (cts.IsCancellationRequested || !ReferenceEquals(Volatile.Read(ref _settingsSaveDebounceCts), cts))
            {
                return;
            }
            await PersistSettingsSnapshotAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SaveStatusText = $"บันทึกการตั้งค่าไม่สำเร็จ · {ex.Message}";
        }
        finally
        {
            Interlocked.CompareExchange(ref _settingsSaveDebounceCts, null, cts);
            cts.Dispose();
        }
    }

    private async Task PersistSettingsSnapshotAsync()
    {
        var snapshot = _settings.Clone();
        _hasPendingSettingsSave = false;
        await Task.Run(() =>
        {
            lock (_settingsSaveLock)
            {
                snapshot.Save();
            }
        });
    }

    public async Task FlushPendingSettingsSaveAsync()
    {
        var cts = Interlocked.Exchange(ref _settingsSaveDebounceCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        if (_hasPendingSettingsSave)
        {
            try
            {
                await PersistSettingsSnapshotAsync();
            }
            catch (Exception ex)
            {
                SaveStatusText = $"บันทึกการตั้งค่าไม่สำเร็จ · {ex.Message}";
            }
        }
    }

    public async Task FlushPendingSaveAsync()
    {
        if (_autoSaveTimer.IsEnabled)
        {
            _autoSaveTimer.Stop();
            await TrackSaveTask(SaveCurrentChapterInternalAsync(isAutoSave: true));
        }

        while (true)
        {
            Task[] pending;
            lock (_activeSavesLock)
            {
                if (_activeSaveTasks.Count == 0) break;
                pending = _activeSaveTasks.ToArray();
            }
            try { await Task.WhenAll(pending); } catch { }
        }
    }

    public async Task PrepareForCloseAsync()
    {
        StopFakeProgressTimer();
        CancelPendingFilterDebounce();
        CancelPendingWordCountDebounce();
        try { _translationCts?.Cancel(); } catch { }
        try { _summaryCts?.Cancel(); } catch { }
        try { _webImportCts?.Cancel(); } catch (ObjectDisposedException) { }
        CancelBackgroundGlossaryScan();
        var activeTask = _activeTranslationTask;
        if (activeTask != null && !activeTask.IsCompleted)
        {
            try { await Task.WhenAny(activeTask, Task.Delay(3000)); } catch { }
        }
        var activeSummaryTask = _activeSummaryTask;
        if (activeSummaryTask != null && !activeSummaryTask.IsCompleted)
        {
            try { await Task.WhenAny(activeSummaryTask, Task.Delay(3000)); } catch { }
        }
        await FlushPendingSaveAsync();
        await FlushPendingSettingsSaveAsync();
    }

    private static NovelDatabase CreateInitializedDatabase()
    {
        var db = new NovelDatabase();
        db.Initialize();
        return db;
    }

    public void ReloadSettings()
    {
        var fresh = AppSettings.Load();
        _isReloadingSettings = true;
        try
        {
            _settings.Backend = fresh.Backend;
            _settings.BaseUrl = fresh.BaseUrl;
            _settings.ApiKey = fresh.ApiKey;
            _settings.ModelName = fresh.ModelName;
            _settings.Temperature = fresh.Temperature;
            _settings.TopP = fresh.TopP;
            _settings.MaxTokens = fresh.MaxTokens;
            _settings.FrequencyPenalty = fresh.FrequencyPenalty;
            _settings.RequestTimeoutSeconds = fresh.RequestTimeoutSeconds;
            _settings.MaxChunkWords = fresh.MaxChunkWords;
            _settings.MaxParallelChapters = Math.Clamp(fresh.MaxParallelChapters > 0 ? fresh.MaxParallelChapters : 1, 1, 8);
            _settings.ContextParagraphCount = fresh.ContextParagraphCount;
            _settings.CustomSystemPrompt = fresh.CustomSystemPrompt;
            _settings.CustomPolishSystemPrompt = fresh.CustomPolishSystemPrompt;
            _settings.CustomGlossaryPrompt = fresh.CustomGlossaryPrompt;
            _settings.EnableCrossChapterContext = fresh.EnableCrossChapterContext;
            _settings.EnableLookAheadContext = fresh.EnableLookAheadContext;
            _settings.PovMode = fresh.PovMode;
            _settings.StripThinkTags = fresh.StripThinkTags;
            _settings.MaxEnglishRatioPercent = fresh.MaxEnglishRatioPercent;
            _settings.MaxRetryAttempts = fresh.MaxRetryAttempts;
            _settings.CustomStripPrefixes = fresh.CustomStripPrefixes;
            _settings.GlossaryScanMaxWords = fresh.GlossaryScanMaxWords;
            _settings.GlossaryModelName = fresh.GlossaryModelName;
            _settings.EnableAutoGlossaryScan = fresh.EnableAutoGlossaryScan;
            _settings.EnablePolishMode = fresh.EnablePolishMode;
            _settings.PolishModelName = fresh.PolishModelName;
            _settings.ReasoningEffort = fresh.ReasoningEffort;
            _settings.PolishReasoningEffort = fresh.PolishReasoningEffort;
            _settings.OllamaKeepAlive = fresh.OllamaKeepAlive;
            _settings.SidebarWidth = fresh.SidebarWidth;
            _settings.Shortkeys = fresh.Shortkeys;
            _settings.ThemeMode = fresh.ThemeMode;
            _settings.BrightnessLevel = fresh.BrightnessLevel;
            _settings.TranslationAppearance = fresh.TranslationAppearance;
            _settings.EditorFontFamily = fresh.EditorFontFamily;
            _settings.EditorFontSize = fresh.EditorFontSize;
            _settings.AutoSaveDelaySeconds = fresh.AutoSaveDelaySeconds;
            _settings.MmbScrollSensitivity = fresh.MmbScrollSensitivity;
            _settings.LastSelectedStoryId = fresh.LastSelectedStoryId;
            _settings.LastSelectedChapterId = fresh.LastSelectedChapterId;
            _settings.LastWorkspaceMode = fresh.LastWorkspaceMode;
            _settings.DefaultSummaryStyle = fresh.DefaultSummaryStyle;
            _settings.SummaryModelName = fresh.SummaryModelName;
            _settings.CustomSummaryPrompt = fresh.CustomSummaryPrompt;

            if (!string.IsNullOrWhiteSpace(fresh.ThemeMode) && ThemeMode != fresh.ThemeMode)
            {
                ThemeMode = fresh.ThemeMode;
                App.ApplyTheme(fresh.ThemeMode);
            }
            if (fresh.BrightnessLevel is >= 30.0 and <= 100.0)
            {
                BrightnessLevel = fresh.BrightnessLevel;
            }

            RefreshAvailableFonts();
            if (!string.IsNullOrWhiteSpace(fresh.EditorFontFamily) &&
                AvailableEditorFonts.Contains(fresh.EditorFontFamily, StringComparer.OrdinalIgnoreCase))
            {
                EditorFontFamily = fresh.EditorFontFamily;
            }
            else if (!AvailableEditorFonts.Contains(EditorFontFamily, StringComparer.OrdinalIgnoreCase))
            {
                EditorFontFamily = "Tahoma";
            }
            if (fresh.EditorFontSize > 0)
            {
                EditorFontSize = Math.Clamp(fresh.EditorFontSize, AppSettings.MinEditorFontSize, AppSettings.MaxEditorFontSize);
            }
            if (fresh.AutoSaveDelaySeconds > 0)
            {
                _autoSaveTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(fresh.AutoSaveDelaySeconds, 0.2, 60.0));
            }
        }
        finally
        {
            _isReloadingSettings = false;
        }

        OnPropertyChanged(nameof(MmbScrollSensitivity));
        OnPropertyChanged(nameof(SidebarToggleText));
        OnPropertyChanged(nameof(TranslateKeyText));
        OnPropertyChanged(nameof(AddToGlossaryKeyText));
        OnPropertyChanged(nameof(GlossaryMenuText));
        OnPropertyChanged(nameof(FocusModeKeyText));
        OnPropertyChanged(nameof(SearchReplaceMenuText));
        OnPropertyChanged(nameof(PrevChapterTooltipText));
        OnPropertyChanged(nameof(NextChapterTooltipText));
        OnPropertyChanged(nameof(TranslateTooltipText));
        OnPropertyChanged(nameof(TranslateAllTooltipText));
        OnPropertyChanged(nameof(SaveTooltipText));
        OnPropertyChanged(nameof(FocusModeTooltipText));

        UpdateActiveModelDisplay();
        PrewarmLlmConnection();
    }

    private void UpdateActiveModelDisplay()
    {
        string model = string.IsNullOrWhiteSpace(_settings.ModelName) ? "ยังไม่ระบุโมเดล" : _settings.ModelName;
        string polishSuffix = _settings.EnablePolishMode
            ? (string.IsNullOrWhiteSpace(_settings.PolishModelName)
                ? " (+เกลาคำ)"
                : $" (+เกลา: {_settings.PolishModelName.Trim()})")
            : string.Empty;
        ActiveModelDisplay = $"{_settings.Backend} · {model}{polishSuffix}";
    }

    [RelayCommand]
    public void CycleTheme()
    {
        ThemeMode = ThemeMode switch
        {
            "Light" => "Dark",
            "Dark" => "Sepia",
            _ => "Light"
        };
        _settings.ThemeMode = ThemeMode;
        ScheduleSettingsSave();
        App.ApplyTheme(ThemeMode);
    }

    [RelayCommand]
    public void ToggleSidebar() => IsSidebarVisible = !IsSidebarVisible;

    [RelayCommand]
    public void ToggleFocusMode()
    {
        if (IsMainMenuVisible) return;

        if (!IsFocusMode)
        {
            _sidebarBeforeFocusMode = IsSidebarVisible;
            if (_autoSaveTimer.IsEnabled)
            {
                _autoSaveTimer.Stop();
                _ = TrackSaveTask(SaveCurrentChapterInternalAsync(isAutoSave: true));
            }
            IsFocusMode = true;
            IsSidebarVisible = false;
            if (IsSummaryModeVisible && Summary.IsContinuousReadingMode)
            {
                _ = RefreshSummaryTimelineAsync();
            }
        }
        else
        {
            IsFocusMode = false;
            IsSidebarVisible = _sidebarBeforeFocusMode;
        }
    }

    [RelayCommand]
    public void ToggleOriginalPane()
    {
        if (IsOriginalPaneVisible && !IsTranslatedPaneVisible)
        {
            IsTranslatedPaneVisible = true;
            IsOriginalPaneVisible = false;
        }
        else
        {
            IsOriginalPaneVisible = !IsOriginalPaneVisible;
        }
    }

    [RelayCommand]
    public void ToggleTranslatedPane()
    {
        if (IsTranslatedPaneVisible && !IsOriginalPaneVisible)
        {
            IsOriginalPaneVisible = true;
            IsTranslatedPaneVisible = false;
        }
        else
        {
            IsTranslatedPaneVisible = !IsTranslatedPaneVisible;
        }
    }

    [RelayCommand]
    public void IncreaseFontSize()
    {
        EditorFontSize = Math.Clamp(EditorFontSize + 2, AppSettings.MinEditorFontSize, AppSettings.MaxEditorFontSize);
    }

    [RelayCommand]
    public void DecreaseFontSize()
    {
        EditorFontSize = Math.Clamp(EditorFontSize - 2, AppSettings.MinEditorFontSize, AppSettings.MaxEditorFontSize);
    }

    [RelayCommand]
    public void ToggleStoryDetails() => IsStoryDetailsExpanded = !IsStoryDetailsExpanded;

    [RelayCommand]
    public void ApplyStylePreset(string presetKey)
    {
        string preset = presetKey switch
        {
            "Modern" => "นิยายยุคปัจจุบัน/ไลท์โนเวล: บุรุษที่ 1 ใช้ ผม/ฉัน บทสนทนาเป็นธรรมชาติ ลื่นไหล ไม่ใช้คำราชาศัพท์หรือสำนวนโบราณ",
            "Wuxia" => "นิยายจีนโบราณ/กำลังภายใน: ใช้สรรพนาม ข้า/เจ้า/ท่าน คำบรรยายสละสลวยทรงพลัง คงกลิ่นอายยุทธภพ",
            "Fantasy" => "นิยายแฟนตาซี/ผจญภัย: สำนวนนิยายแปลสากล กระชับ เห็นภาพฉากแอ็กชันและเวทมนตร์ชัดเจน สรรพนามตามฐานะตัวละคร",
            "Dark" => "นิยายดาร์ก/สืบสวน/จริงจัง: น้ำเสียงขรึม กระชับ ลุ่มลึก ไม่ใช้คำฟุ่มเฟือย สื่ออารมณ์กดดันได้ชัดเจน",
            _ => string.Empty
        };

        if (!string.IsNullOrEmpty(preset))
        {
            StoryStyleNotesEdit = preset;
        }
    }

    [RelayCommand]
    public async Task SaveStoryDetailsAsync()
    {
        if (SelectedStory == null || string.IsNullOrWhiteSpace(StoryTitleEdit)) return;
        SelectedStory.Title = StoryTitleEdit.Trim();
        SelectedStory.StyleNotes = StoryStyleNotesEdit?.Trim() ?? string.Empty;
        await _repository.UpdateStoryAsync(SelectedStory);
        IsStoryDetailsExpanded = false;
        SaveStatusText = $"บันทึกข้อมูลเรื่อง \"{SelectedStory.Title}\" แล้ว";
    }

    internal async Task LoadInitialDataAsync()
    {
        try
        {
            PrewarmLlmConnection();
            var stories = await _repository.GetAllStoriesAsync();
            if (stories.Count == 0)
            {
                StoryList.Stories.ReplaceAll(stories);
                SelectedStory = null;
                StoryList.IsSummaryMode = false;
                CurrentScreenMode = AppScreenMode.MainMenu;
                await RefreshStoryCardsAsync();
                return;
            }

            var restoredMode = string.Equals(_settings.LastWorkspaceMode, "Summary", StringComparison.OrdinalIgnoreCase)
                ? AppScreenMode.Summary
                : AppScreenMode.Translate;
            StoryList.IsSummaryMode = restoredMode == AppScreenMode.Summary;
            CurrentScreenMode = restoredMode;

            StoryList.Stories.ReplaceAll(stories);

            // กู้คืนเรื่องล่าสุดที่เลือกไว้
            if (_settings.LastSelectedStoryId.HasValue)
            {
                SelectedStory = Stories.FirstOrDefault(s => s.Id == _settings.LastSelectedStoryId.Value)
                                ?? Stories.FirstOrDefault();
            }
            else
            {
                SelectedStory = Stories.FirstOrDefault();
            }

            if (_activeStoryLoadTask is { IsCompleted: false } storyTask)
            {
                await storyTask;
            }
        }
        catch (Exception ex)
        {
            HasError = true;
            LastErrorDetails = ex.ToString();
            SaveStatusText = $"โหลดข้อมูลเริ่มต้นไม่สำเร็จ · {ex.Message}";
            SaveStateColor = "#E5484D";
        }
    }

    partial void OnSelectedStoryChanged(Story? oldValue, Story? newValue)
    {
        if (!_isRevertingStorySelection && IsAnyAiBusy && oldValue != null && !ReferenceEquals(oldValue, newValue))
        {
            _isRevertingStorySelection = true;
            try
            {
                SelectedStory = oldValue;
                SaveStatusText = "กรุณาหยุดการทำงานของ AI ก่อนสลับเรื่อง";
            }
            finally
            {
                _isRevertingStorySelection = false;
            }
            return;
        }
        if (_isRevertingStorySelection) return;

        Interlocked.Exchange(ref _wifiPreferredStoryId, newValue?.Id ?? 0);
        _activeStoryLoadTask = LoadStoryChaptersCoreAsync(newValue);
    }

    private async Task LoadStoryChaptersCoreAsync(Story? value)
    {
        int loadVersion = Interlocked.Increment(ref _storyLoadVersion);
        Interlocked.Increment(ref _chapterLoadVersion);
        CancelPendingFilterDebounce();
        CancelBackgroundGlossaryScan();
        if (Chapters.Count > 0) StoryList.Chapters.ReplaceAll(Array.Empty<Chapter>());
        if (FilteredChapters.Count > 0) StoryList.FilteredChapters.ReplaceAll(Array.Empty<Chapter>());
        SelectedChapter = null;
        OriginalText = string.Empty;
        TranslatedText = string.Empty;
        OnPropertyChanged(nameof(CanUndoDeleteChapter));
        OnPropertyChanged(nameof(UndoDeleteButtonText));

        if (value != null)
        {
            try
            {
                PrewarmLlmConnection();
                StoryTitleEdit = value.Title;
                StoryStyleNotesEdit = value.StyleNotes;

                // บันทึกเรื่องล่าสุด
                _settings.LastSelectedStoryId = value.Id;
                ScheduleSettingsSave();

                var chapters = await _repository.GetChapterSummariesByStoryAsync(value.Id, DefaultPlaceholderText);
                if (loadVersion != Volatile.Read(ref _storyLoadVersion) || !ReferenceEquals(SelectedStory, value)) return;

                foreach (var c in chapters)
                {
                    if (!IsTranslating && c.Status == ChapterStatus.Translating)
                    {
                        c.Status = c.HasTranslatedContentSummary
                            ? ChapterStatus.Edited
                            : ChapterStatus.NotTranslated;
                        await _repository.UpdateChapterStatusAsync(c.Id, c.Status);
                        if (loadVersion != Volatile.Read(ref _storyLoadVersion) || !ReferenceEquals(SelectedStory, value)) return;
                    }
                    if (!Summary.IsSummarizing && c.SummaryStatus == SummaryStatus.Summarizing)
                    {
                        c.SummaryStatus = c.HasSummaryContentSummary
                            ? SummaryStatus.Edited
                            : SummaryStatus.NotSummarized;
                        await _repository.UpdateChapterSummaryStatusAsync(c.Id, c.SummaryStatus);
                        if (loadVersion != Volatile.Read(ref _storyLoadVersion) || !ReferenceEquals(SelectedStory, value)) return;
                    }
                }

                if (chapters.Count == 0)
                {
                    // สร้างตอนเริ่มต้น
                    var firstChap = new Chapter
                    {
                        StoryId = value.Id,
                        Ordinal = 1,
                        Title = "ตอนที่ 1",
                        OriginalText = DefaultPlaceholderText,
                        Status = ChapterStatus.NotTranslated,
                        IsContentLoaded = true,
                        HasOriginalContentSummary = false,
                        HasTranslatedContentSummary = false
                    };
                    firstChap.Id = await _repository.InsertChapterAsync(firstChap);
                    if (loadVersion != Volatile.Read(ref _storyLoadVersion) || !ReferenceEquals(SelectedStory, value)) return;
                    chapters.Add(firstChap);
                }

                // กู้คืนตอนล่าสุดของเรื่องนี้ถ้ามี แล้วโหลดเนื้อหาเฉพาะตอนที่เปิดอยู่ทันที
                Chapter? targetChapter = _settings.LastSelectedChapterId.HasValue
                    ? (chapters.FirstOrDefault(c => c.Id == _settings.LastSelectedChapterId.Value) ?? chapters.FirstOrDefault())
                    : chapters.FirstOrDefault();

                await EnsureChapterContentLoadedAsync(targetChapter);
                if (loadVersion != Volatile.Read(ref _storyLoadVersion) || !ReferenceEquals(SelectedStory, value)) return;

                StoryList.Chapters.ReplaceAll(chapters);
                RefreshFilteredChapters();
                SelectedChapter = targetChapter;
                UpdateReadingChapterPosition();
                if (IsSummaryModeVisible && IsFocusMode && Summary.IsContinuousReadingMode)
                {
                    await RefreshSummaryTimelineAsync();
                }
            }
            catch (Exception ex)
            {
                if (loadVersion == Volatile.Read(ref _storyLoadVersion))
                {
                    HasError = true;
                    LastErrorDetails = ex.ToString();
                    SaveStatusText = $"โหลดข้อมูลเรื่องไม่สำเร็จ · {ex.Message}";
                    SaveStateColor = "#E5484D";
                }
            }
        }
        else
        {
            StoryTitleEdit = string.Empty;
            StoryStyleNotesEdit = string.Empty;
        }
    }

    private void RefreshFilteredChapters()
    {
        var current = SelectedChapter;
        IsRefreshingFilteredChapters = true;
        try
        {
            StoryList.RefreshFiltered(current);
            var visible = FilteredChapters.ToHashSet();
            foreach (var c in Chapters)
            {
                if (!visible.Contains(c)) c.IsSelected = false;
            }
            OnPropertyChanged(nameof(StoryProgressText));
            OnPropertyChanged(nameof(StoryProgressPercentage));

            if (current != null && FilteredChapters.Contains(current) && SelectedChapter != current)
            {
                SelectedChapter = current;
            }
            NotifyChapterSelectionChanged();
        }
        finally
        {
            IsRefreshingFilteredChapters = false;
            OnFilteredChaptersRefreshed?.Invoke();
        }
    }

    private void UpdateStoryProgress()
    {
        StoryList.UpdateStoryProgress();
        OnPropertyChanged(nameof(StoryProgressText));
        OnPropertyChanged(nameof(StoryProgressPercentage));
        UpdateReadingChapterPosition();
    }

    private void UpdateStoryProgressIncremental(ChapterStatus prevStatus, ChapterStatus newStatus)
    {
        StoryList.UpdateStoryProgressForStatusTransition(prevStatus, newStatus);
        OnPropertyChanged(nameof(StoryProgressText));
        OnPropertyChanged(nameof(StoryProgressPercentage));
    }

    internal async Task EnsureChapterContentLoadedAsync(Chapter? chapter)
    {
        if (chapter == null || chapter.IsContentLoaded || chapter.Id <= 0) return;

        var full = await _repository.GetChapterByIdAsync(chapter.Id);
        if (full != null)
        {
            chapter.OriginalText = full.OriginalText ?? string.Empty;
            chapter.TranslatedText = full.TranslatedText ?? string.Empty;
            chapter.Status = full.Status;
            chapter.SummaryText = full.SummaryText ?? string.Empty;
            chapter.SummaryStatus = full.SummaryStatus;
            chapter.UpdatedAt = full.UpdatedAt;
            chapter.HasOriginalContentSummary =
                !string.IsNullOrWhiteSpace(chapter.OriginalText) &&
                chapter.OriginalText.Trim() != DefaultPlaceholderText;
            chapter.HasTranslatedContentSummary = !string.IsNullOrWhiteSpace(chapter.TranslatedText);
            chapter.HasSummaryContentSummary = !string.IsNullOrWhiteSpace(chapter.SummaryText);
            chapter.IsContentLoaded = true;
        }
    }

    private void ApplyLoadedChapterToEditor(Chapter value)
    {
        ChapterTitleEdit = value.Title ?? string.Empty;
        OriginalText = value.OriginalText ?? string.Empty;
        TranslatedText = value.TranslatedText ?? string.Empty;
        ApplyChapterSummaryToViewModel(value);
        RefreshCurrentChapterStatusDisplay();
        UpdateWordAndParagraphCounts(OriginalText);
        TranslatedWordCount = Chunker.EstimateWordCount(TranslatedText);
        SaveStatusText = $"บันทึกแล้ว {value.UpdatedAt.ToLocalTime():HH:mm:ss}";
        SaveStateColor = "#4CC38A";

        if (Editor.IsParagraphMode)
        {
            Editor.SyncParagraphPairs(OriginalText, TranslatedText);
        }
        if (SelectedStory != null)
        {
            _ = Editor.RefreshActiveGlossaryAsync(SelectedStory.Id, OriginalText);
        }
    }

    private async Task LoadSelectedChapterContentAsync(Chapter chapter, int chapterVersion)
    {
        try
        {
            await EnsureChapterContentLoadedAsync(chapter);
            if (chapterVersion != Volatile.Read(ref _chapterLoadVersion) ||
                !ReferenceEquals(SelectedChapter, chapter))
            {
                return;
            }

            _isLoadingChapter = true;
            try
            {
                ApplyLoadedChapterToEditor(chapter);
            }
            finally
            {
                _isLoadingChapter = false;
                NotifyChapterSelectionChanged();
            }
        }
        catch (Exception ex)
        {
            if (chapterVersion == Volatile.Read(ref _chapterLoadVersion) &&
                ReferenceEquals(SelectedChapter, chapter))
            {
                SaveStatusText = $"โหลดเนื้อหาตอนไม่สำเร็จ · {ex.Message}";
                SaveStateColor = "#E5484D";
            }
        }
    }

    partial void OnSelectedChapterChanging(Chapter? value)
    {
        if (IsTranslating && !_isBatchSwitchingChapter && !ReferenceEquals(SelectedChapter, value))
        {
            _userNavigatedDuringBatch = true;
        }

        if (SelectedChapter != null &&
            !ReferenceEquals(SelectedChapter, value) &&
            SelectedChapter.IsContentLoaded &&
            !IsChapterBusyWithAi(SelectedChapter) &&
            _autoSaveTimer.IsEnabled)
        {
            _autoSaveTimer.Stop();
            var outgoing = SelectedChapter;
            outgoing.OriginalText = OriginalText;
            outgoing.TranslatedText = TranslatedText;
            outgoing.SummaryText = Summary.SummaryText;
            _ = TrackSaveTask(SaveChapterSnapshotAsync(outgoing, isAutoSave: true));
        }
    }

    partial void OnSelectedChapterChanged(Chapter? value)
    {
        CancelPendingWordCountDebounce();
        UpdateReadingChapterPosition();
        OnPropertyChanged(nameof(HasTranslatedContent));
        OnPropertyChanged(nameof(ReadingTranslatedText));
        NotifyReadingModePropertiesChanged();
        int chapterVersion = Interlocked.Increment(ref _chapterLoadVersion);
        _isLoadingChapter = true;
        try
        {
            if (value != null)
            {
                // บันทึกตอนล่าสุด
                _settings.LastSelectedChapterId = value.Id;
                ScheduleSettingsSave();

                if (!value.IsContentLoaded)
                {
                    ChapterTitleEdit = value.Title ?? string.Empty;
                    OriginalText = string.Empty;
                    TranslatedText = string.Empty;
                    Summary.SetSummaryTextSilently(string.Empty);
                    Summary.CanUseTranslatedSource = value.HasTranslatedContentSummary;
                    if (!Summary.CanUseTranslatedSource) Summary.SelectedSummarySourceIndex = 0;
                    RefreshCurrentChapterStatusDisplay();
                    OriginalWordCount = 0;
                    OriginalParagraphCount = 0;
                    TranslatedWordCount = 0;
                    SaveStatusText = "กำลังโหลดเนื้อหาตอน...";
                    SaveStateColor = "#F59E0B";
                    if (Editor.IsParagraphMode)
                    {
                        Editor.SyncParagraphPairs(string.Empty, string.Empty);
                    }
                    _ = LoadSelectedChapterContentAsync(value, chapterVersion);
                }
                else
                {
                    ApplyLoadedChapterToEditor(value);
                }
            }
            else
            {
                Editor.ClearChapterState();
                ChapterTitleEdit = string.Empty;
                OriginalText = string.Empty;
                TranslatedText = string.Empty;
                Summary.SetSummaryTextSilently(string.Empty);
                Summary.CanUseTranslatedSource = false;
                Summary.SelectedSummarySourceIndex = 0;
                OriginalWordCount = 0;
                OriginalParagraphCount = 0;
                TranslatedWordCount = 0;
                ChapterStatusText = "";
                SaveStatusText = "";
            }
        }
        finally
        {
            _isLoadingChapter = false;
            NotifyChapterSelectionChanged();
        }
    }

    private void MarkUnsavedChanges()
    {
        SaveStatusText = "ยังไม่ได้บันทึก";
        SaveStateColor = "#F59E0B";
        _autoSaveTimer.Stop();
        _autoSaveTimer.Start();
    }

    partial void OnChapterTitleEditChanged(string value)
    {
        if (!_isLoadingChapter && SelectedChapter != null && !string.IsNullOrWhiteSpace(value) && SelectedChapter.Title != value)
        {
            SelectedChapter.Title = value;
            MarkUnsavedChanges();
        }
    }

    partial void OnOriginalTextChanged(string value)
    {
        if (_isLoadingChapter)
        {
            return;
        }

        if (string.IsNullOrEmpty(value))
        {
            OriginalWordCount = 0;
            OriginalParagraphCount = 0;
        }
        else
        {
            ScheduleWordCountUpdate();
        }

        if (SelectedChapter != null && SelectedChapter.IsContentLoaded && !IsChapterBusyWithAi(SelectedChapter) && SelectedChapter.OriginalText != value)
        {
            SelectedChapter.OriginalText = value;
            if (Editor.IsParagraphMode && !Editor.IsUpdatingFromParagraph)
            {
                Editor.SyncParagraphPairs(value, TranslatedText);
            }
            MarkUnsavedChanges();
        }
    }

    partial void OnTranslatedTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasTranslatedContent));
        Summary.CanUseTranslatedSource = !string.IsNullOrWhiteSpace(value);
        if (IsFocusMode)
        {
            OnPropertyChanged(nameof(ReadingTranslatedText));
            NotifyReadingModePropertiesChanged();
        }

        if (_isLoadingChapter)
        {
            return;
        }

        if (string.IsNullOrEmpty(value))
        {
            TranslatedWordCount = 0;
        }
        else
        {
            ScheduleWordCountUpdate();
        }

        if (SelectedChapter != null && SelectedChapter.IsContentLoaded && SelectedChapter.TranslatedText != value && !IsChapterTranslating(SelectedChapter))
        {
            var prevStatus = SelectedChapter.Status;
            SelectedChapter.TranslatedText = value;
            SelectedChapter.Status = ChapterStatus.Edited;
            if (Editor.IsParagraphMode && !Editor.IsUpdatingFromParagraph)
            {
                Editor.SyncParagraphPairs(OriginalText, value);
            }
            if (prevStatus != ChapterStatus.Edited)
            {
                UpdateChapterStatusDisplay(ChapterStatus.Edited);
                UpdateStoryProgressIncremental(prevStatus, ChapterStatus.Edited);
            }
            MarkUnsavedChanges();
        }
    }

    private void UpdateWordAndParagraphCounts(string text)
    {
        OriginalWordCount = Chunker.EstimateWordCount(text);
        OriginalParagraphCount = CountParagraphs(text);
    }

    internal static int CountParagraphs(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;

        var span = text.AsSpan();
        int count = 0;
        bool inParagraph = false;
        int i = 0;

        while (i < span.Length)
        {
            char c = span[i];
            if (c == '\r' || c == '\n')
            {
                i += (c == '\r' && i + 1 < span.Length && span[i + 1] == '\n') ? 2 : 1;

                int probe = i;
                while (probe < span.Length && (span[probe] == ' ' || span[probe] == '\t'))
                {
                    probe++;
                }
                if (probe < span.Length && (span[probe] == '\r' || span[probe] == '\n'))
                {
                    inParagraph = false;
                    i = probe + (span[probe] == '\r' && probe + 1 < span.Length && span[probe + 1] == '\n' ? 2 : 1);
                }
                continue;
            }

            if (!char.IsWhiteSpace(c) && !inParagraph)
            {
                count++;
                inParagraph = true;
            }
            i++;
        }

        return count;
    }

    private void UpdateChapterStatusDisplay(ChapterStatus status)
    {
        ChapterStatusText = Chapter.GetStatusBadgeText(status);
        ChapterStatusColor = Chapter.GetStatusBadgeColor(status);
    }

    // ================= คำสั่งควบคุมการแปล =================

    private static bool HasTranslatableContent(Chapter? chapter) =>
        chapter != null &&
        (chapter.IsContentLoaded
            ? !string.IsNullOrWhiteSpace(chapter.OriginalText) && chapter.OriginalText.Trim() != DefaultPlaceholderText
            : chapter.HasOriginalContentSummary);

    [RelayCommand]
    public async Task StartTranslationAsync()
    {
        if (IsTranslating || SelectedStory == null) return;

        var selected = FilteredChapters.Where(c => c.IsSelected).ToList();
        if (selected.Count > 1)
        {
            if (SelectedChapter != null && SelectedChapter.IsContentLoaded && !string.IsNullOrWhiteSpace(OriginalText))
            {
                SelectedChapter.OriginalText = OriginalText;
            }
            await TranslateBatchChaptersAsync(selected, forceRetranslate: false);
            return;
        }

        var target = selected.FirstOrDefault() ?? SelectedChapter;
        if (target == null) return;
        if (ReferenceEquals(SelectedChapter, target) && target.IsContentLoaded && !string.IsNullOrWhiteSpace(OriginalText))
        {
            target.OriginalText = OriginalText;
        }
        await TranslateBatchChaptersAsync(new List<Chapter> { target }, forceRetranslate: false);
    }

    [RelayCommand]
    public async Task TranslateAllChaptersAsync()
    {
        if (SelectedStory == null || IsTranslating) return;

        var pending = Chapters.Where(c => c.Status == ChapterStatus.NotTranslated && HasTranslatableContent(c)).ToList();
        if (pending.Count == 0)
        {
            ProgressText = "แปลครบทุกตอนแล้ว";
            return;
        }

        if (RequestConfirmDialog != null)
        {
            bool ok = await RequestConfirmDialog($"ต้องการแปลต่อเนื่องทุกตอนที่ยังไม่แปล จำนวน {pending.Count} ตอน ใช่หรือไม่?");
            if (!ok) return;
        }

        await TranslateBatchChaptersAsync(pending, forceRetranslate: false);
    }

    [RelayCommand]
    public async Task RetranslateAllAsync()
    {
        if (IsTranslating || SelectedStory == null) return;

        var selected = FilteredChapters.Where(c => c.IsSelected).ToList();
        if (selected.Count > 1)
        {
            if (SelectedChapter != null && SelectedChapter.IsContentLoaded && !string.IsNullOrWhiteSpace(OriginalText))
            {
                SelectedChapter.OriginalText = OriginalText;
            }

            var validTargets = selected.Where(HasTranslatableContent).ToList();
            if (validTargets.Count == 0)
            {
                ProgressText = "ตอนที่เลือกไม่มีเนื้อหาต้นฉบับสำหรับแปล";
                return;
            }

            if (RequestConfirmDialog != null)
            {
                bool ok = await RequestConfirmDialog($"คุณต้องการล้างคำแปลเดิมแล้วแปลใหม่ทั้งหมดสำหรับ {validTargets.Count} ตอนที่เลือกใช่หรือไม่?");
                if (!ok) return;
            }

            await TranslateBatchChaptersAsync(validTargets, forceRetranslate: true);
            return;
        }

        var target = selected.FirstOrDefault() ?? SelectedChapter;
        if (target == null) return;
        if (ReferenceEquals(SelectedChapter, target) && target.IsContentLoaded && !string.IsNullOrWhiteSpace(OriginalText))
        {
            target.OriginalText = OriginalText;
        }
        if (!HasTranslatableContent(target)) return;

        if (RequestConfirmDialog != null)
        {
            bool ok = await RequestConfirmDialog("คุณต้องการล้างคำแปลเดิมแล้วแปลใหม่ทั้งหมดสำหรับตอนนี้ใช่หรือไม่?");
            if (!ok) return;
        }

        await TranslateBatchChaptersAsync(new List<Chapter> { target }, forceRetranslate: true);
    }

    private readonly object _fakeProgressLock = new();

    private void StartFakeProgressTimer(double basePercent, double spanPercent)
    {
        lock (_fakeProgressLock)
        {
            _fakeProgressBase = basePercent;
            _fakeProgressSpan = spanPercent;
            _fakeProgressSub = 0.0;

            if (_fakeProgressTimer == null)
            {
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
                timer.Tick += (_, _) =>
                {
                    double nextPercent;
                    lock (_fakeProgressLock)
                    {
                        _fakeProgressSub += (42.0 - _fakeProgressSub) * 0.08;
                        nextPercent = Math.Min(99.0, _fakeProgressBase + (_fakeProgressSpan * (Math.Min(45.0, _fakeProgressSub) / 100.0)));
                    }
                    TranslationProgressPercentage = nextPercent;
                };
                _fakeProgressTimer = timer;
            }
            else
            {
                _fakeProgressTimer.Stop();
            }

            _fakeProgressTimer.Start();
        }
    }

    private void StopFakeProgressTimer()
    {
        lock (_fakeProgressLock)
        {
            _fakeProgressTimer?.Stop();
        }
    }

    private async Task TranslateBatchChaptersAsync(List<Chapter> targets, bool forceRetranslate)
    {
        var task = TranslateBatchChaptersCoreAsync(targets, forceRetranslate);
        _activeTranslationTask = task;
        try
        {
            await task;
        }
        finally
        {
            if (ReferenceEquals(_activeTranslationTask, task))
            {
                _activeTranslationTask = null;
            }
        }
    }

    private async Task TranslateBatchChaptersCoreAsync(List<Chapter> targets, bool forceRetranslate)
    {
        if (IsTranslating || SelectedStory == null) return;

        if (SelectedChapter != null && SelectedChapter.IsContentLoaded && targets.Contains(SelectedChapter) && !string.IsNullOrWhiteSpace(OriginalText))
        {
            SelectedChapter.OriginalText = OriginalText;
        }

        var validTargets = targets.Where(HasTranslatableContent).DistinctBy(c => c.Id).ToList();
        if (validTargets.Count == 0) return;

        await FlushPendingSaveAsync();
        CancelBackgroundGlossaryScan();
        var story = SelectedStory;
        var runSettings = _settings.Clone();

        IsTranslating = true;
        HasError = false;
        LastErrorDetails = string.Empty;
        TranslationProgressPercentage = 0;
        IsTranslatingIndeterminate = false;
        _userNavigatedDuringBatch = false;
        _translationCts?.Dispose();
        _translationCts = new CancellationTokenSource();

        bool isMulti = validTargets.Count > 1;
        int effectiveParallel = Math.Clamp(runSettings.MaxParallelChapters > 0 ? runSettings.MaxParallelChapters : 1, 1, 8);
        int translatedCount = 0;
        int skippedCount = 0;
        int totalWarningChunks = 0;

        try
        {
            if (isMulti && effectiveParallel > 1)
            {
                if (!IsFocusMode && !_userNavigatedDuringBatch && !ReferenceEquals(SelectedChapter, validTargets[0]))
                {
                    _isBatchSwitchingChapter = true;
                    try
                    {
                        SelectedChapter = validTargets[0];
                    }
                    finally
                    {
                        _isBatchSwitchingChapter = false;
                    }
                }

                using var semaphore = new SemaphoreSlim(effectiveParallel, effectiveParallel);
                using var failFastCts = CancellationTokenSource.CreateLinkedTokenSource(_translationCts.Token);
                var parallelBatch = new ParallelBatchContext(validTargets);
                var workerTasks = new List<Task>(validTargets.Count);

                for (int i = 0; i < validTargets.Count; i++)
                {
                    try
                    {
                        await semaphore.WaitAsync(failFastCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    var chapter = validTargets[i];
                    string batchPrefix = $"[{i + 1}/{validTargets.Count}] {chapter.Title} · ";
                    parallelBatch.MarkStarted();
                    MarkChapterTranslating(chapter, true);
                    var firstSnap = parallelBatch.ReportChapterProgress(chapter.Id, 0);
                    if (!HasError)
                    {
                        ProgressText = $"กำลังแปลพร้อมกัน {Math.Max(1, firstSnap.Active)} ตอน (เสร็จ {firstSnap.Finished}/{firstSnap.Total} ตอน)...";
                    }

                    workerTasks.Add(RunParallelChapterWorkerAsync(
                        story,
                        chapter,
                        forceRetranslate,
                        batchPrefix,
                        runSettings,
                        parallelBatch,
                        semaphore,
                        failFastCts,
                        warnings =>
                        {
                            Interlocked.Increment(ref translatedCount);
                            if (warnings > 0) Interlocked.Add(ref totalWarningChunks, warnings);
                        },
                        () => Interlocked.Increment(ref skippedCount)));
                }

                await Task.WhenAll(workerTasks);
            }
            else
            {
                for (int i = 0; i < validTargets.Count; i++)
                {
                    if (_translationCts.IsCancellationRequested) break;

                    var chapter = validTargets[i];
                    if (!IsFocusMode && !_userNavigatedDuringBatch && !ReferenceEquals(SelectedChapter, chapter))
                    {
                        _isBatchSwitchingChapter = true;
                        try
                        {
                            SelectedChapter = chapter;
                        }
                        finally
                        {
                            _isBatchSwitchingChapter = false;
                        }
                    }

                    MarkChapterTranslating(chapter, true);
                    string batchPrefix = isMulti ? $"[{i + 1}/{validTargets.Count}] {chapter.Title} · " : string.Empty;
                    var outcome = await TranslateChapterCoreAsync(
                        story,
                        chapter,
                        forceRetranslate,
                        batchPrefix,
                        runAutoGlossaryInBackground: !isMulti,
                        _translationCts.Token,
                        runSettings: runSettings);
                    MarkChapterTranslating(chapter, false);

                    if (outcome.WasCanceled || outcome.HadError)
                    {
                        break;
                    }

                    if (outcome.AnyChunkTranslated)
                    {
                        translatedCount++;
                        totalWarningChunks += outcome.WarningCount;
                    }
                    else
                    {
                        skippedCount++;
                    }
                }
            }

            if (isMulti && !HasError)
            {
                string batchWarnSuffix = totalWarningChunks > 0 ? $" · มีข้อควรตรวจสอบ {totalWarningChunks} ส่วน" : string.Empty;
                if (_translationCts.IsCancellationRequested)
                {
                    ProgressText = $"หยุดการแปลแล้ว (เสร็จ {translatedCount}/{validTargets.Count} ตอน{batchWarnSuffix})";
                }
                else if (translatedCount == 0 && skippedCount > 0)
                {
                    ProgressText = "ทุกตอนที่เลือกแปลเสร็จเรียบร้อยแล้ว (ใช้ 'แปลซ้ำที่เลือก' เพื่อแปลใหม่)";
                }
                else if (skippedCount > 0)
                {
                    ProgressText = $"แปลเสร็จสิ้น {translatedCount} ตอน (ข้ามที่แปลแล้ว {skippedCount} ตอน){batchWarnSuffix}";
                }
                else
                {
                    ProgressText = $"แปลเสร็จสิ้นทั้งหมด {translatedCount} ตอน{batchWarnSuffix}";
                }
            }
        }
        finally
        {
            StopFakeProgressTimer();
            ClearTranslatingChapters();
            _userNavigatedDuringBatch = false;
            IsTranslating = false;
            IsTranslatingIndeterminate = false;
            _translationCts?.Dispose();
            _translationCts = null;
            UpdateStoryProgress();
        }
    }

    private async Task RunParallelChapterWorkerAsync(
        Story story,
        Chapter chapter,
        bool forceRetranslate,
        string batchPrefix,
        AppSettings runSettings,
        ParallelBatchContext parallelBatch,
        SemaphoreSlim semaphore,
        CancellationTokenSource failFastCts,
        Action<int> onTranslated,
        Action onSkipped)
    {
        bool completedOk = false;
        try
        {
            var outcome = await TranslateChapterCoreAsync(
                story,
                chapter,
                forceRetranslate,
                batchPrefix,
                runAutoGlossaryInBackground: false,
                failFastCts.Token,
                parallelBatch,
                runSettings);

            if (outcome.HadError)
            {
                failFastCts.Cancel();
            }
            else if (!outcome.WasCanceled)
            {
                completedOk = true;
                if (outcome.AnyChunkTranslated) onTranslated(outcome.WarningCount);
                else onSkipped();
            }
        }
        finally
        {
            MarkChapterTranslating(chapter, false);
            var snap = parallelBatch.MarkFinished(chapter.Id, completedOk);
            TranslationProgressPercentage = Math.Max(TranslationProgressPercentage, snap.OverallPercent);
            if (!HasError && !failFastCts.IsCancellationRequested && snap.Active > 0)
            {
                ProgressText = $"กำลังแปลพร้อมกัน {snap.Active} ตอน (เสร็จ {snap.Finished}/{snap.Total} ตอน)...";
            }
            semaphore.Release();
        }
    }

    private sealed class ParallelBatchContext
    {
        private readonly object _lock = new();
        private readonly Dictionary<long, double> _chapterPercents;
        private readonly int _totalChapters;
        private int _activeChapters;
        private int _finishedChapters;

        public ParallelBatchContext(IEnumerable<Chapter> chapters)
        {
            _chapterPercents = new Dictionary<long, double>();
            foreach (var c in chapters)
            {
                _chapterPercents.TryAdd(c.Id, 0.0);
            }
            _totalChapters = _chapterPercents.Count;
        }

        public void MarkStarted()
        {
            lock (_lock) { _activeChapters++; }
        }

        public (int Active, int Finished, int Total, double OverallPercent) ReportChapterProgress(long chapterId, double chapterPercent)
        {
            lock (_lock)
            {
                _chapterPercents[chapterId] = Math.Clamp(chapterPercent, 0.0, 100.0);
                double avg = _totalChapters > 0 ? _chapterPercents.Values.Sum() / _totalChapters : 0.0;
                return (_activeChapters, _finishedChapters, _totalChapters, avg);
            }
        }

        public (int Active, int Finished, int Total, double OverallPercent) MarkFinished(long chapterId, bool completedSuccessfully)
        {
            lock (_lock)
            {
                if (_activeChapters > 0) _activeChapters--;
                if (completedSuccessfully)
                {
                    _finishedChapters++;
                    _chapterPercents[chapterId] = 100.0;
                }
                double avg = _totalChapters > 0 ? _chapterPercents.Values.Sum() / _totalChapters : 0.0;
                return (_activeChapters, _finishedChapters, _totalChapters, avg);
            }
        }
    }

    private void CancelBackgroundGlossaryScan()
    {
        var cts = Interlocked.Exchange(ref _backgroundGlossaryCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void StartBackgroundGlossaryScan(Story story, Chapter chapter, AppSettings runSettings, int warningCount = 0)
    {
        CancelBackgroundGlossaryScan();
        var bgCts = new CancellationTokenSource();
        _backgroundGlossaryCts = bgCts;

        // Snapshot chapter text so immediate user edits after unlock don't race with background scan
        var snapshot = new Chapter
        {
            Id = chapter.Id,
            StoryId = chapter.StoryId,
            Ordinal = chapter.Ordinal,
            Title = chapter.Title,
            OriginalText = chapter.OriginalText,
            TranslatedText = chapter.TranslatedText,
            Status = chapter.Status
        };

        LastBackgroundGlossaryTask = RunBackgroundGlossaryScanAsync(story, snapshot, runSettings, warningCount, bgCts);
    }

    private async Task RunBackgroundGlossaryScanAsync(Story story, Chapter snapshot, AppSettings runSettings, int warningCount, CancellationTokenSource bgCts)
    {
        try
        {
            var addedTerms = await AutoExtractAndSaveGlossaryAsync(story, snapshot, bgCts.Token, settingsOverride: runSettings);
            if (!bgCts.IsCancellationRequested && !IsTranslating && addedTerms.Count > 0)
            {
                string warnSuffix = warningCount > 0 ? $" · มีข้อควรตรวจสอบ {warningCount} ส่วน" : string.Empty;
                ProgressText = $"แปลเสร็จสิ้น{warnSuffix} · เพิ่มชื่อเฉพาะเข้า Glossary {addedTerms.Count} คำ";
            }
        }
        catch
        {
            // Background auto-glossary is best-effort; never interrupt user workflow.
        }
        finally
        {
            Interlocked.CompareExchange(ref _backgroundGlossaryCts, null, bgCts);
            bgCts.Dispose();
        }
    }

    private async Task<(bool AnyChunkTranslated, bool WasCanceled, bool HadError, int WarningCount)> TranslateChapterCoreAsync(
        Story story,
        Chapter chapter,
        bool forceRetranslate,
        string batchPrefix,
        bool runAutoGlossaryInBackground,
        CancellationToken ct,
        ParallelBatchContext? parallelBatch = null,
        AppSettings? runSettings = null)
    {
        var effectiveSettings = runSettings ?? _settings.Clone();
        await EnsureChapterContentLoadedAsync(chapter);
        if (ct.IsCancellationRequested)
        {
            ProgressText = $"{batchPrefix}หยุดการแปลแล้ว";
            return (false, true, false, 0);
        }

        if (ReferenceEquals(SelectedChapter, chapter) && chapter.IsContentLoaded && !string.IsNullOrWhiteSpace(OriginalText))
        {
            chapter.OriginalText = OriginalText;
        }

        if (forceRetranslate)
        {
            chapter.TranslatedText = string.Empty;
            if (ReferenceEquals(SelectedChapter, chapter))
            {
                TranslatedText = string.Empty;
            }
        }
        else if (ReferenceEquals(SelectedChapter, chapter))
        {
            // แสดงเฉพาะคำแปลเดิมของตอนนี้เท่านั้น (ถ้ายังไม่มีก็จะเป็นค่าว่าง)
            TranslatedText = chapter.TranslatedText ?? string.Empty;
        }

        if (parallelBatch == null)
        {
            TranslationProgressPercentage = 0;
            StartFakeProgressTimer(0, 100.0);
        }

        // ใช้ workChapter แยกออกจาก UI Chapter เพื่อกันการแก้ Property/PropertyChanged ข้าม Thread ใน Task.Run
        chapter.Status = ChapterStatus.Translating;
        var workChapter = new Chapter
        {
            Id = chapter.Id,
            StoryId = chapter.StoryId,
            Ordinal = chapter.Ordinal,
            Title = chapter.Title,
            OriginalText = chapter.OriginalText,
            TranslatedText = chapter.TranslatedText ?? string.Empty,
            Status = chapter.Status,
            UpdatedAt = chapter.UpdatedAt
        };

        var llmClient = CreateLlmClient(effectiveSettings);
        var pipeline = new TranslationPipeline(_repository, llmClient, effectiveSettings);

        int lastReportedChunk = 0;
        long lastUiStreamTimestamp = 0;
        long uiStreamMinIntervalTicks = Math.Max(1L, (long)(Stopwatch.Frequency * 0.05));
        bool isPipelineActive = true;
        var progress = new Progress<TranslationProgressInfo>(info =>
        {
            if (!Volatile.Read(ref isPipelineActive)) return;

            if (!string.IsNullOrEmpty(info.CombinedTranslatedTextSoFar))
            {
                long nowTicks = Stopwatch.GetTimestamp();
                bool chunkChanged = info.CurrentChunkIndex != lastReportedChunk;
                if (chunkChanged || (nowTicks - lastUiStreamTimestamp) >= uiStreamMinIntervalTicks)
                {
                    lastUiStreamTimestamp = nowTicks;
                    chapter.TranslatedText = info.CombinedTranslatedTextSoFar;
                    if (ReferenceEquals(SelectedChapter, chapter))
                    {
                        TranslatedText = info.CombinedTranslatedTextSoFar;
                    }
                }
            }

            int total = Math.Max(1, info.TotalChunks);
            int currentChunk = Math.Clamp(info.CurrentChunkIndex, 1, total);
            double chunkBase = ((double)(currentChunk - 1) / total) * 100.0;
            double chunkSpan = 100.0 / total;

            if (parallelBatch != null)
            {
                double withinChunk = info.StreamedWordCount > 0
                    ? 50.0 + Math.Min(45.0, (info.StreamedWordCount / 200.0) * 45.0)
                    : 0.0;
                double chapterPercent = chunkBase + (chunkSpan * (withinChunk / 100.0));
                var snap = parallelBatch.ReportChapterProgress(chapter.Id, chapterPercent);
                TranslationProgressPercentage = Math.Max(TranslationProgressPercentage, snap.OverallPercent);
                if (!HasError)
                {
                    ProgressText = $"กำลังแปลพร้อมกัน {Math.Max(1, snap.Active)} ตอน (เสร็จ {snap.Finished}/{snap.Total} ตอน)...";
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(info.StatusMessage))
                {
                    ProgressText = string.IsNullOrEmpty(batchPrefix)
                        ? info.StatusMessage
                        : $"{batchPrefix}{info.StatusMessage}";
                }

                if (currentChunk != lastReportedChunk)
                {
                    lastReportedChunk = currentChunk;
                    StartFakeProgressTimer(chunkBase, chunkSpan);
                }

                if (info.StreamedWordCount > 0)
                {
                    StopFakeProgressTimer();
                    double withinChunk = 50.0 + Math.Min(45.0, (info.StreamedWordCount / 200.0) * 45.0);
                    double targetPercent = chunkBase + (chunkSpan * (withinChunk / 100.0));
                    TranslationProgressPercentage = Math.Max(TranslationProgressPercentage, targetPercent);
                }
            }
        });

        try
        {
            if (parallelBatch == null)
            {
                ProgressText = string.IsNullOrEmpty(batchPrefix)
                    ? (forceRetranslate ? "กำลังแปลใหม่ทั้งหมดตั้งแต่เริ่มต้น..." : "กำลังเริ่มขั้นตอนการแปล...")
                    : $"{batchPrefix}{(forceRetranslate ? "กำลังแปลใหม่ทั้งหมด..." : "กำลังเริ่มแปล...")}";
            }

            bool anyChunkTranslated = await Task.Run(async () =>
            {
                return await pipeline.TranslateChapterAsync(story, workChapter, progress, forceRetranslate, ct);
            });
            Volatile.Write(ref isPipelineActive, false);

            chapter.TranslatedText = workChapter.TranslatedText ?? string.Empty;
            chapter.Status = workChapter.Status;
            chapter.UpdatedAt = workChapter.UpdatedAt;
            chapter.HasOriginalContentSummary = HasTranslatableContent(chapter);
            chapter.HasTranslatedContentSummary = !string.IsNullOrWhiteSpace(chapter.TranslatedText);

            // หากผู้ใช้แก้ชื่อตอนระหว่างที่ AI กำลังแปล ให้บันทึกชื่อล่าสุดทับลง DB ด้วย
            if (!string.Equals(chapter.Title, workChapter.Title, StringComparison.Ordinal))
            {
                try { await _repository.UpdateChapterTitleAsync(chapter.Id, chapter.Title); } catch { }
            }

            if (ReferenceEquals(SelectedChapter, chapter))
            {
                _isLoadingChapter = true;
                try
                {
                    TranslatedText = chapter.TranslatedText ?? string.Empty;
                    TranslatedWordCount = Chunker.EstimateWordCount(TranslatedText);
                    UpdateChapterStatusDisplay(chapter.Status);
                    SaveStatusText = $"บันทึกอัตโนมัติ {DateTime.Now:HH:mm:ss}";
                    SaveStateColor = "#4CC38A";
                    if (Editor.IsParagraphMode)
                    {
                        Editor.SyncParagraphPairs(OriginalText, TranslatedText);
                    }
                }
                finally
                {
                    _isLoadingChapter = false;
                }
            }

            UpdateStoryProgress();
            if (parallelBatch == null)
            {
                StopFakeProgressTimer();
                TranslationProgressPercentage = 100;
            }
            else
            {
                var snap = parallelBatch.ReportChapterProgress(chapter.Id, 100.0);
                TranslationProgressPercentage = Math.Max(TranslationProgressPercentage, snap.OverallPercent);
            }

            int warningCount = anyChunkTranslated
                ? (await _repository.GetChunksByChapterAsync(chapter.Id)).Count(c => c.HasWarning)
                : 0;
            string warnSuffix = warningCount > 0 ? $" · มีข้อควรตรวจสอบ {warningCount} ส่วน" : string.Empty;

            if (anyChunkTranslated &&
                effectiveSettings.EnableAutoGlossaryScan &&
                chapter.Status == ChapterStatus.Translated &&
                !ct.IsCancellationRequested)
            {
                if (runAutoGlossaryInBackground)
                {
                    ProgressText = $"{batchPrefix}แปลเสร็จสิ้น{warnSuffix}";
                    StartBackgroundGlossaryScan(story, chapter, effectiveSettings, warningCount);
                }
                else
                {
                    if (parallelBatch == null)
                    {
                        ProgressText = $"{batchPrefix}แปลเสร็จสิ้น{warnSuffix} · กำลังสแกนชื่อเฉพาะเข้า Glossary อัตโนมัติ...";
                    }
                    try
                    {
                        var addedTerms = await AutoExtractAndSaveGlossaryAsync(story, chapter, ct, settingsOverride: effectiveSettings);
                        if (parallelBatch == null)
                        {
                            ProgressText = addedTerms.Count > 0
                                ? $"{batchPrefix}แปลเสร็จสิ้น{warnSuffix} · เพิ่มชื่อเฉพาะเข้า Glossary {addedTerms.Count} คำ"
                                : $"{batchPrefix}แปลเสร็จสิ้น{warnSuffix}";
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        if (parallelBatch == null)
                        {
                            ProgressText = $"{batchPrefix}แปลเสร็จสิ้น{warnSuffix} (ข้ามการสแกนศัพท์)";
                        }
                    }
                    catch
                    {
                        if (parallelBatch == null)
                        {
                            ProgressText = $"{batchPrefix}แปลเสร็จสิ้น{warnSuffix}";
                        }
                    }
                }
            }
            else if (parallelBatch == null)
            {
                ProgressText = $"{batchPrefix}แปลเสร็จสิ้น{warnSuffix}";
            }

            return (anyChunkTranslated, false, false, warningCount);
        }
        catch (OperationCanceledException)
        {
            Volatile.Write(ref isPipelineActive, false);
            chapter.TranslatedText = workChapter.TranslatedText ?? string.Empty;
            if (!string.Equals(chapter.Title, workChapter.Title, StringComparison.Ordinal))
            {
                try { await _repository.UpdateChapterTitleAsync(chapter.Id, chapter.Title); } catch { }
            }
            if (parallelBatch == null) StopFakeProgressTimer();
            if (!HasError)
            {
                ProgressText = $"{batchPrefix}หยุดการแปลแล้ว";
            }
            await PersistInterruptedChapterStatusAsync(chapter);
            return (false, true, false, 0);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref isPipelineActive, false);
            chapter.TranslatedText = workChapter.TranslatedText ?? string.Empty;
            if (!string.Equals(chapter.Title, workChapter.Title, StringComparison.Ordinal))
            {
                try { await _repository.UpdateChapterTitleAsync(chapter.Id, chapter.Title); } catch { }
            }
            if (parallelBatch == null) StopFakeProgressTimer();
            HasError = true;
            LastErrorDetails = ex.ToString();
            string firstLine = ex.Message.Split('\n')[0];
            ProgressText = $"{batchPrefix}ข้อผิดพลาด · {firstLine}";
            await PersistInterruptedChapterStatusAsync(chapter);
            return (false, false, true, 0);
        }
    }

    private async Task PersistInterruptedChapterStatusAsync(Chapter chapter)
    {
        chapter.Status = string.IsNullOrWhiteSpace(chapter.TranslatedText)
            ? ChapterStatus.NotTranslated
            : ChapterStatus.Edited;
        chapter.HasOriginalContentSummary = HasTranslatableContent(chapter);
        chapter.HasTranslatedContentSummary = !string.IsNullOrWhiteSpace(chapter.TranslatedText);
        try
        {
            await _repository.UpdateChapterAsync(chapter);
        }
        catch (Exception ex)
        {
            SaveStatusText = $"อัปเดตสถานะตอนไม่สำเร็จ · {ex.Message}";
        }
        if (ReferenceEquals(SelectedChapter, chapter))
        {
            UpdateChapterStatusDisplay(chapter.Status);
        }
        UpdateStoryProgress();
    }

    [RelayCommand]
    public async Task CopyErrorDetailsAsync()
    {
        if (!string.IsNullOrEmpty(LastErrorDetails) && RequestCopyToClipboard != null)
        {
            await RequestCopyToClipboard(LastErrorDetails);
            SaveStatusText = "คัดลอกรายละเอียดข้อผิดพลาดแล้ว";
        }
    }

    [RelayCommand]
    public void ShowErrorDialog()
    {
        if (!string.IsNullOrEmpty(LastErrorDetails) && RequestShowErrorDialog != null)
        {
            RequestShowErrorDialog(LastErrorDetails);
        }
    }

    [RelayCommand]
    public void StopTranslation()
    {
        try { _translationCts?.Cancel(); } catch (ObjectDisposedException) { }
        CancelBackgroundGlossaryScan();
        try { _webImportCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    [RelayCommand]
    public void ToggleParagraphMode()
    {
        SetParagraphMode(!Editor.IsParagraphMode);
    }

    [RelayCommand]
    public void SetParagraphMode(bool enabled)
    {
        if (Editor.IsParagraphMode == enabled) return;

        if (enabled)
        {
            Editor.SyncParagraphPairs(OriginalText, TranslatedText);
            Editor.IsParagraphMode = true;
        }
        else
        {
            TranslatedText = Editor.CombineTranslatedParagraphs();
            OriginalText = Editor.CombineSourceParagraphs();
            UpdateWordAndParagraphCounts(OriginalText);
            TranslatedWordCount = Chunker.EstimateWordCount(TranslatedText);
            Editor.IsParagraphMode = false;
        }
    }

    public async Task RetranslateParagraphInPlaceAsync(ParagraphPairViewModel pair)
    {
        if (IsTranslating || SelectedStory == null || SelectedChapter == null || string.IsNullOrWhiteSpace(pair.SourceText)) return;

        var task = RetranslateParagraphCoreAsync(pair);
        _activeTranslationTask = task;
        try
        {
            await task;
        }
        finally
        {
            if (ReferenceEquals(_activeTranslationTask, task))
            {
                _activeTranslationTask = null;
            }
        }
    }

    private async Task RetranslateParagraphCoreAsync(ParagraphPairViewModel pair)
    {
        if (SelectedStory == null || SelectedChapter == null) return;
        var story = SelectedStory;
        var chapter = SelectedChapter;

        IsTranslating = true;
        MarkChapterTranslating(chapter, true);
        CancellationTokenSource? localCts = null;
        try
        {
            localCts = new CancellationTokenSource();
            var prevCts = Interlocked.Exchange(ref _translationCts, localCts);
            if (prevCts != null)
            {
                try { prevCts.Cancel(); } catch (ObjectDisposedException) { }
                prevCts.Dispose();
            }
            var ct = localCts.Token;

            ProgressText = $"กำลังแปลใหม่เฉพาะย่อหน้าที่ {pair.Index}...";
            var runSettings = _settings.Clone();
            var llmClient = CreateLlmClient(runSettings);
            var pipeline = new TranslationPipeline(_repository, llmClient, runSettings);

            var prevPair = pair.Index > 1 && pair.Index - 2 < Editor.ParagraphPairs.Count
                ? Editor.ParagraphPairs[pair.Index - 2]
                : null;
            var nextPair = pair.Index >= 1 && pair.Index < Editor.ParagraphPairs.Count
                ? Editor.ParagraphPairs[pair.Index]
                : null;
            string? surroundingContext = prevPair?.SourceText;
            string? surroundingTranslationContext = prevPair?.TranslatedText;
            string? nextSourceContext = nextPair?.SourceText;

            string newTranslation = await Task.Run(async () =>
            {
                return await pipeline.RetranslateParagraphAsync(
                    story,
                    pair.SourceText,
                    surroundingContext,
                    ct,
                    surroundingTranslationContext,
                    nextSourceContext);
            }, ct);

            if (!string.IsNullOrWhiteSpace(newTranslation) &&
                ReferenceEquals(SelectedChapter, chapter) &&
                Editor.ParagraphPairs.Contains(pair))
            {
                string oldParagraph = pair.TranslatedText;
                pair.TranslatedText = newTranslation.Trim();
                TranslatedText = Editor.CombineTranslatedParagraphs();
                chapter.TranslatedText = TranslatedText;
                chapter.HasTranslatedContentSummary = !string.IsNullOrWhiteSpace(chapter.TranslatedText);
                await _repository.SyncParagraphTranslationAsync(chapter, oldParagraph, pair.TranslatedText, paragraphIndex: pair.Index - 1);
                ProgressText = $"แปลใหม่ย่อหน้าที่ {pair.Index} สำเร็จแล้ว";
                _autoSaveTimer.Stop();
                SaveStatusText = $"บันทึกแล้ว {DateTime.Now:HH:mm:ss}";
                SaveStateColor = "#4CC38A";
            }
        }
        catch (OperationCanceledException)
        {
            ProgressText = $"ยกเลิกการแปลใหม่ย่อหน้าที่ {pair.Index} แล้ว";
        }
        catch (Exception ex)
        {
            ProgressText = $"แปลใหม่ย่อหน้าที่ {pair.Index} ล้มเหลว · {ex.Message}";
        }
        finally
        {
            MarkChapterTranslating(chapter, false);
            IsTranslating = false;
            if (localCts != null)
            {
                Interlocked.CompareExchange(ref _translationCts, null, localCts);
                localCts.Dispose();
            }
        }
    }

    // ================= จัดการเรื่อง (Story) =================

    [RelayCommand]
    public async Task CreateStoryAsync()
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
        Stories.Insert(0, story);
        SelectedStory = story;
    }

    [RelayCommand]
    public async Task DeleteStoryAsync()
    {
        if (IsAnyAiBusy)
        {
            SaveStatusText = "กรุณาหยุดการทำงานของ AI ก่อนลบเรื่อง";
            return;
        }
        if (SelectedStory == null || RequestConfirmDialog == null) return;
        bool ok = await RequestConfirmDialog($"คุณแน่ใจหรือไม่ว่าต้องการลบเรื่อง \"{SelectedStory.Title}\" รวมทั้งทุกตอนในเรื่องนี้?");
        if (!ok) return;

        _autoSaveTimer.Stop();
        CancelBackgroundGlossaryScan();
        IsStoryDetailsExpanded = false;
        _lastDeletedChapters.Clear();
        OnPropertyChanged(nameof(CanUndoDeleteChapter));
        OnPropertyChanged(nameof(UndoDeleteButtonText));
        Editor.ParagraphPairs.Clear();
        Editor.ActiveGlossary.Clear();

        await _repository.DeleteStoryAsync(SelectedStory.Id);
        Stories.Remove(SelectedStory);
        if (Stories.Count == 0)
        {
            await LoadInitialDataAsync();
        }
        else
        {
            SelectedStory = Stories.FirstOrDefault();
        }
    }

    // ================= จัดการตอน (Chapter) =================

    [RelayCommand]
    public async Task CreateChapterAsync()
    {
        if (IsAnyAiBusy || SelectedStory == null) return;
        var story = SelectedStory;

        try
        {
            await FlushPendingSaveAsync();
            if (!ReferenceEquals(SelectedStory, story)) return;

            int nextOrdinal = Chapters.Count > 0 ? Chapters.Max(c => c.Ordinal) + 1 : 1;

            var chapter = new Chapter
            {
                StoryId = story.Id,
                Ordinal = nextOrdinal,
                Title = $"ตอนที่ {nextOrdinal}",
                OriginalText = string.Empty,
                TranslatedText = string.Empty,
                Status = ChapterStatus.NotTranslated,
                IsContentLoaded = true
            };
            chapter.Id = await _repository.InsertChapterAsync(chapter);
            if (!ReferenceEquals(SelectedStory, story)) return;

            Chapters.Add(chapter);
            RefreshFilteredChapters();
            SelectedChapter = chapter;

            OriginalText = string.Empty;
            TranslatedText = string.Empty;
            if (!IsTranslating)
            {
                ProgressText = string.Empty;
                TranslationProgressPercentage = 0;
            }
            HasError = false;
            LastErrorDetails = string.Empty;
            UpdateChapterStatusDisplay(ChapterStatus.NotTranslated);
            SaveStatusText = "ตอนใหม่ (ยังไม่มีข้อความ)";
        }
        catch (Exception ex)
        {
            SaveStatusText = $"สร้างตอนใหม่ไม่สำเร็จ · {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task InsertChapterBeforeAsync(Chapter? targetChapter = null)
    {
        if (IsTranslating || SelectedStory == null) return;
        await InsertChapterRelativeAsync(targetChapter, insertAfter: false);
    }

    [RelayCommand]
    public async Task InsertChapterAfterAsync(Chapter? targetChapter = null)
    {
        if (IsTranslating || SelectedStory == null) return;
        await InsertChapterRelativeAsync(targetChapter, insertAfter: true);
    }

    private async Task InsertChapterRelativeAsync(Chapter? targetChapter, bool insertAfter)
    {
        var story = SelectedStory;
        if (IsTranslating || story == null) return;

        try
        {
            await FlushPendingSaveAsync();
            if (!ReferenceEquals(SelectedStory, story)) return;

            Chapter? anchor = targetChapter ?? SelectedChapter;
            int targetIndex = anchor != null
                ? Chapters.IndexOf(anchor) + (insertAfter ? 1 : 0)
                : (insertAfter ? Chapters.Count : 0);
            targetIndex = Math.Clamp(targetIndex, 0, Chapters.Count);

            int newOrdinal = targetIndex + 1;
            var chapter = new Chapter
            {
                StoryId = story.Id,
                Ordinal = newOrdinal,
                Title = $"ตอนที่ {newOrdinal}",
                OriginalText = string.Empty,
                TranslatedText = string.Empty,
                Status = ChapterStatus.NotTranslated,
                IsContentLoaded = true
            };
            chapter.Id = await _repository.InsertChapterAsync(chapter);
            if (!ReferenceEquals(SelectedStory, story)) return;

            Chapters.Insert(targetIndex, chapter);
            await ResequenceOrdinalsAsync();
            RefreshFilteredChapters();
            SelectedChapter = chapter;

            OriginalText = string.Empty;
            TranslatedText = string.Empty;
            if (!IsTranslating)
            {
                ProgressText = string.Empty;
                TranslationProgressPercentage = 0;
            }
            HasError = false;
            LastErrorDetails = string.Empty;
            UpdateChapterStatusDisplay(ChapterStatus.NotTranslated);
            SaveStatusText = insertAfter ? "แทรกตอนใหม่ต่อจากนี้แล้ว" : "แทรกตอนใหม่ก่อนหน้าแล้ว";
        }
        catch (Exception ex)
        {
            SaveStatusText = $"แทรกตอนไม่สำเร็จ · {ex.Message}";
        }
    }

    [RelayCommand]
    public void StartRenameChapter(Chapter? chapter)
    {
        chapter ??= SelectedChapter;
        if (chapter == null) return;

        foreach (var c in Chapters)
        {
            if (c != chapter && c.IsEditingTitle)
            {
                c.IsEditingTitle = false;
            }
        }

        chapter.EditingTitle = chapter.Title;
        chapter.IsEditingTitle = true;
    }

    [RelayCommand]
    public async Task CommitRenameChapterAsync(Chapter? chapter)
    {
        chapter ??= SelectedChapter;
        if (chapter == null || !chapter.IsEditingTitle) return;

        string newTitle = chapter.EditingTitle?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(newTitle) && newTitle != chapter.Title)
        {
            chapter.Title = newTitle;
            await _repository.UpdateChapterAsync(chapter);
            RefreshFilteredChapters();
            if (chapter == SelectedChapter)
            {
                ChapterTitleEdit = newTitle;
            }
        }

        chapter.IsEditingTitle = false;
    }

    [RelayCommand]
    public void CancelRenameChapter(Chapter? chapter)
    {
        chapter ??= SelectedChapter;
        if (chapter == null) return;
        chapter.EditingTitle = chapter.Title;
        chapter.IsEditingTitle = false;
    }

    [RelayCommand]
    public void ToggleSelectAllChapters()
    {
        if (FilteredChapters.Count == 0) return;
        bool allChecked = FilteredChapters.All(c => c.IsSelected);
        if (allChecked)
        {
            RequestClearChapterSelection?.Invoke();
            foreach (var c in FilteredChapters)
            {
                c.IsSelected = false;
            }
        }
        else
        {
            RequestSelectAllChapters?.Invoke();
            foreach (var c in FilteredChapters)
            {
                c.IsSelected = true;
            }
        }
        NotifyChapterSelectionChanged();
    }

    private sealed record DeletedChapterSnapshot(Chapter Chapter, List<ChapterChunk> Chunks, int OriginalIndex);
    private List<DeletedChapterSnapshot> _lastDeletedChapters = new();

    private int GetCurrentStoryUndoCount() =>
        SelectedStory == null ? 0 : _lastDeletedChapters.Count(s => s.Chapter.StoryId == SelectedStory.Id);

    public bool CanUndoDeleteChapter => GetCurrentStoryUndoCount() > 0;
    public string UndoDeleteButtonText => GetCurrentStoryUndoCount() > 1
        ? $"เลิกทำลบ ({GetCurrentStoryUndoCount()} ตอน)"
        : "เลิกทำลบตอน";

    [RelayCommand]
    public async Task DeleteChapterAsync()
    {
        if (IsAnyAiBusy)
        {
            SaveStatusText = "กรุณาหยุดการทำงานของ AI ก่อนลบตอน";
            return;
        }
        var story = SelectedStory;
        if (story == null || RequestConfirmDialog == null) return;

        var checkedChapters = FilteredChapters.Where(c => c.IsSelected).ToList();
        var targets = checkedChapters.Count > 1
            ? checkedChapters
            : (checkedChapters.FirstOrDefault() ?? SelectedChapter) is { } single
                ? new List<Chapter> { single }
                : new List<Chapter>();
        if (targets.Count == 0) return;

        string prompt = targets.Count > 1
            ? $"คุณแน่ใจหรือไม่ว่าต้องการลบตอนที่เลือกทั้งหมด {targets.Count} ตอน?"
            : $"คุณแน่ใจหรือไม่ว่าต้องการลบตอน \"{targets[0].Title}\"?";

        try
        {
            bool ok = await RequestConfirmDialog(prompt);
            if (!ok || IsAnyAiBusy || !ReferenceEquals(SelectedStory, story)) return;

            var deleteSet = targets.ToHashSet();
            if (SelectedChapter != null && !deleteSet.Contains(SelectedChapter))
            {
                await FlushPendingSaveAsync();
            }
            else
            {
                _autoSaveTimer.Stop();
            }
            if (!ReferenceEquals(SelectedStory, story)) return;

            var snapshots = new List<DeletedChapterSnapshot>(targets.Count);
            foreach (var ch in targets)
            {
                await EnsureChapterContentLoadedAsync(ch);
                var chunks = await _repository.GetChunksByChapterAsync(ch.Id);
                snapshots.Add(new DeletedChapterSnapshot(ch, chunks, Chapters.IndexOf(ch)));
            }
            _lastDeletedChapters = snapshots;
            OnPropertyChanged(nameof(CanUndoDeleteChapter));
            OnPropertyChanged(nameof(UndoDeleteButtonText));

            await _repository.DeleteChaptersAsync(targets.Select(c => c.Id));
            var remaining = Chapters.Where(c => !deleteSet.Contains(c)).ToList();
            StoryList.Chapters.ReplaceAll(remaining);
            await ResequenceOrdinalsAsync();
            RefreshFilteredChapters();
            SelectedChapter = FilteredChapters.FirstOrDefault() ?? Chapters.FirstOrDefault();
            UpdateReadingChapterPosition();

            SaveStatusText = targets.Count > 1
                ? $"ลบ {targets.Count} ตอนแล้ว (กด Ctrl+Z หรือ 'เลิกทำ' เพื่อกู้คืน)"
                : $"ลบตอน \"{targets[0].Title}\" แล้ว (กด Ctrl+Z หรือ 'เลิกทำ' เพื่อกู้คืน)";
        }
        catch (Exception ex)
        {
            SaveStatusText = $"ลบตอนไม่สำเร็จ · {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task UndoDeleteChapterAsync()
    {
        if (IsAnyAiBusy)
        {
            SaveStatusText = "กรุณาหยุดการทำงานของ AI ก่อนกู้คืนตอน";
            return;
        }
        if (_lastDeletedChapters.Count == 0 || SelectedStory == null) return;

        long activeStoryId = SelectedStory.Id;
        var toRestore = _lastDeletedChapters
            .Where(s => s.Chapter.StoryId == activeStoryId)
            .OrderBy(s => s.OriginalIndex)
            .ToList();
        if (toRestore.Count == 0) return;

        var restoreSet = toRestore.ToHashSet();
        _lastDeletedChapters.RemoveAll(s => restoreSet.Contains(s));
        OnPropertyChanged(nameof(CanUndoDeleteChapter));
        OnPropertyChanged(nameof(UndoDeleteButtonText));

        Chapter? firstRestored = null;
        int restoredCount = 0;
        foreach (var snap in toRestore)
        {
            snap.Chapter.IsSelected = false;
            await _repository.RestoreChapterWithChunksAsync(snap.Chapter, snap.Chunks);
            int insertIndex = Math.Clamp(snap.OriginalIndex, 0, Chapters.Count);
            Chapters.Insert(insertIndex, snap.Chapter);
            firstRestored ??= snap.Chapter;
            restoredCount++;
        }

        await ResequenceOrdinalsAsync();
        RefreshFilteredChapters();
        UpdateReadingChapterPosition();
        if (firstRestored != null)
        {
            SelectedChapter = firstRestored;
            SaveStatusText = restoredCount > 1
                ? $"กู้คืน {restoredCount} ตอนที่ลบเรียบร้อยแล้ว"
                : $"กู้คืนตอน \"{firstRestored.Title}\" เรียบร้อยแล้ว";
        }
    }

    public async Task ReorderChaptersAsync(IList<Chapter> movingChapters, Chapter targetChapter, bool dropAfter)
    {
        if (IsTranslating) return;
        if (movingChapters == null || movingChapters.Count == 0 || targetChapter == null) return;

        var movingSet = movingChapters.ToHashSet();
        if (movingSet.Contains(targetChapter)) return;

        var selectedIds = Chapters.Where(c => c.IsSelected).Select(c => c.Id).ToHashSet();
        foreach (var m in movingSet)
        {
            selectedIds.Add(m.Id);
        }

        var toMove = Chapters.Where(c => movingSet.Contains(c)).ToList();
        if (toMove.Count == 0) return;

        var reordered = Chapters.Where(c => !movingSet.Contains(c)).ToList();
        int targetIdx = reordered.IndexOf(targetChapter);
        if (targetIdx < 0)
        {
            targetIdx = reordered.Count;
        }
        else if (dropAfter)
        {
            targetIdx++;
        }
        targetIdx = Math.Clamp(targetIdx, 0, reordered.Count);
        reordered.InsertRange(targetIdx, toMove);

        StoryList.Chapters.ReplaceAll(reordered);
        await ResequenceOrdinalsAsync();
        RefreshFilteredChapters();

        var visibleSet = FilteredChapters.ToHashSet();
        foreach (var c in Chapters)
        {
            c.IsSelected = visibleSet.Contains(c) && selectedIds.Contains(c.Id);
        }
        SelectedChapter = toMove[0];
        UpdateReadingChapterPosition();
        NotifyChapterSelectionChanged();
    }

    public async Task ResequenceOrdinalsAsync()
    {
        var updates = new List<(long Id, int Ordinal)>();
        for (int i = 0; i < Chapters.Count; i++)
        {
            int newOrd = i + 1;
            if (Chapters[i].Ordinal != newOrd)
            {
                Chapters[i].Ordinal = newOrd;
                updates.Add((Chapters[i].Id, newOrd));
            }
        }
        if (updates.Count > 0)
        {
            await _repository.UpdateChapterOrdinalsAsync(updates);
        }
    }

    [RelayCommand]
    public void PreviousChapter()
    {
        if (SelectedChapter == null || Chapters.Count == 0) return;
        int idx = Chapters.IndexOf(SelectedChapter);
        if (idx > 0)
        {
            SelectedChapter = Chapters[idx - 1];
        }
    }

    [RelayCommand]
    public void NextChapter()
    {
        if (SelectedChapter == null || Chapters.Count == 0) return;
        int idx = Chapters.IndexOf(SelectedChapter);
        if (idx >= 0 && idx < Chapters.Count - 1)
        {
            SelectedChapter = Chapters[idx + 1];
        }
    }

    // ================= บันทึกและนำเข้า/ส่งออก =================

    [RelayCommand]
    public async Task SaveCurrentChapterAsync()
    {
        await SaveCurrentChapterInternalAsync(isAutoSave: false);
    }

    private async Task SaveCurrentChapterInternalAsync(bool isAutoSave)
    {
        if (SelectedChapter == null) return;

        if (IsChapterBusyWithAi(SelectedChapter))
        {
            var translatingChapter = SelectedChapter;
            try
            {
                await _repository.UpdateChapterTitleAsync(translatingChapter.Id, translatingChapter.Title);
                if (ReferenceEquals(SelectedChapter, translatingChapter))
                {
                    SaveStatusText = isAutoSave
                        ? $"บันทึกชื่อตอนอัตโนมัติ {DateTime.Now:HH:mm:ss}"
                        : $"บันทึกชื่อตอนแล้ว {DateTime.Now:HH:mm:ss}";
                    SaveStateColor = "#4CC38A";
                }
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(SelectedChapter, translatingChapter))
                {
                    SaveStatusText = $"บันทึกชื่อตอนล้มเหลว · {ex.Message}";
                    SaveStateColor = "#E5484D";
                }
            }
            return;
        }

        if (!SelectedChapter.IsContentLoaded) return;

        SelectedChapter.OriginalText = OriginalText;
        SelectedChapter.TranslatedText = TranslatedText;
        SelectedChapter.SummaryText = Summary.SummaryText;
        await SaveChapterSnapshotAsync(SelectedChapter, isAutoSave);
    }

    private async Task SaveChapterSnapshotAsync(Chapter chapter, bool isAutoSave)
    {
        if (!chapter.IsContentLoaded) return;

        bool isCurrent = ReferenceEquals(SelectedChapter, chapter);
        if (isCurrent)
        {
            SaveStatusText = "กำลังบันทึก";
            SaveStateColor = "#F59E0B";
        }

        try
        {
            chapter.HasOriginalContentSummary = HasTranslatableContent(chapter);
            chapter.HasTranslatedContentSummary = !string.IsNullOrWhiteSpace(chapter.TranslatedText);
            chapter.HasSummaryContentSummary = !string.IsNullOrWhiteSpace(chapter.SummaryText);
            await _repository.UpdateChapterAsync(chapter);

            if (ReferenceEquals(SelectedChapter, chapter))
            {
                SaveStatusText = isAutoSave
                    ? $"บันทึกอัตโนมัติ {DateTime.Now:HH:mm:ss}"
                    : $"บันทึกแล้ว {DateTime.Now:HH:mm:ss}";
                SaveStateColor = "#4CC38A";
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(SelectedChapter, chapter))
            {
                SaveStatusText = $"บันทึกล้มเหลว · {ex.Message}";
                SaveStateColor = "#E5484D";
            }
        }
    }

    [RelayCommand]
    public async Task ImportTxtFilesAsync()
    {
        if (IsAnyAiBusy)
        {
            SaveStatusText = "กรุณาหยุดการทำงานของ AI ก่อนนำเข้าไฟล์";
            return;
        }
        var targetStory = SelectedStory;
        if (targetStory == null || RequestOpenFilesDialog == null) return;

        try
        {
            var files = await RequestOpenFilesDialog("เลือกไฟล์ .txt ต้นฉบับ");
            if (files == null || files.Length == 0 || IsAnyAiBusy || !ReferenceEquals(SelectedStory, targetStory)) return;

            var sortedFiles = files
                .OrderBy(f => System.Text.RegularExpressions.Regex.Replace(System.IO.Path.GetFileName(f), @"\d+", m => m.Value.PadLeft(10, '0')))
                .ToList();

            Chapter? firstImported = null;
            int startIndex = 0;

            if (Chapters.Count == 1)
            {
                await EnsureChapterContentLoadedAsync(Chapters[0]);
                if (!ReferenceEquals(SelectedStory, targetStory)) return;
            }

            if (Chapters.Count == 1 &&
                (string.IsNullOrWhiteSpace(Chapters[0].OriginalText) || Chapters[0].OriginalText.Trim() == DefaultPlaceholderText) &&
                string.IsNullOrWhiteSpace(Chapters[0].TranslatedText))
            {
                if (SelectedChapter != null && !ReferenceEquals(SelectedChapter, Chapters[0]))
                {
                    await FlushPendingSaveAsync();
                }
                else
                {
                    _autoSaveTimer.Stop();
                }
                var starter = Chapters[0];
                var importedFirst = await TextExportImportService.ImportChapterFromFileAsync(sortedFiles[0], targetStory.Id, starter.Ordinal, targetStory.Title);
                if (!ReferenceEquals(SelectedStory, targetStory)) return;

                starter.Title = importedFirst.Title;
                starter.OriginalText = importedFirst.OriginalText;
                starter.Status = ChapterStatus.NotTranslated;
                starter.IsContentLoaded = true;
                starter.HasOriginalContentSummary = HasTranslatableContent(starter);
                await _repository.UpdateChapterAsync(starter);
                if (ReferenceEquals(SelectedChapter, starter))
                {
                    _isLoadingChapter = true;
                    try
                    {
                        ChapterTitleEdit = starter.Title;
                        OriginalText = starter.OriginalText;
                        UpdateChapterStatusDisplay(starter.Status);
                        UpdateWordAndParagraphCounts(OriginalText);
                        if (Editor.IsParagraphMode)
                        {
                            Editor.SyncParagraphPairs(OriginalText, TranslatedText);
                        }
                    }
                    finally
                    {
                        _isLoadingChapter = false;
                    }
                    _ = Editor.RefreshActiveGlossaryAsync(targetStory.Id, OriginalText);
                    UpdateStoryProgress();
                }
                firstImported = starter;
                startIndex = 1;
            }

            int nextOrdinal = Chapters.Count > 0 ? Chapters.Max(c => c.Ordinal) + 1 : 1;
            var newChapters = new List<Chapter>(Math.Max(0, sortedFiles.Count - startIndex));
            for (int i = startIndex; i < sortedFiles.Count; i++)
            {
                var chap = await TextExportImportService.ImportChapterFromFileAsync(sortedFiles[i], targetStory.Id, nextOrdinal++, targetStory.Title);
                chap.IsContentLoaded = true;
                chap.HasOriginalContentSummary = HasTranslatableContent(chap);
                newChapters.Add(chap);
            }

            if (!ReferenceEquals(SelectedStory, targetStory)) return;

            if (newChapters.Count > 0)
            {
                await _repository.InsertChaptersBatchAsync(newChapters);
                if (!ReferenceEquals(SelectedStory, targetStory)) return;

                var combined = Chapters.Concat(newChapters).ToList();
                StoryList.Chapters.ReplaceAll(combined);
                firstImported ??= newChapters[0];
            }

            RefreshFilteredChapters();
            if (firstImported != null)
            {
                SelectedChapter = firstImported;
            }
            UpdateReadingChapterPosition();
            SaveStatusText = $"นำเข้าแล้ว {sortedFiles.Count} ตอน";
        }
        catch (Exception ex)
        {
            SaveStatusText = $"นำเข้าไฟล์ไม่สำเร็จ · {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task ImportFromUrlAsync()
    {
        if (SelectedStory == null || IsImportingFromWeb) return;
        if (RequestWebImportDialog == null && RequestPromptDialog == null) return;

        var targetStory = SelectedStory;

        WebMultiImportOptions? options = null;
        if (RequestWebImportDialog != null)
        {
            options = await RequestWebImportDialog();
        }
        else if (RequestPromptDialog != null)
        {
            string? url = await RequestPromptDialog("นำเข้าจาก URL (Reader Mode)", "วางลิงก์หน้าเว็บนิยาย (http:// หรือ https://):");
            if (!string.IsNullOrWhiteSpace(url))
            {
                options = new WebMultiImportOptions(url, WebImportRangeMode.ByCount, 1);
            }
        }

        if (options == null || string.IsNullOrWhiteSpace(options.Url)) return;

        _webImportCts?.Cancel();
        _webImportCts?.Dispose();
        _webImportCts = new CancellationTokenSource();
        var ct = _webImportCts.Token;

        int importedCount = 0;
        string lastImportedTitle = string.Empty;
        IsImportingFromWeb = true;
        if (!IsTranslating)
        {
            IsTranslatingIndeterminate = options.EffectiveCount <= 1;
            TranslationProgressPercentage = 0;
            HasError = false;
            LastErrorDetails = string.Empty;
            ProgressText = "กำลังเตรียมดึงเนื้อหาจากเว็บ...";
        }
        SaveStatusText = "กำลังดึงเนื้อหาจากเว็บ...";

        try
        {
            await WebChapterImportService.FetchChaptersBatchAsync(
                options,
                async (result, current, total) =>
                {
                    importedCount = current;
                    lastImportedTitle = result.Title;
                    await ImportWebChapterInternalAsync(
                        result,
                        selectChapter: current == 1 && !IsTranslating && !IsFocusMode,
                        targetStory);
                    SaveStatusText = $"กำลังนำเข้าจากเว็บ ({current}/{total}): {result.Title}";
                    if (!IsTranslating)
                    {
                        TranslationProgressPercentage = total > 0 ? Math.Round(current * 100.0 / total) : 0;
                        ProgressText = $"กำลังนำเข้าจากเว็บ ({current}/{total}): {result.Title}";
                    }
                },
                ct);

            if (!IsTranslating)
            {
                ProgressText = string.Empty;
            }

            if (options.EffectiveCount > 1 && importedCount < options.EffectiveCount)
            {
                SaveStatusText = $"นำเข้าได้ {importedCount}/{options.EffectiveCount} ตอน (ไม่พบลิงก์ตอนถัดไปในหน้าเว็บนี้)";
            }
            else if (importedCount <= 1)
            {
                string title = string.IsNullOrWhiteSpace(lastImportedTitle)
                    ? SelectedChapter?.Title ?? "ตอนจากเว็บ"
                    : lastImportedTitle;
                SaveStatusText = $"นำเข้า \"{title}\" เรียบร้อย";
            }
            else
            {
                SaveStatusText = $"นำเข้าจากเว็บแล้ว {importedCount} ตอน";
            }
        }
        catch (OperationCanceledException)
        {
            if (!IsTranslating)
            {
                ProgressText = string.Empty;
            }
            SaveStatusText = $"หยุดการนำเข้าแล้ว (บันทึกไว้ {importedCount} ตอน)";
        }
        catch (Exception ex) when (importedCount == 0
                                   && ex is HttpRequestException or TimeoutException or InvalidOperationException
                                   && (RequestOpenBrowserMultiImport != null || RequestOpenBrowserImport != null))
        {
            // เว็บบล็อก HttpClient หรือโหลดด้วย JS — สลับไปเปิดเบราว์เซอร์ WebView ให้อัตโนมัติ
            if (!IsTranslating)
            {
                ProgressText = string.Empty;
            }
            SaveStatusText = "เว็บอาจป้องกันบอท กำลังเปิดเบราว์เซอร์...";
            if (RequestOpenBrowserMultiImport != null)
            {
                await RequestOpenBrowserMultiImport(options);
            }
            else if (RequestOpenBrowserImport != null)
            {
                await RequestOpenBrowserImport(options.Url);
            }
        }
        catch (Exception ex)
        {
            if (!IsTranslating)
            {
                ProgressText = string.Empty;
            }
            if (importedCount > 0)
            {
                SaveStatusText = $"นำเข้าได้ {importedCount}/{options.EffectiveCount} ตอน (หยุดที่: {ex.Message})";
            }
            else
            {
                SaveStatusText = "นำเข้าจาก URL ไม่สำเร็จ";
                RequestShowErrorDialog?.Invoke(ex.Message);
            }
        }
        finally
        {
            IsImportingFromWeb = false;
            if (!IsTranslating)
            {
                IsTranslatingIndeterminate = false;
            }
            _webImportCts?.Dispose();
            _webImportCts = null;
        }
    }

    [RelayCommand]
    public async Task OpenBrowserImportAsync()
    {
        if (SelectedStory == null || RequestOpenBrowserImport == null) return;
        await RequestOpenBrowserImport(null);
    }

    public Task ImportWebChapterAsync(WebChapterResult result, Story? targetStory = null)
        => ImportWebChapterInternalAsync(result, selectChapter: !IsTranslating && !IsFocusMode, targetStory);

    private async Task ImportWebChapterInternalAsync(WebChapterResult result, bool selectChapter, Story? targetStory = null)
    {
        var story = targetStory != null
            ? Stories.FirstOrDefault(s => s.Id == targetStory.Id)
            : SelectedStory;
        if (story == null || !Stories.Contains(story)) return;

        string sourceForNaming = !string.IsNullOrWhiteSpace(result.RawTitle) ? result.RawTitle : result.Title;

        if (!ReferenceEquals(SelectedStory, story))
        {
            int nextOrd = await _repository.GetMaxChapterOrdinalAsync(story.Id) + 1;
            string bgTitle = SmartChapterNaming.ResolveTitle(sourceForNaming, result.Content, nextOrd, story.Title, result.SourceUrl);
            var bgChap = new Chapter
            {
                StoryId = story.Id,
                Ordinal = nextOrd,
                Title = bgTitle,
                OriginalText = result.Content,
                TranslatedText = string.Empty,
                Status = ChapterStatus.NotTranslated,
                IsContentLoaded = true
            };
            bgChap.HasOriginalContentSummary = HasTranslatableContent(bgChap);
            await _repository.InsertChapterAsync(bgChap);
            SaveStatusText = $"นำเข้า \"{bgChap.Title}\" เข้าเรื่อง \"{story.Title}\" แล้ว";
            return;
        }

        if (!IsTranslating &&
            SelectedChapter != null &&
            SelectedChapter.IsContentLoaded &&
            !IsChapterTranslating(SelectedChapter) &&
            (string.IsNullOrWhiteSpace(OriginalText) || OriginalText.Trim() == DefaultPlaceholderText) &&
            string.IsNullOrWhiteSpace(TranslatedText) &&
            string.IsNullOrWhiteSpace(SelectedChapter.TranslatedText))
        {
            _autoSaveTimer.Stop();
            string cleanTitle = SmartChapterNaming.ResolveTitle(
                sourceForNaming,
                result.Content,
                SelectedChapter.Ordinal,
                story.Title,
                result.SourceUrl);
            _isLoadingChapter = true;
            try
            {
                SelectedChapter.Title = cleanTitle;
                SelectedChapter.OriginalText = result.Content;
                SelectedChapter.Status = ChapterStatus.NotTranslated;
                SelectedChapter.HasOriginalContentSummary = HasTranslatableContent(SelectedChapter);
                ChapterTitleEdit = cleanTitle;
                OriginalText = result.Content;
                UpdateChapterStatusDisplay(SelectedChapter.Status);
                UpdateWordAndParagraphCounts(OriginalText);
                UpdateStoryProgress();
                if (Editor.IsParagraphMode)
                {
                    Editor.SyncParagraphPairs(OriginalText, TranslatedText);
                }
            }
            finally
            {
                _isLoadingChapter = false;
            }
            _ = Editor.RefreshActiveGlossaryAsync(story.Id, OriginalText);
            await SaveCurrentChapterInternalAsync(isAutoSave: false);
            SaveStatusText = $"ดึงเนื้อหา \"{SelectedChapter.Title}\" เรียบร้อย";
        }
        else
        {
            int nextOrdinal = Chapters.Count > 0 ? Chapters.Max(c => c.Ordinal) + 1 : 1;
            string cleanTitle = SmartChapterNaming.ResolveTitle(
                sourceForNaming,
                result.Content,
                nextOrdinal,
                story.Title,
                result.SourceUrl);
            var chap = new Chapter
            {
                StoryId = story.Id,
                Ordinal = nextOrdinal,
                Title = cleanTitle,
                OriginalText = result.Content,
                TranslatedText = string.Empty,
                Status = ChapterStatus.NotTranslated,
                IsContentLoaded = true
            };
            chap.HasOriginalContentSummary = HasTranslatableContent(chap);
            chap.Id = await _repository.InsertChapterAsync(chap);
            Chapters.Add(chap);
            if (StoryList.MatchesCurrentFilter(chap))
            {
                FilteredChapters.Add(chap);
            }
            UpdateStoryProgress();
            if (selectChapter)
            {
                SelectedChapter = chap;
            }
            SaveStatusText = $"นำเข้า \"{chap.Title}\" จากเว็บแล้ว";
        }
    }

    [RelayCommand]
    public async Task ExportCurrentChapterAsync()
    {
        if (SelectedChapter == null || RequestSaveFileDialog == null) return;
        var chapter = SelectedChapter;
        try
        {
            await FlushPendingSaveAsync();
            await EnsureChapterContentLoadedAsync(chapter);
            string? path = await RequestSaveFileDialog($"{SanitizeFileName(chapter.Title)}.txt");
            if (string.IsNullOrEmpty(path)) return;

            await TextExportImportService.ExportChapterAsync(path, chapter);
            SaveStatusText = "ส่งออกตอนนี้แล้ว";
        }
        catch (Exception ex)
        {
            SaveStatusText = $"ส่งออกตอนล้มเหลว · {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task ExportStoryAsync()
    {
        var story = SelectedStory;
        if (story == null || RequestSaveFileDialog == null) return;
        try
        {
            await FlushPendingSaveAsync();
            string? path = await RequestSaveFileDialog($"{SanitizeFileName(story.Title)}.txt");
            if (string.IsNullOrEmpty(path)) return;

            var fullChapters = await _repository.GetChaptersByStoryAsync(story.Id);
            await TextExportImportService.ExportStorySingleFileAsync(path, story, fullChapters);
            SaveStatusText = "ส่งออกทั้งเรื่องแล้ว";
        }
        catch (Exception ex)
        {
            SaveStatusText = $"ส่งออกทั้งเรื่องล้มเหลว · {ex.Message}";
        }
    }

    private string SanitizeFileName(string name)
    {
        char[] invalid = System.IO.Path.GetInvalidFileNameChars();
        string cleaned = string.Concat((name ?? string.Empty).Select(c => invalid.Contains(c) ? '_' : c)).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "novel" : cleaned;
    }

    [RelayCommand]
    public async Task ExportMobileHtmlAsync()
    {
        var story = SelectedStory;
        if (story == null || RequestSaveFileDialog == null) return;

        try
        {
            ExportContentMode? mode = RequestExportContentModeDialog != null
                ? await RequestExportContentModeDialog("เว็บอ่านบนมือถือ (.html)")
                : ExportContentMode.TranslatedOnly;
            if (!mode.HasValue) return;

            await FlushPendingSaveAsync();
            string? path = await RequestSaveFileDialog($"{SanitizeFileName(story.Title)}.html");
            if (string.IsNullOrEmpty(path)) return;

            var fullChapters = await _repository.GetChaptersByStoryAsync(story.Id);
            await MobileExportService.ExportHtmlAsync(path, story, fullChapters, mode.Value, preferredFontFamily: EditorFontFamily);
            SaveStatusText = "ส่งออกไฟล์เว็บ (.html) สำหรับมือถือแล้ว";
        }
        catch (Exception ex)
        {
            SaveStatusText = $"ส่งออก HTML ล้มเหลว · {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task ExportEpubAsync()
    {
        var story = SelectedStory;
        if (story == null || RequestSaveFileDialog == null) return;

        try
        {
            ExportContentMode? mode = RequestExportContentModeDialog != null
                ? await RequestExportContentModeDialog("อีบุ๊ก (.epub)")
                : ExportContentMode.TranslatedOnly;
            if (!mode.HasValue) return;

            await FlushPendingSaveAsync();
            string? path = await RequestSaveFileDialog($"{SanitizeFileName(story.Title)}.epub");
            if (string.IsNullOrEmpty(path)) return;

            var fullChapters = await _repository.GetChaptersByStoryAsync(story.Id);
            await MobileExportService.ExportEpubAsync(path, story, fullChapters, mode.Value);
            SaveStatusText = "ส่งออกไฟล์อีบุ๊ก (.epub) แล้ว";
        }
        catch (Exception ex)
        {
            SaveStatusText = $"ส่งออก EPUB ล้มเหลว · {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task ToggleWifiServerAsync()
    {
        try
        {
            if (_wifiServer is { IsRunning: true } && RequestShowWifiServerDialog == null)
            {
                StopWifiServer();
                return;
            }

            if (_wifiServer == null || !_wifiServer.IsRunning)
            {
                await FlushPendingSaveAsync();
                _wifiServer?.Dispose();
                _wifiServer = new LocalWifiServer(
                    _repository,
                    () =>
                    {
                        long id = Interlocked.Read(ref _wifiPreferredStoryId);
                        return id > 0 ? id : null;
                    },
                    getPreferredFontFamily: () => _wifiPreferredFontFamily);
                _wifiServer.Start();
                OnPropertyChanged(nameof(IsWifiServerRunning));
                OnPropertyChanged(nameof(WifiServerMenuText));
                SaveStatusText = $"เปิดเซิร์ฟเวอร์อ่านบนมือถือแล้ว: {_wifiServer.LanUrl}";
            }

            if (RequestShowWifiServerDialog != null && _wifiServer != null)
            {
                await RequestShowWifiServerDialog(_wifiServer);
            }
        }
        catch (Exception ex)
        {
            SaveStatusText = $"เปิดเซิร์ฟเวอร์ Wi-Fi ล้มเหลว · {ex.Message}";
        }
    }

    public void StopWifiServer()
    {
        if (_wifiServer == null) return;
        _wifiServer.Stop();
        _wifiServer.Dispose();
        _wifiServer = null;
        OnPropertyChanged(nameof(IsWifiServerRunning));
        OnPropertyChanged(nameof(WifiServerMenuText));
        SaveStatusText = "ปิดเซิร์ฟเวอร์อ่านบนมือถือแล้ว";
    }

    // ================= เปิดหน้าต่างเสริม =================

    [RelayCommand]
    public async Task OpenSettingsAsync()
    {
        if (RequestOpenSettings != null)
        {
            await RequestOpenSettings();
        }
    }

    [RelayCommand]
    public async Task OpenGlossaryAsync()
    {
        if (SelectedStory != null && RequestOpenGlossary != null)
        {
            await RequestOpenGlossary(SelectedStory);
        }
    }

    [RelayCommand]
    public async Task AddSelectedToGlossaryAsync()
    {
        if (SelectedStory == null) return;
        if (RequestAddSelectedOrOpenGlossary != null)
        {
            await RequestAddSelectedOrOpenGlossary();
        }
        else
        {
            await OpenGlossaryAsync();
        }
    }

    [RelayCommand]
    public void DismissAutoGlossaryNotification() => HasAutoGlossaryNotification = false;

    [RelayCommand]
    public async Task OpenGlossaryFromNotificationAsync()
    {
        HasAutoGlossaryNotification = false;
        if (SelectedStory != null && RequestOpenGlossary != null)
        {
            await RequestOpenGlossary(SelectedStory);
        }
    }

    public async Task<IReadOnlyList<GlossaryEntry>> AutoExtractAndSaveGlossaryAsync(
        Story story,
        Chapter chapter,
        CancellationToken cancellationToken = default,
        ILlmClient? llmClientOverride = null,
        AppSettings? settingsOverride = null)
    {
        if (string.IsNullOrWhiteSpace(chapter.OriginalText) || string.IsNullOrWhiteSpace(chapter.TranslatedText))
        {
            return Array.Empty<GlossaryEntry>();
        }

        long? initialSelectedStoryId = SelectedStory?.Id;
        var effectiveSettings = settingsOverride ?? _settings;
        ILlmClient llm = llmClientOverride ?? CreateLlmClient(effectiveSettings);
        var extractor = new GlossaryExtractor(llm, effectiveSettings);

        var existingGlossary = await _repository.GetGlossaryByStoryAsync(story.Id);
        var extracted = await extractor.ExtractNewTermsAsync(
            chapter.OriginalText,
            chapter.TranslatedText,
            existingGlossary,
            cancellationToken);

        if (extracted.Count == 0)
        {
            return Array.Empty<GlossaryEntry>();
        }

        var entries = extracted.Select(t => new GlossaryEntry
        {
            StoryId = story.Id,
            SourceTerm = t.SourceTerm.Trim(),
            TargetTerm = t.TargetTerm.Trim(),
            Category = t.Category,
            Notes = t.Notes.Trim()
        }).ToList();

        var inserted = await _repository.BulkInsertUniqueGlossaryEntriesAsync(entries);
        if (inserted.Count == 0)
        {
            return Array.Empty<GlossaryEntry>();
        }

        if (SelectedStory?.Id == story.Id)
        {
            await Editor.RefreshActiveGlossaryAsync(story.Id, OriginalText);
        }

        bool switchedAway = initialSelectedStoryId.HasValue
            ? SelectedStory?.Id != story.Id
            : (SelectedStory != null && SelectedStory.Id != story.Id);

        if (!cancellationToken.IsCancellationRequested && !switchedAway)
        {
            string preview = string.Join(", ", inserted.Take(4).Select(e => $"{e.SourceTerm} → {e.TargetTerm}"));
            if (inserted.Count > 4)
            {
                preview += $" และอีก {inserted.Count - 4} คำ";
            }
            AutoGlossaryNotificationText = $"เพิ่มชื่อเฉพาะเข้า Glossary อัตโนมัติ {inserted.Count} คำ: {preview}";
            HasAutoGlossaryNotification = true;
        }

        return inserted;
    }

    [RelayCommand]
    public async Task ScanNewTermsAsync()
    {
        if (SelectedStory == null || SelectedChapter == null || IsTranslating) return;
        if (string.IsNullOrWhiteSpace(OriginalText))
        {
            SaveStatusText = "ไม่มีข้อความต้นฉบับสำหรับสแกน";
            return;
        }
        if (string.IsNullOrWhiteSpace(TranslatedText))
        {
            SaveStatusText = "กรุณาแปลเนื้อหาก่อนสแกนหาชื่อเฉพาะ";
            return;
        }

        var task = ScanNewTermsCoreAsync();
        _activeTranslationTask = task;
        try
        {
            await task;
        }
        finally
        {
            if (ReferenceEquals(_activeTranslationTask, task))
            {
                _activeTranslationTask = null;
            }
        }
    }

    private async Task ScanNewTermsCoreAsync()
    {
        if (SelectedStory == null || SelectedChapter == null) return;
        var story = SelectedStory;
        var chapter = SelectedChapter;

        CancelBackgroundGlossaryScan();
        IsTranslating = true;
        IsTranslatingIndeterminate = true;
        MarkChapterTranslating(chapter, true);
        HasError = false;
        LastErrorDetails = string.Empty;
        ProgressText = "กำลังสแกนและบันทึกชื่อเฉพาะใหม่ด้วย AI...";
        CancellationTokenSource? localCts = null;

        try
        {
            var runSettings = _settings.Clone();
            chapter.OriginalText = OriginalText;
            chapter.TranslatedText = TranslatedText;

            localCts = new CancellationTokenSource();
            var prevCts = Interlocked.Exchange(ref _translationCts, localCts);
            if (prevCts != null)
            {
                try { prevCts.Cancel(); } catch (ObjectDisposedException) { }
                prevCts.Dispose();
            }
            var ct = localCts.Token;

            var added = await AutoExtractAndSaveGlossaryAsync(story, chapter, ct, settingsOverride: runSettings);
            if (added.Count == 0)
            {
                ProgressText = "ไม่พบชื่อเฉพาะใหม่ในตอนนี้";
                SaveStatusText = "ไม่พบชื่อเฉพาะใหม่ในตอนนี้";
            }
            else
            {
                ProgressText = $"สแกนเสร็จสิ้น · เพิ่มเข้า Glossary {added.Count} คำ";
                SaveStatusText = $"เพิ่ม {added.Count} คำเข้า Glossary แล้ว";
            }
        }
        catch (OperationCanceledException)
        {
            ProgressText = "ยกเลิกการสแกนคำศัพท์แล้ว";
        }
        catch (Exception ex)
        {
            HasError = true;
            LastErrorDetails = ex.ToString();
            string firstLine = ex.Message.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? ex.Message;
            ProgressText = $"สแกนศัพท์ไม่สำเร็จ · {firstLine}";
        }
        finally
        {
            MarkChapterTranslating(chapter, false);
            IsTranslating = false;
            IsTranslatingIndeterminate = false;
            if (localCts != null)
            {
                Interlocked.CompareExchange(ref _translationCts, null, localCts);
                localCts.Dispose();
            }
        }
    }

    [RelayCommand]
    public async Task OpenSearchReplaceAsync()
    {
        if (IsAnyAiBusy)
        {
            SaveStatusText = "กรุณาหยุดการทำงานของ AI ก่อนค้นหาและแทนที่";
            return;
        }
        var story = SelectedStory;
        if (story == null || RequestOpenSearchReplace == null) return;

        try
        {
            if (SelectedChapter != null)
            {
                await EnsureChapterContentLoadedAsync(SelectedChapter);
                await FlushPendingSaveAsync();
            }

            bool didReplace = await RequestOpenSearchReplace(story, SelectedChapter);
            if (!didReplace || !ReferenceEquals(SelectedStory, story)) return;

            var freshSummaries = await _repository.GetChapterSummariesByStoryAsync(story.Id, DefaultPlaceholderText);
            var freshMap = freshSummaries.ToDictionary(c => c.Id);
            foreach (var ch in Chapters)
            {
                if (freshMap.TryGetValue(ch.Id, out var fresh))
                {
                    ch.Status = fresh.Status;
                    ch.UpdatedAt = fresh.UpdatedAt;
                    ch.HasOriginalContentSummary = fresh.HasOriginalContentSummary;
                    ch.HasTranslatedContentSummary = fresh.HasTranslatedContentSummary;
                    if (!ReferenceEquals(SelectedChapter, ch) && ch.IsContentLoaded)
                    {
                        ch.OriginalText = string.Empty;
                        ch.TranslatedText = string.Empty;
                        ch.IsContentLoaded = false;
                    }
                }
            }

            if (SelectedChapter != null)
            {
                var current = SelectedChapter;
                var refreshed = await _repository.GetChapterByIdAsync(current.Id);
                if (refreshed != null && ReferenceEquals(SelectedChapter, current))
                {
                    current.OriginalText = refreshed.OriginalText ?? string.Empty;
                    current.TranslatedText = refreshed.TranslatedText ?? string.Empty;
                    current.Status = refreshed.Status;
                    current.UpdatedAt = refreshed.UpdatedAt;
                    current.IsContentLoaded = true;
                    current.HasOriginalContentSummary = HasTranslatableContent(current);
                    current.HasTranslatedContentSummary = !string.IsNullOrWhiteSpace(current.TranslatedText);

                    _isLoadingChapter = true;
                    try
                    {
                        TranslatedText = current.TranslatedText;
                        TranslatedWordCount = Chunker.EstimateWordCount(TranslatedText);
                        UpdateChapterStatusDisplay(refreshed.Status);
                        if (Editor.IsParagraphMode)
                        {
                            Editor.SyncParagraphPairs(OriginalText, TranslatedText);
                        }
                    }
                    finally
                    {
                        _isLoadingChapter = false;
                    }
                }
            }
            RefreshFilteredChapters();
            UpdateReadingChapterPosition();
        }
        catch (Exception ex)
        {
            SaveStatusText = $"ค้นหาและแทนที่ไม่สำเร็จ · {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task BackupDatabaseAsync()
    {
        if (RequestSaveFileDialog == null) return;
        try
        {
            string? path = await RequestSaveFileDialog($"novels_backup_{DateTime.Now:yyyyMMdd_HHmm}.db");
            if (string.IsNullOrEmpty(path)) return;

            await FlushPendingSaveAsync();
            await _database.BackupToAsync(path);
            SaveStatusText = "สำรองฐานข้อมูลแล้ว";
        }
        catch (Exception ex)
        {
            SaveStatusText = $"สำรองฐานข้อมูลล้มเหลว · {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task RestoreDatabaseAsync()
    {
        if (IsAnyAiBusy)
        {
            SaveStatusText = "กรุณาหยุดการทำงานของ AI ก่อนกู้คืนฐานข้อมูล";
            return;
        }
        if (RequestOpenFilesDialog == null || RequestConfirmDialog == null) return;

        try
        {
            var files = await RequestOpenFilesDialog("เลือกไฟล์ .db เพื่อกู้คืนฐานข้อมูล");
            if (files == null || files.Length == 0 || IsAnyAiBusy) return;

            bool ok = await RequestConfirmDialog("การกู้คืนจะเขียนทับข้อมูลปัจจุบันทั้งหมด คุณต้องการดำเนินการต่อหรือไม่?");
            if (!ok || IsAnyAiBusy) return;

            _autoSaveTimer.Stop();
            CancelPendingFilterDebounce();
            CancelPendingWordCountDebounce();
            CancelBackgroundGlossaryScan();
            try { _summaryCts?.Cancel(); } catch (ObjectDisposedException) { }
            try { _webImportCts?.Cancel(); } catch (ObjectDisposedException) { }
            StopWifiServer();
            _lastDeletedChapters.Clear();
            OnPropertyChanged(nameof(CanUndoDeleteChapter));
            OnPropertyChanged(nameof(UndoDeleteButtonText));
            Editor.ClearChapterState();

            await _database.RestoreFromAsync(files[0]);
            await LoadInitialDataAsync();
            SaveStatusText = "กู้คืนฐานข้อมูลแล้ว";
        }
        catch (Exception ex)
        {
            SaveStatusText = $"กู้คืนฐานข้อมูลล้มเหลว · {ex.Message}";
        }
    }
}
