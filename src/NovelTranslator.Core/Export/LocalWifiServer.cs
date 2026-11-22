using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;

namespace NovelTranslator.Core.Export;

/// <summary>
/// เซิร์ฟเวอร์ HTTP ขนาดเล็กสำหรับเปิดอ่านนิยายในเบราว์เซอร์มือถือผ่าน Wi-Fi วงเดียวกัน (ไม่ต้องใช้สิทธิ์ Admin)
/// </summary>
public sealed class LocalWifiServer : IDisposable
{
    internal const int MaxConcurrentClients = 16;
    private const int MaxHeaderBytes = 8192;
    private const int MaxHeaderLines = 64;
    private const string AuthCookieName = "nt_wifi_token";

    private readonly NovelRepository _repository;
    private readonly Func<long?>? _getPreferredStoryId;
    private readonly Func<string?>? _getPreferredFontFamily;
    private readonly string? _customFontsDirectory;
    private readonly int _preferredPort;
    private readonly object _lifecycleLock = new();
    private readonly SemaphoreSlim _concurrencyGate = new(MaxConcurrentClients, MaxConcurrentClients);
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;

    public int Port { get; private set; }
    public bool IsRunning { get; private set; }
    public string AccessToken { get; private set; } = string.Empty;
    internal TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);
    public string LanUrl => $"http://{GetLocalLanIp()}:{Port}/?token={AccessToken}";
    public string LocalUrl => $"http://127.0.0.1:{Port}/";
    public string AuthenticatedLocalUrl => $"http://127.0.0.1:{Port}/?token={AccessToken}";

    public LocalWifiServer(
        NovelRepository repository,
        Func<long?>? getPreferredStoryId = null,
        int preferredPort = 8765,
        Func<string?>? getPreferredFontFamily = null,
        string? customFontsDirectory = null)
    {
        _repository = repository;
        _getPreferredStoryId = getPreferredStoryId;
        _preferredPort = preferredPort;
        _getPreferredFontFamily = getPreferredFontFamily;
        _customFontsDirectory = customFontsDirectory;
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (IsRunning) return;

            try
            {
                _listener = new TcpListener(IPAddress.Any, _preferredPort);
                _listener.Start();
            }
            catch (SocketException)
            {
                _listener?.Stop();
                _listener = new TcpListener(IPAddress.Any, 0);
                _listener.Start();
            }

            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            AccessToken = RandomNumberGenerator.GetHexString(16, lowercase: true);
            _cts = new CancellationTokenSource();
            IsRunning = true;

            var token = _cts.Token;
            var listenerSnapshot = _listener;
            _ = Task.Run(() => AcceptLoopAsync(listenerSnapshot, token), CancellationToken.None);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? ctsToDispose;
        lock (_lifecycleLock)
        {
            if (!IsRunning && _listener == null) return;
            IsRunning = false;
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            _listener = null;
            ctsToDispose = _cts;
            _cts = null;
        }
        ctsToDispose?.Dispose();
    }

    public void Dispose() => Stop();

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }

            if (!_concurrencyGate.Wait(0))
            {
                try { client.Dispose(); } catch { }
                continue;
            }

            _ = Task.Run(() => HandleClientWithGateAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientWithGateAsync(TcpClient client, CancellationToken serverCt)
    {
        try
        {
            await HandleClientAsync(client, serverCt);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private enum HttpHeaderReadStatus { Eof, Ok, TooLarge, Invalid }

    private static async Task<(HttpHeaderReadStatus Status, string RequestLine, string? CookieToken)> ReadBoundedHttpHeadersAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        var ms = new MemoryStream();
        byte[] buf = new byte[1024];
        int terminatorIndex = -1;
        int terminatorLen = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buf, ct);
            if (read == 0)
            {
                return (HttpHeaderReadStatus.Eof, string.Empty, null);
            }

            if (ms.Length + read > MaxHeaderBytes)
            {
                return (HttpHeaderReadStatus.TooLarge, string.Empty, null);
            }

            ms.Write(buf, 0, read);
            byte[] raw = ms.GetBuffer();
            int len = (int)ms.Length;

            for (int i = 0; i < len - 1; i++)
            {
                if (i + 3 < len && raw[i] == '\r' && raw[i + 1] == '\n' && raw[i + 2] == '\r' && raw[i + 3] == '\n')
                {
                    terminatorIndex = i;
                    terminatorLen = 4;
                    break;
                }
                if (raw[i] == '\n' && raw[i + 1] == '\n')
                {
                    terminatorIndex = i;
                    terminatorLen = 2;
                    break;
                }
            }

            if (terminatorIndex >= 0) break;
        }

        string headerText = Encoding.ASCII.GetString(ms.GetBuffer(), 0, terminatorIndex);
        string[] lines = headerText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        if (lines.Length == 0 || lines.Length > MaxHeaderLines)
        {
            return (HttpHeaderReadStatus.TooLarge, string.Empty, null);
        }

        string requestLine = lines[0];
        if (string.IsNullOrWhiteSpace(requestLine))
        {
            return (HttpHeaderReadStatus.Invalid, string.Empty, null);
        }

        string? cookieToken = null;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            string name = lines[i][..colon].Trim();
            if (!name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)) continue;

            string cookieHeader = lines[i][(colon + 1)..];
            foreach (string part in cookieHeader.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                if (part[..eq].Trim().Equals(AuthCookieName, StringComparison.Ordinal))
                {
                    cookieToken = part[(eq + 1)..].Trim();
                    break;
                }
            }
        }

        _ = terminatorLen;
        return (HttpHeaderReadStatus.Ok, requestLine, cookieToken);
    }

    private static bool FixedTimeEqualsAscii(string? candidate, string expected)
    {
        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(expected)) return false;
        byte[] a = Encoding.UTF8.GetBytes(candidate);
        byte[] b = Encoding.UTF8.GetBytes(expected);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverCt)
    {
        using (client)
        {
            try
            {
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                reqCts.CancelAfter(RequestTimeout);
                CancellationToken ct = reqCts.Token;

                await using var stream = client.GetStream();
                var (readStatus, requestLine, cookieToken) = await ReadBoundedHttpHeadersAsync(stream, ct);
                if (readStatus == HttpHeaderReadStatus.Eof || readStatus == HttpHeaderReadStatus.Invalid)
                {
                    return;
                }
                if (readStatus == HttpHeaderReadStatus.TooLarge)
                {
                    await WriteResponseAsync(stream, "431 Request Header Fields Too Large", "text/plain; charset=utf-8", Array.Empty<byte>(), ct);
                    return;
                }

                string[] parts = requestLine.Split(' ');
                string method = parts.Length >= 1 ? parts[0].ToUpperInvariant() : "GET";
                if (method != "GET" && method != "HEAD")
                {
                    await WriteResponseAsync(stream, "405 Method Not Allowed", "text/plain", Array.Empty<byte>(), ct);
                    return;
                }
                bool isHead = method == "HEAD";

                string rawTarget = parts.Length >= 2 ? parts[1] : "/";
                int qIdx = rawTarget.IndexOf('?');
                string path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;

                if (string.Equals(path, "/favicon.ico", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteResponseAsync(stream, "204 No Content", "text/plain", Array.Empty<byte>(), ct);
                    return;
                }

                var (storyIdParam, modeParam, queryToken) = ParseQuery(rawTarget);
                string expectedToken = AccessToken;
                bool authorizedByQuery = FixedTimeEqualsAscii(queryToken, expectedToken);
                bool authorizedByCookie = FixedTimeEqualsAscii(cookieToken, expectedToken);
                if (!authorizedByQuery && !authorizedByCookie)
                {
                    byte[] unauthBody = isHead
                        ? Array.Empty<byte>()
                        : Encoding.UTF8.GetBytes("Unauthorized: กรุณาเปิดลิงก์จากหน้าต่าง Wi-Fi ในโปรแกรม ReadLator");
                    await WriteResponseAsync(stream, "401 Unauthorized", "text/plain; charset=utf-8", unauthBody, ct);
                    return;
                }

                string? extraHeaders = authorizedByQuery
                    ? $"Set-Cookie: {AuthCookieName}={expectedToken}; Path=/; HttpOnly; SameSite=Strict\r\n"
                    : null;

                if (path.StartsWith("/fonts/", StringComparison.Ordinal))
                {
                    await HandleFontRequestAsync(stream, path["/fonts/".Length..], isHead, extraHeaders, ct);
                    return;
                }

                if (!string.Equals(path, "/", StringComparison.Ordinal))
                {
                    await WriteResponseAsync(stream, "404 Not Found", "text/plain", Array.Empty<byte>(), ct, extraHeaders: extraHeaders);
                    return;
                }

                var stories = await _repository.GetAllStoriesAsync();
                Story? activeStory = storyIdParam.HasValue
                    ? stories.FirstOrDefault(s => s.Id == storyIdParam.Value)
                    : null;

                if (activeStory == null)
                {
                    long? preferredId = _getPreferredStoryId?.Invoke();
                    activeStory = preferredId.HasValue
                        ? stories.FirstOrDefault(s => s.Id == preferredId.Value)
                        : null;
                }
                activeStory ??= stories.FirstOrDefault();

                string html;
                if (activeStory == null)
                {
                    html = "<!DOCTYPE html><html lang=\"th\"><meta charset=\"utf-8\"/><body style=\"font-family:sans-serif;padding:24px\">ยังไม่มีนิยายในระบบ</body></html>";
                }
                else
                {
                    var chapters = await _repository.GetChaptersByStoryAsync(activeStory.Id);
                    ExportContentMode mode = string.Equals(modeParam, "bilingual", StringComparison.OrdinalIgnoreCase)
                        ? ExportContentMode.Bilingual
                        : ExportContentMode.TranslatedOnly;
                    var installedFonts = CustomFontService.GetCustomFonts(_customFontsDirectory);
                    var customFontOptions = new List<WebReaderFontOption>(installedFonts.Count);
                    for (int i = 0; i < installedFonts.Count; i++)
                    {
                        var info = installedFonts[i];
                        string? fontFile = MobileExportService.SelectPrimaryFontFile(info.FilePaths);
                        if (string.IsNullOrWhiteSpace(fontFile)) continue;
                        bool isOtf = Path.GetExtension(fontFile).Equals(".otf", StringComparison.OrdinalIgnoreCase);
                        string fmt = isOtf ? "opentype" : "truetype";
                        string cssName = $"NTWifiFont_{i}";
                        string faceCss = $"@font-face {{ font-family: '{cssName}'; src: url('/fonts/{i}') format('{fmt}'); font-display: swap; }}";
                        customFontOptions.Add(new WebReaderFontOption(
                            $"custom_{i}",
                            $"{info.FamilyName} (ฟอนต์ของคุณ)",
                            $"\"{cssName}\", -apple-system, BlinkMacSystemFont, \"Leelawadee UI\", sans-serif",
                            faceCss));
                    }

                    html = MobileExportService.BuildMobileHtml(
                        activeStory,
                        chapters,
                        mode,
                        stories,
                        preferredFontFamily: _getPreferredFontFamily?.Invoke(),
                        customFonts: customFontOptions,
                        customFontsDirectory: _customFontsDirectory);
                }

                byte[] body = isHead ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(html);
                await WriteResponseAsync(stream, "200 OK", "text/html; charset=utf-8", body, ct, extraHeaders: extraHeaders);
            }
            catch
            {
                // ข้ามกรณีไคลเอนต์ตัดการเชื่อมต่อหรือหมดเวลารอคำขอ
            }
        }
    }

    private async Task HandleFontRequestAsync(
        NetworkStream stream,
        string indexSegment,
        bool isHead,
        string? extraHeaders,
        CancellationToken ct)
    {
        if (!int.TryParse(indexSegment, NumberStyles.None, CultureInfo.InvariantCulture, out int fontIdx))
        {
            await WriteResponseAsync(stream, "404 Not Found", "text/plain", Array.Empty<byte>(), ct, extraHeaders: extraHeaders);
            return;
        }

        var installedFonts = CustomFontService.GetCustomFonts(_customFontsDirectory);
        if (fontIdx < 0 || fontIdx >= installedFonts.Count)
        {
            await WriteResponseAsync(stream, "404 Not Found", "text/plain", Array.Empty<byte>(), ct, extraHeaders: extraHeaders);
            return;
        }

        string? fontFile = MobileExportService.SelectPrimaryFontFile(installedFonts[fontIdx].FilePaths);
        if (string.IsNullOrWhiteSpace(fontFile) || !File.Exists(fontFile))
        {
            await WriteResponseAsync(stream, "404 Not Found", "text/plain", Array.Empty<byte>(), ct, extraHeaders: extraHeaders);
            return;
        }

        byte[] fontBytes = isHead ? Array.Empty<byte>() : await File.ReadAllBytesAsync(fontFile, ct);
        string contentType = Path.GetExtension(fontFile).Equals(".otf", StringComparison.OrdinalIgnoreCase)
            ? "font/otf"
            : "font/ttf";
        await WriteResponseAsync(stream, "200 OK", contentType, fontBytes, ct, cacheControl: "public, max-age=3600", extraHeaders: extraHeaders);
    }

    private static string SafeUnescape(string s)
    {
        try { return Uri.UnescapeDataString(s); }
        catch { return s; }
    }

    private static (long? StoryId, string? Mode, string? Token) ParseQuery(string rawTarget)
    {
        int qIdx = rawTarget.IndexOf('?');
        if (qIdx < 0 || qIdx + 1 >= rawTarget.Length) return (null, null, null);

        long? storyId = null;
        string? mode = null;
        string? token = null;

        string query = rawTarget[(qIdx + 1)..];
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            string key = SafeUnescape(pair[..eq]);
            string val = SafeUnescape(pair[(eq + 1)..]);

            if (key.Equals("story", StringComparison.OrdinalIgnoreCase) && long.TryParse(val, out long id))
            {
                storyId = id;
            }
            else if (key.Equals("mode", StringComparison.OrdinalIgnoreCase))
            {
                mode = val;
            }
            else if (key.Equals("token", StringComparison.OrdinalIgnoreCase))
            {
                token = val;
            }
        }

        return (storyId, mode, token);
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        string status,
        string contentType,
        byte[] body,
        CancellationToken ct,
        string cacheControl = "no-store",
        string? extraHeaders = null)
    {
        string headers =
            $"HTTP/1.1 {status}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            $"Cache-Control: {cacheControl}\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            (extraHeaders ?? string.Empty) +
            "Connection: close\r\n\r\n";

        byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes, ct);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, ct);
        }
        await stream.FlushAsync(ct);
    }

    public static string GetLocalLanIp()
    {
        try
        {
            var candidates = new List<(string Ip, int Priority)>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                bool looksVirtual = nic.Name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)
                    || nic.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
                    || nic.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
                    || nic.Description.Contains("WSL", StringComparison.OrdinalIgnoreCase);

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address)) continue;

                    byte[] b = ua.Address.GetAddressBytes();
                    bool isPrivateLan = b[0] == 192 && b[1] == 168
                        || b[0] == 10
                        || (b[0] == 172 && b[1] >= 16 && b[1] <= 31);

                    int priority = (looksVirtual ? 10 : 0) + (isPrivateLan ? 0 : 5) + (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 0 : 1);
                    candidates.Add((ua.Address.ToString(), priority));
                }
            }

            if (candidates.Count > 0)
            {
                return candidates.OrderBy(c => c.Priority).First().Ip;
            }
        }
        catch
        {
            // Fallback
        }

        return "127.0.0.1";
    }
}
