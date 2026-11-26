using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NovelTranslator.App.Controls;
using NovelTranslator.App.ViewModels;
using NovelTranslator.App.Views;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Settings;

namespace NovelTranslator.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        RegisterGlobalExceptionHandlers();
        var settings = AppSettings.Load();
        if (!string.Equals(settings.ThemeMode, "Light", StringComparison.OrdinalIgnoreCase))
        {
            ApplyTheme(settings.ThemeMode);
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var splash = new SplashWindow();
            desktop.MainWindow = splash;
            splash.Show();

            _ = InitializeMainWindowAsync(desktop, splash, settings);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task InitializeMainWindowAsync(
        IClassicDesktopStyleApplicationLifetime desktop,
        SplashWindow splash,
        AppSettings settings)
    {
        bool splashClosed = false;
        void OnSplashClosed(object? _, EventArgs __) => splashClosed = true;
        splash.Closed += OnSplashClosed;

        // Let Avalonia render the splash frame before running initialization work
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        if (splashClosed) return;

        MainViewModel? viewModel = null;
        MainWindow? mainWindow = null;

        try
        {
            splash.SetStatus("กำลังเชื่อมต่อฐานข้อมูลและเตรียมฟอนต์...");
            var (database, preloadedFonts) = await Task.Run(() =>
            {
                WebView2Host.CleanupStaleTempUserDataFolders();
                var db = new NovelDatabase();
                db.Initialize();
                var fonts = CustomFontService.GetCustomFonts();
                return (db, fonts);
            });

            if (splashClosed) return;

            CustomFontRegistry.RegisterAllInstalledFonts(preloadedFonts);

            splash.SetStatus("กำลังเตรียมหน้าต่างหลัก...");
            await Task.Yield();
            if (splashClosed) return;

            viewModel = new MainViewModel(settings, database, deferInitialLoad: true, preloadedCustomFonts: preloadedFonts);
            mainWindow = new MainWindow { DataContext = viewModel };

            splash.SetStatus("กำลังโหลดรายการนิยาย...");
            await viewModel.LoadInitialDataAsync();
            if (splashClosed)
            {
                await viewModel.PrepareForCloseAsync();
                return;
            }

            desktop.MainWindow = mainWindow;
            mainWindow.Show();
            splash.Closed -= OnSplashClosed;
            splash.Close();
            splashClosed = true;
        }
        catch (Exception ex)
        {
            splash.Closed -= OnSplashClosed;
            LogUnhandledException("App.Startup", ex);
            if (!splashClosed)
            {
                splash.ShowError($"ไม่สามารถเริ่มโปรแกรมได้:\n{ex.Message}");
            }
            return;
        }

        if (!settings.HasCompletedFirstRun && string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            try
            {
                var firstRun = new FirstRunWindow(settings);
                await firstRun.ShowDialog(mainWindow);
                if (firstRun.SettingsUpdated)
                {
                    viewModel.ReloadSettings();
                }
            }
            catch (Exception ex)
            {
                LogUnhandledException("App.FirstRunSetup", ex);
            }
        }
    }

    public static void ApplyTheme(string? mode)
    {
        if (Current == null) return;

        switch (mode)
        {
            case "Dark":
                Current.RequestedThemeVariant = ThemeVariant.Dark;
                SetBrush("HeaderBgBrush", "#0F0F10");
                SetBrush("SidebarBgBrush", "#0F0F10");
                SetBrush("MainBgBrush", "#141415");
                SetBrush("CardBgBrush", "#19191B");
                SetBrush("EditorBgBrush", "#19191B");
                SetBrush("RaisedBgBrush", "#232325");
                SetBrush("BorderSubtleBrush", "#27272A");
                SetBrush("TextPrimaryBrush", "#EDEDED");
                SetBrush("TextSecondaryBrush", "#A1A1A6");
                SetBrush("TextMutedBrush", "#85858B");
                SetBrush("BadgeBgBrush", "#232325");
                break;

            case "Sepia":
                Current.RequestedThemeVariant = ThemeVariant.Light;
                SetBrush("HeaderBgBrush", "#EFE9DF");
                SetBrush("SidebarBgBrush", "#EFE9DF");
                SetBrush("MainBgBrush", "#F7F4EE");
                SetBrush("CardBgBrush", "#FDFBF7");
                SetBrush("EditorBgBrush", "#FDFBF7");
                SetBrush("RaisedBgBrush", "#EFE9DF");
                SetBrush("BorderSubtleBrush", "#E0D8CA");
                SetBrush("TextPrimaryBrush", "#1F1B16");
                SetBrush("TextSecondaryBrush", "#5E554A");
                SetBrush("TextMutedBrush", "#7B7266");
                SetBrush("BadgeBgBrush", "#EFE9DF");
                break;

            default: // Light Graphite
                Current.RequestedThemeVariant = ThemeVariant.Light;
                SetBrush("HeaderBgBrush", "#F4F4F5");
                SetBrush("SidebarBgBrush", "#F4F4F5");
                SetBrush("MainBgBrush", "#FAFAFA");
                SetBrush("CardBgBrush", "#FFFFFF");
                SetBrush("EditorBgBrush", "#FFFFFF");
                SetBrush("RaisedBgBrush", "#F4F4F5");
                SetBrush("BorderSubtleBrush", "#E4E4E7");
                SetBrush("TextPrimaryBrush", "#171717");
                SetBrush("TextSecondaryBrush", "#525252");
                SetBrush("TextMutedBrush", "#737373");
                SetBrush("BadgeBgBrush", "#F4F4F5");
                break;
        }
    }

    private static void SetBrush(string key, string hex)
    {
        if (Current != null)
        {
            Current.Resources[key] = SolidColorBrush.Parse(hex);
        }
    }

    internal static void DeselectAndUnfocusTextBox(Window window, TextBox focused, Action? onCleared = null)
    {
        focused.SelectionStart = focused.SelectionEnd;
        TopLevel.GetTopLevel(window)?.FocusManager?.Focus(null);
        onCleared?.Invoke();
    }

    internal static void HandleOutsideTextBoxPointerPressed(Window window, PointerPressedEventArgs e, Action? onCleared = null)
    {
        if (TopLevel.GetTopLevel(window)?.FocusManager?.GetFocusedElement() is not TextBox focused)
        {
            return;
        }

        if (e.Source is Visual src)
        {
            foreach (var ancestor in src.GetVisualAncestors().Prepend(src))
            {
                if (ReferenceEquals(ancestor, focused)) return;
                if (ancestor is Button or Avalonia.Controls.Primitives.Popup or MenuItem) return;
            }
        }

        DeselectAndUnfocusTextBox(window, focused, onCleared);
    }

    private static int _globalHandlersRegistered;
    private static readonly object CrashLogLock = new();

    public static void RegisterGlobalExceptionHandlers()
    {
        if (Interlocked.Exchange(ref _globalHandlersRegistered, 1) != 0) return;

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                LogUnhandledException("AppDomain.UnhandledException", ex);
            }
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogUnhandledException("TaskScheduler.UnobservedTaskException", e.Exception);
            e.SetObserved();
        };

        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            LogUnhandledException("Dispatcher.UIThread.UnhandledException", e.Exception);
            e.Handled = true;
        };
    }

    public static void LogUnhandledException(string source, Exception ex, string? customLogPath = null)
    {
        try
        {
            string logPath = customLogPath ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "NovelTranslator",
                "crash.log");
            string? dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string entry = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] [{source}] {ex}{Environment.NewLine}{new string('-', 60)}{Environment.NewLine}";
            lock (CrashLogLock)
            {
                File.AppendAllText(logPath, entry);
            }
        }
        catch
        {
            // Logging errors must never escalate into an unhandled exception
        }
    }
}