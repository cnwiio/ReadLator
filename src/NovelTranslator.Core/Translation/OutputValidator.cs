using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NovelTranslator.Core.Glossary;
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
    // Label prefixes that may share a line with story text ("คำแปล: เขาเดิน...") -> strip only prefix (#32)
    private static readonly string[] InlineLabelPrefixes = new[]
    {
        "นี่คือผลการแปล:",
        "นี่คือผลการแปล",
        "แน่นอน นี่คือคำแปล:",
        "แน่นอน นี่คือคำแปล",
        "นี่คือคำแปล:",
        "นี่คือคำแปล",
        "คำแปลมีดังนี้:",
        "คำแปลมีดังนี้",
        "คำแปลที่เกลาแล้ว:",
        "ข้อความที่เกลาแล้ว:",
        "นี่คือข้อความที่เกลาแล้ว:",
        "นี่คือข้อความที่เกลาแล้ว",
        "ฉบับเกลาคำ:",
        "คำแปล:",
        "บทแปล:",
        "Here is the translation:",
        "Here is the translation",
        "Here's the translation:",
        "Here's the translation",
        "Translation:",
        "Sure, here is the translation:",
        "Sure, here is",
        "Here is the polished translation:",
        "Here is the polished"
    };

    // Unambiguous translator-note prefixes at the very end -> always safe to strip
    private static readonly string[] ExplicitTrailingNotePrefixes = new[]
    {
        "คำอธิบายเพิ่มเติม:",
        "หมายเหตุผู้แปล:",
        "Translator's Note:",
        "TL Note:",
        "T/N:"
    };

    // Ambiguous prefixes ("หมายเหตุ:", "Note:") -> strip ONLY after blank line or divider so story text is spared (#32)
    private static readonly string[] AmbiguousTrailingNotePrefixes = new[]
    {
        "หมายเหตุ:",
        "หมายเหตุ :",
        "Note:",
        "Notes:"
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

    private static readonly Regex CollapseWhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    private static readonly ConcurrentDictionary<string, string[]> CustomPrefixCache = new(StringComparer.Ordinal);

    private static string[] GetParsedCustomPrefixes(string? customStripPrefixes)
    {
        if (string.IsNullOrWhiteSpace(customStripPrefixes)) return Array.Empty<string>();
        return CustomPrefixCache.GetOrAdd(customStripPrefixes, static raw =>
            raw.Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .Where(p => !string.IsNullOrEmpty(p))
                .ToArray());
    }

    /// <summary>
    /// ตัดคำเกริ่น แท็กคิดวิเคราะห์ (<think>/<thought>/<reasoning>) หมายเหตุต่อท้าย และ Markdown โค้ดบล็อกที่ AI แอบใส่มา
    /// </summary>
    public static string CleanPreamble(string rawText, bool stripThinkTags = true, string? customStripPrefixes = null)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return string.Empty;

        string text = rawText.Replace("\r\n", "\n").Replace("\r", "\n").Trim();

        if (stripThinkTags && text.IndexOf('<') >= 0)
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

        string[] customPrefixes = GetParsedCustomPrefixes(customStripPrefixes);

        while (true)
        {
            string before = text;

            // 1. ตัดครอบโค้ดบล็อกทั้งแบบหลายบรรทัดและแบบบรรทัดเดียว (```text```)
            if (text.StartsWith("```", StringComparison.Ordinal))
            {
                int firstNewline = text.IndexOf('\n');
                text = firstNewline >= 0
                    ? text.Substring(firstNewline + 1).Trim()
                    : text.Substring(3).Trim();
                if (text.EndsWith("```", StringComparison.Ordinal))
                {
                    text = text.Substring(0, text.Length - 3).Trim();
                }
            }

            // 2. ตัดบรรทัด/ป้ายคำเกริ่นต้นข้อความและหมายเหตุต่อท้ายอย่างระมัดระวัง (#32)
            var lines = text.Split('\n', StringSplitOptions.None).ToList();
            while (lines.Count > 0)
            {
                string firstLine = lines[0].Trim();
                if (string.IsNullOrEmpty(firstLine))
                {
                    lines.RemoveAt(0);
                    continue;
                }

                if (customPrefixes.Any(p => firstLine.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                {
                    lines.RemoveAt(0);
                    continue;
                }

                string? matchedPrefix = InlineLabelPrefixes.FirstOrDefault(p =>
                    firstLine.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                if (matchedPrefix == null) break;

                string remainder = firstLine.Substring(matchedPrefix.Length).TrimStart(' ', '\t', ':', '：', '-');
                if (string.IsNullOrWhiteSpace(remainder))
                {
                    lines.RemoveAt(0);
                }
                else
                {
                    lines[0] = remainder;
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

                bool isExplicitNote = ExplicitTrailingNotePrefixes.Any(p =>
                    lastLine.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                bool prevIsSeparator = string.IsNullOrWhiteSpace(lines[lastIdx - 1])
                    || lines[lastIdx - 1].Trim() is "---" or "***";
                bool isSeparatedAmbiguousNote = (prevIsSeparator || strippedTrailingNote) &&
                    AmbiguousTrailingNotePrefixes.Any(p => lastLine.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                bool isDividerBeforeRemovedNote = strippedTrailingNote && (lastLine == "---" || lastLine == "***");

                if ((isExplicitNote || isSeparatedAmbiguousNote || isDividerBeforeRemovedNote) &&
                    lines.Take(lastIdx).Any(l => !string.IsNullOrWhiteSpace(l)))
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

        // 2. ตรวจจับ AI วนลูปพิมพ์ประโยคซ้ำติดกันผิดปกติแบบ O(N) (#22)
        if (HasRepetitionLoop(cleaned))
        {
            return new ValidationResult
            {
                IsValid = false,
                CleanedText = cleaned,
                RetryHint = "พบประโยคซ้ำวนลูปผิดปกติ กรุณาแปลต่อเนื่องตามต้นฉบับโดยไม่พิมพ์ซ้ำ"
            };
        }

        // 3. ตรวจสอบความยาวเทียบกับต้นฉบับ (ขยายเพดานสำหรับ CJK -> ไทย #31)
        string trimmedSource = sourceChunk.Trim();
        int sourceLen = trimmedSource.Length;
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

            int sourceCjkCount = 0;
            for (int i = 0; i < trimmedSource.Length; i++)
            {
                if (Chunker.IsCjkChar(trimmedSource[i])) sourceCjkCount++;
            }
            double upperMultiplier = ((double)sourceCjkCount / sourceLen) > 0.3 ? 6.5 : 4.5;
            if (translatedLen > sourceLen * upperMultiplier)
            {
                return new ValidationResult
                {
                    IsValid = false,
                    CleanedText = cleaned,
                    RetryHint = "คำแปลยาวผิดปกติมาก กรุณาไม่เติมแต่งบทวิเคราะห์หรือคำอธิบายเพิ่ม"
                };
            }
        }

        // 4. ตรวจสอบภาษาต้นฉบับที่หลงเหลือ โดยยกเว้น Glossary ตามขอบคำ (ไม่ตัดคำกลาง word เช่น "in" ใน "walking" #86)
        string textForRatio = cleaned;
        if (activeGlossary != null)
        {
            foreach (var g in activeGlossary)
            {
                if (!string.IsNullOrWhiteSpace(g.TargetTerm) &&
                    g.TargetTerm.Any(c => char.IsAsciiLetter(c) || Chunker.IsCjkChar(c)))
                {
                    textForRatio = RemoveGlossaryExemptTerm(textForRatio, g.TargetTerm.Trim());
                }
            }
        }

        int nonWhitespaceCount = 0;
        int latinCount = 0;
        int cjkCount = 0;
        for (int i = 0; i < textForRatio.Length; i++)
        {
            char c = textForRatio[i];
            if (char.IsWhiteSpace(c)) continue;
            nonWhitespaceCount++;
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) latinCount++;
            else if (Chunker.IsCjkChar(c)) cjkCount++;
        }

        string destLabel = string.IsNullOrWhiteSpace(targetLang) ? "ภาษาไทย" : targetLang.Trim();

        if (!IsLatinTargetLanguage(targetLang) && nonWhitespaceCount > 20)
        {
            double latinRatio = (double)latinCount / nonWhitespaceCount;
            int effectiveMaxEnglish = Math.Clamp(maxEnglishRatioPercent, 5, 100);
            if (effectiveMaxEnglish < 100 && latinRatio > (effectiveMaxEnglish / 100.0))
            {
                return new ValidationResult
                {
                    IsValid = false,
                    CleanedText = cleaned,
                    RetryHint = $"มีข้อความภาษาอังกฤษค้างอยู่มากเกินไป ({latinRatio * 100:F0}%) กรุณาแปลข้อความทั้งหมดเป็น{destLabel}"
                };
            }
        }

        if (!IsCjkTargetLanguage(targetLang) && nonWhitespaceCount > 20)
        {
            double cjkRatio = (double)cjkCount / nonWhitespaceCount;
            if (cjkCount >= 6 && cjkRatio > 0.15)
            {
                string cjkDest = string.IsNullOrWhiteSpace(targetLang) ? "ภาษาเป้าหมาย" : targetLang.Trim();
                return new ValidationResult
                {
                    IsValid = false,
                    CleanedText = cleaned,
                    RetryHint = $"มีอักษรจีน/ญี่ปุ่นค้างอยู่มากเกินไป ({cjkRatio * 100:F0}%) กรุณาแปลข้อความทั้งหมดเป็น{cjkDest}"
                };
            }
        }

        // 5. ตรวจสอบจำนวนย่อหน้าเทียบกับต้นฉบับ และคำศัพท์ Glossary ที่ตกหล่น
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

    private static string RemoveGlossaryExemptTerm(string text, string targetTerm)
    {
        bool checkLeft = GlossaryMatcher.IsBoundaryWordChar(targetTerm[0]);
        bool checkRight = GlossaryMatcher.IsBoundaryWordChar(targetTerm[^1]);
        if (!checkLeft && !checkRight)
        {
            return text.Replace(targetTerm, string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        StringBuilder? sb = null;
        int lastCopied = 0;
        int searchPos = 0;
        while (searchPos <= text.Length - targetTerm.Length)
        {
            int idx = text.IndexOf(targetTerm, searchPos, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) break;

            bool leftOk = !checkLeft || idx == 0 || !GlossaryMatcher.IsBoundaryWordChar(text[idx - 1]);
            int afterIdx = idx + targetTerm.Length;
            bool rightOk = !checkRight || afterIdx == text.Length || !GlossaryMatcher.IsBoundaryWordChar(text[afterIdx]);
            if (leftOk && rightOk)
            {
                sb ??= new StringBuilder(text.Length);
                sb.Append(text, lastCopied, idx - lastCopied);
                lastCopied = afterIdx;
                searchPos = afterIdx;
            }
            else
            {
                searchPos = idx + 1;
            }
        }

        if (sb == null) return text;
        sb.Append(text, lastCopied, text.Length - lastCopied);
        return sb.ToString();
    }

    private static string StripLeadingContextEcho(string cleaned, string previousTranslationContext)
    {
        var prevSet = new HashSet<string>(
            Chunker.NormalizeParagraphBreaks(previousTranslationContext)
                .Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(NormalizeParagraphForEcho)
                .Where(p => p.Length >= 10),
            StringComparer.Ordinal);
        if (prevSet.Count == 0) return cleaned;

        var paras = Chunker.NormalizeParagraphBreaks(cleaned)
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

    internal static bool HasRepetitionLoop(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length < 60) return false;

        // 1. Consecutive identical lines (>= 4 times)
        var lines = text.Split('\n', StringSplitOptions.None);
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

        // 2. Consecutive identical sentences of arbitrary length (>= 15 chars, handles >80 chars too #22)
        int sentenceStart = 0;
        string? prevSentence = null;
        int sentConsecutive = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            bool isSep = c == '.' || c == '!' || c == '?' || c == '。' || c == '！' || c == '？' || c == '\n';
            if (!isSep && i < text.Length - 1) continue;

            int sliceEnd = isSep ? i + 1 : text.Length;
            string s = text.Substring(sentenceStart, sliceEnd - sentenceStart).Trim();
            sentenceStart = sliceEnd;
            if (s.Length < 15)
            {
                if (s.Length > 0)
                {
                    prevSentence = null;
                    sentConsecutive = 0;
                }
                continue;
            }

            if (string.Equals(s, prevSentence, StringComparison.OrdinalIgnoreCase))
            {
                if (++sentConsecutive >= 4) return true;
            }
            else
            {
                prevSentence = s;
                sentConsecutive = 1;
            }
        }

        // 3. Linear anchor periodicity scan for inline unpunctuated 4x repeats (15..500 chars)
        ReadOnlySpan<char> span = text.AsSpan();
        const int anchorLen = 15;
        for (int i = 0; i + anchorLen * 4 <= span.Length; i += anchorLen)
        {
            var anchor = span.Slice(i, anchorLen);
            int searchStart = i + anchorLen;
            int searchLimit = Math.Min(span.Length - anchorLen, i + 500);
            if (searchStart > searchLimit) continue;

            int relNext = span.Slice(searchStart, searchLimit - searchStart + anchorLen)
                .IndexOf(anchor, StringComparison.OrdinalIgnoreCase);
            if (relNext < 0) continue;

            int period = anchorLen + relNext;
            if (i + period * 4 > span.Length) continue;

            var unit = span.Slice(i, period);
            if (span.Slice(i + period, period).Equals(unit, StringComparison.OrdinalIgnoreCase) &&
                span.Slice(i + period * 2, period).Equals(unit, StringComparison.OrdinalIgnoreCase) &&
                span.Slice(i + period * 3, period).Equals(unit, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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
            || targetLang.Contains("Latin", StringComparison.OrdinalIgnoreCase)
            || targetLang.Contains("อังกฤษ", StringComparison.Ordinal)
            || targetLang.Contains("ฝรั่งเศส", StringComparison.Ordinal)
            || targetLang.Contains("สเปน", StringComparison.Ordinal)
            || targetLang.Contains("เยอรมัน", StringComparison.Ordinal)
            || targetLang.Contains("อิตาลี", StringComparison.Ordinal)
            || targetLang.Contains("โปรตุเกส", StringComparison.Ordinal)
            || targetLang.Contains("อินโดนีเซีย", StringComparison.Ordinal)
            || targetLang.Contains("เวียดนาม", StringComparison.Ordinal);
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
            || targetLang.Contains("한국어", StringComparison.Ordinal)
            || targetLang.Contains("จีน", StringComparison.Ordinal)
            || targetLang.Contains("ญี่ปุ่น", StringComparison.Ordinal)
            || targetLang.Contains("เกาหลี", StringComparison.Ordinal);
    }

    private static int CountParagraphs(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        string normalized = Chunker.NormalizeParagraphBreaks(text);
        return normalized.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries).Length;
    }
}
