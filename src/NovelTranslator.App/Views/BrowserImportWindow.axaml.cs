using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;
using NovelTranslator.Core.Export;

namespace NovelTranslator.App.Views;

public partial class BrowserImportWindow : Window
{
    private readonly string? _initialUrl;
    private readonly Func<WebChapterResult, Task> _onImported;
    private bool _isBusy;
    private bool _isClosing;
    private CoreWebView2? _boundCore;
    private CancellationTokenSource? _importCts;
    private TaskCompletionSource<bool>? _pendingNavTcs;

    public BrowserImportWindow() : this((WebMultiImportOptions?)null, _ => Task.CompletedTask) { }

    public BrowserImportWindow(string? initialUrl, Func<WebChapterResult, Task> onImported)
        : this(string.IsNullOrWhiteSpace(initialUrl) ? null : new WebMultiImportOptions(initialUrl), onImported)
    {
    }

    public BrowserImportWindow(WebMultiImportOptions? initialOptions, Func<WebChapterResult, Task> onImported)
    {
        _onImported = onImported;
        InitializeComponent();

        if (initialOptions != null)
        {
            string url = initialOptions.Url?.Trim() ?? string.Empty;
            if (WebChapterImportService.IsTemplateUrl(url))
            {
                int firstNum = initialOptions.Mode == WebImportRangeMode.ByRange
                    ? Math.Max(1, initialOptions.StartChapter)
                    : 1;
                url = WebChapterImportService.TryReplaceUrlChapterNumber(url, firstNum) ?? url;
            }

            _initialUrl = url;
            if (!string.IsNullOrWhiteSpace(url))
            {
                UrlTextBox.Text = url;
            }

            if (initialOptions.Mode == WebImportRangeMode.ByRange)
            {
                ImportModeCombo.SelectedIndex = 1;
                RangeStartBox.Text = Math.Max(1, initialOptions.StartChapter).ToString();
                RangeEndBox.Text = Math.Max(1, initialOptions.EndChapter).ToString();
            }
            else
            {
                ImportModeCombo.SelectedIndex = 0;
                ChapterCountBox.Text = Math.Clamp(initialOptions.Count, 1, 200).ToString();
            }
            UpdateImportModePanels();
        }

        Loaded += OnLoaded;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        _isClosing = true;
        Loaded -= OnLoaded;
        WebView.CoreWebView2Ready -= OnCoreWebView2Ready;
        WebView.ProcessFailedNotice -= OnWebViewProcessFailedNotice;
        DetachCoreEvents();
        _importCts?.Cancel();
        var pending = Interlocked.Exchange(ref _pendingNavTcs, null);
        pending?.TrySetCanceled();
        base.OnClosing(e);
    }

    private void DetachCoreEvents()
    {
        if (_boundCore == null) return;
        try
        {
            _boundCore.SourceChanged -= OnCoreSourceChanged;
            _boundCore.NavigationStarting -= OnCoreNavigationStarting;
            _boundCore.FrameNavigationStarting -= OnCoreFrameNavigationStarting;
            _boundCore.NewWindowRequested -= OnCoreNewWindowRequested;
            _boundCore.DownloadStarting -= OnCoreDownloadStarting;
            _boundCore.PermissionRequested -= OnCorePermissionRequested;
            _boundCore.NavigationCompleted -= OnCoreNavigationCompleted;
        }
        catch
        {
            // Ignore if CoreWebView2 was already disposed by controller close
        }
        _boundCore = null;
    }

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (_isClosing) return;
        WebView.CoreWebView2Ready += OnCoreWebView2Ready;
        WebView.ProcessFailedNotice += OnWebViewProcessFailedNotice;
        try
        {
            await WebView.InitializeAsync(_initialUrl);
            if (!_isClosing && string.IsNullOrWhiteSpace(_initialUrl))
            {
                StatusText.Text = "พร้อมใช้งาน — วาง URL ด้านบนแล้วกด Enter เพื่อเปิดหน้าเว็บ";
            }
        }
        catch (Exception ex)
        {
            if (!_isClosing)
            {
                StatusText.Text = $"ไม่สามารถเปิด WebView2 ได้ (กรุณาตรวจสอบ Microsoft Edge WebView2 Runtime): {ex.Message}";
            }
        }
    }

    private void OnWebViewProcessFailedNotice(string message)
    {
        if (!_isClosing)
        {
            StatusText.Text = message;
        }
    }

    internal static bool IsAllowedNavigationUri(string? rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri)) return false;
        if (string.Equals(rawUri.Trim(), "about:blank", StringComparison.OrdinalIgnoreCase)) return true;
        return Uri.TryCreate(rawUri.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !WebChapterImportService.IsBlockedUri(uri);
    }

    private void OnCoreWebView2Ready()
    {
        var core = WebView.CoreWebView2;
        if (core == null || _isClosing) return;

        DetachCoreEvents();
        _boundCore = core;

        core.SourceChanged += OnCoreSourceChanged;
        core.NavigationStarting += OnCoreNavigationStarting;
        core.FrameNavigationStarting += OnCoreFrameNavigationStarting;
        core.NewWindowRequested += OnCoreNewWindowRequested;
        core.DownloadStarting += OnCoreDownloadStarting;
        core.PermissionRequested += OnCorePermissionRequested;
        core.NavigationCompleted += OnCoreNavigationCompleted;
    }

    private void OnCoreSourceChanged(object? sender, CoreWebView2SourceChangedEventArgs args)
    {
        string source = (sender as CoreWebView2)?.Source ?? string.Empty;
        Dispatcher.UIThread.Post(() =>
        {
            if (_isClosing) return;
            UrlTextBox.Text = source;
            UpdateNavButtons();
        });
    }

    private void OnCoreNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!IsAllowedNavigationUri(args.Uri))
        {
            args.Cancel = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (_isClosing) return;
                StatusText.Text = "บล็อกการนำทางไปยังที่อยู่ภายในหรือโปรโตคอลที่ไม่ปลอดภัย";
                UpdateNavButtons();
            });
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_isClosing) return;
            if (!_isBusy)
            {
                StatusText.Text = "กำลังโหลดหน้าเว็บ...";
            }
            UpdateNavButtons();
        });
    }

    private static void OnCoreFrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!IsAllowedNavigationUri(args.Uri))
        {
            args.Cancel = true;
        }
    }

    private void OnCoreNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        string targetUri = args.Uri;
        Dispatcher.UIThread.Post(() =>
        {
            if (_isClosing) return;
            if (IsAllowedNavigationUri(targetUri))
            {
                WebView.Navigate(targetUri);
            }
            else
            {
                StatusText.Text = "บล็อกหน้าต่างป๊อปอัปหรือลิงก์ที่อาจไม่ปลอดภัย";
            }
        });
    }

    private void OnCoreDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs args)
    {
        args.Cancel = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (_isClosing) return;
            StatusText.Text = "บล็อกการดาวน์โหลดไฟล์อัตโนมัติเพื่อความปลอดภัย";
        });
    }

    private static void OnCorePermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs args)
    {
        args.State = CoreWebView2PermissionState.Deny;
    }

    private void OnCoreNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        bool isSuccess = args.IsSuccess;
        string docTitle = string.Empty;
        string errStatus = args.WebErrorStatus.ToString();
        if (isSuccess && sender is CoreWebView2 core)
        {
            try { docTitle = core.DocumentTitle ?? string.Empty; } catch { }
        }

        var tcs = Interlocked.Exchange(ref _pendingNavTcs, null);
        tcs?.TrySetResult(isSuccess);

        Dispatcher.UIThread.Post(() =>
        {
            if (_isClosing) return;
            UpdateNavButtons();
            if (!_isBusy)
            {
                StatusText.Text = isSuccess
                    ? $"โหลดเสร็จแล้ว: {docTitle}"
                    : $"โหลดหน้าเว็บมีปัญหา (รหัส {errStatus})";
            }
        });
    }

    private void UpdateNavButtons()
    {
        var core = WebView.CoreWebView2;
        BackButton.IsEnabled = core?.CanGoBack == true;
        ForwardButton.IsEnabled = core?.CanGoForward == true;
    }

    private void OnImportModeChanged(object? sender, SelectionChangedEventArgs e)
        => UpdateImportModePanels();

    private void UpdateImportModePanels()
    {
        if (CountPanel == null || RangePanel == null || ImportModeCombo == null) return;
        bool isRange = ImportModeCombo.SelectedIndex == 1;
        CountPanel.IsVisible = !isRange;
        RangePanel.IsVisible = isRange;
    }

    private void OnBackClicked(object? sender, RoutedEventArgs e) => WebView.CoreWebView2?.GoBack();
    private void OnForwardClicked(object? sender, RoutedEventArgs e) => WebView.CoreWebView2?.GoForward();
    private void OnReloadClicked(object? sender, RoutedEventArgs e) => WebView.CoreWebView2?.Reload();

    private void OnUrlKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            string rawUrl = UrlTextBox.Text?.Trim() ?? string.Empty;
            if (!rawUrl.Contains("://", StringComparison.Ordinal) &&
                !string.Equals(rawUrl, "about:blank", StringComparison.OrdinalIgnoreCase))
            {
                rawUrl = "https://" + rawUrl;
            }
            if (!IsAllowedNavigationUri(rawUrl))
            {
                StatusText.Text = "ไม่อนุญาตให้เปิด URL นี้ (รองรับเฉพาะเว็บ http/https สาธารณะเท่านั้น)";
                return;
            }
            WebView.Navigate(rawUrl);
        }
    }

    private async void OnImportKeepOpenClicked(object? sender, RoutedEventArgs e)
        => await ImportCurrentPageAsync(closeAfterImport: false);

    private async void OnImportAndCloseClicked(object? sender, RoutedEventArgs e)
        => await ImportCurrentPageAsync(closeAfterImport: true);

    private void OnStopImportClicked(object? sender, RoutedEventArgs e)
    {
        _importCts?.Cancel();
        StatusText.Text = "กำลังหยุดการดึงเนื้อหา...";
    }

    private static string NormalizeVisitedUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.ToString() : url;

    private string GetEffectiveBrowserUrl()
    {
        string? source = WebView.CoreWebView2?.Source;
        if (!string.IsNullOrWhiteSpace(source) &&
            !string.Equals(source, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            return source;
        }
        return UrlTextBox.Text?.Trim() ?? string.Empty;
    }

    private bool TryBuildImportOptions(out WebMultiImportOptions? options, out string error)
    {
        options = null;
        error = string.Empty;
        string url = GetEffectiveBrowserUrl();
        if (string.IsNullOrWhiteSpace(url))
        {
            error = "กรุณาวาง URL หน้าเว็บนิยายก่อนดึงเนื้อหา";
            return false;
        }

        if (ImportModeCombo.SelectedIndex == 1)
        {
            if (!int.TryParse(RangeStartBox.Text?.Trim(), out int start) ||
                !int.TryParse(RangeEndBox.Text?.Trim(), out int end) ||
                start < 1 || end < start)
            {
                error = "กรุณาระบุช่วงเลขตอนให้ถูกต้อง (เริ่มต้น >= 1 และไม่เกินเลขสิ้นสุด)";
                return false;
            }
            if (end - start + 1 > 200)
            {
                error = "ดึงต่อเนื่องได้สูงสุดครั้งละ 200 ตอน";
                return false;
            }
            options = new WebMultiImportOptions(url, WebImportRangeMode.ByRange, end - start + 1, start, end);
            return true;
        }

        if (!int.TryParse(ChapterCountBox.Text?.Trim(), out int count) || count < 1 || count > 200)
        {
            error = "กรุณาระบุจำนวนตอนระหว่าง 1 ถึง 200";
            return false;
        }
        options = new WebMultiImportOptions(url, WebImportRangeMode.ByCount, count, 1, count);
        return true;
    }

    private void SetBusyState(bool busy)
    {
        _isBusy = busy;
        KeepOpenButton.IsEnabled = !busy;
        ImportCloseButton.IsEnabled = !busy;
        ImportModeCombo.IsEnabled = !busy;
        ChapterCountBox.IsEnabled = !busy;
        RangeStartBox.IsEnabled = !busy;
        RangeEndBox.IsEnabled = !busy;
        StopImportButton.IsVisible = busy;
    }

    private async Task NavigateAndWaitAsync(string targetUrl, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prev = Interlocked.Exchange(ref _pendingNavTcs, tcs);
        prev?.TrySetCanceled();

        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        if (!WebView.Navigate(targetUrl))
        {
            Interlocked.CompareExchange(ref _pendingNavTcs, null, tcs);
            throw new InvalidOperationException($"ไม่สามารถเปิดลิงก์: {targetUrl}");
        }

        bool success = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(25), ct);
        if (!success)
        {
            throw new InvalidOperationException($"ไม่สามารถโหลดหน้าเว็บ: {targetUrl}");
        }
    }

    private async Task<(WebChapterResult Chapter, string ActualUrl)> FetchChapterInBrowserAsync(string targetUrl, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // ลองดึงเฉพาะ HTML ผ่านเซสชันเบราว์เซอร์โดยตรงก่อน (เร็ว ไม่ต้องโหลดรูป/โฆษณาทั้งหน้า)
        string? fastHtml = null;
        try
        {
            fastHtml = await WebView.FetchHtmlViaBrowserSessionAsync(targetUrl, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            fastHtml = null;
        }

        if (!string.IsNullOrWhiteSpace(fastHtml))
        {
            try
            {
                var fastResult = await Task.Run(() => WebChapterImportService.ExtractFromHtml(targetUrl, fastHtml), ct);
                return (fastResult, targetUrl);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (NotSupportedException)
            {
                throw;
            }
            catch
            {
                // หน้าเว็บอาจต้องรัน JS เพื่อสร้างเนื้อหา — สลับไปเปิดโหลดหน้าจริงด้านล่าง
            }
        }

        await NavigateAndWaitAsync(targetUrl, ct);
        string pageHtml = await WebView.GetPageHtmlAsync();
        string actualUrl = WebView.CoreWebView2?.Source ?? targetUrl;
        try
        {
            return (await Task.Run(() => WebChapterImportService.ExtractFromHtml(actualUrl, pageHtml), ct), actualUrl);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (NotSupportedException)
        {
            throw;
        }
        catch
        {
            // กรณีเว็บ SPA กำลังเรนเดอร์เนื้อหาหลังโหลดเสร็จ รอสั้นๆ แล้วอ่านซ้ำอีกหนึ่งครั้ง
            await Task.Delay(250, ct);
            pageHtml = await WebView.GetPageHtmlAsync();
            actualUrl = WebView.CoreWebView2?.Source ?? targetUrl;
            return (await Task.Run(() => WebChapterImportService.ExtractFromHtml(actualUrl, pageHtml), ct), actualUrl);
        }
    }

    private async Task ImportCurrentPageAsync(bool closeAfterImport)
    {
        if (_isBusy) return;
        if (!TryBuildImportOptions(out var options, out string err) || options == null)
        {
            StatusText.Text = err;
            return;
        }

        SetBusyState(true);
        _importCts?.Cancel();
        _importCts?.Dispose();
        _importCts = new CancellationTokenSource();
        var ct = _importCts.Token;

        int importedCount = 0;
        bool shouldClose = false;

        try
        {
            string rawInputUrl = UrlTextBox.Text?.Trim() ?? string.Empty;
            if (WebChapterImportService.IsTemplateUrl(rawInputUrl))
            {
                int firstNum = options.Mode == WebImportRangeMode.ByRange ? Math.Max(1, options.StartChapter) : 1;
                int total = options.EffectiveCount;
                for (int i = 0; i < total; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    string? targetUrl = WebChapterImportService.TryReplaceUrlChapterNumber(rawInputUrl, firstNum + i);
                    if (string.IsNullOrWhiteSpace(targetUrl)) break;

                    StatusText.Text = $"กำลังดึงตอนที่ {i + 1}/{total}...";
                    var (chapter, _) = await FetchChapterInBrowserAsync(targetUrl, ct);
                    await _onImported(chapter);
                    importedCount++;
                    StatusText.Text = $"นำเข้าแล้ว ({importedCount}/{total}): {chapter.Title}";
                }

                if (closeAfterImport && importedCount > 0)
                {
                    shouldClose = true;
                    return;
                }

                StatusText.Text = $"นำเข้าเสร็จสิ้น {importedCount} ตอน";
                return;
            }

            string? loadedSource = WebView.CoreWebView2?.Source;
            if (string.IsNullOrWhiteSpace(loadedSource) ||
                string.Equals(loadedSource, "about:blank", StringComparison.OrdinalIgnoreCase))
            {
                StatusText.Text = "กำลังโหลดหน้าเว็บ...";
                await NavigateAndWaitAsync(options.Url, ct);
            }

            string currentUrl = GetEffectiveBrowserUrl();
            if (string.IsNullOrWhiteSpace(currentUrl))
            {
                currentUrl = "https://localhost/";
            }

            StatusText.Text = "กำลังดึงเนื้อหาจากหน้าเว็บ (Reader Mode)...";
            string initialHtml = await WebView.GetPageHtmlAsync();

            int? currentUrlChapterNum = WebChapterImportService.ExtractUrlChapterNumber(currentUrl);
            if (options.EffectiveCount == 1 &&
                (options.Mode == WebImportRangeMode.ByCount || currentUrlChapterNum == options.StartChapter))
            {
                var result = await Task.Run(() => WebChapterImportService.ExtractFromHtml(currentUrl, initialHtml), ct);
                await _onImported(result);
                importedCount = 1;

                if (closeAfterImport)
                {
                    shouldClose = true;
                    return;
                }

                StatusText.Text = $"นำเข้า \"{result.Title}\" แล้ว — กดตอนถัดไปบนหน้าเว็บเพื่อดึงต่อได้";
                return;
            }

            var (isTocPage, tocLinks, firstArticle) = await Task.Run(() => WebChapterImportService.TryAnalyzePageForBatchImport(
                currentUrl, initialHtml, options.Mode, out var links, out var first)
                ? (true, links, first)
                : (false, links, first), ct);
            bool stoppedDueToMissingNext = false;

            if (isTocPage)
            {
                int start = Math.Max(1, Math.Min(options.StartChapter, options.EndChapter));
                int end = Math.Max(start, options.EndChapter);
                var selected = WebChapterImportService.SelectTocLinksForImport(
                    tocLinks, options.Mode, options.EffectiveCount, start, end);

                if (selected.Count == 0)
                {
                    throw new InvalidOperationException("ไม่พบตอนที่ตรงกับช่วงที่ระบุในหน้าสารบัญนี้");
                }

                for (int i = 0; i < selected.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    StatusText.Text = $"กำลังดึงตอนที่ {i + 1}/{selected.Count}...";
                    var (chapter, _) = await FetchChapterInBrowserAsync(selected[i].Url, ct);
                    await _onImported(chapter);
                    importedCount++;
                    StatusText.Text = $"นำเข้าแล้ว ({importedCount}/{selected.Count}): {chapter.Title}";
                }
            }
            else
            {
                int total = options.EffectiveCount;
                int start = Math.Max(1, Math.Min(options.StartChapter, options.EndChapter));
                bool useRangePattern = false;
                string? startPatternUrl = null;
                if (options.Mode == WebImportRangeMode.ByRange)
                {
                    int? detectedNum = WebChapterImportService.ExtractUrlChapterNumber(currentUrl);
                    if (detectedNum.HasValue && detectedNum.Value != start)
                    {
                        startPatternUrl = WebChapterImportService.TryReplaceUrlChapterNumber(currentUrl, start);
                        useRangePattern = !string.IsNullOrWhiteSpace(startPatternUrl);
                    }
                }

                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string basePatternUrl = currentUrl;
                string? targetUrl = useRangePattern ? startPatternUrl : currentUrl;
                WebChapterResult? currentChapter = useRangePattern ? null : firstArticle;

                for (int i = 0; i < total; i++)
                {
                    ct.ThrowIfCancellationRequested();

                    if (currentChapter == null)
                    {
                        if (string.IsNullOrWhiteSpace(targetUrl) || !visited.Add(NormalizeVisitedUrl(targetUrl)))
                        {
                            break;
                        }

                        StatusText.Text = $"กำลังดึงตอนที่ {i + 1}/{total}...";
                        var (fetchedChapter, actualUrl) = await FetchChapterInBrowserAsync(targetUrl, ct);
                        visited.Add(NormalizeVisitedUrl(actualUrl));
                        currentChapter = fetchedChapter;
                    }
                    else
                    {
                        visited.Add(NormalizeVisitedUrl(targetUrl!));
                    }

                    await _onImported(currentChapter);
                    importedCount++;
                    StatusText.Text = $"นำเข้าแล้ว ({importedCount}/{total}): {currentChapter.Title}";

                    if (i + 1 >= total) break;

                    string? nextUrl = useRangePattern
                        ? currentChapter.NextChapterUrl ?? WebChapterImportService.TryReplaceUrlChapterNumber(basePatternUrl, start + i + 1)
                        : currentChapter.NextChapterUrl;

                    if (string.IsNullOrWhiteSpace(nextUrl) || visited.Contains(NormalizeVisitedUrl(nextUrl)))
                    {
                        stoppedDueToMissingNext = string.IsNullOrWhiteSpace(nextUrl);
                        break;
                    }

                    targetUrl = nextUrl;
                    currentChapter = null;
                }
            }

            if (closeAfterImport && importedCount > 0)
            {
                shouldClose = true;
                return;
            }

            StatusText.Text = stoppedDueToMissingNext && importedCount < options.EffectiveCount
                ? $"นำเข้าได้ {importedCount}/{options.EffectiveCount} ตอน (ไม่พบลิงก์ตอนถัดไปในหน้าเว็บนี้ — ลองเปิดหน้าสารบัญหรือระบุลิงก์แบบ {{n}})"
                : $"นำเข้าเสร็จสิ้น {importedCount} ตอน";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = $"หยุดการดึงเนื้อหาแล้ว (นำเข้าสำเร็จ {importedCount} ตอน)";
        }
        catch (Exception ex)
        {
            StatusText.Text = importedCount > 0
                ? $"นำเข้าได้ {importedCount} ตอน (หยุดกลางคัน: {ex.Message})"
                : $"ดึงเนื้อหาไม่สำเร็จ: {ex.Message}";
        }
        finally
        {
            _importCts?.Dispose();
            _importCts = null;
            if (shouldClose)
            {
                Dispatcher.UIThread.Post(Close, DispatcherPriority.Background);
            }
            else
            {
                SetBusyState(false);
            }
        }
    }
}
