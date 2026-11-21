using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace NovelTranslator.Core.Translation;

public class Chunker
{
    private static readonly HashSet<string> CommonAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "Mr", "Mrs", "Ms", "Miss", "Dr", "Prof", "Sr", "Jr", "St", "Mt",
        "Rev", "Hon", "Gen", "Col", "Maj", "Capt", "Lt", "Sgt", "vs", "etc",
        "e.g", "i.e", "Inc", "Ltd", "Co", "No"
    };

    public static bool IsCjkChar(char c) =>
        (c >= '\u3040' && c <= '\u30FF') || // Hiragana & Katakana
        (c >= '\u3400' && c <= '\u4DBF') || // CJK Unified Extension A
        (c >= '\u4E00' && c <= '\u9FFF') || // CJK Unified Ideographs
        (c >= '\uAC00' && c <= '\uD7AF');   // Hangul Syllables

    private static bool IsCjkOrClosingQuotePunct(char c) =>
        IsCjkChar(c) || c == '。' || c == '！' || c == '？' || c == '，' || c == '、' || c == '”' || c == '」' || c == '』';

    public static int EstimateWordCount(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;

        int nonCjkWords = 0;
        int cjkChars = 0;
        bool inToken = false;
        bool tokenHasNonCjk = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                if (inToken && tokenHasNonCjk) nonCjkWords++;
                inToken = false;
                tokenHasNonCjk = false;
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
            }
        }

        if (inToken && tokenHasNonCjk) nonCjkWords++;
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

        string normalized = text.Replace("\r\n", "\n").Replace("\r", "\n");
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
    /// และไม่ตัดกลางบทสนทนา (พร้อม fallback หากต้นฉบับเปิด quote ทิ้งไว้)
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

    /// <summary>
    /// แยกประโยคโดยระวังไม่ตัดกลางเครื่องหมายคำพูด คำย่อ (Mr./Dr.) หรือจุดไข่ปลา (...)
    /// </summary>
    private static List<string> ExtractSentencesSafe(string text, bool respectQuotes)
    {
        var sentences = new List<string>();
        var sb = new StringBuilder();
        bool inDoubleQuotes = false;
        bool inCurlyQuotes = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            sb.Append(c);

            if (respectQuotes)
            {
                if (c == '"') inDoubleQuotes = !inDoubleQuotes;
                else if (c == '“') inCurlyQuotes = true;
                else if (c == '”') inCurlyQuotes = false;
            }

            bool inQuotes = respectQuotes && (inDoubleQuotes || inCurlyQuotes);
            if (inQuotes) continue;

            if (c == '。' || c == '！' || c == '？')
            {
                if (i + 1 < text.Length && (text[i + 1] == '”' || text[i + 1] == '」' || text[i + 1] == '"'))
                {
                    continue;
                }
                sentences.Add(sb.ToString().Trim());
                sb.Clear();
                continue;
            }

            if ((c == '”' || c == '」' || c == '"') && sb.Length >= 2)
            {
                char prev = sb[sb.Length - 2];
                if (prev == '。' || prev == '！' || prev == '？' || prev == '.' || prev == '!' || prev == '?')
                {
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
