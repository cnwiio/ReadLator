using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NovelTranslator.App.ViewModels;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Export;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;

namespace NovelTranslator.App.Views;

public sealed class ChapterTitleTemplateConverter : IValueConverter
{
    public IDataTemplate? DisplayTemplate { get; set; }
    public IDataTemplate? EditTemplate { get; set; }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? EditTemplate : DisplayTemplate;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => BindingOperations.DoNothing;
}

public partial class MainWindow : Window
{
    private MainViewModel? ViewModel => DataContext as MainViewModel;
    private bool _isSyncingScroll;
    private int _scrollSyncGeneration;
    private ScrollViewer? _originalScrollViewer;
    private ScrollViewer? _translatedScrollViewer;
    private ScrollViewer? _chapterListScrollViewer;
    private bool _autoScrollQueued;
    private bool _isWindowClosed;
    private double _lastSidebarWidth = 280.0;

    // สถานะสำหรับการ Drag & Drop จัดลำดับตอน
    private Chapter? _draggedChapter;
    private List<Chapter> _movingChapters = new();
    private Point _dragStartPoint;
    private bool _isDragging;
    private ListBoxItem? _currentIndicatorItem;
    private Chapter? _targetChapter;
    private bool _dropAfter;
    private bool _isInternalSelectionSync;
    private IPointer? _dragCapturedPointer;
    private DispatcherTimer? _dragEdgeScrollTimer;
    private int _dragEdgeScrollDirection;
    private readonly IBrush _dragIndicatorBrush = new SolidColorBrush(Color.Parse("#2563EB"));
    private string _glossarySelectedText = "";

    // สถานะสำหรับการเลื่อนหน้าจอด้วยปุ่มเมาส์กลาง (MMB Quick Scroll)
    private ScrollViewer? _mmbScrollViewer;
    private Point _mmbAnchorPoint;
    private Point _mmbCurrentPoint;
    private bool _mmbActive;
    private bool _mmbLatched;
    private bool _mmbMovedBeyondDeadzone;
    private DateTime _mmbPressTimeUtc;
    private readonly Stopwatch _mmbStopwatch = new();
    private DispatcherTimer? _mmbScrollTimer;
    private Cursor? _mmbCursorIdle;
    private Cursor? _mmbCursorUp;
    private Cursor? _mmbCursorDown;
    private Cursor? _activeMmbCursor;
    private IBrush? _mmbAccentBrush;
    private IBrush? _mmbBorderBrush;
    private IBrush? _mmbMutedBrush;
    private IBrush? _mmbPrimaryBrush;
    private readonly List<(InputElement Element, Optional<Cursor?> PreviousLocalCursor)> _mmbCursorOverrides = new();
    private IPointer? _mmbCapturedPointer;

    private enum CloseFlushState
    {
        None,
        Flushing,
        ReadyToClose
    }

    internal sealed class CloseFlushCoordinator
    {
        private CloseFlushState _state = CloseFlushState.None;

        public async Task<bool> HandleClosingAsync(
            bool hasPendingWork,
            Func<Task> prepareAsync,
            Action closeWindow,
            Action stopWifi)
        {
            if (_state == CloseFlushState.Flushing)
            {
                return true;
            }

            if (_state == CloseFlushState.None && hasPendingWork)
            {
                _state = CloseFlushState.Flushing;
                try
                {
                    await prepareAsync();
                }
                catch (Exception ex)
                {
                    App.LogUnhandledException("MainWindow.OnClosing.PrepareForClose", ex);
                }
                finally
                {
                    _state = CloseFlushState.ReadyToClose;
                }
                closeWindow();
                return true;
            }

            try
            {
                stopWifi();
            }
            catch (Exception ex)
            {
                App.LogUnhandledException("MainWindow.OnClosing.StopWifiServer", ex);
            }
            return false;
        }
    }

    private readonly CloseFlushCoordinator _closeCoordinator = new();

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
        AddHandler(PointerPressedEvent, OnWindowOutsidePointerPressed, RoutingStrategies.Tunnel);
    }

    private void OnWindowOutsidePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        App.HandleOutsideTextBoxPointerPressed(this, e, () => GlossaryPopup.IsOpen = false);
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        try
        {
            var vm = ViewModel;
            if (vm is { IsSidebarVisible: true } && MainLayoutGrid.ColumnDefinitions.Count > 0)
            {
                double currentW = MainLayoutGrid.ColumnDefinitions[0].ActualWidth;
                if (currentW is >= 180.0 and <= 520.0)
                {
                    _lastSidebarWidth = Math.Round(currentW);
                    if (Math.Abs(vm.Settings.SidebarWidth - _lastSidebarWidth) > 0.5)
                    {
                        vm.Settings.SidebarWidth = _lastSidebarWidth;
                        vm.ScheduleSettingsSave();
                    }
                }
            }

            bool shouldCancel = await _closeCoordinator.HandleClosingAsync(
                vm is { HasPendingCloseWork: true },
                () => vm != null ? vm.PrepareForCloseAsync() : Task.CompletedTask,
                Close,
                () => vm?.StopWifiServer());
            if (shouldCancel)
            {
                e.Cancel = true;
                return;
            }
        }
        catch (Exception ex)
        {
            App.LogUnhandledException("MainWindow.OnClosing", ex);
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isWindowClosed = true;
        Loaded -= MainWindow_Loaded;
        Deactivated -= OnWindowDeactivated;
        RemoveHandler(PointerPressedEvent, OnWindowOutsidePointerPressed);
        RemoveHandler(PointerPressedEvent, OnWindowPointerPressed);
        RemoveHandler(PointerMovedEvent, OnWindowPointerMoved);
        RemoveHandler(PointerReleasedEvent, OnWindowPointerReleased);
        RemoveHandler(PointerWheelChangedEvent, OnWindowPointerWheelChanged);

        OriginalTextBox.RemoveHandler(ScrollViewer.ScrollChangedEvent, OnOriginalScrollChanged);
        TranslatedTextBox.RemoveHandler(ScrollViewer.ScrollChangedEvent, OnTranslatedScrollChanged);
        OriginalTextBox.RemoveHandler(InputElement.PointerReleasedEvent, OnTextBoxPointerReleased);
        TranslatedTextBox.RemoveHandler(InputElement.PointerReleasedEvent, OnTextBoxPointerReleased);
        OriginalTextBox.RemoveHandler(InputElement.PointerPressedEvent, OnTextBoxPointerPressed);
        TranslatedTextBox.RemoveHandler(InputElement.PointerPressedEvent, OnTextBoxPointerPressed);
        OriginalTextBox.KeyUp -= OnTextBoxKeyUp;
        TranslatedTextBox.KeyUp -= OnTextBoxKeyUp;
        ChapterListBox.SelectionChanged -= OnChapterListBoxSelectionChanged;
        ReadingScrollViewer.ScrollChanged -= OnReadingScrollChanged;

        CancelActiveDrag();
        StopMmbAutoScroll();
        if (_mmbScrollTimer != null)
        {
            _mmbScrollTimer.Stop();
            _mmbScrollTimer.Tick -= OnMmbScrollTimerTick;
            _mmbScrollTimer = null;
        }
        if (_dragEdgeScrollTimer != null)
        {
            _dragEdgeScrollTimer.Stop();
            _dragEdgeScrollTimer.Tick -= OnDragEdgeScrollTimerTick;
            _dragEdgeScrollTimer = null;
        }

        _mmbCursorIdle?.Dispose();
        _mmbCursorIdle = null;
        _mmbCursorUp?.Dispose();
        _mmbCursorUp = null;
        _mmbCursorDown?.Dispose();
        _mmbCursorDown = null;
        _originalScrollViewer = null;
        _translatedScrollViewer = null;
        _chapterListScrollViewer = null;

        if (ViewModel != null)
        {
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ViewModel.RequestToggleFullScreen = null;
            ViewModel.RequestOpenSettings = null;
            ViewModel.RequestOpenGlossary = null;
            ViewModel.RequestAddSelectedOrOpenGlossary = null;
            ViewModel.RequestOpenSearchReplace = null;
            ViewModel.RequestOpenBrowserImport = null;
            ViewModel.RequestOpenBrowserMultiImport = null;
            ViewModel.RequestWebImportDialog = null;
            ViewModel.RequestSaveFileDialog = null;
            ViewModel.RequestExportContentModeDialog = null;
            ViewModel.RequestShowWifiServerDialog = null;
            ViewModel.RequestOpenFilesDialog = null;
            ViewModel.RequestPromptDialog = null;
            ViewModel.RequestConfirmDialog = null;
            ViewModel.RequestCopyToClipboard = null;
            ViewModel.RequestShowErrorDialog = null;
            ViewModel.RequestSelectAllChapters = null;
            ViewModel.RequestClearChapterSelection = null;
            ViewModel.OnFilteredChaptersRefreshed = null;
        }

        base.OnClosed(e);
    }

    private void MainWindow_Loaded(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;

        _lastSidebarWidth = ViewModel.Settings.SidebarWidth is >= 180.0 and <= 520.0
            ? ViewModel.Settings.SidebarWidth
            : 280.0;
        if (ViewModel.IsSidebarVisible)
        {
            MainLayoutGrid.ColumnDefinitions[0].Width = new GridLength(_lastSidebarWidth);
            MainLayoutGrid.ColumnDefinitions[1].Width = new GridLength(4);
        }
        else
        {
            MainLayoutGrid.ColumnDefinitions[0].Width = new GridLength(0);
            MainLayoutGrid.ColumnDefinitions[1].Width = new GridLength(0);
        }

        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ApplyKeyBindings();
        MmbTetherLine.StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 3, 3 };
        OriginalTextBox.AddHandler(ScrollViewer.ScrollChangedEvent, OnOriginalScrollChanged);
        TranslatedTextBox.AddHandler(ScrollViewer.ScrollChangedEvent, OnTranslatedScrollChanged);

        // ตรวจจับการคลุมข้อความเพื่อแสดงปุ่มลอยเพิ่มเข้า Glossary
        OriginalTextBox.AddHandler(InputElement.PointerReleasedEvent, OnTextBoxPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        TranslatedTextBox.AddHandler(InputElement.PointerReleasedEvent, OnTextBoxPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        OriginalTextBox.AddHandler(InputElement.PointerPressedEvent, OnTextBoxPointerPressed, RoutingStrategies.Bubble, handledEventsToo: true);
        TranslatedTextBox.AddHandler(InputElement.PointerPressedEvent, OnTextBoxPointerPressed, RoutingStrategies.Bubble, handledEventsToo: true);
        OriginalTextBox.KeyUp += OnTextBoxKeyUp;
        TranslatedTextBox.KeyUp += OnTextBoxKeyUp;

        ViewModel.RequestToggleFullScreen = () =>
        {
            WindowState = WindowState == WindowState.FullScreen
                ? WindowState.Normal
                : WindowState.FullScreen;
        };

        // เชื่อมต่อการเปิดหน้าต่างย่อย
        ViewModel.RequestOpenSettings = async () =>
        {
            var settings = ViewModel.Settings;
            var vm = new SettingsViewModel(settings);
            var win = new SettingsWindow(vm);
            await win.ShowDialog(this);
            ViewModel.RefreshAvailableFonts();
            if (vm.IsSaved)
            {
                ViewModel.ReloadSettings();
                ApplyKeyBindings();
            }
            else
            {
                vm.RevertLiveThemePreview();
            }
        };

        ViewModel.RequestOpenGlossary = story => ShowGlossaryWindowAsync(story);
        ViewModel.RequestAddSelectedOrOpenGlossary = AddSelectedOrOpenGlossaryAsync;

        ViewModel.RequestOpenSearchReplace = async (story, chapter) =>
        {
            var vm = new SearchReplaceViewModel(ViewModel.Repository, story, chapter);
            var win = new SearchReplaceWindow(vm);
            await win.ShowDialog(this);
            return vm.DidReplace;
        };

        ViewModel.RequestOpenBrowserImport = (initialUrl) =>
        {
            var story = ViewModel.SelectedStory;
            var win = new BrowserImportWindow(initialUrl, result => ViewModel.ImportWebChapterAsync(result, story));
            win.Show(this);
            return Task.CompletedTask;
        };

        ViewModel.RequestOpenBrowserMultiImport = (options) =>
        {
            var story = ViewModel.SelectedStory;
            var win = new BrowserImportWindow(options, result => ViewModel.ImportWebChapterAsync(result, story));
            win.Show(this);
            return Task.CompletedTask;
        };

        ViewModel.RequestWebImportDialog = async () =>
        {
            WebMultiImportOptions? result = null;

            var urlLabel = new TextBlock
            {
                Text = "ลิงก์หน้าเว็บนิยาย หรือหน้าสารบัญ",
                FontSize = 12,
                Foreground = GetThemeBrush("TextSecondaryBrush", "#A1A1A6"),
                Margin = new Thickness(0, 0, 0, 4)
            };
            var urlBox = new TextBox
            {
                PlaceholderText = "วางลิงก์หน้าเนื้อหาตอน หรือหน้าสารบัญนิยาย (http:// หรือ https://)",
                Height = 32,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
            };

            var modeLabel = new TextBlock
            {
                Text = "รูปแบบการนำเข้า",
                FontSize = 12,
                Foreground = GetThemeBrush("TextSecondaryBrush", "#A1A1A6"),
                Margin = new Thickness(0, 12, 0, 4)
            };
            var modeCombo = new ComboBox
            {
                SelectedIndex = 0,
                Height = 32,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                ItemsSource = new[]
                {
                    "ดึงตามจำนวนตอน (ไล่ตามปุ่ม Next / สารบัญ)",
                    "ดึงตามช่วงตอน (เช่น ตอนที่ 1 ถึง 20)"
                }
            };

            var countBox = new TextBox
            {
                Text = "1",
                Width = 80,
                Height = 32,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            var countPanel = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 8,
                Margin = new Thickness(0, 12, 0, 0),
                Children =
                {
                    new TextBlock
                    {
                        Text = "จำนวนตอนที่ต้องการ (1–200):",
                        FontSize = 13,
                        Foreground = GetThemeBrush("TextPrimaryBrush", "#EDEDED"),
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                    },
                    countBox
                }
            };

            var startBox = new TextBox
            {
                Text = "1",
                Width = 80,
                Height = 32,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            var endBox = new TextBox
            {
                Text = "10",
                Width = 80,
                Height = 32,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            var rangePanel = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 8,
                Margin = new Thickness(0, 12, 0, 0),
                IsVisible = false,
                Children =
                {
                    new TextBlock
                    {
                        Text = "ตั้งแต่ตอนที่",
                        FontSize = 13,
                        Foreground = GetThemeBrush("TextPrimaryBrush", "#EDEDED"),
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                    },
                    startBox,
                    new TextBlock
                    {
                        Text = "ถึงตอนที่",
                        FontSize = 13,
                        Foreground = GetThemeBrush("TextPrimaryBrush", "#EDEDED"),
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                    },
                    endBox
                }
            };

            modeCombo.SelectionChanged += (_, _) =>
            {
                bool isRange = modeCombo.SelectedIndex == 1;
                countPanel.IsVisible = !isRange;
                rangePanel.IsVisible = isRange;
            };

            var hintBlock = new TextBlock
            {
                Text = "รองรับทั้งหน้าตอนเดียว (ไล่ตามปุ่มตอนถัดไปอัตโนมัติ), หน้าสารบัญนิยาย และลิงก์แม่แบบ เช่น .../chapter-{n}",
                FontSize = 12,
                Foreground = GetThemeBrush("TextMutedBrush", "#85858B"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 12, 0, 12)
            };

            var errorBlock = new TextBlock
            {
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.Parse("#E5484D")),
                TextWrapping = TextWrapping.Wrap,
                IsVisible = false,
                Margin = new Thickness(0, 0, 0, 12)
            };

            var okBtn = new Button { Content = "นำเข้า", Classes = { "primary" }, Height = 32, Padding = new Thickness(18, 0), VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center };
            var cancelBtn = new Button { Content = "ยกเลิก", Classes = { "ghost" }, Height = 32, Padding = new Thickness(14, 0), VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center };

            var dialog = CreateModalDialog(
                "นำเข้าจาก URL (Reader Mode)",
                480,
                null,
                false,
                new Control[] { urlLabel, urlBox, modeLabel, modeCombo, countPanel, rangePanel, hintBlock, errorBlock },
                cancelBtn,
                okBtn);

            void Submit()
            {
                string rawUrl = urlBox.Text?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(rawUrl))
                {
                    errorBlock.Text = "กรุณาวาง URL หน้าเว็บนิยาย";
                    errorBlock.IsVisible = true;
                    return;
                }

                if (modeCombo.SelectedIndex == 1)
                {
                    if (!int.TryParse(startBox.Text?.Trim(), out int start) ||
                        !int.TryParse(endBox.Text?.Trim(), out int end) ||
                        start < 1 || end < start)
                    {
                        errorBlock.Text = "กรุณาระบุช่วงเลขตอนให้ถูกต้อง (เลขเริ่มต้น >= 1 และไม่มากกว่าเลขสิ้นสุด)";
                        errorBlock.IsVisible = true;
                        return;
                    }

                    if (end - start + 1 > 200)
                    {
                        errorBlock.Text = "ดึงต่อเนื่องได้สูงสุดครั้งละ 200 ตอน";
                        errorBlock.IsVisible = true;
                        return;
                    }

                    result = new WebMultiImportOptions(rawUrl, WebImportRangeMode.ByRange, end - start + 1, start, end);
                }
                else
                {
                    if (!int.TryParse(countBox.Text?.Trim(), out int count) || count < 1 || count > 200)
                    {
                        errorBlock.Text = "กรุณาระบุจำนวนตอนระหว่าง 1 ถึง 200";
                        errorBlock.IsVisible = true;
                        return;
                    }

                    result = new WebMultiImportOptions(rawUrl, WebImportRangeMode.ByCount, count, 1, count);
                }

                dialog.Close();
            }

            okBtn.Click += (_, _) => Submit();
            cancelBtn.Click += (_, _) => dialog.Close();

            void OnInputKeyDown(object? _, KeyEventArgs ke)
            {
                if (ke.Key == Key.Enter) { ke.Handled = true; Submit(); }
                else if (ke.Key == Key.Escape) { ke.Handled = true; dialog.Close(); }
            }

            urlBox.KeyDown += OnInputKeyDown;
            countBox.KeyDown += OnInputKeyDown;
            startBox.KeyDown += OnInputKeyDown;
            endBox.KeyDown += OnInputKeyDown;

            dialog.Loaded += (_, _) => urlBox.Focus();
            await dialog.ShowDialog(this);
            return result;
        };

        ViewModel.RequestSaveFileDialog = async (suggestedFileName) =>
        {
            var topLevel = GetTopLevel(this);
            if (topLevel == null) return null;

            string ext = Path.GetExtension(suggestedFileName).TrimStart('.').ToLowerInvariant();
            FilePickerFileType[]? choices = null;
            if (!string.IsNullOrWhiteSpace(ext))
            {
                string typeName = ext switch
                {
                    "html" => "Web Reader HTML (.html)",
                    "epub" => "EPUB E-Book (.epub)",
                    "md" => "Markdown (.md)",
                    "db" => "SQLite Database (.db)",
                    _ => "Text / Data Files"
                };
                choices = new[]
                {
                    new FilePickerFileType(typeName) { Patterns = new[] { $"*.{ext}" } }
                };
            }

            using var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "บันทึกไฟล์",
                SuggestedFileName = suggestedFileName,
                DefaultExtension = string.IsNullOrWhiteSpace(ext) ? null : ext,
                FileTypeChoices = choices
            });

            return file?.TryGetLocalPath();
        };

        ViewModel.RequestExportContentModeDialog = async (formatLabel) =>
        {
            ExportContentMode? selected = null;
            var msgBlock = new TextBlock
            {
                Text = $"เลือกรูปแบบเนื้อหาสำหรับส่งออกเป็น {formatLabel}:",
                FontSize = 13,
                Foreground = GetThemeBrush("TextSecondaryBrush", "#A1A1A6"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 16)
            };

            var translatedBtn = new Button
            {
                Content = "เฉพาะคำแปลภาษาไทย",
                Classes = { "primary" },
                Height = 32,
                Padding = new Thickness(14, 0),
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            var bilingualBtn = new Button
            {
                Content = "คำแปลควบคู่ต้นฉบับ",
                Height = 32,
                Padding = new Thickness(14, 0),
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            var cancelBtn = new Button
            {
                Content = "ยกเลิก",
                Classes = { "ghost" },
                Height = 32,
                Padding = new Thickness(12, 0),
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
            };

            var dialog = CreateModalDialog("เลือกรูปแบบเนื้อหาที่ส่งออก", 480, null, false, new Control[] { msgBlock }, cancelBtn, bilingualBtn, translatedBtn);
            translatedBtn.Click += (_, _) => { selected = ExportContentMode.TranslatedOnly; dialog.Close(); };
            bilingualBtn.Click += (_, _) => { selected = ExportContentMode.Bilingual; dialog.Close(); };
            cancelBtn.Click += (_, _) => dialog.Close();

            await dialog.ShowDialog(this);
            return selected;
        };

        ViewModel.RequestShowWifiServerDialog = async (server) =>
        {
            var infoBlock = new TextBlock
            {
                Text = "เปิดลิงก์นี้ในเบราว์เซอร์บนโทรศัพท์มือถือที่เชื่อมต่อ Wi-Fi วงเดียวกัน:",
                FontSize = 13,
                Foreground = GetThemeBrush("TextSecondaryBrush", "#A1A1A6"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            };
            var urlBox = new TextBox
            {
                Text = server.LanUrl,
                IsReadOnly = true,
                Height = 34,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(0, 0, 0, 8)
            };
            var hintBlock = new TextBlock
            {
                Text = $"ลิงก์ทดสอบบนเครื่องนี้: {server.AuthenticatedLocalUrl}\nหมายเหตุ: ลิงก์มีรหัสผ่านชั่วคราว (Session Token) เฉพาะเซสชันนี้ · หากมือถือเปิดไม่ได้ในครั้งแรก ให้กดอนุญาต (Allow) ใน Windows Firewall",
                FontSize = 11,
                Foreground = GetThemeBrush("TextMutedBrush", "#85858B"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 16)
            };

            var copyBtn = new Button
            {
                Content = "คัดลอกลิงก์",
                Height = 32,
                Padding = new Thickness(14, 0),
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            var stopBtn = new Button
            {
                Content = "ปิดเซิร์ฟเวอร์ Wi-Fi",
                Classes = { "danger" },
                Height = 32,
                Padding = new Thickness(14, 0),
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            var hideBtn = new Button
            {
                Content = "เปิดค้างไว้",
                Classes = { "primary" },
                Height = 32,
                Padding = new Thickness(16, 0),
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
            };

            var dialog = CreateModalDialog("เซิร์ฟเวอร์อ่านนิยายบนมือถือ (Wi-Fi)", 520, null, false, new Control[] { infoBlock, urlBox, hintBlock }, stopBtn, copyBtn, hideBtn);

            copyBtn.Click += async (_, _) =>
            {
                try
                {
                    var topLevel = GetTopLevel(dialog);
                    if (topLevel?.Clipboard != null)
                    {
                        await topLevel.Clipboard.SetTextAsync(server.LanUrl);
                        copyBtn.Content = "คัดลอกแล้ว ✓";
                    }
                }
                catch (Exception ex)
                {
                    App.LogUnhandledException("WifiDialog.Copy", ex);
                }
            };
            stopBtn.Click += (_, _) =>
            {
                ViewModel.StopWifiServer();
                dialog.Close();
            };
            hideBtn.Click += (_, _) => dialog.Close();

            await dialog.ShowDialog(this);
        };

        ViewModel.RequestOpenFilesDialog = async (title) =>
        {
            var topLevel = GetTopLevel(this);
            if (topLevel == null) return null;

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = true
            });

            var paths = new List<string>(files.Count);
            foreach (var f in files)
            {
                try
                {
                    string? localPath = f.TryGetLocalPath();
                    if (!string.IsNullOrWhiteSpace(localPath))
                    {
                        paths.Add(localPath);
                    }
                }
                finally
                {
                    f.Dispose();
                }
            }
            return paths.ToArray();
        };

        ViewModel.RequestPromptDialog = async (title, message) =>
        {
            string? result = null;
            var inputTextBox = new TextBox
            {
                Text = "",
                Height = 34,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 16),
                CornerRadius = new CornerRadius(6)
            };
            var okBtn = new Button { Content = "ตกลง", Classes = { "primary" }, Height = 32, Padding = new Thickness(18, 0), VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center };
            var cancelBtn = new Button { Content = "ยกเลิก", Classes = { "ghost" }, Height = 32, Padding = new Thickness(14, 0), VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center };
            var messageBlock = new TextBlock { Text = message, FontSize = 13, Foreground = GetThemeBrush("TextSecondaryBrush", "#A1A1A6"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };

            var dialog = CreateModalDialog(title, 440, null, false, new Control[] { messageBlock, inputTextBox }, cancelBtn, okBtn);

            void Submit()
            {
                if (!string.IsNullOrWhiteSpace(inputTextBox.Text))
                {
                    result = inputTextBox.Text.Trim();
                    dialog.Close();
                }
            }

            okBtn.Click += (_, _) => Submit();
            cancelBtn.Click += (_, _) => dialog.Close();
            inputTextBox.KeyDown += (_, ke) =>
            {
                if (ke.Key == Key.Enter) { ke.Handled = true; Submit(); }
                else if (ke.Key == Key.Escape) { ke.Handled = true; dialog.Close(); }
            };
            dialog.Loaded += (_, _) => { inputTextBox.Focus(); };
            await dialog.ShowDialog(this);
            return result;
        };

        ViewModel.RequestConfirmDialog = msg => ShowConfirmDialogAsync(this, msg);

        ViewModel.RequestCopyToClipboard = async (text) =>
        {
            try
            {
                var topLevel = GetTopLevel(this);
                if (topLevel?.Clipboard != null)
                {
                    await topLevel.Clipboard.SetTextAsync(text);
                }
            }
            catch (Exception ex)
            {
                App.LogUnhandledException("MainWindow.CopyToClipboard", ex);
            }
        };

        ViewModel.RequestShowErrorDialog = (errorDetails) =>
        {
            var closeBtn = new Button { Content = "ปิด", Classes = { "primary" }, Height = 32, Padding = new Thickness(20, 0), VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center };
            var copyBtn = new Button { Content = "คัดลอกข้อผิดพลาด", Height = 32, Padding = new Thickness(14, 0), VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center };
            var subheadBlock = new TextBlock { Text = "เกิดข้อผิดพลาดในการแปลหรือเชื่อมต่อ AI กรุณาตรวจสอบรายละเอียดด้านล่าง", FontSize = 12, Foreground = GetThemeBrush("TextSecondaryBrush", "#A1A1A6"), Margin = new Thickness(0, 0, 0, 12) };
            var tb = new TextBox
            {
                Text = errorDetails,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 280,
                Margin = new Thickness(0, 0, 0, 16),
                AcceptsReturn = true,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12),
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Segoe UI, monospace"),
                FontSize = 12,
                Background = GetThemeBrush("EditorBgBrush", "#19191B")
            };

            var dialog = CreateModalDialog("รายละเอียดข้อผิดพลาด", 640, 440, true, new Control[] { subheadBlock, tb }, copyBtn, closeBtn);

            copyBtn.Click += async (_, _) =>
            {
                try
                {
                    var topLevel = GetTopLevel(dialog);
                    if (topLevel?.Clipboard != null)
                    {
                        await topLevel.Clipboard.SetTextAsync(errorDetails);
                        copyBtn.Content = "คัดลอกเรียบร้อย ✓";
                    }
                }
                catch (Exception ex)
                {
                    App.LogUnhandledException("ErrorDialog.Copy", ex);
                }
            };
            closeBtn.Click += (_, _) => dialog.Close();
            dialog.ShowDialog(this);
        };

        // ซิงโครไนซ์การเลือกหลายตอนกับ ViewModel
        ChapterListBox.SelectionChanged += OnChapterListBoxSelectionChanged;

        ViewModel.RequestSelectAllChapters = () =>
        {
            _isInternalSelectionSync = true;
            try
            {
                ChapterListBox.SelectAll();
                var visible = ViewModel.FilteredChapters.ToHashSet();
                foreach (var c in ViewModel.Chapters) c.IsSelected = visible.Contains(c);
            }
            finally
            {
                _isInternalSelectionSync = false;
            }
        };

        ViewModel.RequestClearChapterSelection = () =>
        {
            _isInternalSelectionSync = true;
            try
            {
                ChapterListBox.UnselectAll();
                foreach (var c in ViewModel.Chapters) c.IsSelected = false;
            }
            finally
            {
                _isInternalSelectionSync = false;
            }
        };

        ViewModel.OnFilteredChaptersRefreshed = SyncListBoxSelectionFromViewModel;

        // ตรวจจับการเลื่อนหน้าในโหมดอ่านหนังสือเพื่อควบคุม Auto-hide แถบ Minimal ด้านบน
        ReadingScrollViewer.ScrollChanged += OnReadingScrollChanged;

        // ตรวจจับเมาส์ระดับ Window (Tunnel เท่านั้นเพื่อไม่ให้ทำงาน 2 รอบต่อพิกเซล)
        AddHandler(PointerPressedEvent, OnWindowPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnWindowPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnWindowPointerReleased, RoutingStrategies.Tunnel);
        AddHandler(PointerWheelChangedEvent, OnWindowPointerWheelChanged, RoutingStrategies.Tunnel);
        Deactivated += OnWindowDeactivated;

        SyncListBoxSelectionFromViewModel();
    }

    private void OnReadingScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (ViewModel?.IsFocusMode != true || ReadingTopBar == null) return;
        if (ReadingScrollViewer.Offset.Y <= 30)
        {
            ReadingTopBar.Classes.Set("is-active", true);
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        StopMmbAutoScroll();
        CancelActiveDrag();
    }

    private ScrollViewer? EnsureCachedScrollViewer(TextBox tb, ref ScrollViewer? cache)
        => cache ??= tb.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ViewModel == null || _isWindowClosed) return;

        if (e.PropertyName == nameof(MainViewModel.TranslatedText))
        {
            if (ViewModel.IsTranslating && !ViewModel.IsFocusMode && !ViewModel.Editor.IsParagraphMode && !_autoScrollQueued)
            {
                _autoScrollQueued = true;
                Dispatcher.UIThread.Post(() =>
                {
                    _autoScrollQueued = false;
                    if (_isWindowClosed || ViewModel is not { IsTranslating: true, IsFocusMode: false }) return;
                    var sv = EnsureCachedScrollViewer(TranslatedTextBox, ref _translatedScrollViewer);
                    if (sv == null) return;
                    double maxY = sv.Extent.Height - sv.Viewport.Height;
                    if (maxY > 0 && (maxY - sv.Offset.Y) <= 80.0)
                    {
                        sv.ScrollToEnd();
                    }
                }, DispatcherPriority.Background);
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.IsSidebarVisible))
        {
            if (ViewModel.IsSidebarVisible)
            {
                MainLayoutGrid.ColumnDefinitions[0].Width = new GridLength(_lastSidebarWidth);
                MainLayoutGrid.ColumnDefinitions[1].Width = new GridLength(4);
            }
            else
            {
                double curW = MainLayoutGrid.ColumnDefinitions[0].ActualWidth;
                if (curW is >= 180.0 and <= 520.0)
                {
                    _lastSidebarWidth = Math.Round(curW);
                    ViewModel.Settings.SidebarWidth = _lastSidebarWidth;
                    ViewModel.ScheduleSettingsSave();
                }
                MainLayoutGrid.ColumnDefinitions[0].Width = new GridLength(0);
                MainLayoutGrid.ColumnDefinitions[1].Width = new GridLength(0);
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.IsOriginalPaneVisible) ||
                 e.PropertyName == nameof(MainViewModel.IsTranslatedPaneVisible))
        {
            EditorSplitGrid.ColumnDefinitions[0].Width = ViewModel.OriginalColumnWidth;
            EditorSplitGrid.ColumnDefinitions[1].Width = ViewModel.SplitterColumnWidth;
            EditorSplitGrid.ColumnDefinitions[2].Width = ViewModel.TranslatedColumnWidth;
        }
        else if (e.PropertyName is nameof(MainViewModel.IsFocusMode) or nameof(MainViewModel.IsReadingContinuousSummary))
        {
            StopMmbAutoScroll();
            if (ViewModel.IsFocusMode)
            {
                ReadingScrollViewer?.ScrollToHome();
                ReadingTopBar?.Classes.Set("is-active", true);
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.SelectedChapter))
        {
            if (ViewModel.SelectedChapter != null &&
                !_isInternalSelectionSync &&
                ChapterListBox.SelectedItems != null &&
                !ChapterListBox.SelectedItems.Contains(ViewModel.SelectedChapter))
            {
                _isInternalSelectionSync = true;
                try
                {
                    ChapterListBox.SelectedItems.Clear();
                    ChapterListBox.SelectedItems.Add(ViewModel.SelectedChapter);
                    foreach (var c in ViewModel.Chapters)
                    {
                        c.IsSelected = ReferenceEquals(c, ViewModel.SelectedChapter);
                    }
                }
                finally
                {
                    _isInternalSelectionSync = false;
                }
            }

            if (ViewModel.IsFocusMode)
            {
                ReadingScrollViewer?.ScrollToHome();
                ReadingTopBar?.Classes.Set("is-active", true);
            }
        }
    }

    public void ApplyKeyBindings()
    {
        if (ViewModel == null) return;
        KeyBindings.Clear();

        void AddBinding(string? gestureStr, ICommand command)
        {
            if (string.IsNullOrWhiteSpace(gestureStr)) return;
            try
            {
                var gesture = KeyGesture.Parse(gestureStr);
                if (gesture != null)
                {
                    KeyBindings.Add(new KeyBinding { Gesture = gesture, Command = command });
                }
            }
            catch
            {
                // Ignore invalid gesture syntax
            }
        }

        var s = ViewModel.Settings.Shortkeys;
        AddBinding(s.SaveKey, ViewModel.SaveCurrentChapterCommand);
        AddBinding(s.TranslateKey, ViewModel.StartTranslationCommand);
        AddBinding(s.TranslateAllKey, ViewModel.TranslateAllChaptersCommand);
        AddBinding(s.SearchReplaceKey, ViewModel.OpenSearchReplaceCommand);
        AddBinding(s.FullScreenKey, ViewModel.ToggleFullScreenCommand);
        AddBinding(s.FocusModeKey, ViewModel.ToggleFocusModeCommand);
        AddBinding(s.PrevChapterKey, ViewModel.PreviousChapterCommand);
        AddBinding(s.NextChapterKey, ViewModel.NextChapterCommand);
        AddBinding(s.ToggleSidebarKey, ViewModel.ToggleSidebarCommand);
        AddBinding(s.AddToGlossaryKey, ViewModel.AddSelectedToGlossaryCommand);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (ViewModel is { IsFocusMode: true })
        {
            if (e.Key == Key.Escape)
            {
                ViewModel.ToggleFocusMode();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Left)
            {
                if (ViewModel.PreviousChapterCommand.CanExecute(null))
                {
                    ViewModel.PreviousChapterCommand.Execute(null);
                    e.Handled = true;
                    return;
                }
            }
            if (e.Key == Key.Right)
            {
                if (ViewModel.NextChapterCommand.CanExecute(null))
                {
                    ViewModel.NextChapterCommand.Execute(null);
                    e.Handled = true;
                    return;
                }
            }
        }
        if (e.Key == Key.F2 && ViewModel?.SelectedChapter != null && !ViewModel.SelectedChapter.IsEditingTitle)
        {
            ViewModel.StartRenameChapter(ViewModel.SelectedChapter);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _mmbActive)
        {
            StopMmbAutoScroll();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Z && e.KeyModifiers.HasFlag(KeyModifiers.Control) &&
            FocusManager?.GetFocusedElement() is not TextBox &&
            ViewModel?.CanUndoDeleteChapter == true)
        {
            ViewModel.UndoDeleteChapterCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnChapterTitleDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is TextBlock tb && tb.DataContext is Chapter chapter && ViewModel != null)
        {
            ViewModel.StartRenameChapter(chapter);
            e.Handled = true;
        }
    }

    private void OnChapterContextMenuOpening(object? sender, CancelEventArgs e)
    {
        if (sender is not ContextMenu menu || ViewModel == null) return;

        bool isSummary = ViewModel.IsSummaryModeVisible;
        bool isBusy = ViewModel.IsAnyAiBusy;

        foreach (var mi in menu.Items.OfType<MenuItem>())
        {
            switch (mi.Tag as string)
            {
                case "InsertBefore":
                case "InsertAfter":
                case "Rename":
                    mi.IsEnabled = !isBusy;
                    break;
                case "Translate":
                    mi.IsVisible = !isSummary;
                    mi.Header = ViewModel.TranslateButtonText;
                    mi.IsEnabled = !isBusy;
                    break;
                case "Retranslate":
                    mi.IsVisible = !isSummary;
                    mi.Header = ViewModel.RetranslateMenuText;
                    mi.IsEnabled = !isBusy;
                    break;
                case "Summarize":
                    mi.IsVisible = isSummary;
                    mi.Header = ViewModel.Summary.SummarizeButtonText;
                    mi.IsEnabled = !isBusy;
                    break;
                case "Resummarize":
                    mi.IsVisible = isSummary;
                    mi.Header = ViewModel.Summary.ResummarizeMenuText;
                    mi.IsEnabled = !isBusy;
                    break;
            }
        }
    }

    private async void OnContextInsertChapterBeforeClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null || ViewModel.IsAnyAiBusy) return;
        try
        {
            var target = sender is MenuItem mi ? mi.DataContext as Chapter : null;
            await ViewModel.InsertChapterBeforeAsync(target);
        }
        catch (Exception ex)
        {
            App.LogUnhandledException("MainWindow.InsertChapterBefore", ex);
        }
    }

    private async void OnContextInsertChapterAfterClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null || ViewModel.IsAnyAiBusy) return;
        try
        {
            var target = sender is MenuItem mi ? mi.DataContext as Chapter : null;
            await ViewModel.InsertChapterAfterAsync(target);
        }
        catch (Exception ex)
        {
            App.LogUnhandledException("MainWindow.InsertChapterAfter", ex);
        }
    }

    private async void OnContextTranslateChapterClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null || ViewModel.IsAnyAiBusy) return;
        try
        {
            EnsureSingleContextTarget(sender);
            await ViewModel.StartTranslationAsync();
        }
        catch (Exception ex)
        {
            App.LogUnhandledException("MainWindow.ContextTranslate", ex);
        }
    }

    private async void OnContextRetranslateChapterClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null || ViewModel.IsAnyAiBusy) return;
        try
        {
            EnsureSingleContextTarget(sender);
            await ViewModel.RetranslateAllAsync();
        }
        catch (Exception ex)
        {
            App.LogUnhandledException("MainWindow.ContextRetranslate", ex);
        }
    }

    private async void OnContextSummarizeChapterClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null || ViewModel.IsAnyAiBusy) return;
        try
        {
            EnsureSingleContextTarget(sender);
            await ViewModel.StartSummarizationAsync();
        }
        catch (Exception ex)
        {
            App.LogUnhandledException("MainWindow.ContextSummarize", ex);
        }
    }

    private async void OnContextResummarizeChapterClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null || ViewModel.IsAnyAiBusy) return;
        try
        {
            EnsureSingleContextTarget(sender);
            await ViewModel.ResummarizeAsync();
        }
        catch (Exception ex)
        {
            App.LogUnhandledException("MainWindow.ContextResummarize", ex);
        }
    }

    private void EnsureSingleContextTarget(object? sender)
    {
        if (ViewModel != null &&
            ViewModel.SelectedChaptersCount <= 1 &&
            sender is MenuItem mi &&
            mi.DataContext is Chapter clickedChapter &&
            !ReferenceEquals(ViewModel.SelectedChapter, clickedChapter))
        {
            ViewModel.SelectedChapter = clickedChapter;
        }
    }

    private void OnRenameChapterMenuItemClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.DataContext is Chapter chapter && ViewModel != null)
        {
            ViewModel.StartRenameChapter(chapter);
        }
    }

    private void OnChapterRenameTextBoxLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (tb.IsVisible && tb.IsAttachedToVisualTree())
                {
                    tb.Focus();
                    tb.SelectAll();
                }
            }, DispatcherPriority.Render);
        }
    }

    private async void OnChapterRenameTextBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is TextBox tb && tb.DataContext is Chapter chapter && ViewModel != null)
        {
            try
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    await ViewModel.CommitRenameChapterAsync(chapter);
                }
                else if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    ViewModel.CancelRenameChapter(chapter);
                    ChapterListBox.Focus();
                }
            }
            catch (Exception ex)
            {
                App.LogUnhandledException("MainWindow.RenameKeyDown", ex);
            }
        }
    }

    private async void OnChapterRenameTextBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb && tb.DataContext is Chapter chapter && ViewModel != null)
        {
            if (chapter.IsEditingTitle)
            {
                try
                {
                    await ViewModel.CommitRenameChapterAsync(chapter);
                }
                catch (Exception ex)
                {
                    App.LogUnhandledException("MainWindow.RenameLostFocus", ex);
                }
            }
        }
    }

    private void OnOriginalScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_isSyncingScroll || Math.Abs(e.OffsetDelta.Y) < 0.01 || ViewModel is not { IsSyncScrollEnabled: true, IsBothPanesVisible: true }) return;
        SyncScroll(OriginalTextBox, ref _originalScrollViewer, TranslatedTextBox, ref _translatedScrollViewer);
    }

    private void OnTranslatedScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_isSyncingScroll || Math.Abs(e.OffsetDelta.Y) < 0.01 || ViewModel is not { IsSyncScrollEnabled: true, IsBothPanesVisible: true }) return;
        SyncScroll(TranslatedTextBox, ref _translatedScrollViewer, OriginalTextBox, ref _originalScrollViewer);
    }

    private void SyncScroll(TextBox sourceBox, ref ScrollViewer? sourceCache, TextBox targetBox, ref ScrollViewer? targetCache)
    {
        var sourceSv = EnsureCachedScrollViewer(sourceBox, ref sourceCache);
        var targetSv = EnsureCachedScrollViewer(targetBox, ref targetCache);
        if (sourceSv == null || targetSv == null) return;

        double sourceMaxY = sourceSv.Extent.Height - sourceSv.Viewport.Height;
        double targetMaxY = targetSv.Extent.Height - targetSv.Viewport.Height;
        if (sourceMaxY <= 0 || targetMaxY <= 0) return;

        double ratio = Math.Clamp(sourceSv.Offset.Y / sourceMaxY, 0.0, 1.0);
        double nextY = ratio * targetMaxY;
        if (Math.Abs(targetSv.Offset.Y - nextY) < 0.5) return;

        int gen = ++_scrollSyncGeneration;
        _isSyncingScroll = true;
        try
        {
            targetSv.Offset = new Vector(targetSv.Offset.X, nextY);
        }
        catch
        {
            _isSyncingScroll = false;
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_scrollSyncGeneration == gen)
            {
                _isSyncingScroll = false;
            }
        }, DispatcherPriority.Loaded);
    }

    private void OnTextBoxPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is TextBox tb)
        {
            CheckAndShowGlossaryPopup(tb);
        }
    }

    private void OnTextBoxKeyUp(object? sender, KeyEventArgs e)
    {
        if (sender is TextBox tb)
        {
            CheckAndShowGlossaryPopup(tb);
        }
    }

    private void OnTextBoxPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (GlossaryPopup.IsOpen)
        {
            GlossaryPopup.IsOpen = false;
        }
    }

    private void CheckAndShowGlossaryPopup(TextBox tb)
    {
        if (tb.SelectionStart == tb.SelectionEnd)
        {
            _glossarySelectedText = string.Empty;
            if (GlossaryPopup.IsOpen) GlossaryPopup.IsOpen = false;
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_isWindowClosed) return;
            string selected = tb.SelectedText;
            if (!string.IsNullOrWhiteSpace(selected))
            {
                _glossarySelectedText = selected.Trim();

                var presenter = tb.GetVisualDescendants()
                    .OfType<Avalonia.Controls.Presenters.TextPresenter>()
                    .FirstOrDefault();

                if (presenter?.TextLayout != null)
                {
                    int endIndex = Math.Max(tb.SelectionStart, tb.SelectionEnd);
                    var endCharRect = presenter.TextLayout.HitTestTextPosition(endIndex);

                    var endBottomPoint = presenter.TranslatePoint(new Point(endCharRect.Right, endCharRect.Bottom), tb)
                                         ?? new Point(endCharRect.Right, endCharRect.Bottom);

                    GlossaryPopup.Placement = Avalonia.Controls.PlacementMode.BottomEdgeAlignedLeft;
                    GlossaryPopup.PlacementTarget = tb;
                    GlossaryPopup.PlacementRect = new Rect(endBottomPoint.X - endCharRect.Width, endBottomPoint.Y, 1, 1);
                    GlossaryPopup.HorizontalOffset = 0;
                    GlossaryPopup.VerticalOffset = 0;
                }
                else
                {
                    GlossaryPopup.Placement = Avalonia.Controls.PlacementMode.Bottom;
                    GlossaryPopup.PlacementTarget = tb;
                    GlossaryPopup.HorizontalOffset = 0;
                    GlossaryPopup.VerticalOffset = 0;
                }

                GlossaryPopup.IsOpen = true;
            }
            else
            {
                GlossaryPopup.IsOpen = false;
            }
        });
    }

    private async void OnAddSelectedToGlossaryClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            await AddSelectedOrOpenGlossaryAsync();
        }
        catch (Exception ex)
        {
            App.LogUnhandledException("MainWindow.AddSelectedToGlossary", ex);
        }
    }

    private async Task AddSelectedOrOpenGlossaryAsync()
    {
        GlossaryPopup.IsOpen = false;
        if (ViewModel?.SelectedStory == null) return;

        string? focusedTbSelected = (GetTopLevel(this)?.FocusManager?.GetFocusedElement() as TextBox)?.SelectedText;
        string? readingSelected = ViewModel.IsFocusMode ? ReadingContentTextBlock.SelectedText : null;
        string selected = !string.IsNullOrWhiteSpace(focusedTbSelected)
            ? focusedTbSelected
            : !string.IsNullOrWhiteSpace(readingSelected)
                ? readingSelected
                : !string.IsNullOrWhiteSpace(_glossarySelectedText)
                    ? _glossarySelectedText
                    : !string.IsNullOrWhiteSpace(OriginalTextBox.SelectedText)
                        ? OriginalTextBox.SelectedText
                        : TranslatedTextBox.SelectedText;

        _glossarySelectedText = string.Empty;

        if (string.IsNullOrWhiteSpace(selected))
        {
            await ViewModel.OpenGlossaryAsync();
            return;
        }

        await ShowGlossaryWindowAsync(ViewModel.SelectedStory, selected.Trim());
    }

    private async Task ShowGlossaryWindowAsync(Story story, string? initialSource = null)
    {
        if (ViewModel == null) return;
        var vm = new GlossaryViewModel(ViewModel.Repository, story, initialSource: initialSource);
        var win = new GlossaryWindow(vm);
        await win.ShowDialog(this);
        await ViewModel.Editor.RefreshActiveGlossaryAsync(story.Id, ViewModel.OriginalText);
        if (ViewModel.Editor.IsParagraphMode)
        {
            ViewModel.Editor.SyncParagraphPairs(ViewModel.OriginalText, ViewModel.TranslatedText);
        }
    }

    private void OnChapterListBoxSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ViewModel == null || _isInternalSelectionSync || ViewModel.IsRefreshingFilteredChapters) return;

        var selectedSet = ChapterListBox.SelectedItems?.OfType<Chapter>().ToHashSet() ?? new HashSet<Chapter>();
        foreach (var c in ViewModel.Chapters)
        {
            c.IsSelected = selectedSet.Contains(c);
        }
        ViewModel.NotifyChapterSelectionChanged();

        // โหลดเนื้อหาของตอนล่าสุดที่คลิกเลือกเข้าสู่หน้าต่างแปลด้านขวาทันที
        var newlySelected = e.AddedItems?.OfType<Chapter>().LastOrDefault();
        if (newlySelected != null)
        {
            _isInternalSelectionSync = true;
            try
            {
                ViewModel.SelectedChapter = newlySelected;
            }
            finally
            {
                _isInternalSelectionSync = false;
            }
        }
        else if (selectedSet.Count > 0 && ViewModel.SelectedChapter != null && !selectedSet.Contains(ViewModel.SelectedChapter))
        {
            _isInternalSelectionSync = true;
            try
            {
                ViewModel.SelectedChapter = selectedSet.LastOrDefault();
            }
            finally
            {
                _isInternalSelectionSync = false;
            }
        }
    }

    private void SyncListBoxSelectionFromViewModel()
    {
        if (ViewModel == null) return;
        _isInternalSelectionSync = true;
        try
        {
            ChapterListBox.SelectedItems?.Clear();
            foreach (var c in ViewModel.FilteredChapters.Where(ch => ch.IsSelected))
            {
                ChapterListBox.SelectedItems?.Add(c);
            }
            if (ViewModel.SelectedChapter != null &&
                ViewModel.FilteredChapters.Contains(ViewModel.SelectedChapter) &&
                ChapterListBox.SelectedItems != null &&
                !ChapterListBox.SelectedItems.Contains(ViewModel.SelectedChapter))
            {
                ChapterListBox.SelectedItems.Add(ViewModel.SelectedChapter);
            }
        }
        finally
        {
            _isInternalSelectionSync = false;
        }
    }

    private void OnDragHandlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;

        // อนุญาตให้ลากเฉพาะเมื่อแสดง "ทั้งหมด" และไม่มีการพิมพ์ค้นหา
        if (ViewModel != null && (ViewModel.ChapterStatusFilterIndex != 0 || !string.IsNullOrWhiteSpace(ViewModel.ChapterSearchFilter)))
        {
            return;
        }

        if (sender is Control handle && handle.DataContext is Chapter chapter)
        {
            _draggedChapter = chapter;
            _dragStartPoint = point.Position;
            _isDragging = false;
            _targetChapter = null;

            var selectedList = ViewModel?.Chapters.Where(c => c.IsSelected).ToList() ?? new List<Chapter>();
            _movingChapters = selectedList.Contains(chapter) && selectedList.Count > 1
                ? selectedList
                : new List<Chapter> { chapter };

            _dragCapturedPointer = e.Pointer;
            e.Pointer.Capture(ChapterListBox);
            e.Handled = true;
        }
    }

    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var props = e.GetCurrentPoint(this).Properties;

        if (_mmbActive)
        {
            StopMmbAutoScroll();
            e.Handled = true;
            return;
        }

        if (props.IsMiddleButtonPressed)
        {
            var sv = FindScrollableViewerAt(e.Source as Visual);
            if (sv != null)
            {
                StartMmbAutoScroll(sv, e.GetPosition(DragGhostCanvas), e);
                e.Handled = true;
            }
        }
    }

    private void OnWindowPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_mmbActive)
        {
            StopMmbAutoScroll();
        }

        if (ViewModel != null &&
            (e.KeyModifiers & KeyModifiers.Control) != 0 &&
            Math.Abs(e.Delta.Y) > 0.01)
        {
            GlossaryPopup.IsOpen = false;
            if (e.Delta.Y > 0)
            {
                ViewModel.IncreaseFontSize();
            }
            else
            {
                ViewModel.DecreaseFontSize();
            }
            e.Handled = true;
        }
    }

    private static ScrollViewer? FindScrollableViewerAt(Visual? source)
    {
        var current = source;
        while (current != null)
        {
            if (current is ScrollViewer sv && sv.Extent.Height > sv.Viewport.Height + 1)
            {
                return sv;
            }
            if (current is TextBox tb)
            {
                var innerSv = tb.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
                if (innerSv != null && innerSv.Extent.Height > innerSv.Viewport.Height + 1)
                {
                    return innerSv;
                }
            }
            current = current.GetVisualParent();
        }
        return null;
    }

    private void StartMmbAutoScroll(ScrollViewer sv, Point anchorPos, PointerPressedEventArgs e)
    {
        _mmbScrollViewer = sv;
        _mmbAnchorPoint = anchorPos;
        _mmbCurrentPoint = anchorPos;
        _mmbActive = true;
        _mmbLatched = false;
        _mmbMovedBeyondDeadzone = false;
        _mmbPressTimeUtc = DateTime.UtcNow;
        _mmbStopwatch.Restart();

        _mmbAccentBrush = GetThemeBrush("AccentBrush", "#2563EB");
        _mmbBorderBrush = GetThemeBrush("BorderSubtleBrush", "#27272A");
        _mmbMutedBrush = GetThemeBrush("TextMutedBrush", "#85858B");
        _mmbPrimaryBrush = GetThemeBrush("TextPrimaryBrush", "#EDEDED");

        EnsureMmbCursors();
        _activeMmbCursor = null;
        CollectMmbCursorOverrides(sv, e.Source as Visual);
        _mmbCapturedPointer = e.Pointer;
        e.Pointer.Capture(DragGhostCanvas);

        Canvas.SetLeft(MmbScrollAnchor, anchorPos.X - 18);
        Canvas.SetTop(MmbScrollAnchor, anchorPos.Y - 18);
        MmbScrollAnchor.IsVisible = true;
        DragGhostCanvas.Background = Brushes.Transparent;
        DragGhostCanvas.IsHitTestVisible = true;
        DragGhostCanvas.IsVisible = true;
        UpdateMmbVisuals();

        if (_mmbScrollTimer == null)
        {
            _mmbScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _mmbScrollTimer.Tick += OnMmbScrollTimerTick;
        }
        _mmbScrollTimer.Start();
    }

    private void EnsureMmbCursors()
    {
        if (_mmbCursorIdle != null && _mmbCursorUp != null && _mmbCursorDown != null) return;
        // Win32 maps StandardCursorType.TopSide/BottomSide to IDC_SIZENS (same as SizeNorthSouth), so draw crisp directional cursors.
        _mmbCursorIdle ??= CreateMmbDirectionalCursor(0);
        _mmbCursorUp ??= CreateMmbDirectionalCursor(-1);
        _mmbCursorDown ??= CreateMmbDirectionalCursor(1);
    }

    private static Cursor CreateMmbDirectionalCursor(int direction)
    {
        try
        {
            using var rtb = new RenderTargetBitmap(new PixelSize(32, 32), new Vector(96, 96));
            using (var ctx = rtb.CreateDrawingContext())
            {
                var haloPen = new Pen(Brushes.White, 2.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
                var fill = new SolidColorBrush(direction == 0 ? Color.Parse("#18181B") : Color.Parse("#2563EB"));

                static StreamGeometry Poly(params Point[] pts)
                {
                    var g = new StreamGeometry();
                    using var gc = g.Open();
                    gc.BeginFigure(pts[0], isFilled: true);
                    for (int i = 1; i < pts.Length; i++) gc.LineTo(pts[i]);
                    gc.EndFigure(isClosed: true);
                    return g;
                }

                void DrawOutlined(Geometry g)
                {
                    ctx.DrawGeometry(null, haloPen, g);
                    ctx.DrawGeometry(fill, null, g);
                }

                void DrawDot(Point center, double radius)
                {
                    ctx.DrawEllipse(Brushes.White, null, center, radius + 1.4, radius + 1.4);
                    ctx.DrawEllipse(fill, null, center, radius, radius);
                }

                if (direction == 0)
                {
                    DrawOutlined(Poly(new Point(16, 4), new Point(10.5, 11), new Point(21.5, 11)));
                    DrawDot(new Point(16, 16), 2.2);
                    DrawOutlined(Poly(new Point(16, 28), new Point(10.5, 21), new Point(21.5, 21)));
                }
                else if (direction < 0)
                {
                    DrawOutlined(Poly(
                        new Point(16, 3), new Point(9, 12), new Point(13.5, 12),
                        new Point(13.5, 19.5), new Point(18.5, 19.5),
                        new Point(18.5, 12), new Point(23, 12)));
                    DrawDot(new Point(16, 25), 2.0);
                }
                else
                {
                    DrawOutlined(Poly(
                        new Point(16, 29), new Point(9, 20), new Point(13.5, 20),
                        new Point(13.5, 12.5), new Point(18.5, 12.5),
                        new Point(18.5, 20), new Point(23, 20)));
                    DrawDot(new Point(16, 7), 2.0);
                }
            }

            return new Cursor(rtb, new PixelPoint(16, 16));
        }
        catch
        {
            return new Cursor(StandardCursorType.SizeNorthSouth);
        }
    }

    private void CollectMmbCursorOverrides(ScrollViewer sv, Visual? source)
    {
        _mmbCursorOverrides.Clear();
        var seen = new HashSet<InputElement>();
        void Add(Visual? v)
        {
            if (v is InputElement ie && seen.Add(ie))
            {
                _mmbCursorOverrides.Add((ie, ie.GetBaseValue(CursorProperty)));
            }
        }

        Add(sv);
        Add(source);
        for (var cur = source; cur != null && !ReferenceEquals(cur, this); cur = cur.GetVisualParent())
        {
            if (cur is TextBox or SelectableTextBlock or ScrollViewer or Avalonia.Controls.Presenters.TextPresenter)
            {
                Add(cur);
            }
            if (cur is TextBox tb)
            {
                foreach (var tp in tb.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.TextPresenter>())
                {
                    Add(tp);
                }
                break;
            }
        }

        Add(OriginalTextBox);
        Add(TranslatedTextBox);
        Add(ReadingContentTextBlock);
        foreach (var tp in OriginalTextBox.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.TextPresenter>()) Add(tp);
        foreach (var tp in TranslatedTextBox.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.TextPresenter>()) Add(tp);
    }

    private void ApplyMmbCursor(Cursor? cursor)
    {
        if (cursor == null || ReferenceEquals(_activeMmbCursor, cursor)) return;
        _activeMmbCursor = cursor;
        Cursor = cursor;
        DragGhostCanvas.Cursor = cursor;
        foreach (var (el, _) in _mmbCursorOverrides)
        {
            el.Cursor = cursor;
        }
    }

    private void StopMmbAutoScroll()
    {
        _mmbActive = false;
        _mmbLatched = false;
        _mmbScrollViewer = null;
        _activeMmbCursor = null;
        _mmbStopwatch.Stop();
        _mmbScrollTimer?.Stop();

        if (_mmbCapturedPointer?.Captured == DragGhostCanvas)
        {
            _mmbCapturedPointer.Capture(null);
        }
        _mmbCapturedPointer = null;

        MmbScrollAnchor.IsVisible = false;
        MmbTetherLine.IsVisible = false;
        MmbCursorDot.IsVisible = false;
        MmbSpeedBadge.IsVisible = false;
        DragGhostCanvas.IsHitTestVisible = false;
        DragGhostCanvas.Background = null;
        DragGhostCanvas.ClearValue(CursorProperty);
        foreach (var (el, prevLocal) in _mmbCursorOverrides)
        {
            if (!prevLocal.HasValue)
            {
                el.ClearValue(CursorProperty);
            }
            else
            {
                el.SetValue(CursorProperty, prevLocal.Value);
            }
        }
        _mmbCursorOverrides.Clear();
        ClearValue(CursorProperty);
    }

    private void UpdateMmbVisuals()
    {
        var accentBrush = _mmbAccentBrush ??= GetThemeBrush("AccentBrush", "#2563EB");
        var borderBrush = _mmbBorderBrush ??= GetThemeBrush("BorderSubtleBrush", "#27272A");
        var mutedBrush = _mmbMutedBrush ??= GetThemeBrush("TextMutedBrush", "#85858B");
        var primaryBrush = _mmbPrimaryBrush ??= GetThemeBrush("TextPrimaryBrush", "#EDEDED");

        double dy = _mmbCurrentPoint.Y - _mmbAnchorPoint.Y;
        const double deadzone = 8.0;
        if (Math.Abs(dy) <= deadzone)
        {
            ApplyMmbCursor(_mmbCursorIdle);
            MmbScrollAnchor.BorderBrush = borderBrush;
            MmbCenterDot.Fill = primaryBrush;
            MmbUpArrow.Stroke = mutedBrush;
            MmbUpArrow.Opacity = 0.65;
            MmbDownArrow.Stroke = mutedBrush;
            MmbDownArrow.Opacity = 0.65;
            MmbTetherLine.IsVisible = false;
            MmbCursorDot.IsVisible = false;
            MmbSpeedBadge.IsVisible = false;
            return;
        }

        bool isDown = dy > 0;
        ApplyMmbCursor(isDown ? _mmbCursorDown : _mmbCursorUp);
        MmbScrollAnchor.BorderBrush = accentBrush;
        MmbCenterDot.Fill = accentBrush;
        MmbUpArrow.Stroke = isDown ? mutedBrush : accentBrush;
        MmbUpArrow.Opacity = isDown ? 0.30 : 1.0;
        MmbDownArrow.Stroke = isDown ? accentBrush : mutedBrush;
        MmbDownArrow.Opacity = isDown ? 1.0 : 0.30;

        double vx = _mmbCurrentPoint.X - _mmbAnchorPoint.X;
        double vy = _mmbCurrentPoint.Y - _mmbAnchorPoint.Y;
        double dist = Math.Sqrt(vx * vx + vy * vy);
        if (dist > 20.0)
        {
            double ux = vx / dist;
            double uy = vy / dist;
            MmbTetherLine.StartPoint = new Point(_mmbAnchorPoint.X + ux * 18.0, _mmbAnchorPoint.Y + uy * 18.0);
            MmbTetherLine.EndPoint = _mmbCurrentPoint;
            MmbTetherLine.IsVisible = true;
            Canvas.SetLeft(MmbCursorDot, _mmbCurrentPoint.X - 3);
            Canvas.SetTop(MmbCursorDot, _mmbCurrentPoint.Y - 3);
            MmbCursorDot.IsVisible = true;
        }
        else
        {
            MmbTetherLine.IsVisible = false;
            MmbCursorDot.IsVisible = false;
        }

        double deltaPx = ComputeMmbScrollDeltaPx(Math.Abs(dy));
        double speedRatio = Math.Clamp(deltaPx / 4.0, 0.2, 25.0);
        MmbSpeedText.Text = $"{speedRatio:0.0}×";
        double canvasWidth = DragGhostCanvas.Bounds.Width > 0 ? DragGhostCanvas.Bounds.Width : Bounds.Width;
        double badgeX = _mmbAnchorPoint.X + 86 > canvasWidth
            ? Math.Max(8, _mmbAnchorPoint.X - 72)
            : _mmbAnchorPoint.X + 24;
        Canvas.SetLeft(MmbSpeedBadge, badgeX);
        Canvas.SetTop(MmbSpeedBadge, _mmbAnchorPoint.Y - 11);
        MmbSpeedBadge.IsVisible = true;
    }

    private double ComputeMmbScrollDeltaPx(double absDy)
    {
        double effectiveMag = Math.Max(0, absDy - 8.0);
        double sensitivity = ViewModel?.MmbScrollSensitivity ?? 1.0;
        return Math.Pow(effectiveMag * 0.22, 1.35) * sensitivity;
    }

    private void OnMmbScrollTimerTick(object? sender, EventArgs e)
    {
        if (!_mmbActive || _mmbScrollViewer == null) return;

        double elapsedSeconds = _mmbStopwatch.Elapsed.TotalSeconds;
        _mmbStopwatch.Restart();

        double dy = _mmbCurrentPoint.Y - _mmbAnchorPoint.Y;
        const double deadzone = 8.0;
        if (Math.Abs(dy) <= deadzone) return;

        double frameScale = elapsedSeconds > 0 ? Math.Clamp(elapsedSeconds * 60.0, 0.25, 3.0) : 1.0;
        double delta = Math.Sign(dy) * ComputeMmbScrollDeltaPx(Math.Abs(dy)) * frameScale;

        double maxY = Math.Max(0, _mmbScrollViewer.Extent.Height - _mmbScrollViewer.Viewport.Height);
        double nextY = Math.Clamp(_mmbScrollViewer.Offset.Y + delta, 0, maxY);
        _mmbScrollViewer.Offset = new Vector(_mmbScrollViewer.Offset.X, nextY);
    }

    private void OnDragEdgeScrollTimerTick(object? sender, EventArgs e)
    {
        if (!_isDragging || _dragEdgeScrollDirection == 0) return;
        _chapterListScrollViewer ??= ChapterListBox.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (_chapterListScrollViewer == null) return;

        double maxY = Math.Max(0, _chapterListScrollViewer.Extent.Height - _chapterListScrollViewer.Viewport.Height);
        double nextY = Math.Clamp(_chapterListScrollViewer.Offset.Y + (_dragEdgeScrollDirection * 6.0), 0, maxY);
        _chapterListScrollViewer.Offset = new Vector(_chapterListScrollViewer.Offset.X, nextY);
    }

    private void OnWindowPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_mmbActive)
        {
            _mmbCurrentPoint = e.GetPosition(DragGhostCanvas);
            if (Math.Abs(_mmbCurrentPoint.Y - _mmbAnchorPoint.Y) > 8.0)
            {
                _mmbMovedBeyondDeadzone = true;
            }
            UpdateMmbVisuals();
        }

        if (ViewModel?.IsFocusMode == true && ReadingTopBar != null && !_mmbActive)
        {
            var pt = e.GetPosition(this);
            bool nearTop = pt.Y <= 60;
            if (nearTop || (ReadingScrollViewer?.Offset.Y ?? 0) <= 30)
            {
                ReadingTopBar.Classes.Set("is-active", true);
            }
            else
            {
                ReadingTopBar.Classes.Set("is-active", false);
            }
        }

        if (_draggedChapter == null) return;

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            _ = EndDrag(null);
            return;
        }

        var currentPoint = point.Position;
        if (!_isDragging)
        {
            if (Math.Abs(currentPoint.Y - _dragStartPoint.Y) > 5 || Math.Abs(currentPoint.X - _dragStartPoint.X) > 5)
            {
                _isDragging = true;
                DragGhostBorder.IsVisible = true;
                DragGhostCanvas.IsVisible = true;

                if (_movingChapters.Count > 1)
                {
                    DragGhostText.Text = $"{_movingChapters[0].Title} (+อีก {_movingChapters.Count - 1} ตอน)";
                }
                else
                {
                    DragGhostText.Text = _movingChapters.FirstOrDefault()?.Title ?? _draggedChapter?.Title ?? "";
                }
            }
            else
            {
                return;
            }
        }

        // เคลื่อนที่ Floating Drag Ghost Card ตามพิกัดเมาส์
        var canvasPt = e.GetPosition(DragGhostCanvas);
        Canvas.SetLeft(DragGhostBorder, canvasPt.X + 16);
        Canvas.SetTop(DragGhostBorder, canvasPt.Y - 14);

        // Edge Auto-scroll 28px บน/ล่างของ ChapterListBox
        var listPos = e.GetPosition(ChapterListBox);
        const double edgeZonePx = 28.0;
        if (listPos.Y >= -32.0 && listPos.Y < edgeZonePx)
        {
            _dragEdgeScrollDirection = -1;
            if (_dragEdgeScrollTimer == null)
            {
                _dragEdgeScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                _dragEdgeScrollTimer.Tick += OnDragEdgeScrollTimerTick;
            }
            if (!_dragEdgeScrollTimer.IsEnabled) _dragEdgeScrollTimer.Start();
        }
        else if (listPos.Y > ChapterListBox.Bounds.Height - edgeZonePx && listPos.Y <= ChapterListBox.Bounds.Height + 32.0)
        {
            _dragEdgeScrollDirection = 1;
            if (_dragEdgeScrollTimer == null)
            {
                _dragEdgeScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                _dragEdgeScrollTimer.Tick += OnDragEdgeScrollTimerTick;
            }
            if (!_dragEdgeScrollTimer.IsEnabled) _dragEdgeScrollTimer.Start();
        }
        else
        {
            _dragEdgeScrollDirection = 0;
            _dragEdgeScrollTimer?.Stop();
        }
        var items = ChapterListBox.GetVisualDescendants().OfType<ListBoxItem>().Where(i => i.IsVisible).ToList();
        ClearDragIndicator();
        _targetChapter = null;

        if (items.Count > 0 && listPos.X >= -60 && listPos.X <= ChapterListBox.Bounds.Width + 60)
        {
            ListBoxItem? targetItem = null;
            foreach (var item in items)
            {
                var itemPos = item.TranslatePoint(new Point(0, 0), ChapterListBox);
                if (itemPos.HasValue)
                {
                    double top = itemPos.Value.Y;
                    double bottom = top + item.Bounds.Height;
                    if (listPos.Y >= top && listPos.Y <= bottom)
                    {
                        targetItem = item;
                        _dropAfter = (listPos.Y - top) > (item.Bounds.Height / 2.0);
                        break;
                    }
                }
            }

            if (targetItem == null)
            {
                if (listPos.Y < 0)
                {
                    targetItem = items.First();
                    _dropAfter = false;
                }
                else if (listPos.Y > ChapterListBox.Bounds.Height)
                {
                    targetItem = items.Last();
                    _dropAfter = true;
                }
            }

            if (targetItem != null && targetItem.DataContext is Chapter targetCh)
            {
                if (!_movingChapters.Contains(targetCh))
                {
                    _targetChapter = targetCh;
                    _currentIndicatorItem = targetItem;
                    targetItem.BorderBrush = _dragIndicatorBrush;
                    targetItem.BorderThickness = _dropAfter ? new Thickness(0, 0, 0, 2) : new Thickness(0, 2, 0, 0);
                }
            }
        }
    }

    private async void OnWindowPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        try
        {
            if (_mmbActive && !_mmbLatched && e.InitialPressMouseButton == MouseButton.Middle)
            {
                var elapsedMs = (DateTime.UtcNow - _mmbPressTimeUtc).TotalMilliseconds;
                if (_mmbMovedBeyondDeadzone || elapsedMs > 250)
                {
                    StopMmbAutoScroll();
                }
                else
                {
                    _mmbLatched = true;
                    if (_mmbCapturedPointer?.Captured == DragGhostCanvas)
                    {
                        _mmbCapturedPointer.Capture(null);
                    }
                    _mmbCapturedPointer = null;
                }
                e.Handled = true;
                return;
            }

            if (_draggedChapter == null) return;
            await EndDrag(e);
        }
        catch (Exception ex)
        {
            App.LogUnhandledException("MainWindow.PointerReleased", ex);
        }
    }

    private async Task EndDrag(PointerReleasedEventArgs? e)
    {
        bool wasDragging = _isDragging;
        var target = _targetChapter;
        bool dropAfter = _dropAfter;
        var toMove = new List<Chapter>(_movingChapters);

        CancelActiveDrag();

        if (wasDragging && target != null && ViewModel != null && toMove.Count > 0)
        {
            await ViewModel.ReorderChaptersAsync(toMove, target, dropAfter);
            SyncListBoxSelectionFromViewModel();
        }

        if (e != null)
        {
            e.Handled = true;
        }
    }

    private void CancelActiveDrag()
    {
        _dragEdgeScrollDirection = 0;
        _dragEdgeScrollTimer?.Stop();
        if (_dragCapturedPointer?.Captured != null)
        {
            _dragCapturedPointer.Capture(null);
        }
        _dragCapturedPointer = null;
        ClearDragIndicator();
        DragGhostBorder.IsVisible = false;
        ClearValue(CursorProperty);
        ResetDragState();
    }

    private void ClearDragIndicator()
    {
        if (_currentIndicatorItem != null)
        {
            _currentIndicatorItem.BorderThickness = new Thickness(0);
            _currentIndicatorItem.BorderBrush = null;
            _currentIndicatorItem = null;
        }
    }

    private void ResetDragState()
    {
        _isDragging = false;
        _draggedChapter = null;
        _targetChapter = null;
        _movingChapters.Clear();
    }

    internal static async Task<bool> ShowConfirmDialogAsync(Window owner, string message)
    {
        bool result = false;
        var okBtn = new Button { Content = "ยืนยัน", Classes = { "primary" }, Height = 32, Padding = new Thickness(18, 0), VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center };
        var cancelBtn = new Button { Content = "ยกเลิก", Classes = { "ghost" }, Height = 32, Padding = new Thickness(14, 0), VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center };
        var messageBlock = new TextBlock { Text = message, FontSize = 13, Foreground = GetThemeBrush("TextSecondaryBrush", "#A1A1A6"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 20) };

        var dialog = CreateModalDialog("ยืนยันการดำเนินการ", 420, null, false, new Control[] { messageBlock }, cancelBtn, okBtn);

        okBtn.Click += (_, _) => { result = true; dialog.Close(); };
        cancelBtn.Click += (_, _) => dialog.Close();
        dialog.KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter) { ke.Handled = true; result = true; dialog.Close(); }
        };
        await dialog.ShowDialog(owner);
        return result;
    }

    private static Window CreateModalDialog(string title, double width, double? height, bool canResize, Control[] bodyControls, params Button[] buttons)
    {
        var dialog = new Window
        {
            Title = title,
            Width = width,
            SizeToContent = height.HasValue ? SizeToContent.Manual : SizeToContent.Height,
            CanResize = canResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            WindowDecorations = Avalonia.Controls.WindowDecorations.None,
            Background = Brushes.Transparent,
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent }
        };
        if (height.HasValue) dialog.Height = height.Value;

        var closeBtn = new Button
        {
            Content = "✕",
            Classes = { "ghost" },
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            FontSize = 12,
            Foreground = GetThemeBrush("TextMutedBrush", "#85858B"),
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        closeBtn.Click += (_, _) => dialog.Close();
        dialog.KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Escape) { ke.Handled = true; dialog.Close(); }
        };

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*, Auto"),
            Margin = new Thickness(0, 0, 0, 10)
        };
        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = GetThemeBrush("TextPrimaryBrush", "#EDEDED"),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        Grid.SetColumn(titleBlock, 0);
        Grid.SetColumn(closeBtn, 1);
        headerGrid.Children.Add(titleBlock);
        headerGrid.Children.Add(closeBtn);
        headerGrid.PointerPressed += (_, pe) =>
        {
            if (pe.GetCurrentPoint(dialog).Properties.IsLeftButtonPressed)
            {
                dialog.BeginMoveDrag(pe);
            }
        };

        var actionsPanel = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8
        };
        foreach (var btn in buttons) actionsPanel.Children.Add(btn);

        var contentStack = new StackPanel();
        contentStack.Children.Add(headerGrid);
        foreach (var ctrl in bodyControls) contentStack.Children.Add(ctrl);
        contentStack.Children.Add(actionsPanel);

        dialog.Content = new Border
        {
            Background = GetThemeBrush("CardBgBrush", "#19191B"),
            BorderBrush = GetThemeBrush("BorderSubtleBrush", "#27272A"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            BoxShadow = new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 8, Blur = 24, Spread = 0, Color = Color.Parse("#60000000") }),
            Margin = new Thickness(12),
            Padding = new Thickness(20),
            Child = contentStack
        };

        return dialog;
    }

    private static IBrush GetThemeBrush(string resourceKey, string fallbackHex)
    {
        if (Application.Current?.Resources.TryGetResource(resourceKey, null, out var val) == true && val is IBrush brush)
        {
            return brush;
        }
        return new SolidColorBrush(Color.Parse(fallbackHex));
    }
}
