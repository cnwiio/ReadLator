using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NovelTranslator.Core.Models;

namespace NovelTranslator.Core.Translation;

public class ValidationResult
{
    public bool IsValid { get; set; }
    public string CleanedText { get; set; } = string.Empty;
    public string? RetryHint { get; set; }
    public bool HasParagraphMismatchWarning { get; set; }
    public string? WarningMessage { get; set; }
    public bool HasWarning => HasParagraphMismatchWarning || !string.IsNullOrWhiteSpace(WarningMessage);
}

public class OutputValidator
{
    // คำเกริ่นหรือเครื่องหมายที่ AI มักชอบใส่ติดมา
    private static readonly string[] PreamblePrefixes = new[]
    {
        "นี่คือคำแปล",
        "นี่คือผลการแปล",
        "คำแปล:",
        "คำแปลมีดังนี้",
        "Here is the translation",
        "Translation:",
        "Sure, here is",
        "Here's the translation",
        "บทแปล:",
        "แน่นอน นี่คือคำแปล",
        "นี่คือข้อความที่เกลาแล้ว",
        "ข้อความที่เกลาแล้ว:",
        "ฉบับเกลาคำ:",
        "คำแปลที่เกลาแล้ว:",
        "Here is the polished"
    };

    private static readonly string[] TrailingNotePrefixes = new[]
    {
        "หมายเหตุ:",
        "หมายเหตุ :",
        "คำอธิบายเพิ่มเติม:",
        "หมายเหตุผู้แปล:",
        "Note:",
        "Notes:",
        "Translator's Note:",
        "TL Note:",
        "T/N:"
    };

    private static readonly Regex ThinkTagRegex = new(
        @"<(think|thought|reasoning)>[\s\S]*?</\1>|<\|thought\|>[\s\S]*?<\|/thought\|>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] UnmatchedCloseTags = new[]
    {
        "</think>", "</thought>", "</reasoning>", "<|/thought|>"
    };

    private static readonly string[] UnmatchedOpenTags = new[]
    {
        "<think>", "<thought>", "<reasoning>", "<|thought|>"
    };

    private static readonly Regex RepetitionLoopRegex = new(
        @"(.{15,80}?)(?:\s*\1){3,}",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex CollapseWhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    /// <summary>
    /// ตัดคำเกริ่น แท็กคิดวิเคราะห์ (<think>/<thought>/<reasoning>) หมายเหตุต่อท้าย และ Markdown โค้ดบล็อกที่ AI แอบใส่มา
    /// </summary>
    public static string CleanPreamble(string rawText, bool stripThinkTags = true, string? customStripPrefixes = null)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return string.Empty;

        string text = rawText.Trim();

        if (stripThinkTags)
        {
            text = ThinkTagRegex.Replace(text, string.Empty).Trim();
            foreach (string closeTag in UnmatchedCloseTags)
            {
                int closeIdx = text.LastIndexOf(closeTag, StringComparison.OrdinalIgnoreCase);
                if (closeIdx >= 0)
                {
                    text = text.Substring(closeIdx + closeTag.Length).Trim();
                }
            }
            foreach (string openTag in UnmatchedOpenTags)
            {
                int openIdx = text.IndexOf(openTag, StringComparison.OrdinalIgnoreCase);
                if (openIdx >= 0)
                {
                    text = text.Substring(0, openIdx).Trim();
                }
            }
        }

        string[] customPrefixes = string.IsNullOrWhiteSpace(customStripPrefixes)
            ? Array.Empty<string>()
            : customStripPrefixes.Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .Where(p => !string.IsNullOrEmpty(p))
                .ToArray();

        while (true)
        {
            string before = text;

            // 1. ตัดครอบโค้ดบล็อกทั้งแบบหลายบรรทัดและแบบบรรทัดเดียว (```text```)
            if (text.StartsWith("```", StringComparison.Ordinal))
            {
                int firstNewline = text.IndexOf('\n');
                if (firstNewline >= 0)
                {
                    text = text.Substring(firstNewline + 1).Trim();
                }
                else
                {
                    text = text.Substring(3).Trim();
                }
                if (text.EndsWith("```", StringComparison.Ordinal))
                {
                    text = text.Substring(0, text.Length - 3).Trim();
                }
            }

            // 2. ตัดบรรทัดคำเกริ่นต้นข้อความและหมายเหตุต่อท้าย
            var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None).ToList();
            while (lines.Count > 0)
            {
                string firstLine = lines[0].Trim();
                bool isPreamble = PreamblePrefixes.Any(p => firstLine.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                    || customPrefixes.Any(p => firstLine.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                if (isPreamble)
                {
                    lines.RemoveAt(0);
                    while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[0]))
                    {
                        lines.RemoveAt(0);
                    }
                }
                else
                {
                    break;
                }
            }

            bool strippedTrailingNote = false;
            while (lines.Count > 1)
            {
                int lastIdx = lines.Count - 1;
                string lastLine = lines[lastIdx].Trim();
                if (string.IsNullOrEmpty(lastLine))
                {
                    lines.RemoveAt(lastIdx);
                    continue;
                }

                bool isNote = TrailingNotePrefixes.Any(p => lastLine.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                bool isDividerBeforeRemovedNote = strippedTrailingNote && (lastLine == "---" || lastLine == "***");
                if ((isNote || isDividerBeforeRemovedNote) && lines.Take(lastIdx).Any(l => !string.IsNullOrWhiteSpace(l)))
                {
                    lines.RemoveAt(lastIdx);
                    strippedTrailingNote = true;
                }
                else
                {
                    break;
                }
            }

            text = string.Join("\n", lines).Trim();
            if (text == before) break;
        }

        return text;
    }

    /// <summary>
    /// ตรวจสอบคุณภาพคำแปล
    /// </summary>
    public static ValidationResult Validate(
        string sourceChunk,
        string rawTranslation,
        IReadOnlyList<GlossaryEntry>? activeGlossary = null,
        bool stripThinkTags = true,
        int maxEnglishRatioPercent = 25,
        string? customStripPrefixes = null,
        string? targetLang = null,
        string? previousTranslationContext = null)
    {
        string cleaned = CleanPreamble(rawTranslation, stripThinkTags, customStripPrefixes);
        if (!string.IsNullOrWhiteSpace(previousTranslationContext))
        {
            cleaned = StripLeadingContextEcho(cleaned, previousTranslationContext);
        }

        // 1. ตรวจว่าว่างเปล่าหรือไม่
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return new ValidationResult
            {
                IsValid = false,
                CleanedText = string.Empty,
                RetryHint = string.IsNullOrWhiteSpace(previousTranslationContext)
                    ? "ผลการแปลว่างเปล่า กรุณาแปลเนื้อหาทั้งหมดและตอบเฉพาะคำแปลเท่านั้น"
                    : "พบการแปลซ้ำบริบทก่อนหน้าหรือผลลัพธ์ว่างเปล่า กรุณาแปลเฉพาะเนื้อหาในหัวข้อ 'ข้อความที่ต้องแปล' เท่านั้น"
            };
        }

        // 2. ตรวจจับ AI วนลูปพิมพ์ประโยคซ้ำติดกันผิดปกติ
        if (HasRepetitionLoop(cleaned))
        {
            return new ValidationResult
            {
                IsValid = false,
                CleanedText = cleaned,
                RetryHint = "พบประโยคซ้ำวนลูปผิดปกติ กรุณาแปลต่อเนื่องตามต้นฉบับโดยไม่พิมพ์ซ้ำ"
            };
        }

        // 3. ตรวจสอบความยาวเทียบกับต้นฉบับ
        int sourceLen = sourceChunk.Trim().Length;
        int translatedLen = cleaned.Length;

        if (sourceLen > 50)
        {
            if (translatedLen < sourceLen * 0.2)
            {
                return new ValidationResult
                {
                    IsValid = false,
                    CleanedText = cleaned,
                    RetryHint = "คำแปลสั้นผิดปกติมากเมื่อเทียบกับต้นฉบับ (อาจมีการตัดทอนเนื้อหา) กรุณาแปลให้ครบทุกประโยค"
                };
            }
            if (translatedLen > sourceLen * 4.5)
            {
                return new ValidationResult
                {
                    IsValid = false,
                    CleanedText = cleaned,
                    RetryHint = "คำแปลยาวผิดปกติมาก กรุณาไม่เติมแต่งบทวิเคราะห์หรือคำอธิบายเพิ่ม"
                };
            }
        }

        // 4. ตรวจสอบภาษาต้นฉบับที่หลงเหลือ (Latin ratio และ CJK leftover) โดยยกเว้น Glossary ที่เป็นภาษาละติน/CJK แบบ case-insensitive (ห้ามหักคำไทยออกจากตัวหาร)
        string textForRatio = cleaned;
        if (activeGlossary != null)
        {
            foreach (var g in activeGlossary)
            {
                if (!string.IsNullOrWhiteSpace(g.TargetTerm) &&
                    g.TargetTerm.Any(c => char.IsAsciiLetter(c) || Chunker.IsCjkChar(c)))
                {
                    textForRatio = textForRatio.Replace(g.TargetTerm, string.Empty, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        int nonWhitespaceCount = textForRatio.Count(c => !char.IsWhiteSpace(c));

        if (!IsLatinTargetLanguage(targetLang) && nonWhitespaceCount > 40)
        {
            int latinCount = textForRatio.Count(c => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'));
            double latinRatio = (double)latinCount / nonWhitespaceCount;
            int effectiveMaxEnglish = Math.Clamp(maxEnglishRatioPercent, 5, 100);
            if (effectiveMaxEnglish < 100 && latinRatio > (effectiveMaxEnglish / 100.0))
            {
                return new ValidationResult
                {
                    IsValid = false,
                    CleanedText = cleaned,
                    RetryHint = $"มีข้อความภาษาอังกฤษค้างอยู่มากเกินไป ({latinRatio * 100:F0}%) กรุณาแปลข้อความทั้งหมดเป็นภาษาไทย"
                };
            }
        }

        if (!IsCjkTargetLanguage(targetLang) && nonWhitespaceCount > 20)
        {
            int cjkCount = textForRatio.Count(Chunker.IsCjkChar);
            double cjkRatio = (double)cjkCount / nonWhitespaceCount;
            if (cjkCount >= 6 && cjkRatio > 0.15)
            {
                string destLabel = string.IsNullOrWhiteSpace(targetLang) ? "ภาษาเป้าหมาย" : targetLang;
                return new ValidationResult
                {
                    IsValid = false,
                    CleanedText = cleaned,
                    RetryHint = $"มีอักษรจีน/ญี่ปุ่นค้างอยู่มากเกินไป ({cjkRatio * 100:F0}%) กรุณาแปลข้อความทั้งหมดเป็น{destLabel}"
                };
            }
        }

        // 5. ตรวจสอบจำนวนย่อหน้าเทียบกับต้นฉบับ และคำศัพท์ Glossary ที่ตกหล่น (แจ้ง Warning โดยไม่เสียโควตา Retry)
        int sourceParagraphs = CountParagraphs(sourceChunk);
        int translatedParagraphs = CountParagraphs(cleaned);

        bool paragraphMismatch = sourceParagraphs > 1 && Math.Abs(sourceParagraphs - translatedParagraphs) >= 2;
        var warnings = new List<string>();
        string? paragraphHint = paragraphMismatch
            ? $"จำนวนย่อหน้า ({translatedParagraphs} ย่อหน้า) ไม่ตรงกับต้นฉบับ ({sourceParagraphs} ย่อหน้า)"
            : null;
        if (paragraphHint != null)
        {
            warnings.Add(paragraphHint);
        }

        if (activeGlossary != null && activeGlossary.Count > 0)
        {
            var missingTerms = new List<string>();
            foreach (var g in activeGlossary)
            {
                if (!string.IsNullOrWhiteSpace(g.SourceTerm) &&
                    !string.IsNullOrWhiteSpace(g.TargetTerm) &&
                    sourceChunk.Contains(g.SourceTerm, StringComparison.OrdinalIgnoreCase) &&
                    !cleaned.Contains(g.TargetTerm, StringComparison.OrdinalIgnoreCase))
                {
                    missingTerms.Add($"{g.SourceTerm} -> {g.TargetTerm}");
                }
            }
            if (missingTerms.Count > 0)
            {
                warnings.Add($"ไม่พบคำศัพท์ Glossary: {string.Join(", ", missingTerms.Take(5))}");
            }
        }

        string? combinedWarning = warnings.Count > 0 ? string.Join(" | ", warnings) : null;
        return new ValidationResult
        {
            IsValid = true,
            CleanedText = cleaned,
            HasParagraphMismatchWarning = paragraphMismatch,
            WarningMessage = combinedWarning,
            RetryHint = paragraphHint
        };
    }

    private static string StripLeadingContextEcho(string cleaned, string previousTranslationContext)
    {
        var prevSet = new HashSet<string>(
            previousTranslationContext.Replace("\r\n", "\n")
                .Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(NormalizeParagraphForEcho)
                .Where(p => p.Length >= 10),
            StringComparer.Ordinal);
        if (prevSet.Count == 0) return cleaned;

        var paras = cleaned.Replace("\r\n", "\n")
            .Split(new[] { "\n\n" }, StringSplitOptions.None)
            .ToList();

        while (paras.Count > 0)
        {
            string normalized = NormalizeParagraphForEcho(paras[0]);
            if (normalized.Length >= 10 && prevSet.Contains(normalized))
            {
                paras.RemoveAt(0);
            }
            else
            {
                break;
            }
        }

        return string.Join("\n\n", paras).Trim();
    }

    private static string NormalizeParagraphForEcho(string text)
        => CollapseWhitespaceRegex.Replace(text.Trim(), " ");

    private static bool HasRepetitionLoop(string text)
    {
        var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        string? prevLine = null;
        int consecutive = 0;
        foreach (string rawLine in lines)
        {
            string trimmed = rawLine.Trim();
            if (trimmed.Length < 15)
            {
                prevLine = null;
                consecutive = 0;
                continue;
            }
            if (string.Equals(trimmed, prevLine, StringComparison.OrdinalIgnoreCase))
            {
                if (++consecutive >= 4) return true;
            }
            else
            {
                prevLine = trimmed;
                consecutive = 1;
            }
        }

        try
        {
            return RepetitionLoopRegex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool IsLatinTargetLanguage(string? targetLang)
    {
        if (string.IsNullOrWhiteSpace(targetLang)) return false;
        return targetLang.Contains("English", StringComparison.OrdinalIgnoreCase)
            || targetLang.Contains("French", StringComparison.OrdinalIgnoreCase)
            || targetLang.Contains("Spanish", StringComparison.OrdinalIgnoreCase)
            || targetLang.Contains("German", StringComparison.OrdinalIgnoreCase)
            || targetLang.Contains("Italian", StringComparison.OrdinalIgnoreCase)
            || targetLang.Contains("Portuguese", StringComparison.OrdinalIgnoreCase)
            || targetLang.Contains("Indonesian", StringComparison.OrdinalIgnoreCase)
            || targetLang.Contains("Vietnamese", StringComparison.OrdinalIgnoreCase)
            || targetLang.Contains("Latin", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCjkTargetLanguage(string? targetLang)
    {
        if (string.IsNullOrWhiteSpace(targetLang)) return false;
        return targetLang.Contains("Chinese", StringComparison.OrdinalIgnoreCase)
            || targetLang.Contains("Japanese", StringComparison.OrdinalIgnoreCase)
            || targetLang.Contains("Korean", StringComparison.OrdinalIgnoreCase)
            || targetLang.Contains("Mandarin", StringComparison.OrdinalIgnoreCase)
            || targetLang.Contains("Cantonese", StringComparison.OrdinalIgnoreCase)
            || targetLang.Contains("中文", StringComparison.Ordinal)
            || targetLang.Contains("日本語", StringComparison.Ordinal)
            || targetLang.Contains("한국어", StringComparison.Ordinal);
    }

    private static int CountParagraphs(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        string normalized = text.Replace("\r\n", "\n").Replace("\r", "\n");
        return normalized.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries).Length;
    }
}
