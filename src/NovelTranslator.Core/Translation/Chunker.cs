using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace NovelTranslator.Core.Translation;

public class Chunker
{
    private static readonly HashSet<string> CommonAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "Mr", "Mrs", "Ms", "Miss", "Dr", "Prof", "Sr", "Jr", "St", "Mt",
        "Rev", "Hon", "Gen", "Col", "Maj", "Capt", "Lt", "Sgt", "vs", "etc",
        "e.g", "i.e", "Inc", "Ltd", "Co", "No"
    };

    private static readonly Regex WhitespaceOnlyLineRegex = new(@"(?<=\n)[ \t]+(?=\n)", RegexOptions.Compiled);

    public static bool IsCjkChar(char c) =>
        (c >= '\u3040' && c <= '\u30FF') || // Hiragana & Katakana
        (c >= '\u3400' && c <= '\u4DBF') || // CJK Unified Extension A
        (c >= '\u4E00' && c <= '\u9FFF') || // CJK Unified Ideographs
        (c >= '\uAC00' && c <= '\uD7AF');   // Hangul Syllables

    public static bool IsSoutheastAsianSpacelessChar(char c) =>
        (c >= '\u0E00' && c <= '\u0E7F') || // Thai
        (c >= '\u0E80' && c <= '\u0EFF') || // Lao
        (c >= '\u1000' && c <= '\u109F') || // Myanmar
        (c >= '\u1780' && c <= '\u17FF');   // Khmer

    public static string NormalizeParagraphBreaks(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string normalized = text.Replace("\r\n", "\n").Replace("\r", "\n");
        if (normalized.Contains("\n ", StringComparison.Ordinal) || normalized.Contains("\n\t", StringComparison.Ordinal))
        {
            normalized = WhitespaceOnlyLineRegex.Replace(normalized, string.Empty);
        }
        return normalized;
    }

    private static bool IsCjkOrClosingQuotePunct(char c) =>
        IsCjkChar(c) || c == '。' || c == '！' || c == '？' || c == '，' || c == '、' || c == '”' || c == '」' || c == '』';

    public static int EstimateWordCount(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;

        int nonCjkWords = 0;
        int cjkChars = 0;
        bool inToken = false;
        bool tokenHasNonCjk = false;
        int tokenSeaChars = 0;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                if (inToken && tokenHasNonCjk)
                {
                    nonCjkWords += tokenSeaChars <= 10 ? 1 : (tokenSeaChars + 4) / 5;
                }
                inToken = false;
                tokenHasNonCjk = false;
                tokenSeaChars = 0;
            }
            else if (IsCjkChar(c))
            {
                cjkChars++;
                inToken = true;
            }
            else
            {
                inToken = true;
                tokenHasNonCjk = true;
                if (IsSoutheastAsianSpacelessChar(c))
                {
                    tokenSeaChars++;
                }
            }
        }

        if (inToken && tokenHasNonCjk)
        {
            nonCjkWords += tokenSeaChars <= 10 ? 1 : (tokenSeaChars + 4) / 5;
        }
        return nonCjkWords + (cjkChars == 0 ? 0 : (cjkChars + 1) / 2);
    }

    /// <summary>
    /// แบ่งข้อความเป็นชิ้นๆ (Chunks) ตามย่อหน้าโดยไม่ตัดกลางประโยคหรือบทสนทนา
    /// หากมีย่อหน้าเดียวยาวเกิน maxWords จะแบ่งตามบรรทัดหรือจุดจบประโยค
    /// </summary>
    public static List<string> SplitIntoChunks(string text, int maxWords = 600)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        if (maxWords <= 0) maxWords = 600;

        string normalized = NormalizeParagraphBreaks(text);
        string[] rawParagraphs = normalized.Split(new[] { "\n\n" }, StringSplitOptions.None);

        var currentChunkParagraphs = new List<string>();
        int currentWordCount = 0;

        foreach (var p in rawParagraphs)
        {
            string trimmedP = p.Trim();
            if (string.IsNullOrEmpty(trimmedP)) continue;

            int pWords = EstimateWordCount(trimmedP);

            if (pWords > maxWords)
            {
                if (currentChunkParagraphs.Count > 0)
                {
                    result.Add(string.Join("\n\n", currentChunkParagraphs));
                    currentChunkParagraphs.Clear();
                    currentWordCount = 0;
                }

                // รักษานิยายที่ขึ้นบรรทัดใหม่ด้วย \n เดี่ยวก่อนจะลงไปตัดระดับประโยค
                if (trimmedP.Contains('\n'))
                {
                    SplitSingleNewlineBlock(trimmedP, maxWords, result);
                }
                else
                {
                    result.AddRange(SplitLongParagraphBySentences(trimmedP, maxWords));
                }
                continue;
            }

            if (currentWordCount + pWords > maxWords && currentChunkParagraphs.Count > 0)
            {
                result.Add(string.Join("\n\n", currentChunkParagraphs));
                currentChunkParagraphs.Clear();
                currentWordCount = 0;
            }

            currentChunkParagraphs.Add(trimmedP);
            currentWordCount += pWords;
        }

        if (currentChunkParagraphs.Count > 0)
        {
            result.Add(string.Join("\n\n", currentChunkParagraphs));
        }

        return result;
    }

    private static void SplitSingleNewlineBlock(string block, int maxWords, List<string> result)
    {
        string[] lines = block.Split('\n');
        var currentLines = new List<string>();
        int currentWords = 0;

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            int lineWords = EstimateWordCount(line);
            if (lineWords > maxWords)
            {
                if (currentLines.Count > 0)
                {
                    result.Add(string.Join("\n", currentLines));
                    currentLines.Clear();
                    currentWords = 0;
                }
                result.AddRange(SplitLongParagraphBySentences(line, maxWords));
                continue;
            }

            if (currentWords + lineWords > maxWords && currentLines.Count > 0)
            {
                result.Add(string.Join("\n", currentLines));
                currentLines.Clear();
                currentWords = 0;
            }

            currentLines.Add(line);
            currentWords += lineWords;
        }

        if (currentLines.Count > 0)
        {
            result.Add(string.Join("\n", currentLines));
        }
    }

    /// <summary>
    /// แบ่งย่อหน้าที่ยาวมากออกเป็นชิ้นย่อยโดยแบ่งตามจุดสิ้นสุดประโยค (. ! ? และ 。！？)
    /// และไม่ตัดกลางบทสนทนา (พร้อม fallback หากต้นฉบับเปิด quote ทิ้งไว้หรือไร้จุดจบประโยค)
    /// </summary>
    private static List<string> SplitLongParagraphBySentences(string paragraph, int maxWords)
    {
        var pieces = new List<string>();
        var sentences = ExtractSentencesSafe(paragraph, respectQuotes: true);
        if (sentences.Count <= 1 && EstimateWordCount(paragraph) > maxWords)
        {
            sentences = ExtractSentencesSafe(paragraph, respectQuotes: false);
        }

        var currentPiece = new StringBuilder();
        int currentWords = 0;

        foreach (var s in sentences)
        {
            int sWords = EstimateWordCount(s);
            if (sWords > maxWords)
            {
                if (currentPiece.Length > 0)
                {
                    pieces.Add(currentPiece.ToString().Trim());
                    currentPiece.Clear();
                    currentWords = 0;
                }
                HardSplitOversizedPiece(s, maxWords, pieces);
                continue;
            }

            if (currentWords + sWords > maxWords && currentPiece.Length > 0)
            {
                pieces.Add(currentPiece.ToString().Trim());
                currentPiece.Clear();
                currentWords = 0;
            }

            if (currentPiece.Length > 0)
            {
                char prevLast = currentPiece[currentPiece.Length - 1];
                char nextFirst = s[0];
                if (!IsCjkOrClosingQuotePunct(prevLast) && !IsCjkOrClosingQuotePunct(nextFirst))
                {
                    currentPiece.Append(' ');
                }
            }
            currentPiece.Append(s);
            currentWords += sWords;
        }

        if (currentPiece.Length > 0)
        {
            pieces.Add(currentPiece.ToString().Trim());
        }

        return pieces;
    }

    private static void HardSplitOversizedPiece(string text, int maxWords, List<string> output)
    {
        // Prefer clause delimiters (， 、 , ; ；) before raw word/character slicing (#80)
        var clauses = new List<string>();
        var sb = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            sb.Append(c);
            if (c == '，' || c == '、' || c == '；' ||
                ((c == ',' || c == ';') && (i + 1 == text.Length || char.IsWhiteSpace(text[i + 1]))))
            {
                clauses.Add(sb.ToString().Trim());
                sb.Clear();
            }
        }
        if (sb.Length > 0)
        {
            string rem = sb.ToString().Trim();
            if (!string.IsNullOrEmpty(rem)) clauses.Add(rem);
        }

        if (clauses.Count >= 2)
        {
            var cur = new StringBuilder();
            int curWords = 0;
            foreach (string clause in clauses)
            {
                int cw = EstimateWordCount(clause);
                if (curWords + cw > maxWords && cur.Length > 0)
                {
                    output.Add(cur.ToString().Trim());
                    cur.Clear();
                    curWords = 0;
                }
                if (cw > maxWords)
                {
                    SliceByWordBudget(clause, maxWords, output);
                    continue;
                }
                if (cur.Length > 0 && !IsCjkOrClosingQuotePunct(cur[^1]) && !IsCjkOrClosingQuotePunct(clause[0]))
                {
                    cur.Append(' ');
                }
                cur.Append(clause);
                curWords += cw;
            }
            if (cur.Length > 0) output.Add(cur.ToString().Trim());
            return;
        }

        SliceByWordBudget(text, maxWords, output);
    }

    private static void SliceByWordBudget(string text, int maxWords, List<string> output)
    {
        int approxSliceLen = Math.Max(40, Math.Min(text.Length - 1, maxWords * 2));
        int pos = 0;
        while (pos < text.Length)
        {
            if (EstimateWordCount(text.Substring(pos)) <= maxWords || text.Length - pos <= approxSliceLen)
            {
                string tail = text.Substring(pos).Trim();
                if (!string.IsNullOrEmpty(tail)) output.Add(tail);
                break;
            }

            int end = Math.Min(text.Length, pos + approxSliceLen);
            int spaceBreak = text.LastIndexOf(' ', end - 1, Math.Min(approxSliceLen / 2, end - pos));
            if (spaceBreak > pos)
            {
                end = spaceBreak;
            }
            else
            {
                // Avoid splitting inside Thai combining marks or UTF-16 surrogate pairs
                while (end < text.Length && (char.IsLowSurrogate(text[end]) || IsCombiningMark(text[end])))
                {
                    end++;
                }
            }

            string slice = text.Substring(pos, end - pos).Trim();
            if (!string.IsNullOrEmpty(slice)) output.Add(slice);
            pos = end;
            while (pos < text.Length && char.IsWhiteSpace(text[pos])) pos++;
        }
    }

    private static bool IsCombiningMark(char c)
        => (c >= '\u0E31' && c <= '\u0E3A') || (c >= '\u0E47' && c <= '\u0E4E');

    /// <summary>
    /// แยกประโยคโดยระวังไม่ตัดกลางเครื่องหมายคำพูด (รวมถึง 「」/『』), คำย่อ (Mr./Dr.), จุดไข่ปลา (...), หรือ ！？+Speaker tag
    /// </summary>
    private static List<string> ExtractSentencesSafe(string text, bool respectQuotes)
    {
        var sentences = new List<string>();
        var sb = new StringBuilder();
        bool inDoubleQuotes = false;
        bool inCurlyQuotes = false;
        int cornerQuoteDepth = 0;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            sb.Append(c);

            if (respectQuotes)
            {
                if (c == '"') inDoubleQuotes = !inDoubleQuotes;
                else if (c == '“') inCurlyQuotes = true;
                else if (c == '”') inCurlyQuotes = false;
                else if (c == '「' || c == '『') cornerQuoteDepth++;
                else if ((c == '」' || c == '』') && cornerQuoteDepth > 0) cornerQuoteDepth--;
            }

            bool inQuotes = respectQuotes && (inDoubleQuotes || inCurlyQuotes || cornerQuoteDepth > 0);
            if (inQuotes) continue;

            if (c == '。' || c == '！' || c == '？')
            {
                if (i + 1 < text.Length)
                {
                    char next = text[i + 1];
                    if (next == '。' || next == '！' || next == '？' || next == '”' || next == '」' || next == '』' || next == '"')
                    {
                        continue;
                    }
                }
                sentences.Add(sb.ToString().Trim());
                sb.Clear();
                continue;
            }

            if ((c == '”' || c == '」' || c == '』' || c == '"') && sb.Length >= 2)
            {
                char prev = sb[sb.Length - 2];
                if (prev == '。' || prev == '！' || prev == '？' || prev == '.' || prev == '!' || prev == '?')
                {
                    // Keep speaker tags like `"Wait..." he whispered.` attached to the dialogue quote (#80)
                    int k = i + 1;
                    while (k < text.Length && text[k] == ' ') k++;
                    bool hasSpeakerTag = k > i + 1 && k < text.Length && char.IsAsciiLetterLower(text[k]);
                    if (hasSpeakerTag) continue;

                    if (prev == '。' || prev == '！' || prev == '？' ||
                        i + 1 == text.Length || char.IsWhiteSpace(text[i + 1]))
                    {
                        sentences.Add(sb.ToString().Trim());
                        sb.Clear();
                    }
                }
                continue;
            }

            if (c == '.' || c == '!' || c == '?')
            {
                if (i + 1 < text.Length && (text[i + 1] == '!' || text[i + 1] == '?'))
                {
                    continue;
                }
                if (c == '.')
                {
                    bool isEllipsis = (i > 0 && text[i - 1] == '.') || (i + 1 < text.Length && text[i + 1] == '.');
                    if (isEllipsis || IsAbbreviationBeforePeriod(text, i))
                    {
                        continue;
                    }
                }

                if (i + 1 == text.Length || char.IsWhiteSpace(text[i + 1]))
                {
                    sentences.Add(sb.ToString().Trim());
                    sb.Clear();
                }
            }
        }

        if (sb.Length > 0)
        {
            string remaining = sb.ToString().Trim();
            if (!string.IsNullOrEmpty(remaining))
            {
                sentences.Add(remaining);
            }
        }

        return sentences;
    }

    private static bool IsAbbreviationBeforePeriod(string text, int periodIndex)
    {
        int start = periodIndex - 1;
        while (start >= 0 && (char.IsLetter(text[start]) || text[start] == '.'))
        {
            start--;
        }
        int wordStart = start + 1;
        int len = periodIndex - wordStart;
        if (len <= 0) return false;

        string token = text.Substring(wordStart, len);
        if (CommonAbbreviations.Contains(token)) return true;

        // Initialism like "U.S.A." contains internal period and ends with single letter
        if (token.Contains('.') && token.Length <= 8) return true;

        // Single capital initial followed by another initial or lowercase name like "J. K. Rowling"
        if (len == 1 && char.IsUpper(token[0]) && periodIndex + 2 < text.Length &&
            text[periodIndex + 1] == ' ' && char.IsUpper(text[periodIndex + 2]) &&
            periodIndex + 3 < text.Length && text[periodIndex + 3] == '.')
        {
            return true;
        }

        return false;
    }
}
