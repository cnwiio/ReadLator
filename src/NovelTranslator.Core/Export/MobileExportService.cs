using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;

namespace NovelTranslator.Core.Export;

public enum ExportContentMode
{
    TranslatedOnly,
    Bilingual
}

public sealed record WebReaderFontOption(string Key, string Label, string CssFamily, string? FontFaceCss = null);

public static class MobileExportService
{
    public const int MinWebFontSize = 12;
    public const int MaxWebFontSize = 64;
    // shortcut: skip base64 embedding fonts larger than 15 MB to avoid oversized HTML exports, upgrade if subsetting is added
    private const long MaxEmbeddedFontBytes = 15L * 1024 * 1024;

    internal static string? SelectPrimaryFontFile(IReadOnlyList<string> filePaths)
    {
        if (filePaths == null || filePaths.Count == 0) return null;
        return filePaths
            .FirstOrDefault(p => Path.GetFileNameWithoutExtension(p)
                .Contains("Regular", StringComparison.OrdinalIgnoreCase))
            ?? filePaths
                .OrderBy(p => Path.GetFileName(p).Length)
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
    }

    private static string EscapeForInlineScriptJson(string json)
        => json
            .Replace("<", "\\u003c", StringComparison.Ordinal)
            .Replace(">", "\\u003e", StringComparison.Ordinal)
            .Replace("\u2028", "\\u2028", StringComparison.Ordinal)
            .Replace("\u2029", "\\u2029", StringComparison.Ordinal);

    private static List<WebReaderFontOption> BuildFontOptions(
        IReadOnlyList<Story>? allStories,
        string? preferredFontFamily,
        IReadOnlyList<WebReaderFontOption>? customFonts,
        string? customFontsDirectory)
    {
        var fontOptions = new List<WebReaderFontOption>();
        if (customFonts != null)
        {
            fontOptions.AddRange(customFonts);
        }
        else if (allStories == null && !string.IsNullOrWhiteSpace(preferredFontFamily))
        {
            var customMatch = CustomFontService.GetCustomFonts(customFontsDirectory)
                .FirstOrDefault(f => string.Equals(f.FamilyName, preferredFontFamily.Trim(), StringComparison.OrdinalIgnoreCase));
            string? fontFile = customMatch != null ? SelectPrimaryFontFile(customMatch.FilePaths) : null;
            if (!string.IsNullOrWhiteSpace(fontFile) && File.Exists(fontFile))
            {
                var fi = new FileInfo(fontFile);
                if (fi.Length > 0 && fi.Length <= MaxEmbeddedFontBytes)
                {
                    bool isOtf = Path.GetExtension(fontFile).Equals(".otf", StringComparison.OrdinalIgnoreCase);
                    string mime = isOtf ? "font/otf" : "font/ttf";
                    string fmt = isOtf ? "opentype" : "truetype";
                    string base64 = Convert.ToBase64String(File.ReadAllBytes(fontFile));
                    const string cssName = "NTCustom_0";
                    string faceCss = $"@font-face {{ font-family: '{cssName}'; src: url('data:{mime};base64,{base64}') format('{fmt}'); font-display: swap; }}";
                    fontOptions.Add(new WebReaderFontOption(
                        "custom_0",
                        $"{customMatch!.FamilyName} (ฟอนต์ของคุณ)",
                        $"\"{cssName}\", -apple-system, BlinkMacSystemFont, \"Leelawadee UI\", sans-serif",
                        faceCss));
                }
            }
        }

        fontOptions.AddRange(new[]
        {
            new WebReaderFontOption("system", "ฟอนต์ระบบ (Sans)", "-apple-system, BlinkMacSystemFont, \"Sarabun\", \"Leelawadee UI\", \"Tahoma\", sans-serif"),
            new WebReaderFontOption("sarabun", "Sarabun", "\"Sarabun\", \"TH Sarabun New\", \"Leelawadee UI\", sans-serif"),
            new WebReaderFontOption("noto-serif", "Noto Serif Thai", "\"Noto Serif Thai\", \"Angsana New\", Georgia, serif"),
            new WebReaderFontOption("prompt", "Prompt", "\"Prompt\", \"Leelawadee UI\", \"Segoe UI\", sans-serif"),
            new WebReaderFontOption("ibm-plex", "IBM Plex Sans Thai", "\"IBM Plex Sans Thai\", \"Tahoma\", sans-serif"),
            new WebReaderFontOption("mono", "Mono", "\"Cascadia Mono\", Consolas, ui-monospace, monospace")
        });

        return fontOptions;
    }

    private static string ResolveDefaultFontKey(List<WebReaderFontOption> fontOptions, string? preferredFontFamily)
    {
        if (string.IsNullOrWhiteSpace(preferredFontFamily)) return "system";

        string trimmed = preferredFontFamily.Trim();
        var customMatch = fontOptions.FirstOrDefault(f =>
            f.Key.StartsWith("custom", StringComparison.Ordinal) &&
            (string.Equals(f.Label, trimmed, StringComparison.OrdinalIgnoreCase) ||
             f.Label.StartsWith(trimmed + " (", StringComparison.OrdinalIgnoreCase)));
        if (customMatch != null) return customMatch.Key;
        if (trimmed.Contains("Sarabun", StringComparison.OrdinalIgnoreCase)) return "sarabun";
        if (trimmed.Contains("Consolas", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("Mono", StringComparison.OrdinalIgnoreCase)) return "mono";
        return "system";
    }

    public static string BuildMobileHtml(
        Story story,
        IEnumerable<Chapter> chapters,
        ExportContentMode contentMode,
        IReadOnlyList<Story>? allStories = null,
        string? preferredFontFamily = null,
        IReadOnlyList<WebReaderFontOption>? customFonts = null,
        string? customFontsDirectory = null)
    {
        var orderedChapters = chapters
            .OrderBy(c => c.Ordinal)
            .Where(c => !string.IsNullOrWhiteSpace(c.TranslatedText) || !string.IsNullOrWhiteSpace(c.OriginalText))
            .ToList();

        var chapterDtos = orderedChapters.Select((c, idx) => new
        {
            index = idx,
            title = c.Title,
            html = BuildChapterBodyHtml(c, contentMode)
        }).ToList();

        var jsonOptions = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        string chaptersJson = EscapeForInlineScriptJson(JsonSerializer.Serialize(chapterDtos, jsonOptions));

        var fontOptions = BuildFontOptions(allStories, preferredFontFamily, customFonts, customFontsDirectory);
        string defaultFontKey = ResolveDefaultFontKey(fontOptions, preferredFontFamily);
        string fontsJson = EscapeForInlineScriptJson(
            JsonSerializer.Serialize(fontOptions.Select(f => new { key = f.Key, label = f.Label, css = f.CssFamily }), jsonOptions));
        string customFontFaceCss = string.Join(
            "\n  ",
            fontOptions.Where(f => !string.IsNullOrWhiteSpace(f.FontFaceCss)).Select(f => f.FontFaceCss!));

        string storyTitleHtml = WebUtility.HtmlEncode(story.Title);
        bool hasMultiStories = allStories != null && allStories.Count > 1;
        string storySelectorHtml = string.Empty;
        if (hasMultiStories)
        {
            var sbStory = new StringBuilder();
            sbStory.Append("<select id=\"storySelect\" class=\"ctrl-select\" onchange=\"switchStory(this.value)\" aria-label=\"เลือกเรื่อง\">");
            foreach (var s in allStories!)
            {
                string selected = s.Id == story.Id ? " selected" : string.Empty;
                sbStory.Append($"<option value=\"{s.Id}\"{selected}>{WebUtility.HtmlEncode(s.Title)}</option>");
            }
            sbStory.Append("</select>");
            storySelectorHtml = sbStory.ToString();
        }

        string modeToggleHtml = contentMode == ExportContentMode.Bilingual
            ? "<button id=\"bilingualBtn\" class=\"ctrl-btn\" onclick=\"toggleOriginal()\">ซ่อนต้นฉบับ</button>"
            : (allStories != null
                ? $"<a class=\"ctrl-btn\" href=\"/?story={story.Id}&amp;mode=bilingual\">แสดงคู่ต้นฉบับ</a>"
                : string.Empty);

        string wifiBilingualLink = allStories != null && contentMode == ExportContentMode.Bilingual
            ? $"<a class=\"ctrl-btn\" href=\"/?story={story.Id}&amp;mode=translated\">โหมดแปลล้วน</a>"
            : string.Empty;

        string initialContent = orderedChapters.Count > 0
            ? string.Empty
            : "<div class=\"empty-state\">ยังไม่มีเนื้อหาสำหรับแสดงผล</div>";

        return $$"""
<!DOCTYPE html>
<html lang="th">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1.0, viewport-fit=cover" />
<title>{{storyTitleHtml}} — Reader</title>
<link rel="preconnect" href="https://fonts.googleapis.com" />
<link rel="preconnect" href="https://fonts.gstatic.com" crossorigin />
<link rel="stylesheet" href="https://fonts.googleapis.com/css2?family=IBM+Plex+Sans+Thai:wght@400;500;600&family=Noto+Serif+Thai:wght@400;500;600&family=Prompt:wght@400;500;600&family=Sarabun:wght@400;500;600&display=swap" />
<style>
  {{customFontFaceCss}}
  :root {
    --bg: #FAF9F6;
    --card: #FFFFFF;
    --surface: #F2F0EC;
    --text: #1C1B18;
    --secondary: #524F49;
    --muted: #78736A;
    --border: rgba(28, 27, 24, 0.10);
    --accent: #2563EB;
    --accent-soft: rgba(37, 99, 235, 0.10);
    --reader-font: -apple-system, BlinkMacSystemFont, "Sarabun", "Leelawadee UI", "Tahoma", sans-serif;
  }
  body.theme-dark {
    --bg: #141416;
    --card: #1C1C1F;
    --surface: #242428;
    --text: #E6E6E8;
    --secondary: #A9A9B0;
    --muted: #7E7E87;
    --border: rgba(230, 230, 232, 0.10);
    --accent: #60A5FA;
    --accent-soft: rgba(96, 165, 250, 0.14);
  }
  body.theme-sepia {
    --bg: #F3EBD8;
    --card: #FAF4E6;
    --surface: #EAE0CA;
    --text: #3B3022;
    --secondary: #685845;
    --muted: #84725D;
    --border: rgba(59, 48, 34, 0.12);
    --accent: #9A5B25;
    --accent-soft: rgba(154, 91, 37, 0.12);
  }
  * { box-sizing: border-box; }
  body {
    margin: 0;
    background: var(--bg);
    color: var(--text);
    font-family: var(--reader-font);
    line-height: 1.85;
    transition: background-color 0.18s ease-out, color 0.18s ease-out;
  }
  body.hide-orig .orig-p { display: none; }
  .topbar {
    position: fixed;
    top: 0;
    left: 0;
    right: 0;
    z-index: 20;
    background: var(--card);
    border-bottom: 1px solid var(--border);
    padding: 8px 16px;
    display: flex;
    flex-direction: column;
    gap: 8px;
    transform: translateY(0);
    transition: transform 0.22s ease-out;
  }
  .topbar.is-hidden {
    transform: translateY(-100%);
    pointer-events: none;
  }
  .topbar-peek {
    position: fixed;
    top: 0;
    left: 50%;
    transform: translateX(-50%);
    z-index: 19;
    padding: 4px 20px 10px;
    border: none;
    background: transparent;
    cursor: pointer;
    opacity: 0;
    pointer-events: none;
    transition: opacity 0.18s ease-out;
  }
  .topbar-peek.is-visible {
    opacity: 1;
    pointer-events: auto;
  }
  .topbar-peek-bar {
    display: block;
    width: 36px;
    height: 4px;
    border-radius: 2px;
    background: var(--muted);
    opacity: 0.45;
  }
  .topbar-row {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    flex-wrap: wrap;
  }
  .story-title {
    font-size: 14px;
    font-weight: 600;
    margin: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .ctrl-group {
    display: flex;
    align-items: center;
    gap: 8px;
    flex-wrap: wrap;
  }
  .ctrl-btn, .ctrl-select {
    background: var(--bg);
    color: var(--text);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 0 12px;
    font-size: 13px;
    font-family: inherit;
    text-decoration: none;
    cursor: pointer;
    height: 32px;
    display: inline-flex;
    align-items: center;
    justify-content: center;
    gap: 6px;
    transition: background-color 0.14s ease-out, border-color 0.14s ease-out, color 0.14s ease-out;
  }
  .ctrl-btn:hover:not(:disabled), .ctrl-select:hover {
    background: var(--surface);
  }
  .ctrl-btn:focus-visible, .ctrl-select:focus-visible {
    outline: 2px solid var(--accent);
    outline-offset: 1px;
  }
  .ctrl-select {
    max-width: 100%;
    flex: 1;
    min-width: 112px;
    justify-content: flex-start;
    padding: 0 8px;
  }
  .chapter-nav-group {
    display: flex;
    align-items: center;
    gap: 4px;
    flex: 1 1 220px;
    min-width: 0;
  }
  .top-nav-btn {
    width: 32px;
    height: 32px;
    padding: 0;
    flex-shrink: 0;
  }
  .font-select {
    flex: 0 1 168px;
    min-width: 132px;
  }
  .stepper, .seg-group {
    display: inline-flex;
    align-items: center;
    background: var(--surface);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 2px;
    gap: 2px;
    height: 32px;
  }
  .seg-btn {
    border: none;
    background: transparent;
    color: var(--secondary);
    border-radius: 6px;
    padding: 0 8px;
    height: 26px;
    font-size: 12px;
    font-weight: 500;
    font-family: inherit;
    cursor: pointer;
    transition: background-color 0.14s ease-out, color 0.14s ease-out;
  }
  .seg-btn:hover:not(:disabled) {
    color: var(--text);
  }
  .seg-btn.active {
    background: var(--card);
    color: var(--accent);
    box-shadow: 0 1px 2px rgba(0, 0, 0, 0.08);
  }
  .seg-btn:disabled {
    opacity: 0.4;
    cursor: default;
  }
  .size-readout {
    min-width: 44px;
    text-align: center;
    font-size: 12px;
    font-weight: 500;
    color: var(--secondary);
    font-variant-numeric: tabular-nums;
    user-select: none;
  }
  .ctrl-btn.active { border-color: var(--accent); color: var(--accent); background: var(--accent-soft); font-weight: 500; }
  .reader-wrap {
    max-width: 740px;
    margin: 0 auto;
    padding: calc(var(--topbar-h, 96px) + 20px) 20px 64px;
  }
  .chapter-heading {
    font-size: 1.35em;
    font-weight: 600;
    margin: 8px 0 24px;
    line-height: 1.4;
  }
  .chapter-body {
    font-size: 18px;
    line-height: 1.88;
    font-family: var(--reader-font);
  }
  .pair { margin-bottom: 16px; }
  .trans-p { margin: 0 0 16px; }
  .pair .trans-p { margin-bottom: 0; }
  .orig-p {
    margin: 0 0 4px;
    color: var(--muted);
    font-size: 0.86em;
    line-height: 1.6;
  }
  .untranslated-note {
    color: var(--muted);
    margin: 0 0 12px;
    font-size: 0.9em;
  }
  .nav-bar {
    display: flex;
    justify-content: space-between;
    gap: 12px;
    margin-top: 32px;
    padding-top: 20px;
    border-top: 1px solid var(--border);
  }
  .nav-bar .ctrl-btn {
    flex: 1;
    height: 40px;
    font-weight: 500;
  }
  .nav-icon {
    width: 16px;
    height: 16px;
    flex-shrink: 0;
  }
  .ctrl-btn:disabled { opacity: 0.4; cursor: default; }
  .empty-state {
    text-align: center;
    padding: 48px 16px;
    color: var(--muted);
  }
</style>
</head>
<body>
  <header id="readerTopbar" class="topbar">
    <div class="topbar-row">
      {{(hasMultiStories ? storySelectorHtml : $"<h1 class=\"story-title\">{storyTitleHtml}</h1>")}}
      <div class="ctrl-group">
        <div class="stepper" role="group" aria-label="ปรับขนาดตัวอักษร">
          <button id="btnSizeDec" class="seg-btn" onclick="changeFontSize(-2)" aria-label="ลดขนาดตัวอักษร">A-</button>
          <span id="sizeLabel" class="size-readout">18px</span>
          <button id="btnSizeInc" class="seg-btn" onclick="changeFontSize(2)" aria-label="เพิ่มขนาดตัวอักษร">A+</button>
        </div>
        <div class="seg-group" role="group" aria-label="เลือกโหมดสี">
          <button id="tLight" class="seg-btn" onclick="setTheme('light')">สว่าง</button>
          <button id="tSepia" class="seg-btn" onclick="setTheme('sepia')">ถนอมตา</button>
          <button id="tDark" class="seg-btn" onclick="setTheme('dark')">มืด</button>
        </div>
      </div>
    </div>
    <div class="topbar-row">
      <div class="chapter-nav-group">
        <button id="prevTopBtn" class="ctrl-btn top-nav-btn" onclick="prevChapter()" aria-label="ตอนก่อนหน้า" title="ตอนก่อนหน้า">
          <svg class="nav-icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M15 18l-6-6 6-6"/></svg>
        </button>
        <select id="chapterSelect" class="ctrl-select" onchange="goToChapter(parseInt(this.value, 10))" aria-label="เลือกตอน"></select>
        <button id="nextTopBtn" class="ctrl-btn top-nav-btn" onclick="nextChapter()" aria-label="ตอนถัดไป" title="ตอนถัดไป">
          <svg class="nav-icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M9 18l6-6-6-6"/></svg>
        </button>
      </div>
      <select id="fontSelect" class="ctrl-select font-select" onchange="setFont(this.value)" aria-label="เลือกแบบอักษร"></select>
      <div class="ctrl-group">
        {{modeToggleHtml}}
        {{wifiBilingualLink}}
      </div>
    </div>
  </header>
  <button id="topbarPeek" class="topbar-peek" onclick="showTopbar()" aria-label="แสดงแถบเมนู" title="แสดงแถบเมนู">
    <span class="topbar-peek-bar"></span>
  </button>

  <main id="readerWrap" class="reader-wrap">
    <h2 id="chapterTitle" class="chapter-heading"></h2>
    <article id="chapterBody" class="chapter-body">{{initialContent}}</article>
    <nav class="nav-bar">
      <button id="prevBtn" class="ctrl-btn" onclick="prevChapter()">
        <svg class="nav-icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M15 18l-6-6 6-6"/></svg>
        <span>ตอนก่อนหน้า</span>
      </button>
      <button id="nextBtn" class="ctrl-btn" onclick="nextChapter()">
        <span>ตอนถัดไป</span>
        <svg class="nav-icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M9 18l6-6-6-6"/></svg>
      </button>
    </nav>
  </main>

<script>
const CHAPTERS = {{chaptersJson}};
const FONT_OPTIONS = {{fontsJson}};
const DEFAULT_FONT_KEY = '{{defaultFontKey}}';
const STORY_KEY = 'nt_reader_ch_{{story.Id}}';
const THEME_KEY = 'nt_reader_theme';
const SIZE_KEY = 'nt_reader_size';
const FONT_KEY = 'nt_reader_font';
const MIN_SIZE = {{MinWebFontSize}};
const MAX_SIZE = {{MaxWebFontSize}};
const MODE_PARAM = '{{(contentMode == ExportContentMode.Bilingual ? "bilingual" : "translated")}}';
let currentIdx = 0;
let fontSize = 18;
let lastScrollY = 0;
let downAccum = 0;
let upAccum = 0;
let suppressHideUntil = 0;

function syncTopbarHeight() {
  const bar = document.getElementById('readerTopbar');
  if (bar) {
    document.documentElement.style.setProperty('--topbar-h', bar.offsetHeight + 'px');
  }
}

function showTopbar() {
  const bar = document.getElementById('readerTopbar');
  const peek = document.getElementById('topbarPeek');
  if (bar) bar.classList.remove('is-hidden');
  if (peek) peek.classList.remove('is-visible');
}

function hideTopbar() {
  const bar = document.getElementById('readerTopbar');
  const peek = document.getElementById('topbarPeek');
  if (!bar || bar.contains(document.activeElement)) return;
  bar.classList.add('is-hidden');
  if (peek) peek.classList.add('is-visible');
}

function syncNavButtons(disablePrev, disableNext) {
  document.getElementById('prevBtn').disabled = disablePrev;
  document.getElementById('prevTopBtn').disabled = disablePrev;
  document.getElementById('nextBtn').disabled = disableNext;
  document.getElementById('nextTopBtn').disabled = disableNext;
}

function init() {
  const savedTheme = localStorage.getItem(THEME_KEY) || 'light';
  setTheme(savedTheme);

  const fontSelect = document.getElementById('fontSelect');
  FONT_OPTIONS.forEach(opt => {
    const el = document.createElement('option');
    el.value = opt.key;
    el.textContent = opt.label;
    fontSelect.appendChild(el);
  });
  const savedFont = localStorage.getItem(FONT_KEY);
  const initialFont = FONT_OPTIONS.some(f => f.key === savedFont) ? savedFont : DEFAULT_FONT_KEY;
  setFont(initialFont);

  const savedSize = parseInt(localStorage.getItem(SIZE_KEY) || '18', 10);
  if (!isNaN(savedSize)) {
    fontSize = Math.min(MAX_SIZE, Math.max(MIN_SIZE, savedSize));
  }
  applyFontSize(fontSize);

  const select = document.getElementById('chapterSelect');
  CHAPTERS.forEach((ch, idx) => {
    const opt = document.createElement('option');
    opt.value = idx;
    opt.textContent = ch.title;
    select.appendChild(opt);
  });

  syncTopbarHeight();
  lastScrollY = Math.max(0, window.scrollY || 0);

  if (CHAPTERS.length === 0) {
    syncNavButtons(true, true);
    return;
  }

  const savedIdx = parseInt(localStorage.getItem(STORY_KEY) || '0', 10);
  goToChapter(savedIdx >= 0 && savedIdx < CHAPTERS.length ? savedIdx : 0, false);
}

function goToChapter(idx, scroll = true) {
  if (idx < 0 || idx >= CHAPTERS.length) return;
  currentIdx = idx;
  const ch = CHAPTERS[idx];
  document.getElementById('chapterTitle').textContent = ch.title;
  document.getElementById('chapterBody').innerHTML = ch.html;
  document.getElementById('chapterSelect').value = String(idx);
  syncNavButtons(idx <= 0, idx >= CHAPTERS.length - 1);
  localStorage.setItem(STORY_KEY, String(idx));
  if (scroll) {
    suppressHideUntil = Date.now() + 650;
    downAccum = 0;
    upAccum = 0;
    showTopbar();
    window.scrollTo({ top: 0, behavior: 'smooth' });
  }
}

function prevChapter() { goToChapter(currentIdx - 1); }
function nextChapter() { goToChapter(currentIdx + 1); }

function applyFontSize(size) {
  fontSize = Math.min(MAX_SIZE, Math.max(MIN_SIZE, size));
  const body = document.getElementById('chapterBody');
  body.style.fontSize = fontSize + 'px';
  body.style.lineHeight = Math.max(1.5, 1.9 - Math.max(0, fontSize - 16) * 0.0075).toFixed(2);
  document.getElementById('sizeLabel').textContent = fontSize + 'px';
  document.getElementById('btnSizeDec').disabled = fontSize <= MIN_SIZE;
  document.getElementById('btnSizeInc').disabled = fontSize >= MAX_SIZE;
}

function changeFontSize(delta) {
  applyFontSize(fontSize + delta);
  localStorage.setItem(SIZE_KEY, String(fontSize));
}

function setFont(key) {
  const chosen = FONT_OPTIONS.find(f => f.key === key) || FONT_OPTIONS[0];
  if (!chosen) return;
  document.documentElement.style.setProperty('--reader-font', chosen.css);
  document.getElementById('fontSelect').value = chosen.key;
  localStorage.setItem(FONT_KEY, chosen.key);
}

function setTheme(name) {
  document.body.classList.remove('theme-dark', 'theme-sepia');
  if (name === 'dark') document.body.classList.add('theme-dark');
  else if (name === 'sepia') document.body.classList.add('theme-sepia');
  ['tLight', 'tSepia', 'tDark'].forEach(id => document.getElementById(id).classList.remove('active'));
  const map = { light: 'tLight', sepia: 'tSepia', dark: 'tDark' };
  if (map[name]) document.getElementById(map[name]).classList.add('active');
  localStorage.setItem(THEME_KEY, name);
}

function toggleOriginal() {
  const hidden = document.body.classList.toggle('hide-orig');
  const btn = document.getElementById('bilingualBtn');
  if (btn) btn.textContent = hidden ? 'แสดงต้นฉบับ' : 'ซ่อนต้นฉบับ';
}

function switchStory(storyId) {
  window.location.href = '/?story=' + encodeURIComponent(storyId) + '&mode=' + encodeURIComponent(MODE_PARAM);
}

window.addEventListener('wheel', function(e) {
  if (!e.ctrlKey) return;
  e.preventDefault();
  changeFontSize(e.deltaY < 0 ? 2 : -2);
}, { passive: false });

window.addEventListener('scroll', function() {
  const y = Math.max(0, window.scrollY || 0);
  const dy = y - lastScrollY;
  lastScrollY = y;

  if (y <= 24) {
    downAccum = 0;
    upAccum = 0;
    showTopbar();
    return;
  }
  if (Date.now() < suppressHideUntil) return;

  if (dy > 0) {
    upAccum = 0;
    downAccum += dy;
    if (y > 72 && downAccum >= 28) {
      hideTopbar();
      downAccum = 0;
    }
  } else if (dy < 0) {
    downAccum = 0;
    upAccum += -dy;
    if (upAccum >= 48) {
      showTopbar();
      upAccum = 0;
    }
  }
}, { passive: true });

window.addEventListener('mousemove', function(e) {
  if (e.clientY <= 36 && (window.scrollY || 0) > 24) {
    showTopbar();
  }
}, { passive: true });

window.addEventListener('resize', syncTopbarHeight);

document.getElementById('readerWrap').addEventListener('click', function(e) {
  if (e.target.closest('button, a, select, input, label')) return;
  const sel = window.getSelection();
  if (sel && sel.toString().trim().length > 0) return;
  const bar = document.getElementById('readerTopbar');
  if (!bar) return;
  if (bar.classList.contains('is-hidden')) {
    showTopbar();
  } else if ((window.scrollY || 0) > 72) {
    hideTopbar();
  }
});

init();
</script>
</body>
</html>
""";
    }

    public static async Task ExportHtmlAsync(
        string filePath,
        Story story,
        IEnumerable<Chapter> chapters,
        ExportContentMode contentMode,
        string? preferredFontFamily = null,
        string? customFontsDirectory = null)
    {
        string html = BuildMobileHtml(
            story,
            chapters,
            contentMode,
            allStories: null,
            preferredFontFamily: preferredFontFamily,
            customFonts: null,
            customFontsDirectory: customFontsDirectory);
        await File.WriteAllTextAsync(filePath, html, Encoding.UTF8);
    }

    public static async Task ExportEpubAsync(
        string filePath,
        Story story,
        IEnumerable<Chapter> chapters,
        ExportContentMode contentMode)
    {
        var orderedChapters = chapters
            .OrderBy(c => c.Ordinal)
            .Where(c => !string.IsNullOrWhiteSpace(c.TranslatedText) || !string.IsNullOrWhiteSpace(c.OriginalText))
            .ToList();

        string bookId = $"urn:uuid:{Guid.NewGuid()}";
        string escapedBookTitle = WebUtility.HtmlEncode(story.Title);
        string lang = string.IsNullOrWhiteSpace(story.TargetLang) ? "th" : (story.TargetLang.Contains("Thai", StringComparison.OrdinalIgnoreCase) ? "th" : "en");

        await using var stream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false);

        // 1. mimetype (must be first and uncompressed per EPUB spec)
        var mimeEntry = zip.CreateEntry("mimetype", CompressionLevel.NoCompression);
        await using (var mimeStream = mimeEntry.Open())
        {
            byte[] mimeBytes = Encoding.ASCII.GetBytes("application/epub+zip");
            await mimeStream.WriteAsync(mimeBytes);
        }

        // 2. META-INF/container.xml
        await WriteZipTextAsync(zip, "META-INF/container.xml", """
<?xml version="1.0" encoding="UTF-8"?>
<container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
  <rootfiles>
    <rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/>
  </rootfiles>
</container>
""");

        // 3. OEBPS/style.css
        await WriteZipTextAsync(zip, "OEBPS/style.css", """
body { font-family: sans-serif; line-height: 1.75; margin: 1.2em; }
h1 { font-size: 1.35em; margin-bottom: 1.2em; }
p.trans { margin: 0 0 1em 0; text-indent: 1.5em; }
p.orig { margin: 0 0 0.45em 0; color: #666666; font-size: 0.88em; }
p.note { color: #777777; font-style: italic; }
""");

        // 4. Chapters
        var manifestSb = new StringBuilder();
        var spineSb = new StringBuilder();
        var navListSb = new StringBuilder();
        var ncxNavSb = new StringBuilder();

        for (int i = 0; i < orderedChapters.Count; i++)
        {
            var chap = orderedChapters[i];
            int idx = i + 1;
            string fileName = $"chapter_{idx}.xhtml";
            string chapId = $"chap_{idx}";
            string escapedTitle = WebUtility.HtmlEncode(chap.Title);

            string xhtml = BuildChapterXhtml(chap, contentMode, lang);
            await WriteZipTextAsync(zip, $"OEBPS/{fileName}", xhtml);

            manifestSb.AppendLine($"    <item id=\"{chapId}\" href=\"{fileName}\" media-type=\"application/xhtml+xml\"/>");
            spineSb.AppendLine($"    <itemref idref=\"{chapId}\"/>");
            navListSb.AppendLine($"        <li><a href=\"{fileName}\">{escapedTitle}</a></li>");
            ncxNavSb.AppendLine($"    <navPoint id=\"navPoint-{idx}\" playOrder=\"{idx}\"><navLabel><text>{escapedTitle}</text></navLabel><content src=\"{fileName}\"/></navPoint>");
        }

        // 5. OEBPS/nav.xhtml
        string navXhtml = $$"""
<?xml version="1.0" encoding="utf-8"?>
<!DOCTYPE html>
<html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops" lang="{{lang}}">
<head>
  <meta charset="utf-8" />
  <title>{{escapedBookTitle}}</title>
  <link rel="stylesheet" type="text/css" href="style.css" />
</head>
<body>
  <nav epub:type="toc" id="toc">
    <h1>สารบัญ — {{escapedBookTitle}}</h1>
    <ol>
{{navListSb}}    </ol>
  </nav>
</body>
</html>
""";
        await WriteZipTextAsync(zip, "OEBPS/nav.xhtml", navXhtml);

        // 6. OEBPS/toc.ncx
        string tocNcx = $$"""
<?xml version="1.0" encoding="UTF-8"?>
<ncx xmlns="http://www.daisy.org/z3986/2005/ncx/" version="2005-1">
  <head>
    <meta name="dtb:uid" content="{{bookId}}"/>
    <meta name="dtb:depth" content="1"/>
    <meta name="dtb:totalPageCount" content="0"/>
    <meta name="dtb:maxPageNumber" content="0"/>
  </head>
  <docTitle><text>{{escapedBookTitle}}</text></docTitle>
  <navMap>
{{ncxNavSb}}  </navMap>
</ncx>
""";
        await WriteZipTextAsync(zip, "OEBPS/toc.ncx", tocNcx);

        // 7. OEBPS/content.opf
        string modifiedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
        string contentOpf = $$"""
<?xml version="1.0" encoding="UTF-8"?>
<package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="bookid">
  <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
    <dc:identifier id="bookid">{{bookId}}</dc:identifier>
    <dc:title>{{escapedBookTitle}}</dc:title>
    <dc:language>{{lang}}</dc:language>
    <dc:creator>NovelTranslator</dc:creator>
    <meta property="dcterms:modified">{{modifiedUtc}}</meta>
  </metadata>
  <manifest>
    <item id="style" href="style.css" media-type="text/css"/>
    <item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>
    <item id="ncx" href="toc.ncx" media-type="application/x-dtbncx+xml"/>
{{manifestSb}}  </manifest>
  <spine toc="ncx">
    <itemref idref="nav"/>
{{spineSb}}  </spine>
</package>
""";
        await WriteZipTextAsync(zip, "OEBPS/content.opf", contentOpf);
    }

    private static string BuildChapterBodyHtml(Chapter chapter, ExportContentMode contentMode)
    {
        var origParas = SplitParagraphs(chapter.OriginalText);
        var transParas = SplitParagraphs(chapter.TranslatedText);
        var sb = new StringBuilder();

        if (contentMode == ExportContentMode.Bilingual)
        {
            int count = Math.Max(origParas.Length, transParas.Length);
            for (int i = 0; i < count; i++)
            {
                sb.AppendLine("<div class=\"pair\">");
                if (i < origParas.Length)
                {
                    sb.AppendLine($"  <p class=\"orig-p\">{WebUtility.HtmlEncode(origParas[i])}</p>");
                }
                if (i < transParas.Length)
                {
                    sb.AppendLine($"  <p class=\"trans-p\">{WebUtility.HtmlEncode(transParas[i])}</p>");
                }
                sb.AppendLine("</div>");
            }
        }
        else if (transParas.Length > 0)
        {
            foreach (string p in transParas)
            {
                sb.AppendLine($"<p class=\"trans-p\">{WebUtility.HtmlEncode(p)}</p>");
            }
        }
        else
        {
            sb.AppendLine("<p class=\"untranslated-note\">[ตอนนี้ยังไม่ได้แปล]</p>");
            foreach (string p in origParas)
            {
                sb.AppendLine($"<p class=\"orig-p\">{WebUtility.HtmlEncode(p)}</p>");
            }
        }

        return sb.ToString();
    }

    private static string BuildChapterXhtml(Chapter chapter, ExportContentMode contentMode, string lang)
    {
        string escapedTitle = WebUtility.HtmlEncode(chapter.Title);
        var origParas = SplitParagraphs(chapter.OriginalText);
        var transParas = SplitParagraphs(chapter.TranslatedText);
        var bodySb = new StringBuilder();

        if (contentMode == ExportContentMode.Bilingual)
        {
            int count = Math.Max(origParas.Length, transParas.Length);
            for (int i = 0; i < count; i++)
            {
                if (i < origParas.Length)
                {
                    bodySb.AppendLine($"  <p class=\"orig\">{WebUtility.HtmlEncode(origParas[i])}</p>");
                }
                if (i < transParas.Length)
                {
                    bodySb.AppendLine($"  <p class=\"trans\">{WebUtility.HtmlEncode(transParas[i])}</p>");
                }
            }
        }
        else if (transParas.Length > 0)
        {
            foreach (string p in transParas)
            {
                bodySb.AppendLine($"  <p class=\"trans\">{WebUtility.HtmlEncode(p)}</p>");
            }
        }
        else
        {
            bodySb.AppendLine("  <p class=\"note\">[ตอนนี้ยังไม่ได้แปล]</p>");
            foreach (string p in origParas)
            {
                bodySb.AppendLine($"  <p class=\"orig\">{WebUtility.HtmlEncode(p)}</p>");
            }
        }

        return $$"""
<?xml version="1.0" encoding="utf-8"?>
<!DOCTYPE html>
<html xmlns="http://www.w3.org/1999/xhtml" lang="{{lang}}">
<head>
  <meta charset="utf-8" />
  <title>{{escapedTitle}}</title>
  <link rel="stylesheet" type="text/css" href="style.css" />
</head>
<body>
  <h1>{{escapedTitle}}</h1>
{{bodySb}}</body>
</html>
""";
    }

    private static string[] SplitParagraphs(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        return text.Replace("\r\n", "\n").Replace('\r', '\n')
            .Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrEmpty(p))
            .ToArray();
    }

    private static async Task WriteZipTextAsync(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var entryStream = entry.Open();
        byte[] bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        await entryStream.WriteAsync(bytes);
    }
}
