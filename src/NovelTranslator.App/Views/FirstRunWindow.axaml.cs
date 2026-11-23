using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using NovelTranslator.Core.Settings;

namespace NovelTranslator.App.Views;

public partial class FirstRunWindow : Window
{
    private readonly AppSettings _settings;
    private readonly bool _isInitializing;

    public bool SettingsUpdated { get; private set; }

    public FirstRunWindow() : this(new AppSettings())
    {
    }

    public FirstRunWindow(AppSettings settings)
    {
        _settings = settings;
        _isInitializing = true;
        InitializeComponent();

        BackendComboBox.SelectedIndex = settings.Backend switch
        {
            BackendType.LmStudio => 1,
            BackendType.Custom => 2,
            _ => 0
        };
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) BaseUrlBox.Text = settings.BaseUrl;
        string cleanInitialKey = AppSettings.SanitizeApiKey(settings.ApiKey, out _, out _);
        if (!string.IsNullOrEmpty(cleanInitialKey)) ApiKeyBox.Text = cleanInitialKey;
        if (!string.IsNullOrWhiteSpace(settings.ModelName)) ModelBox.Text = settings.ModelName;
        _isInitializing = false;

        KeyDown += OnWindowKeyDown;
    }

    internal static bool IsValidBaseUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return false;
        return Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            OnSkipClicked(this, new RoutedEventArgs());
        }
        else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            OnSaveClicked(this, new RoutedEventArgs());
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        KeyDown -= OnWindowKeyDown;
        base.OnClosed(e);
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnBackendSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || BaseUrlBox == null) return;

        string current = BaseUrlBox.Text?.Trim() ?? string.Empty;
        bool isDefaultUrl = string.IsNullOrEmpty(current)
            || current == "http://localhost:11434/v1"
            || current == "http://localhost:1234/v1"
            || current == "https://api.openai.com/v1";

        if (!isDefaultUrl) return;

        BaseUrlBox.Text = BackendComboBox.SelectedIndex switch
        {
            1 => "http://localhost:1234/v1",
            2 => "https://api.openai.com/v1",
            _ => "http://localhost:11434/v1"
        };
    }

    private void OnSaveClicked(object? sender, RoutedEventArgs e)
    {
        string baseUrl = BaseUrlBox.Text?.Trim() ?? string.Empty;
        string apiKey = AppSettings.SanitizeApiKey(ApiKeyBox.Text, out _, out bool hasUnsupportedApiKey);
        if (ApiKeyBox.Text != apiKey) ApiKeyBox.Text = apiKey;
        string model = ModelBox.Text?.Trim() ?? string.Empty;
        var backend = BackendComboBox.SelectedIndex switch
        {
            1 => BackendType.LmStudio,
            2 => BackendType.Custom,
            _ => BackendType.Ollama
        };

        if (!IsValidBaseUrl(baseUrl))
        {
            StatusText.IsVisible = true;
            StatusText.Text = "Base URL ต้องขึ้นต้นด้วย http:// หรือ https:// และเป็นรูปแบบ URL ที่ถูกต้อง";
            return;
        }

        if (hasUnsupportedApiKey)
        {
            StatusText.IsVisible = true;
            StatusText.Text = "API Key มีอักขระที่ไม่รองรับ (ต้องเป็นตัวอักษรภาษาอังกฤษ/ASCII ที่ถูกต้องเท่านั้น)";
            return;
        }

        if (backend == BackendType.Custom && string.IsNullOrWhiteSpace(apiKey))
        {
            StatusText.IsVisible = true;
            StatusText.Text = "กรุณากรอก API Key สำหรับ Cloud AI";
            return;
        }

        _settings.Backend = backend;
        _settings.BaseUrl = baseUrl;
        _settings.ApiKey = apiKey;
        if (!string.IsNullOrWhiteSpace(model))
        {
            _settings.ModelName = model;
        }
        _settings.HasCompletedFirstRun = true;
        try
        {
            _settings.Save();
            SettingsUpdated = true;
            Close();
        }
        catch (Exception ex)
        {
            App.LogUnhandledException("FirstRunWindow.Save", ex);
            StatusText.IsVisible = true;
            StatusText.Text = $"บันทึกการตั้งค่าไม่สำเร็จ: {ex.Message}";
        }
    }

    private void OnSkipClicked(object? sender, RoutedEventArgs e)
    {
        _settings.HasCompletedFirstRun = true;
        try
        {
            _settings.Save();
        }
        catch (Exception ex)
        {
            App.LogUnhandledException("FirstRunWindow.Skip", ex);
        }
        Close();
    }
}
