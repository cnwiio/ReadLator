using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;
using NovelTranslator.Core.Export;

namespace NovelTranslator.App.Controls;

public sealed class WebView2Host : NativeControlHost
{
    private const string TempDirPrefix = "NovelTranslator_WebView2_";

    public const string UnlockCopyProtectionScript = @"
(() => {
    try {
        if (!document.getElementById('__nt_unlock_copy_style')) {
            const style = document.createElement('style');
            style.id = '__nt_unlock_copy_style';
            style.textContent = '* { -webkit-user-select: text !important; -moz-user-select: text !important; user-select: text !important; -webkit-touch-callout: default !important; }';
            (document.head || document.documentElement).appendChild(style);
        }
        if (!window.__ntCopyUnlocked) {
            window.__ntCopyUnlocked = true;
            const events = ['copy', 'cut', 'contextmenu', 'selectstart', 'dragstart'];
            for (const ev of events) {
                window.addEventListener(ev, e => e.stopPropagation(), true);
                document.addEventListener(ev, e => e.stopPropagation(), true);
            }
        }
        const clearProps = el => {
            if (!el) return;
            el.oncopy = el.oncut = el.oncontextmenu = el.onselectstart = el.ondragstart = null;
        };
        clearProps(window);
        clearProps(document);
        clearProps(document.documentElement);
        clearProps(document.body);
    } catch {}
})();";

    private IPlatformHandle? _hostHandle;
    private CoreWebView2Controller? _controller;
    private string? _tempUserDataDir;
    private bool _isInitializing;
    private bool _isDestroyed;
    private TopLevel? _subscribedTopLevel;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> _pendingFetches = new(StringComparer.Ordinal);

    public CoreWebView2? CoreWebView2 => _controller?.CoreWebView2;
    public event Action? CoreWebView2Ready;
    public event Action<string>? ProcessFailedNotice;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _subscribedTopLevel = TopLevel.GetTopLevel(this);
        if (_subscribedTopLevel != null)
        {
            _subscribedTopLevel.ScalingChanged += OnTopLevelScalingChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_subscribedTopLevel != null)
        {
            _subscribedTopLevel.ScalingChanged -= OnTopLevelScalingChanged;
            _subscribedTopLevel = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void OnTopLevelScalingChanged(object? sender, EventArgs e)
    {
        UpdateBounds(Bounds.Size);
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        _isDestroyed = false;
        _hostHandle = base.CreateNativeControlCore(parent);
        return _hostHandle;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        _isDestroyed = true;
        foreach (string key in _pendingFetches.Keys)
        {
            if (_pendingFetches.TryRemove(key, out var pending))
            {
                pending.TrySetResult(null);
            }
        }

        if (_controller != null)
        {
            try
            {
                if (_controller.CoreWebView2 != null)
                {
                    _controller.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
                    _controller.CoreWebView2.ProcessFailed -= OnWebViewProcessFailed;
                }
                _controller.Close();
            }
            catch
            {
                // ข้ามกรณี WebView2 ถูกปิดไปแล้วระหว่างปิดหน้าต่าง
            }
            _controller = null;
        }

        CleanupTempUserData(_tempUserDataDir);
        _tempUserDataDir = null;
        _hostHandle = null;
        base.DestroyNativeControlCore(control);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var arranged = base.ArrangeOverride(finalSize);
        UpdateBounds(arranged);
        return arranged;
    }

    public async Task InitializeAsync(string? initialUrl = null)
    {
        if (_controller != null || _isInitializing || _isDestroyed || _hostHandle == null) return;
        _isInitializing = true;
        string? localTempDir = null;

        try
        {
            IntPtr handle = _hostHandle.Handle;
            localTempDir = Path.Combine(
                Path.GetTempPath(),
                TempDirPrefix + Guid.NewGuid().ToString("N"));
            _tempUserDataDir = localTempDir;

            var env = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: localTempDir);

            if (_isDestroyed || _hostHandle == null)
            {
                CleanupTempUserData(localTempDir);
                _tempUserDataDir = null;
                return;
            }

            var options = env.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;

            var controller = await env.CreateCoreWebView2ControllerAsync(handle, options);
            if (_isDestroyed || _hostHandle == null)
            {
                try { controller.Close(); } catch { }
                CleanupTempUserData(localTempDir);
                _tempUserDataDir = null;
                return;
            }

            _controller = controller;
            controller.CoreWebView2.Settings.IsWebMessageEnabled = true;
            controller.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            controller.CoreWebView2.ProcessFailed += OnWebViewProcessFailed;
            await controller.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(UnlockCopyProtectionScript);

            if (_isDestroyed || _controller == null)
            {
                try
                {
                    controller.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
                    controller.CoreWebView2.ProcessFailed -= OnWebViewProcessFailed;
                    controller.Close();
                }
                catch { }
                _controller = null;
                CleanupTempUserData(localTempDir);
                _tempUserDataDir = null;
                return;
            }

            UpdateBounds(Bounds.Size);
            _controller.IsVisible = true;

            CoreWebView2Ready?.Invoke();

            if (!string.IsNullOrWhiteSpace(initialUrl))
            {
                Navigate(initialUrl);
            }
        }
        catch
        {
            CleanupTempUserData(localTempDir);
            if (string.Equals(_tempUserDataDir, localTempDir, StringComparison.OrdinalIgnoreCase))
            {
                _tempUserDataDir = null;
            }
            throw;
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private void OnWebViewProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        string reason = e.ProcessFailedKind.ToString();
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isDestroyed)
            {
                ProcessFailedNotice?.Invoke($"ตัวประมวลผลเบราว์เซอร์หยุดทำงาน ({reason}) — กรุณาโหลดหน้าเว็บใหม่อีกครั้ง");
            }
        });
    }

    public bool Navigate(string url)
    {
        if (_controller?.CoreWebView2 == null || string.IsNullOrWhiteSpace(url)) return false;

        string target = url.Trim();
        if (!target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            target = "https://" + target;
        }

        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            !WebChapterImportService.IsBlockedUri(uri))
        {
            _controller.CoreWebView2.Navigate(uri.AbsoluteUri);
            return true;
        }

        return false;
    }

    public async Task UnlockCopyProtectionAsync()
    {
        if (_controller?.CoreWebView2 == null) return;
        try
        {
            await _controller.CoreWebView2.ExecuteScriptAsync(UnlockCopyProtectionScript);
        }
        catch
        {
            // ข้ามหากหน้าเว็บปิดตัวหรือยังไม่พร้อมรันสคริปต์
        }
    }

    public async Task<string> GetPageHtmlAsync()
    {
        if (_controller?.CoreWebView2 == null)
        {
            throw new InvalidOperationException("เบราว์เซอร์ยังไม่พร้อมใช้งาน");
        }

        string json = await _controller.CoreWebView2.ExecuteScriptAsync("document.documentElement.outerHTML");
        return JsonSerializer.Deserialize<string>(json) ?? string.Empty;
    }

    internal const int MaxBrowserFetchChars = WebChapterImportService.MaxResponseBytes;

    internal static bool IsValidWebMessage(string? messageSource, string? currentSource, string? rawJson)
    {
        if (string.IsNullOrEmpty(rawJson) || rawJson.Length > MaxBrowserFetchChars + 4096)
        {
            return false;
        }
        if (!Uri.TryCreate(messageSource, UriKind.Absolute, out var msgUri) ||
            !Uri.TryCreate(currentSource, UriKind.Absolute, out var curUri))
        {
            return false;
        }
        if ((msgUri.Scheme != Uri.UriSchemeHttp && msgUri.Scheme != Uri.UriSchemeHttps) ||
            WebChapterImportService.IsBlockedUri(msgUri) ||
            WebChapterImportService.IsBlockedUri(curUri))
        {
            return false;
        }
        return string.Equals(msgUri.Scheme, curUri.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(msgUri.Host, curUri.Host, StringComparison.OrdinalIgnoreCase)
            && msgUri.Port == curUri.Port;
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            if (!IsValidWebMessage(e.Source, _controller?.CoreWebView2?.Source, e.WebMessageAsJson))
            {
                return;
            }

            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            if (!doc.RootElement.TryGetProperty("__ntFetchId", out var idProp) || idProp.ValueKind != JsonValueKind.String) return;

            string? fetchId = idProp.GetString();
            if (string.IsNullOrEmpty(fetchId) || !_pendingFetches.TryRemove(fetchId, out var tcs)) return;

            string? html = doc.RootElement.TryGetProperty("html", out var htmlProp) && htmlProp.ValueKind == JsonValueKind.String
                ? htmlProp.GetString()
                : null;
            if (html != null && html.Length > MaxBrowserFetchChars)
            {
                html = null;
            }
            tcs.TrySetResult(html);
        }
        catch
        {
            // ข้ามข้อความจากเว็บอื่นที่ไม่ใช่รูปแบบของโปรแกรม
        }
    }

    public async Task<string?> FetchHtmlViaBrowserSessionAsync(string url, CancellationToken cancellationToken = default)
    {
        if (_controller?.CoreWebView2 == null || string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var targetUri) ||
            (targetUri.Scheme != Uri.UriSchemeHttp && targetUri.Scheme != Uri.UriSchemeHttps) ||
            WebChapterImportService.IsBlockedUri(targetUri))
        {
            return null;
        }

        if (!Uri.TryCreate(_controller.CoreWebView2.Source, UriKind.Absolute, out var currentUri) ||
            !string.Equals(currentUri.Host, targetUri.Host, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(currentUri.Scheme, targetUri.Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // CoreWebView2.ExecuteScriptAsync ไม่ await JS Promise — ใช้ WebMessageReceived รับผลลัพธ์จาก fetch แทน
        string fetchId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingFetches[fetchId] = tcs;

        try
        {
            string escapedId = JsonSerializer.Serialize(fetchId);
            string escapedUrl = JsonSerializer.Serialize(targetUri.AbsoluteUri);
            string script = $@"(() => {{
                const __ntId = {escapedId};
                (async () => {{
                    try {{
                        const origin = location.origin;
                        let nextUrl = {escapedUrl};
                        let resp = null;
                        for (let hop = 0; hop <= 3; hop++) {{
                            resp = await fetch(nextUrl, {{ credentials: 'include', redirect: 'manual' }});
                            if (resp.type === 'opaqueredirect' || (resp.status >= 300 && resp.status < 400)) {{
                                const loc = resp.headers.get('location');
                                if (!loc || hop === 3) {{ resp = null; break; }}
                                const resolved = new URL(loc, nextUrl);
                                if (resolved.origin !== origin) {{ resp = null; break; }}
                                nextUrl = resolved.href;
                                continue;
                            }}
                            break;
                        }}
                        let html = null;
                        if (resp && resp.ok) {{
                            const cl = parseInt(resp.headers.get('content-length') || '0', 10);
                            if (!Number.isFinite(cl) || cl <= {MaxBrowserFetchChars}) {{
                                const text = await resp.text();
                                if (text.length <= {MaxBrowserFetchChars}) {{
                                    html = text;
                                }}
                            }}
                        }}
                        window.chrome.webview.postMessage({{ __ntFetchId: __ntId, html }});
                    }} catch {{
                        try {{ window.chrome.webview.postMessage({{ __ntFetchId: __ntId, html: null }}); }} catch {{}}
                    }}
                }})();
            }})()";

            await _controller.CoreWebView2.ExecuteScriptAsync(script);
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            _pendingFetches.TryRemove(fetchId, out _);
        }
    }

    private void UpdateBounds(Size dipSize)
    {
        if (_controller == null) return;
        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        int w = Math.Max(1, (int)Math.Round(dipSize.Width * scale));
        int h = Math.Max(1, (int)Math.Round(dipSize.Height * scale));
        _controller.Bounds = new System.Drawing.Rectangle(0, 0, w, h);
    }

    private static void CleanupTempUserData(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return;

        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 6; i++)
            {
                try
                {
                    if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                    return;
                }
                catch
                {
                    await Task.Delay(500);
                }
            }
        });
    }

    public static void CleanupStaleTempUserDataFolders(string? tempRootOverride = null, TimeSpan? minAge = null)
    {
        try
        {
            string root = string.IsNullOrWhiteSpace(tempRootOverride) ? Path.GetTempPath() : tempRootOverride;
            if (!Directory.Exists(root)) return;

            TimeSpan threshold = minAge ?? TimeSpan.FromMinutes(30);
            DateTime cutoffUtc = DateTime.UtcNow - threshold;
            foreach (string dir in Directory.EnumerateDirectories(root, $"{TempDirPrefix}*"))
            {
                try
                {
                    if (threshold <= TimeSpan.Zero || Directory.GetLastWriteTimeUtc(dir) <= cutoffUtc)
                    {
                        Directory.Delete(dir, recursive: true);
                    }
                }
                catch
                {
                    // Skip folders locked by running Edge processes
                }
            }
        }
        catch
        {
        }
    }
}
