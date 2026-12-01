using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovelTranslator.Core.Glossary;
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Settings;
using NovelTranslator.Core.Summary;
using NovelTranslator.Core.Translation;

namespace NovelTranslator.App.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly string? _customFontsDirectory;
    private bool _isInitializing;
    private bool _isSanitizingApiKey;
    private CancellationTokenSource? _modelsCts;

    [ObservableProperty]
    private int _backendIndex; // 0: Ollama, 1: LM Studio, 2: Custom

    [ObservableProperty]
    private string _baseUrl = string.Empty;

    [ObservableProperty]
    private string _apiKey = string.Empty;

    [ObservableProperty]
    private string _apiKeyErrorMessage = string.Empty;

    [ObservableProperty]
    private string _apiKeyInfoMessage = string.Empty;

    public bool HasApiKeyError => !string.IsNullOrWhiteSpace(ApiKeyErrorMessage);
    public bool HasApiKeyInfo => !string.IsNullOrWhiteSpace(ApiKeyInfoMessage);

    partial void OnApiKeyErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasApiKeyError));
    partial void OnApiKeyInfoMessageChanged(string value) => OnPropertyChanged(nameof(HasApiKeyInfo));

    partial void OnApiKeyChanged(string value)
    {
        if (_isSanitizingApiKey) return;

        string sanitized = AppSettings.SanitizeApiKey(value, out bool removedInvisible, out bool hasUnsupported);
        if (!string.Equals(sanitized, value, StringComparison.Ordinal))
        {
            _isSanitizingApiKey = true;
            ApiKey = sanitized;
            _isSanitizingApiKey = false;
        }

        if (_isInitializing)
        {
            ApiKeyErrorMessage = hasUnsupported
                ? "API Key มีอักขระที่ไม่รองรับ (ต้องเป็นตัวอักษรภาษาอังกฤษ/ASCII เท่านั้น) กรุณาตรวจสอบอีกครั้ง"
                : string.Empty;
            ApiKeyInfoMessage = string.Empty;
            return;
        }

        if (hasUnsupported)
        {
            ApiKeyErrorMessage = "API Key มีอักขระที่ไม่รองรับ (เช่น ภาษาไทยหรืออักขระพิเศษนอก ASCII) กรุณาตรวจสอบก่อนใช้งาน";
            ApiKeyInfoMessage = string.Empty;
        }
        else if (removedInvisible)
        {
            ApiKeyErrorMessage = string.Empty;
            ApiKeyInfoMessage = "ระบบตัดช่องว่างและอักขระซ่อนเร้นออกจาก API Key อัตโนมัติแล้ว";
        }
        else
        {
            ApiKeyErrorMessage = string.Empty;
            ApiKeyInfoMessage = string.Empty;
        }
    }

    [ObservableProperty]
    private string _modelName = string.Empty;

    [ObservableProperty]
    private float _temperature = 0.3f;

    [ObservableProperty]
    private float _topP = 1.0f;

    [ObservableProperty]
    private int _maxTokens = 0;

    [ObservableProperty]
    private float _frequencyPenalty = 0.0f;

    [ObservableProperty]
    private int _requestTimeoutSeconds = 300;

    [ObservableProperty]
    private int _maxChunkWords = 600;

    [ObservableProperty]
    private int _maxParallelChapters = 1;

    [ObservableProperty]
    private int _contextParagraphCount = 2;

    [ObservableProperty]
    private string _customSystemPrompt = string.Empty;

    [ObservableProperty]
    private string _customPolishSystemPrompt = string.Empty;

    [ObservableProperty]
    private string _customGlossaryPrompt = string.Empty;

    [ObservableProperty]
    private bool _enableCrossChapterContext = true;

    [ObservableProperty]
    private bool _enableLookAheadContext = true;

    [ObservableProperty]
    private int _povModeIndex;

    [ObservableProperty]
    private bool _stripThinkTags = true;

    [ObservableProperty]
    private int _maxEnglishRatioPercent = 25;

    [ObservableProperty]
    private int _maxRetryAttempts = 1;

    [ObservableProperty]
    private string _customStripPrefixes = string.Empty;

    [ObservableProperty]
    private int _glossaryScanMaxWords = 1500;

    [ObservableProperty]
    private string _glossaryModelName = string.Empty;

    [ObservableProperty]
    private string _summaryModelName = string.Empty;

    [ObservableProperty]
    private string _customSummaryPrompt = string.Empty;

    [ObservableProperty]
    private bool _enableAutoGlossaryScan = true;

    [ObservableProperty]
    private bool _enablePolishMode;

    [ObservableProperty]
    private string _polishModelName = string.Empty;

    [ObservableProperty]
    private int _reasoningEffortIndex;

    [ObservableProperty]
    private int _polishReasoningEffortIndex = (int)ReasoningEffortMode.Auto;

    // หมวดการตั้งค่าหลัก (0: AI, 1: Prompts & Pipeline, 2: Shortkeys, 3: System)
    [ObservableProperty]
    private int _selectedCategoryIndex;

    public bool IsAiCategorySelected => SelectedCategoryIndex == 0;
    public bool IsPipelineCategorySelected => SelectedCategoryIndex == 1;
    public bool IsShortkeysCategorySelected => SelectedCategoryIndex == 2;
    public bool IsSystemCategorySelected => SelectedCategoryIndex == 3;

    partial void OnSelectedCategoryIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsAiCategorySelected));
        OnPropertyChanged(nameof(IsPipelineCategorySelected));
        OnPropertyChanged(nameof(IsShortkeysCategorySelected));
        OnPropertyChanged(nameof(IsSystemCategorySelected));
    }

    // หมวด Shortkeys
    [ObservableProperty] private string _translateKey = "Ctrl+Enter";
    [ObservableProperty] private string _translateAllKey = "Ctrl+Shift+Enter";
    [ObservableProperty] private string _searchReplaceKey = "Ctrl+F";
    [ObservableProperty] private string _saveKey = "Ctrl+S";
    [ObservableProperty] private string _fullScreenKey = "F11";
    [ObservableProperty] private string _focusModeKey = "F10";
    [ObservableProperty] private string _prevChapterKey = "Alt+Left";
    [ObservableProperty] private string _nextChapterKey = "Alt+Right";
    [ObservableProperty] private string _toggleSidebarKey = "Ctrl+B";
    [ObservableProperty] private string _addToGlossaryKey = "Ctrl+G";

    [ObservableProperty] private string? _recordingAction;

    partial void OnRecordingActionChanged(string? value)
    {
        OnPropertyChanged(nameof(TranslateKeyDisplay));
        OnPropertyChanged(nameof(TranslateAllKeyDisplay));
        OnPropertyChanged(nameof(SearchReplaceKeyDisplay));
        OnPropertyChanged(nameof(SaveKeyDisplay));
        OnPropertyChanged(nameof(FullScreenKeyDisplay));
        OnPropertyChanged(nameof(FocusModeKeyDisplay));
        OnPropertyChanged(nameof(PrevChapterKeyDisplay));
        OnPropertyChanged(nameof(NextChapterKeyDisplay));
        OnPropertyChanged(nameof(ToggleSidebarKeyDisplay));
        OnPropertyChanged(nameof(AddToGlossaryKeyDisplay));
        OnPropertyChanged(nameof(IsRecording));
        OnPropertyChanged(nameof(RecordingPromptText));
    }

    public bool IsRecording => !string.IsNullOrEmpty(RecordingAction);
    public string RecordingPromptText => IsRecording ? "กำลังบันทึกปุ่มลัด... กรุณากดปุ่มบนคีย์บอร์ดที่ต้องการ (หรือกด Esc เพื่อยกเลิก)" : string.Empty;

    public string TranslateKeyDisplay => RecordingAction == nameof(TranslateKey) ? "กดปุ่ม..." : TranslateKey;
    public string TranslateAllKeyDisplay => RecordingAction == nameof(TranslateAllKey) ? "กดปุ่ม..." : TranslateAllKey;
    public string SearchReplaceKeyDisplay => RecordingAction == nameof(SearchReplaceKey) ? "กดปุ่ม..." : SearchReplaceKey;
    public string SaveKeyDisplay => RecordingAction == nameof(SaveKey) ? "กดปุ่ม..." : SaveKey;
    public string FullScreenKeyDisplay => RecordingAction == nameof(FullScreenKey) ? "กดปุ่ม..." : FullScreenKey;
    public string FocusModeKeyDisplay => RecordingAction == nameof(FocusModeKey) ? "กดปุ่ม..." : FocusModeKey;
    public string PrevChapterKeyDisplay => RecordingAction == nameof(PrevChapterKey) ? "กดปุ่ม..." : PrevChapterKey;
    public string NextChapterKeyDisplay => RecordingAction == nameof(NextChapterKey) ? "กดปุ่ม..." : NextChapterKey;
    public string ToggleSidebarKeyDisplay => RecordingAction == nameof(ToggleSidebarKey) ? "กดปุ่ม..." : ToggleSidebarKey;
    public string AddToGlossaryKeyDisplay => RecordingAction == nameof(AddToGlossaryKey) ? "กดปุ่ม..." : AddToGlossaryKey;

    partial void OnTranslateKeyChanged(string value) => OnPropertyChanged(nameof(TranslateKeyDisplay));
    partial void OnTranslateAllKeyChanged(string value) => OnPropertyChanged(nameof(TranslateAllKeyDisplay));
    partial void OnSearchReplaceKeyChanged(string value) => OnPropertyChanged(nameof(SearchReplaceKeyDisplay));
    partial void OnSaveKeyChanged(string value) => OnPropertyChanged(nameof(SaveKeyDisplay));
    partial void OnFullScreenKeyChanged(string value) => OnPropertyChanged(nameof(FullScreenKeyDisplay));
    partial void OnFocusModeKeyChanged(string value) => OnPropertyChanged(nameof(FocusModeKeyDisplay));
    partial void OnPrevChapterKeyChanged(string value) => OnPropertyChanged(nameof(PrevChapterKeyDisplay));
    partial void OnNextChapterKeyChanged(string value) => OnPropertyChanged(nameof(NextChapterKeyDisplay));
    partial void OnToggleSidebarKeyChanged(string value) => OnPropertyChanged(nameof(ToggleSidebarKeyDisplay));
    partial void OnAddToGlossaryKeyChanged(string value) => OnPropertyChanged(nameof(AddToGlossaryKeyDisplay));

    [RelayCommand]
    public void StartRecording(string action)
    {
        RecordingAction = RecordingAction == action ? null : action;
    }

    [RelayCommand]
    public void ResetShortcut(string action)
    {
        var defaults = new ShortkeysSettings();
        switch (action)
        {
            case nameof(TranslateKey): TranslateKey = defaults.TranslateKey; break;
            case nameof(TranslateAllKey): TranslateAllKey = defaults.TranslateAllKey; break;
            case nameof(SearchReplaceKey): SearchReplaceKey = defaults.SearchReplaceKey; break;
            case nameof(SaveKey): SaveKey = defaults.SaveKey; break;
            case nameof(FullScreenKey): FullScreenKey = defaults.FullScreenKey; break;
            case nameof(FocusModeKey): FocusModeKey = defaults.FocusModeKey; break;
            case nameof(PrevChapterKey): PrevChapterKey = defaults.PrevChapterKey; break;
            case nameof(NextChapterKey): NextChapterKey = defaults.NextChapterKey; break;
            case nameof(ToggleSidebarKey): ToggleSidebarKey = defaults.ToggleSidebarKey; break;
            case nameof(AddToGlossaryKey): AddToGlossaryKey = defaults.AddToGlossaryKey; break;
        }
        if (RecordingAction == action)
        {
            RecordingAction = null;
        }
    }

    [RelayCommand]
    public void ResetAllShortcuts()
    {
        var defaults = new ShortkeysSettings();
        TranslateKey = defaults.TranslateKey;
        TranslateAllKey = defaults.TranslateAllKey;
        SearchReplaceKey = defaults.SearchReplaceKey;
        SaveKey = defaults.SaveKey;
        FullScreenKey = defaults.FullScreenKey;
        FocusModeKey = defaults.FocusModeKey;
        PrevChapterKey = defaults.PrevChapterKey;
        NextChapterKey = defaults.NextChapterKey;
        ToggleSidebarKey = defaults.ToggleSidebarKey;
        AddToGlossaryKey = defaults.AddToGlossaryKey;
        RecordingAction = null;
    }

    public void SetShortcut(string action, string key)
    {
        switch (action)
        {
            case nameof(TranslateKey): TranslateKey = key; break;
            case nameof(TranslateAllKey): TranslateAllKey = key; break;
            case nameof(SearchReplaceKey): SearchReplaceKey = key; break;
            case nameof(SaveKey): SaveKey = key; break;
            case nameof(FullScreenKey): FullScreenKey = key; break;
            case nameof(FocusModeKey): FocusModeKey = key; break;
            case nameof(PrevChapterKey): PrevChapterKey = key; break;
            case nameof(NextChapterKey): NextChapterKey = key; break;
            case nameof(ToggleSidebarKey): ToggleSidebarKey = key; break;
            case nameof(AddToGlossaryKey): AddToGlossaryKey = key; break;
        }
        RecordingAction = null;
    }

    // หมวด System & Appearance
    [ObservableProperty] private int _translationAppearanceIndex; // 0: PerChunk, 1: WordByWord

    [ObservableProperty] private int _themeModeIndex; // 0: Light, 1: Dark, 2: Sepia
    partial void OnThemeModeIndexChanged(int value)
    {
        if (_isInitializing) return;
        string mode = value switch
        {
            1 => "Dark",
            2 => "Sepia",
            _ => "Light"
        };
        App.ApplyTheme(mode);
    }

    [ObservableProperty] private double _brightnessLevel = 100.0;
    partial void OnBrightnessLevelChanged(double value)
    {
        double clamped = Math.Clamp(value, 30.0, 100.0);
        if (Math.Abs(clamped - value) > 0.01)
        {
            BrightnessLevel = clamped;
        }
    }

    [ObservableProperty] private string _editorFontFamily = "Tahoma";
    public FontFamily CurrentFontFamily => new(string.IsNullOrWhiteSpace(EditorFontFamily) ? "Tahoma" : EditorFontFamily);
    partial void OnEditorFontFamilyChanged(string value)
    {
        OnPropertyChanged(nameof(CurrentFontFamily));
    }

    [ObservableProperty] private int _editorFontSize = 20;
    public double PreviewLineHeight => Math.Round(EditorFontSize * 1.6);
    partial void OnEditorFontSizeChanged(int value)
    {
        int clamped = Math.Clamp(value, AppSettings.MinEditorFontSize, AppSettings.MaxEditorFontSize);
        if (clamped != value)
        {
            EditorFontSize = clamped;
            return;
        }
        OnPropertyChanged(nameof(PreviewLineHeight));
    }

    [ObservableProperty] private double _autoSaveDelaySeconds = 1.5;

    [ObservableProperty] private double _mmbScrollSensitivity = 1.0;
    partial void OnMmbScrollSensitivityChanged(double value)
    {
        double clamped = Math.Clamp(Math.Round(value, 1), 0.2, 5.0);
        if (Math.Abs(clamped - value) > 0.01)
        {
            MmbScrollSensitivity = clamped;
        }
    }

    public ObservableCollection<string> AvailableEditorFonts { get; } = new(AppSettings.DefaultEditorFonts);
    public ObservableCollection<CustomFontInfo> UploadedCustomFonts { get; } = new();
    public bool HasUploadedCustomFonts => UploadedCustomFonts.Count > 0;

    [ObservableProperty] private string _fontStatusMessage = string.Empty;
    public bool HasFontStatusMessage => !string.IsNullOrWhiteSpace(FontStatusMessage);
    partial void OnFontStatusMessageChanged(string value) => OnPropertyChanged(nameof(HasFontStatusMessage));

    [ObservableProperty]
    private bool _isApiKeyVisible;

    public char ApiKeyPasswordChar => IsApiKeyVisible ? '\0' : '*';

    partial void OnIsApiKeyVisibleChanged(bool value) => OnPropertyChanged(nameof(ApiKeyPasswordChar));

    [ObservableProperty]
    private string _connectionStatus = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    public ObservableCollection<string> AvailableModels { get; } = new();

    public Action? RequestClose { get; set; }
    public bool IsSaved { get; private set; }

    public SettingsViewModel(AppSettings settings) : this(settings, null) { }

    internal SettingsViewModel(AppSettings settings, string? customFontsDirectory)
    {
        _isInitializing = true;
        _settings = settings;
        _customFontsDirectory = customFontsDirectory;
        RefreshCustomFonts();

        // โหลดค่า Shortkeys ก่อนเสมอ
        TranslateKey = settings.Shortkeys.TranslateKey;
        TranslateAllKey = settings.Shortkeys.TranslateAllKey;
        SearchReplaceKey = settings.Shortkeys.SearchReplaceKey;
        SaveKey = settings.Shortkeys.SaveKey;
        FullScreenKey = settings.Shortkeys.FullScreenKey;
        FocusModeKey = settings.Shortkeys.FocusModeKey;
        PrevChapterKey = settings.Shortkeys.PrevChapterKey;
        NextChapterKey = settings.Shortkeys.NextChapterKey;
        ToggleSidebarKey = settings.Shortkeys.ToggleSidebarKey;
        AddToGlossaryKey = settings.Shortkeys.AddToGlossaryKey;

        // โหลดค่า System & Appearance
        TranslationAppearanceIndex = (int)settings.TranslationAppearance;
        ThemeModeIndex = settings.ThemeMode switch
        {
            "Dark" => 1,
            "Sepia" => 2,
            _ => 0
        };
        BrightnessLevel = settings.BrightnessLevel is >= 30.0 and <= 100.0 ? settings.BrightnessLevel : 100.0;
        string requestedFont = string.IsNullOrWhiteSpace(settings.EditorFontFamily) ? "Tahoma" : settings.EditorFontFamily;
        EditorFontFamily = AvailableEditorFonts.Contains(requestedFont, StringComparer.OrdinalIgnoreCase) ? requestedFont : "Tahoma";
        EditorFontSize = Math.Clamp(
            settings.EditorFontSize > 0 ? settings.EditorFontSize : 20,
            AppSettings.MinEditorFontSize,
            AppSettings.MaxEditorFontSize);
        AutoSaveDelaySeconds = settings.AutoSaveDelaySeconds > 0 ? settings.AutoSaveDelaySeconds : 1.5;
        MmbScrollSensitivity = settings.MmbScrollSensitivity is >= 0.2 and <= 5.0 ? settings.MmbScrollSensitivity : 1.0;

        BackendIndex = (int)settings.Backend;
        BaseUrl = settings.BaseUrl;
        ApiKey = settings.ApiKey;
        ModelName = settings.ModelName;
        Temperature = float.IsFinite(settings.Temperature) ? Math.Clamp(settings.Temperature, 0.0f, 2.0f) : 0.3f;
        TopP = float.IsFinite(settings.TopP) && settings.TopP is > 0f and <= 1.0f ? settings.TopP : 1.0f;
        MaxTokens = Math.Max(0, settings.MaxTokens);
        FrequencyPenalty = float.IsFinite(settings.FrequencyPenalty) ? Math.Clamp(settings.FrequencyPenalty, -2.0f, 2.0f) : 0.0f;
        RequestTimeoutSeconds = Math.Clamp(settings.RequestTimeoutSeconds > 0 ? settings.RequestTimeoutSeconds : 300, 10, 3600);
        MaxChunkWords = settings.MaxChunkWords;
        MaxParallelChapters = Math.Clamp(settings.MaxParallelChapters > 0 ? settings.MaxParallelChapters : 1, 1, 8);
        ContextParagraphCount = settings.ContextParagraphCount;
        AutoSaveDelaySeconds = double.IsFinite(settings.AutoSaveDelaySeconds) && settings.AutoSaveDelaySeconds > 0
            ? Math.Clamp(settings.AutoSaveDelaySeconds, 0.2, 60.0)
            : 1.5;
        CustomSystemPrompt = LoadPromptOrDefault(settings.CustomSystemPrompt, PromptBuilder.DefaultSystemPromptTemplate);
        CustomPolishSystemPrompt = LoadPromptOrDefault(settings.CustomPolishSystemPrompt, PromptBuilder.DefaultPolishSystemPromptTemplate);
        CustomGlossaryPrompt = string.IsNullOrWhiteSpace(settings.CustomGlossaryPrompt)
            ? GlossaryExtractor.DefaultGlossaryPromptTemplate
            : settings.CustomGlossaryPrompt;
        EnableCrossChapterContext = settings.EnableCrossChapterContext;
        EnableLookAheadContext = settings.EnableLookAheadContext;
        PovModeIndex = Enum.IsDefined(typeof(PovDetectionMode), settings.PovMode) ? (int)settings.PovMode : 0;
        StripThinkTags = settings.StripThinkTags;
        MaxEnglishRatioPercent = Math.Clamp(settings.MaxEnglishRatioPercent > 0 ? settings.MaxEnglishRatioPercent : 25, 5, 100);
        MaxRetryAttempts = Math.Clamp(settings.MaxRetryAttempts, 0, 5);
        CustomStripPrefixes = settings.CustomStripPrefixes ?? string.Empty;
        GlossaryScanMaxWords = Math.Max(0, settings.GlossaryScanMaxWords);
        GlossaryModelName = settings.GlossaryModelName ?? string.Empty;
        SummaryModelName = settings.SummaryModelName ?? string.Empty;
        CustomSummaryPrompt = string.IsNullOrWhiteSpace(settings.CustomSummaryPrompt)
            ? SummaryPromptBuilder.DefaultSummarySystemPrompt
            : settings.CustomSummaryPrompt;
        EnableAutoGlossaryScan = settings.EnableAutoGlossaryScan;
        EnablePolishMode = settings.EnablePolishMode;
        PolishModelName = settings.PolishModelName ?? string.Empty;
        ReasoningEffortIndex = Enum.IsDefined(typeof(ReasoningEffortMode), settings.ReasoningEffort)
            ? (int)settings.ReasoningEffort
            : (int)ReasoningEffortMode.Off;
        PolishReasoningEffortIndex = Enum.IsDefined(typeof(ReasoningEffortMode), settings.PolishReasoningEffort)
            ? (int)settings.PolishReasoningEffort
            : (int)ReasoningEffortMode.Auto;
        CommitTypedModelNames();

        _isInitializing = false;
        if (Application.Current != null)
        {
            _ = RefreshModelsSilentAsync();
        }
    }

    private static string LoadPromptOrDefault(string? storedPrompt, string defaultTemplate)
    {
        if (string.IsNullOrWhiteSpace(storedPrompt))
        {
            return defaultTemplate;
        }
        return PromptBuilder.IsFullPromptTemplate(storedPrompt)
            ? storedPrompt
            : $"{defaultTemplate}\nคำสั่งพิเศษจากผู้ใช้: {storedPrompt.Trim()}";
    }

    [RelayCommand]
    public void ResetSystemPrompt() => CustomSystemPrompt = PromptBuilder.DefaultSystemPromptTemplate;

    [RelayCommand]
    public void ResetPolishPrompt() => CustomPolishSystemPrompt = PromptBuilder.DefaultPolishSystemPromptTemplate;

    [RelayCommand]
    public void ResetGlossaryPrompt() => CustomGlossaryPrompt = GlossaryExtractor.DefaultGlossaryPromptTemplate;

    [RelayCommand]
    public void ResetSummaryPrompt() => CustomSummaryPrompt = SummaryPromptBuilder.DefaultSummarySystemPrompt;

    [RelayCommand]
    public void ResetAiParameters()
    {
        Temperature = 0.3f;
        TopP = 1.0f;
        MaxTokens = 0;
        FrequencyPenalty = 0.0f;
        RequestTimeoutSeconds = 300;
        MaxChunkWords = 600;
        MaxParallelChapters = 1;
        ReasoningEffortIndex = (int)ReasoningEffortMode.Off;
        PolishReasoningEffortIndex = (int)ReasoningEffortMode.Auto;
    }

    [RelayCommand]
    public void ResetValidatorSettings()
    {
        StripThinkTags = true;
        MaxEnglishRatioPercent = 25;
        MaxRetryAttempts = 1;
        CustomStripPrefixes = string.Empty;
    }

    [RelayCommand]
    public void ToggleApiKeyVisibility() => IsApiKeyVisible = !IsApiKeyVisible;

    public void RefreshCustomFonts(string? preferSelectFamily = null)
    {
        var customFonts = CustomFontService.GetCustomFonts(_customFontsDirectory);
        UploadedCustomFonts.Clear();
        foreach (var font in customFonts)
        {
            UploadedCustomFonts.Add(font);
        }
        OnPropertyChanged(nameof(HasUploadedCustomFonts));

        var updated = AppSettings.GetAllEditorFonts(_customFontsDirectory);
        if (!string.IsNullOrWhiteSpace(preferSelectFamily) &&
            updated.Contains(preferSelectFamily, StringComparer.OrdinalIgnoreCase))
        {
            string matched = updated.First(f => string.Equals(f, preferSelectFamily, StringComparison.OrdinalIgnoreCase));
            CustomFontService.SyncFontList(AvailableEditorFonts, updated);
            EditorFontFamily = matched;
        }
        else
        {
            string current = string.IsNullOrWhiteSpace(EditorFontFamily) ? "Tahoma" : EditorFontFamily;
            if (!updated.Contains(current, StringComparer.OrdinalIgnoreCase))
            {
                EditorFontFamily = "Tahoma";
            }
            CustomFontService.SyncFontList(AvailableEditorFonts, updated);
        }

        OnPropertyChanged(nameof(CurrentFontFamily));
    }

    public async Task<int> AddCustomFontsFromFilesAsync(IReadOnlyList<string> filePaths)
    {
        if (filePaths == null || filePaths.Count == 0) return 0;

        int addedCount = 0;
        string? lastFamily = null;
        string? lastError = null;
        var validFiles = filePaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();

        var installed = await Task.Run(() =>
        {
            var results = new List<(string FamilyName, string InstalledPath, string? Error)>(validFiles.Count);
            foreach (string filePath in validFiles)
            {
                try
                {
                    var (familyName, installedPath) = CustomFontService.InstallFontFile(filePath, _customFontsDirectory);
                    results.Add((familyName, installedPath, null));
                }
                catch (Exception ex)
                {
                    results.Add((string.Empty, Path.GetFileName(filePath), ex.Message));
                }
            }
            return results;
        });

        foreach (var (familyName, installedPath, error) in installed)
        {
            if (error != null)
            {
                lastError = $"อัปโหลดฟอนต์ \"{installedPath}\" ไม่สำเร็จ: {error}";
                continue;
            }

            if (Application.Current != null && !CustomFontRegistry.TryRegisterFontFile(installedPath, out _))
            {
                try { if (File.Exists(installedPath)) File.Delete(installedPath); } catch { }
                lastError = $"ไม่สามารถโหลดฟอนต์ \"{Path.GetFileName(installedPath)}\" ได้ กรุณาตรวจสอบว่าไฟล์ไม่เสียหาย";
                continue;
            }

            addedCount++;
            lastFamily = familyName;
        }

        if (addedCount > 0)
        {
            RefreshCustomFonts(preferSelectFamily: lastFamily);
            FontStatusMessage = addedCount == 1
                ? $"เพิ่มฟอนต์ \"{lastFamily}\" แล้ว"
                : $"เพิ่มฟอนต์ {addedCount} รายการแล้ว (ล่าสุด: \"{lastFamily}\")";
        }
        else if (lastError != null)
        {
            FontStatusMessage = lastError;
        }

        return addedCount;
    }

    public bool AddCustomFontFromFile(string filePath)
    {
        try
        {
            var (familyName, installedPath) = CustomFontService.InstallFontFile(filePath, _customFontsDirectory);
            if (Application.Current != null && !CustomFontRegistry.TryRegisterFontFile(installedPath, out _))
            {
                if (File.Exists(installedPath)) File.Delete(installedPath);
                FontStatusMessage = $"ไม่สามารถโหลดฟอนต์ \"{Path.GetFileName(filePath)}\" ได้ กรุณาตรวจสอบว่าไฟล์ไม่เสียหาย";
                return false;
            }

            RefreshCustomFonts(preferSelectFamily: familyName);
            FontStatusMessage = $"เพิ่มฟอนต์ \"{familyName}\" แล้ว";
            return true;
        }
        catch (Exception ex)
        {
            FontStatusMessage = $"อัปโหลดฟอนต์ไม่สำเร็จ: {ex.Message}";
            return false;
        }
    }

    [RelayCommand]
    public void DeleteCustomFont(CustomFontInfo? font)
    {
        if (font == null) return;

        try
        {
            foreach (string path in font.FilePaths)
            {
                CustomFontRegistry.UnregisterFontFile(path);
            }
            CustomFontService.DeleteCustomFontFamily(font.FamilyName, _customFontsDirectory);
            if (string.Equals(_settings.EditorFontFamily, font.FamilyName, StringComparison.OrdinalIgnoreCase))
            {
                _settings.EditorFontFamily = "Tahoma";
                if (_customFontsDirectory == null)
                {
                    _settings.Save();
                }
            }

            RefreshCustomFonts();
            FontStatusMessage = $"ลบฟอนต์ \"{font.FamilyName}\" แล้ว";
        }
        catch (Exception ex)
        {
            FontStatusMessage = $"ลบฟอนต์ไม่สำเร็จ: {ex.Message}";
        }
    }

    public void CancelPendingModelRefresh()
    {
        var cts = Interlocked.Exchange(ref _modelsCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public async Task RefreshModelsSilentAsync()
    {
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _modelsCts, cts);
        if (prev != null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
        }

        try
        {
            var draft = BuildDraftSettings();
            var client = LlmClientFactory?.Invoke(draft) ?? new LlmClient(draft);
            var models = await client.GetModelsAsync(cts.Token);
            if (!cts.IsCancellationRequested &&
                ReferenceEquals(Volatile.Read(ref _modelsCts), cts) &&
                models.Count > 0)
            {
                PopulateAvailableModels(models);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Ignore silent refresh error on open
        }
        finally
        {
            Interlocked.CompareExchange(ref _modelsCts, null, cts);
            cts.Dispose();
        }
    }

    partial void OnBackendIndexChanged(int value)
    {
        if (_isInitializing) return;
        if (value == 0) // Ollama
        {
            if (string.IsNullOrWhiteSpace(BaseUrl) || BaseUrl.Contains("localhost:1234"))
            {
                BaseUrl = "http://localhost:11434/v1";
            }
        }
        else if (value == 1) // LM Studio
        {
            if (string.IsNullOrWhiteSpace(BaseUrl) || BaseUrl.Contains("localhost:11434"))
            {
                BaseUrl = "http://localhost:1234/v1";
            }
        }
        _ = RefreshModelsSilentAsync();
    }

    [RelayCommand]
    public async Task TestConnectionAsync()
    {
        IsBusy = true;
        ConnectionStatus = "กำลังทดสอบการเชื่อมต่อ...";

        var draft = BuildDraftSettings();
        var client = LlmClientFactory?.Invoke(draft) ?? new LlmClient(draft);

        try
        {
            var result = await client.TestConnectionWithModelsAsync();
            ConnectionStatus = result.Message;

            if (result.Success)
            {
                PopulateAvailableModels(result.Models);
            }
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"เกิดข้อผิดพลาด: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    internal Func<AppSettings, ILlmClient>? LlmClientFactory { get; set; }

    public void CommitTypedModelNames()
    {
        ModelName = CommitSingleModelName(ModelName);
        PolishModelName = CommitSingleModelName(PolishModelName);
        GlossaryModelName = CommitSingleModelName(GlossaryModelName);
        SummaryModelName = CommitSingleModelName(SummaryModelName);
    }

    private string CommitSingleModelName(string? rawName)
    {
        string trimmed = rawName?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(trimmed) && !AvailableModels.Contains(trimmed))
        {
            AvailableModels.Add(trimmed);
        }
        return trimmed;
    }

    internal void PopulateAvailableModels(System.Collections.Generic.List<ModelInfo> models)
    {
        string currentModel = (ModelName ?? string.Empty).Trim();
        string currentPolishModel = (PolishModelName ?? string.Empty).Trim();
        string currentGlossaryModel = (GlossaryModelName ?? string.Empty).Trim();
        string currentSummaryModel = (SummaryModelName ?? string.Empty).Trim();

        var ordered = new List<string>();
        var orderedSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in models)
        {
            string id = m.Id?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(id) && orderedSet.Add(id))
            {
                ordered.Add(id);
            }
        }

        string? defaultServerModel = ordered
            .FirstOrDefault(id => !id.Contains("embed", StringComparison.OrdinalIgnoreCase)
                && !id.Contains("rerank", StringComparison.OrdinalIgnoreCase)
                && !id.Contains("whisper", StringComparison.OrdinalIgnoreCase))
            ?? ordered.FirstOrDefault();

        string resolvedModel = string.IsNullOrEmpty(currentModel)
            ? (defaultServerModel ?? string.Empty)
            : currentModel;

        if (!string.IsNullOrEmpty(resolvedModel) && orderedSet.Add(resolvedModel))
        {
            ordered.Insert(0, resolvedModel);
        }
        if (!string.IsNullOrEmpty(currentPolishModel) && orderedSet.Add(currentPolishModel))
        {
            ordered.Add(currentPolishModel);
        }
        if (!string.IsNullOrEmpty(currentGlossaryModel) && orderedSet.Add(currentGlossaryModel))
        {
            ordered.Add(currentGlossaryModel);
        }
        if (!string.IsNullOrEmpty(currentSummaryModel) && orderedSet.Add(currentSummaryModel))
        {
            ordered.Add(currentSummaryModel);
        }

        for (int i = AvailableModels.Count - 1; i >= 0; i--)
        {
            if (!orderedSet.Contains(AvailableModels[i]))
            {
                AvailableModels.RemoveAt(i);
            }
        }
        var currentSet = new HashSet<string>(AvailableModels, StringComparer.Ordinal);
        for (int i = 0; i < ordered.Count; i++)
        {
            if (currentSet.Add(ordered[i]))
            {
                AvailableModels.Insert(Math.Min(i, AvailableModels.Count), ordered[i]);
            }
        }

        if (!string.Equals(ModelName, resolvedModel, StringComparison.Ordinal))
        {
            ModelName = resolvedModel;
        }
        if (!string.Equals(PolishModelName, currentPolishModel, StringComparison.Ordinal))
        {
            PolishModelName = currentPolishModel;
        }
        if (!string.Equals(GlossaryModelName, currentGlossaryModel, StringComparison.Ordinal))
        {
            GlossaryModelName = currentGlossaryModel;
        }
        if (!string.Equals(SummaryModelName, currentSummaryModel, StringComparison.Ordinal))
        {
            SummaryModelName = currentSummaryModel;
        }
    }

    [RelayCommand]
    public void SaveAndClose()
    {
        if (HasApiKeyError)
        {
            SelectedCategoryIndex = 0;
            ConnectionStatus = ApiKeyErrorMessage;
            return;
        }

        try
        {
            SaveSettings();
            IsSaved = true;
            RequestClose?.Invoke();
        }
        catch (Exception ex)
        {
            IsSaved = false;
            ConnectionStatus = $"บันทึกการตั้งค่าไม่สำเร็จ: {ex.Message}";
        }
    }

    public void SaveSettings()
    {
        ApplyToSettings();
        _settings.Save();
    }

    public void RevertLiveThemePreview() => App.ApplyTheme(_settings.ThemeMode);

    private AppSettings BuildDraftSettings()
    {
        var draft = new AppSettings();
        ApplyTo(draft);
        return draft;
    }

    private static string NormalizeCustomPrompt(string? value, string defaultTemplate)
    {
        string trimmed = (value ?? string.Empty).Replace("\r\n", "\n").Trim();
        string normalizedDefault = defaultTemplate.Replace("\r\n", "\n").Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed == normalizedDefault
            ? string.Empty
            : trimmed;
    }

    internal void ApplyToSettings() => ApplyTo(_settings);

    private void ApplyTo(AppSettings target)
    {
        CommitTypedModelNames();
        target.Backend = (BackendType)BackendIndex;
        target.BaseUrl = BaseUrl?.Trim() ?? string.Empty;
        target.ApiKey = AppSettings.SanitizeApiKey(ApiKey, out _, out _);
        target.ModelName = ModelName?.Trim() ?? string.Empty;
        target.Temperature = float.IsFinite(Temperature) ? (float)Math.Round(Math.Clamp(Temperature, 0.0f, 2.0f), 2) : 0.3f;
        target.TopP = float.IsFinite(TopP) ? (float)Math.Round(Math.Clamp(TopP, 0.05f, 1.0f), 2) : 1.0f;
        target.MaxTokens = Math.Max(0, MaxTokens);
        target.FrequencyPenalty = float.IsFinite(FrequencyPenalty) ? (float)Math.Round(Math.Clamp(FrequencyPenalty, -2.0f, 2.0f), 2) : 0.0f;
        target.RequestTimeoutSeconds = Math.Clamp(RequestTimeoutSeconds > 0 ? RequestTimeoutSeconds : 300, 10, 3600);
        target.MaxChunkWords = Math.Clamp(MaxChunkWords > 0 ? MaxChunkWords : 600, 50, 10000);
        target.MaxParallelChapters = Math.Clamp(MaxParallelChapters > 0 ? MaxParallelChapters : 1, 1, 8);
        target.ContextParagraphCount = Math.Clamp(ContextParagraphCount, 0, 20);
        target.CustomSystemPrompt = NormalizeCustomPrompt(CustomSystemPrompt, PromptBuilder.DefaultSystemPromptTemplate);
        target.CustomPolishSystemPrompt = NormalizeCustomPrompt(CustomPolishSystemPrompt, PromptBuilder.DefaultPolishSystemPromptTemplate);
        target.CustomGlossaryPrompt = NormalizeCustomPrompt(CustomGlossaryPrompt, GlossaryExtractor.DefaultGlossaryPromptTemplate);
        target.EnableCrossChapterContext = EnableCrossChapterContext;
        target.EnableLookAheadContext = EnableLookAheadContext;
        target.PovMode = Enum.IsDefined(typeof(PovDetectionMode), PovModeIndex) ? (PovDetectionMode)PovModeIndex : PovDetectionMode.Auto;
        target.StripThinkTags = StripThinkTags;
        target.MaxEnglishRatioPercent = Math.Clamp(MaxEnglishRatioPercent, 5, 100);
        target.MaxRetryAttempts = Math.Clamp(MaxRetryAttempts, 0, 5);
        target.CustomStripPrefixes = CustomStripPrefixes?.Trim() ?? string.Empty;
        target.GlossaryScanMaxWords = Math.Max(0, GlossaryScanMaxWords);
        target.GlossaryModelName = GlossaryModelName?.Trim() ?? string.Empty;
        target.SummaryModelName = SummaryModelName?.Trim() ?? string.Empty;
        target.CustomSummaryPrompt = NormalizeCustomPrompt(CustomSummaryPrompt, SummaryPromptBuilder.DefaultSummarySystemPrompt);
        target.EnableAutoGlossaryScan = EnableAutoGlossaryScan;
        target.EnablePolishMode = EnablePolishMode;
        target.PolishModelName = PolishModelName?.Trim() ?? string.Empty;
        target.ReasoningEffort = Enum.IsDefined(typeof(ReasoningEffortMode), ReasoningEffortIndex)
            ? (ReasoningEffortMode)ReasoningEffortIndex
            : ReasoningEffortMode.Off;
        target.PolishReasoningEffort = Enum.IsDefined(typeof(ReasoningEffortMode), PolishReasoningEffortIndex)
            ? (ReasoningEffortMode)PolishReasoningEffortIndex
            : ReasoningEffortMode.Auto;

        // บันทึก Shortkeys
        target.Shortkeys.TranslateKey = TranslateKey;
        target.Shortkeys.TranslateAllKey = TranslateAllKey;
        target.Shortkeys.SearchReplaceKey = SearchReplaceKey;
        target.Shortkeys.SaveKey = SaveKey;
        target.Shortkeys.FullScreenKey = FullScreenKey;
        target.Shortkeys.FocusModeKey = FocusModeKey;
        target.Shortkeys.PrevChapterKey = PrevChapterKey;
        target.Shortkeys.NextChapterKey = NextChapterKey;
        target.Shortkeys.ToggleSidebarKey = ToggleSidebarKey;
        target.Shortkeys.AddToGlossaryKey = AddToGlossaryKey;

        // บันทึก System & Appearance
        target.TranslationAppearance = TranslationAppearanceIndex == 1
            ? TranslationAppearanceMode.WordByWord
            : TranslationAppearanceMode.PerChunk;
        target.ThemeMode = ThemeModeIndex switch
        {
            1 => "Dark",
            2 => "Sepia",
            _ => "Light"
        };
        target.BrightnessLevel = Math.Clamp(BrightnessLevel, 30.0, 100.0);
        target.EditorFontFamily = EditorFontFamily;
        target.EditorFontSize = Math.Clamp(EditorFontSize, AppSettings.MinEditorFontSize, AppSettings.MaxEditorFontSize);
        target.AutoSaveDelaySeconds = double.IsFinite(AutoSaveDelaySeconds) && AutoSaveDelaySeconds > 0
            ? Math.Round(Math.Clamp(AutoSaveDelaySeconds, 0.2, 60.0), 1)
            : 1.5;
        target.MmbScrollSensitivity = Math.Clamp(Math.Round(MmbScrollSensitivity, 1), 0.2, 5.0);
    }
}
