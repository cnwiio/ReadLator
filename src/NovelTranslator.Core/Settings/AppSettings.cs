using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using NovelTranslator.Core.Models;

namespace NovelTranslator.Core.Settings;

public enum BackendType
{
    Ollama,
    LmStudio,
    Custom
}

public enum TranslationAppearanceMode
{
    PerChunk,
    WordByWord
}

public enum PovDetectionMode
{
    Auto,
    FirstPerson,
    ThirdPerson,
    Off
}

public enum ReasoningEffortMode
{
    Off = 0,
    Auto = 1,
    Low = 2,
    Medium = 3
}

public class ShortkeysSettings
{
    public string TranslateKey { get; set; } = "Ctrl+Enter";
    public string TranslateAllKey { get; set; } = "Ctrl+Shift+Enter";
    public string SearchReplaceKey { get; set; } = "Ctrl+F";
    public string SaveKey { get; set; } = "Ctrl+S";
    public string FullScreenKey { get; set; } = "F11";
    public string FocusModeKey { get; set; } = "F10";
    public string PrevChapterKey { get; set; } = "Alt+Left";
    public string NextChapterKey { get; set; } = "Alt+Right";
    public string ToggleSidebarKey { get; set; } = "Ctrl+B";
    public string AddToGlossaryKey { get; set; } = "Ctrl+G";
}

public class AppSettings
{
    public const int MinEditorFontSize = 12;
    public const int MaxEditorFontSize = 96;

    public static IReadOnlyList<string> DefaultEditorFonts { get; } = new[]
    {
        "Leelawadee UI",
        "Tahoma",
        "Cordia New",
        "Angsana New",
        "TH Sarabun New",
        "Segoe UI",
        "Microsoft Sans Serif",
        "Consolas",
        "Arial"
    };

    public static IReadOnlyList<string> GetAllEditorFonts(string? fontsDirectory = null)
        => GetAllEditorFonts(CustomFontService.GetCustomFonts(fontsDirectory));

    public static IReadOnlyList<string> GetAllEditorFonts(IReadOnlyList<CustomFontInfo> customFonts)
    {
        var list = new List<string>(DefaultEditorFonts);
        var seen = new HashSet<string>(DefaultEditorFonts, StringComparer.OrdinalIgnoreCase);

        foreach (var custom in customFonts)
        {
            if (seen.Add(custom.FamilyName))
            {
                list.Add(custom.FamilyName);
            }
        }

        return list;
    }

    public BackendType Backend { get; set; } = BackendType.Ollama;
    public string BaseUrl { get; set; } = "http://localhost:11434/v1";
    public string ApiKey { get; set; } = string.Empty;

    public static string SanitizeApiKey(
        string? raw,
        out bool removedWhitespaceOrInvisible,
        out bool hasUnsupportedCharacters)
    {
        removedWhitespaceOrInvisible = false;
        hasUnsupportedCharacters = false;
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        string input = raw;
        string trimmedStart = input.TrimStart();
        if (trimmedStart.Length < input.Length)
        {
            removedWhitespaceOrInvisible = true;
        }
        if (trimmedStart.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            input = trimmedStart.Substring("Bearer ".Length);
            removedWhitespaceOrInvisible = true;
        }

        var sb = new StringBuilder(input.Length);
        foreach (var rune in input.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (Rune.IsWhiteSpace(rune) ||
                category is UnicodeCategory.Format
                    or UnicodeCategory.Control
                    or UnicodeCategory.LineSeparator
                    or UnicodeCategory.ParagraphSeparator
                    or UnicodeCategory.SpaceSeparator)
            {
                removedWhitespaceOrInvisible = true;
                continue;
            }

            if (rune.Value is >= 0x21 and <= 0x7E)
            {
                sb.Append((char)rune.Value);
            }
            else
            {
                hasUnsupportedCharacters = true;
                sb.Append(rune.ToString());
            }
        }

        return sb.ToString();
    }
    public string ModelName { get; set; } = string.Empty;
    public float Temperature { get; set; } = 0.3f;
    public int MaxChunkWords { get; set; } = 600;
    public int MaxParallelChapters { get; set; } = 1; // 1 = sequential, 2..8 = parallel chapters
    public int ContextParagraphCount { get; set; } = 2;
    public string CustomSystemPrompt { get; set; } = string.Empty;
    public string CustomPolishSystemPrompt { get; set; } = string.Empty;
    public string CustomGlossaryPrompt { get; set; } = string.Empty;
    public float TopP { get; set; } = 1.0f;
    public int MaxTokens { get; set; } = 0; // 0 = unlimited (do not send in JSON)
    public float FrequencyPenalty { get; set; } = 0.0f;
    public int RequestTimeoutSeconds { get; set; } = 300;
    public bool EnableCrossChapterContext { get; set; } = true;
    public bool EnableLookAheadContext { get; set; } = true;
    public PovDetectionMode PovMode { get; set; } = PovDetectionMode.Auto;
    public bool StripThinkTags { get; set; } = true;
    public int MaxEnglishRatioPercent { get; set; } = 25; // 5..100 (100 = disable English ratio check)
    public int MaxRetryAttempts { get; set; } = 1; // 0..5 retries
    public string CustomStripPrefixes { get; set; } = string.Empty;
    public int GlossaryScanMaxWords { get; set; } = 1500; // 0 = scan full chapter
    public string GlossaryModelName { get; set; } = string.Empty;
    public bool EnableAutoGlossaryScan { get; set; } = true;
    public bool EnablePolishMode { get; set; } = false;
    public string PolishModelName { get; set; } = string.Empty;
    public ReasoningEffortMode ReasoningEffort { get; set; } = ReasoningEffortMode.Off;
    public ReasoningEffortMode PolishReasoningEffort { get; set; } = ReasoningEffortMode.Auto;
    public string ThemeMode { get; set; } = "Light"; // Light, Dark, Sepia
    public double BrightnessLevel { get; set; } = 100.0; // 30.0 to 100.0
    public TranslationAppearanceMode TranslationAppearance { get; set; } = TranslationAppearanceMode.PerChunk;
    public int EditorFontSize { get; set; } = 20;
    public string EditorFontFamily { get; set; } = "Tahoma";
    public double AutoSaveDelaySeconds { get; set; } = 1.5;
    public double MmbScrollSensitivity { get; set; } = 1.0; // 0.2 to 5.0
    public ShortkeysSettings Shortkeys { get; set; } = new();
    public long? LastSelectedStoryId { get; set; }
    public long? LastSelectedChapterId { get; set; }
    public string LastWorkspaceMode { get; set; } = "Translate";
    public SummaryStyle DefaultSummaryStyle { get; set; } = SummaryStyle.ConciseBullet;
    public string SummaryModelName { get; set; } = string.Empty;
    public string CustomSummaryPrompt { get; set; } = string.Empty;
    public double SidebarWidth { get; set; } = 280.0;
    public bool HasCompletedFirstRun { get; set; } = false;
    public string OllamaKeepAlive { get; set; } = "15m";

    public AppSettings Clone()
    {
        var copy = (AppSettings)MemberwiseClone();
        copy.Shortkeys = new ShortkeysSettings
        {
            TranslateKey = Shortkeys.TranslateKey,
            TranslateAllKey = Shortkeys.TranslateAllKey,
            SearchReplaceKey = Shortkeys.SearchReplaceKey,
            SaveKey = Shortkeys.SaveKey,
            FullScreenKey = Shortkeys.FullScreenKey,
            FocusModeKey = Shortkeys.FocusModeKey,
            PrevChapterKey = Shortkeys.PrevChapterKey,
            NextChapterKey = Shortkeys.NextChapterKey,
            ToggleSidebarKey = Shortkeys.ToggleSidebarKey,
            AddToGlossaryKey = Shortkeys.AddToGlossaryKey
        };
        return copy;
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly object FileLock = new();
    private const string DpapiPrefix = "dpapi:";
    private const int CryptProtectUiForbidden = 0x1;

    /// <summary>
    /// Optional path override used by automated tests to avoid mutating the user's real settings.json.
    /// </summary>
    public static string? SettingsFilePathOverride { get; set; }

    public static string GetSettingsFilePath()
    {
        if (!string.IsNullOrWhiteSpace(SettingsFilePathOverride))
        {
            string? overrideDir = Path.GetDirectoryName(SettingsFilePathOverride);
            if (!string.IsNullOrEmpty(overrideDir) && !Directory.Exists(overrideDir))
            {
                Directory.CreateDirectory(overrideDir);
            }
            return SettingsFilePathOverride;
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string folder = Path.Combine(appData, "NovelTranslator");
        if (!Directory.Exists(folder))
        {
            Directory.CreateDirectory(folder);
        }
        return Path.Combine(folder, "settings.json");
    }

    internal void Normalize()
    {
        Shortkeys ??= new ShortkeysSettings();
        Temperature = Math.Clamp(Temperature, 0.0f, 2.0f);
        TopP = Math.Clamp(TopP, 0.01f, 1.0f);
        FrequencyPenalty = Math.Clamp(FrequencyPenalty, -2.0f, 2.0f);
        MaxTokens = Math.Clamp(MaxTokens, 0, 131072);
        RequestTimeoutSeconds = Math.Clamp(RequestTimeoutSeconds, 10, 1800);
        MaxChunkWords = Math.Clamp(MaxChunkWords, 100, 10000);
        MaxParallelChapters = Math.Clamp(MaxParallelChapters, 1, 8);
        ContextParagraphCount = Math.Clamp(ContextParagraphCount, 0, 20);
        MaxEnglishRatioPercent = Math.Clamp(MaxEnglishRatioPercent, 0, 100);
        MaxRetryAttempts = Math.Clamp(MaxRetryAttempts, 0, 10);
        BrightnessLevel = Math.Clamp(BrightnessLevel, 30.0, 100.0);
        EditorFontSize = Math.Clamp(EditorFontSize, 10, 96);
        AutoSaveDelaySeconds = Math.Clamp(AutoSaveDelaySeconds, 1.0, 60.0);
        MmbScrollSensitivity = Math.Clamp(MmbScrollSensitivity, 0.1, 5.0);
        SidebarWidth = Math.Clamp(SidebarWidth, 160.0, 600.0);
        LastWorkspaceMode = string.Equals(LastWorkspaceMode, "Summary", StringComparison.OrdinalIgnoreCase)
            ? "Summary"
            : "Translate";
        if (!Enum.IsDefined(DefaultSummaryStyle))
        {
            DefaultSummaryStyle = SummaryStyle.ConciseBullet;
        }
        SummaryModelName ??= string.Empty;
        CustomSummaryPrompt ??= string.Empty;
    }

    public static AppSettings Load(string? customPath = null)
    {
        string path = string.IsNullOrWhiteSpace(customPath) ? GetSettingsFilePath() : customPath;
        lock (FileLock)
        {
            if (File.Exists(path))
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var reader = new StreamReader(stream);
                        string json = reader.ReadToEnd();
                        var settings = JsonSerializer.Deserialize<AppSettings>(json);
                        if (settings != null)
                        {
                            settings.Normalize();
                            settings.ApiKey = SanitizeApiKey(UnprotectApiKey(settings.ApiKey), out _, out _);
                            return settings;
                        }
                    }
                    catch (IOException) when (attempt < 2)
                    {
                        Thread.Sleep(50);
                    }
                    catch (JsonException)
                    {
                        try { File.Copy(path, path + ".corrupt.bak", overwrite: true); } catch { }
                        break;
                    }
                    catch
                    {
                        break;
                    }
                }
            }
            var fallback = new AppSettings();
            fallback.Normalize();
            return fallback;
        }
    }

    public void Save(string? targetPath = null)
    {
        string path = string.IsNullOrWhiteSpace(targetPath) ? GetSettingsFilePath() : targetPath;
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        var snapshot = Clone();
        snapshot.Normalize();
        snapshot.ApiKey = ProtectApiKey(snapshot.ApiKey);

        lock (FileLock)
        {
            try
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        string json = JsonSerializer.Serialize(snapshot, JsonOptions);
                        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        using (var writer = new StreamWriter(stream))
                        {
                            writer.Write(json);
                            writer.Flush();
                            stream.Flush(flushToDisk: true);
                        }
                        File.Move(tempPath, path, overwrite: true);
                        if (!OperatingSystem.IsWindows())
                        {
                            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
                        }
                        break;
                    }
                    catch (IOException) when (attempt < 2)
                    {
                        Thread.Sleep(50);
                    }
                }
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
        }
    }

    internal static Func<byte[], bool, byte[]>? DpapiRunnerOverride { get; set; }

    private static string ProtectApiKey(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey)) return string.Empty;
        if (rawKey.StartsWith(DpapiPrefix, StringComparison.Ordinal)) return rawKey;
        if (!OperatingSystem.IsWindows()) return rawKey;

        byte[] plainBytes = Encoding.UTF8.GetBytes(rawKey);
        try
        {
            var runner = DpapiRunnerOverride ?? RunDpapi;
            byte[] encrypted = runner(plainBytes, true);
            return DpapiPrefix + Convert.ToBase64String(encrypted);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("ไม่สามารถเข้ารหัส API Key ด้วย Windows DPAPI ได้ จึงยกเลิกการบันทึกเพื่อความปลอดภัย", ex);
        }
        finally
        {
            Array.Clear(plainBytes);
        }
    }

    private static string UnprotectApiKey(string? storedKey)
    {
        if (string.IsNullOrWhiteSpace(storedKey)) return string.Empty;
        if (!storedKey.StartsWith(DpapiPrefix, StringComparison.Ordinal)) return storedKey;
        if (!OperatingSystem.IsWindows()) return string.Empty;

        byte[]? plain = null;
        try
        {
            byte[] cipherBytes = Convert.FromBase64String(storedKey.Substring(DpapiPrefix.Length));
            var runner = DpapiRunnerOverride ?? RunDpapi;
            plain = runner(cipherBytes, false);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            if (plain != null) Array.Clear(plain);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[] RunDpapi(byte[] input, bool protect)
    {
        var inBlob = new DataBlob
        {
            cbData = input.Length,
            pbData = Marshal.AllocHGlobal(Math.Max(1, input.Length))
        };
        var outBlob = new DataBlob();
        try
        {
            if (input.Length > 0)
            {
                Marshal.Copy(input, 0, inBlob.pbData, input.Length);
            }

            bool ok = protect
                ? CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob);
            if (!ok || outBlob.pbData == IntPtr.Zero)
            {
                throw new InvalidOperationException($"DPAPI operation failed ({Marshal.GetLastWin32Error()})");
            }

            byte[] output = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, output, 0, outBlob.cbData);
            return output;
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero)
            {
                if (inBlob.cbData > 0) Marshal.Copy(new byte[inBlob.cbData], 0, inBlob.pbData, inBlob.cbData);
                Marshal.FreeHGlobal(inBlob.pbData);
            }
            if (outBlob.pbData != IntPtr.Zero)
            {
                if (outBlob.cbData > 0) Marshal.Copy(new byte[outBlob.cbData], 0, outBlob.pbData, outBlob.cbData);
                LocalFree(outBlob.pbData);
            }
        }
    }
}
