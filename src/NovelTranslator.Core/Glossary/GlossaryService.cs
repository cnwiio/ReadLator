using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Translation;

namespace NovelTranslator.Core.Glossary;

/// <summary>
/// Indexed linear-time glossary matcher supporting word boundaries, Latin accents, English plurals, and CJK terms (#21, #82).
/// </summary>
public sealed class GlossaryMatcher
{
    private readonly List<GlossaryEntry> _orderedEntries = new();
    private readonly Dictionary<string, List<CompiledTerm>> _byFirstWord = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<char, List<CompiledTerm>> _byFirstSymbolChar = new();
    private readonly SearchValues<char>? _symbolStartSearch;

    private readonly record struct CompiledTerm(
        int OrderIndex,
        string Term,
        bool CheckLeftBoundary,
        bool CheckRightBoundary,
        bool AllowEnglishPluralSuffix);

    public GlossaryMatcher(IEnumerable<GlossaryEntry> allEntries)
    {
        var seenTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var symbolStartChars = new HashSet<char>();

        foreach (var entry in allEntries)
        {
            if (string.IsNullOrWhiteSpace(entry.SourceTerm)) continue;

            string term = entry.SourceTerm.Trim();
            if (!seenTerms.Add(term)) continue; // #82: Deduplicate case-insensitively

            int orderIdx = _orderedEntries.Count;
            _orderedEntries.Add(entry);

            bool checkLeft = IsBoundaryWordChar(term[0]);
            bool checkRight = IsBoundaryWordChar(term[^1]);
            bool allowPlural = checkRight && term.Length >= 3 && char.IsAsciiLetter(term[^1]);
            var item = new CompiledTerm(orderIdx, term, checkLeft, checkRight, allowPlural);

            if (checkLeft)
            {
                string firstWord = ExtractFirstWord(term);
                if (!_byFirstWord.TryGetValue(firstWord, out var bucket))
                {
                    bucket = new List<CompiledTerm>();
                    _byFirstWord[firstWord] = bucket;
                }
                bucket.Add(item);
            }
            else
            {
                char first = term[0];
                char lower = char.ToLowerInvariant(first);
                char upper = char.ToUpperInvariant(first);
                AddSymbolBucket(first, item, symbolStartChars);
                if (lower != first) AddSymbolBucket(lower, item, symbolStartChars);
                if (upper != first) AddSymbolBucket(upper, item, symbolStartChars);
            }
        }

        if (symbolStartChars.Count > 0)
        {
            _symbolStartSearch = SearchValues.Create(new List<char>(symbolStartChars).ToArray());
        }
    }

    private void AddSymbolBucket(char c, CompiledTerm item, HashSet<char> searchSet)
    {
        searchSet.Add(c);
        if (!_byFirstSymbolChar.TryGetValue(c, out var bucket))
        {
            bucket = new List<CompiledTerm>();
            _byFirstSymbolChar[c] = bucket;
        }
        bucket.Add(item);
    }

    public List<GlossaryEntry> Match(string chunkText)
    {
        if (string.IsNullOrWhiteSpace(chunkText) || _orderedEntries.Count == 0)
        {
            return new List<GlossaryEntry>();
        }

        var matchedFlags = new bool[_orderedEntries.Count];

        if (_byFirstWord.Count > 0)
        {
            int i = 0;
            while (i < chunkText.Length)
            {
                if (!IsBoundaryWordChar(chunkText[i]))
                {
                    i++;
                    continue;
                }

                int wordStart = i;
                while (i < chunkText.Length && IsBoundaryWordChar(chunkText[i])) i++;
                string word = chunkText.Substring(wordStart, i - wordStart);

                TryMatchWordBucket(chunkText, wordStart, word, matchedFlags);

                // Support English plural tokens ("goblins" -> "Goblin", "foxes" -> "Fox")
                if (word.Length >= 4 && (word.EndsWith('s') || word.EndsWith('S')))
                {
                    TryMatchWordBucket(chunkText, wordStart, word.Substring(0, word.Length - 1), matchedFlags);
                    if (word.Length >= 5 && word.EndsWith("es", StringComparison.OrdinalIgnoreCase))
                    {
                        TryMatchWordBucket(chunkText, wordStart, word.Substring(0, word.Length - 2), matchedFlags);
                    }
                }
            }
        }

        if (_symbolStartSearch != null)
        {
            ReadOnlySpan<char> span = chunkText.AsSpan();
            int pos = 0;
            while (pos < span.Length)
            {
                int relIdx = span.Slice(pos).IndexOfAny(_symbolStartSearch);
                if (relIdx < 0) break;
                int idx = pos + relIdx;
                if (_byFirstSymbolChar.TryGetValue(span[idx], out var bucket))
                {
                    foreach (var item in bucket)
                    {
                        if (matchedFlags[item.OrderIndex]) continue;
                        if (MatchesAtPosition(chunkText, idx, item))
                        {
                            matchedFlags[item.OrderIndex] = true;
                        }
                    }
                }
                pos = idx + 1;
            }
        }

        var results = new List<GlossaryEntry>();
        for (int i = 0; i < matchedFlags.Length; i++)
        {
            if (matchedFlags[i])
            {
                results.Add(_orderedEntries[i]);
            }
        }
        return results;
    }

    private void TryMatchWordBucket(string chunkText, int pos, string lookupKey, bool[] matchedFlags)
    {
        if (!_byFirstWord.TryGetValue(lookupKey, out var bucket)) return;
        foreach (var item in bucket)
        {
            if (matchedFlags[item.OrderIndex]) continue;
            if (MatchesAtPosition(chunkText, pos, item))
            {
                matchedFlags[item.OrderIndex] = true;
            }
        }
    }

    private static bool MatchesAtPosition(string text, int startIdx, CompiledTerm item)
    {
        int len = item.Term.Length;
        if (startIdx + len > text.Length) return false;
        if (string.Compare(text, startIdx, item.Term, 0, len, StringComparison.OrdinalIgnoreCase) != 0)
        {
            return false;
        }

        if (item.CheckLeftBoundary && startIdx > 0 && IsBoundaryWordChar(text[startIdx - 1]))
        {
            return false;
        }

        int afterIdx = startIdx + len;
        if (!item.CheckRightBoundary || afterIdx == text.Length || !IsBoundaryWordChar(text[afterIdx]))
        {
            return true;
        }

        if (item.AllowEnglishPluralSuffix)
        {
            if ((text[afterIdx] == 's' || text[afterIdx] == 'S')
                && (afterIdx + 1 == text.Length || !IsBoundaryWordChar(text[afterIdx + 1])))
            {
                return true;
            }
            if (afterIdx + 1 < text.Length
                && (text[afterIdx] == 'e' || text[afterIdx] == 'E')
                && (text[afterIdx + 1] == 's' || text[afterIdx + 1] == 'S')
                && (afterIdx + 2 == text.Length || !IsBoundaryWordChar(text[afterIdx + 2])))
            {
                return true;
            }
        }

        return false;
    }

    private static string ExtractFirstWord(string term)
    {
        int len = 0;
        while (len < term.Length && IsBoundaryWordChar(term[len])) len++;
        return len == term.Length ? term : term.Substring(0, len);
    }

    internal static bool IsBoundaryWordChar(char c)
        => (char.IsLetterOrDigit(c) || c == '_')
            && !Chunker.IsCjkChar(c)
            && !Chunker.IsSoutheastAsianSpacelessChar(c);
}

public class GlossaryService
{
    /// <summary>
    /// คัดกรองเฉพาะคำศัพท์ที่มีปรากฏอยู่ในข้อความ chunk (แบบ case-insensitive และดูขอบเขตคำ)
    /// </summary>
    public static List<GlossaryEntry> FindMatchingEntries(string chunkText, IEnumerable<GlossaryEntry> allEntries)
    {
        if (string.IsNullOrWhiteSpace(chunkText)) return new List<GlossaryEntry>();
        return new GlossaryMatcher(allEntries).Match(chunkText);
    }

    /// <summary>
    /// ส่งออกรายการ Glossary เป็นไฟล์ CSV
    /// รูปแบบ: SourceTerm,TargetTerm,Category,Notes
    /// </summary>
    public static void ExportToCsv(string filePath, IEnumerable<GlossaryEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("SourceTerm,TargetTerm,Category,Notes");

        foreach (var entry in entries)
        {
            string src = EscapeCsv(entry.SourceTerm);
            string tgt = EscapeCsv(entry.TargetTerm);
            string cat = EscapeCsv(entry.Category.ToString());
            string notes = EscapeCsv(entry.Notes);
            sb.AppendLine($"{src},{tgt},{cat},{notes}");
        }

        File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
    }

    /// <summary>
    /// นำเข้าคำศัพท์จากไฟล์ CSV
    /// </summary>
    public static List<GlossaryEntry> ImportFromCsv(string filePath, long storyId)
    {
        var entries = new List<GlossaryEntry>();
        if (!File.Exists(filePath)) return entries;

        string content = File.ReadAllText(filePath, Encoding.UTF8);
        bool isHeader = true;

        foreach (var parts in ParseCsvRecords(content))
        {
            if (parts.Count == 1 && string.IsNullOrWhiteSpace(parts[0])) continue;
            if (isHeader)
            {
                isHeader = false;
                if (parts[0].Trim().Equals("SourceTerm", StringComparison.OrdinalIgnoreCase)) continue;
            }

            if (parts.Count >= 2)
            {
                string src = parts[0].Trim();
                string tgt = parts[1].Trim();
                if (string.IsNullOrEmpty(src) || string.IsNullOrEmpty(tgt)) continue;

                var cat = GlossaryCategory.Term;
                if (parts.Count >= 3 && Enum.TryParse<GlossaryCategory>(parts[2].Trim(), true, out var parsedCat))
                {
                    cat = parsedCat;
                }

                string notes = parts.Count >= 4 ? parts[3].Trim() : "";

                entries.Add(new GlossaryEntry
                {
                    StoryId = storyId,
                    SourceTerm = src,
                    TargetTerm = tgt,
                    Category = cat,
                    Notes = notes
                });
            }
        }

        return entries;
    }

    private static string EscapeCsv(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.Contains(",") || value.Contains("\"") || value.Contains("\n") || value.Contains("\r"))
        {
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }
        return value;
    }

    private static List<List<string>> ParseCsvRecords(string content)
    {
        var records = new List<List<string>>();
        var row = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < content.Length; i++)
        {
            char c = content[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < content.Length && content[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else if (inQuotes)
                {
                    inQuotes = false;
                }
                else if (current.Length == 0)
                {
                    // RFC 4180: quotes only open when appearing at the very start of a field
                    inQuotes = true;
                }
                else
                {
                    current.Append('"');
                }
            }
            else if (c == ',' && !inQuotes)
            {
                row.Add(current.ToString());
                current.Clear();
            }
            else if ((c == '\r' || c == '\n') && !inQuotes)
            {
                if (c == '\r' && i + 1 < content.Length && content[i + 1] == '\n')
                {
                    i++;
                }
                row.Add(current.ToString());
                current.Clear();
                records.Add(row);
                row = new List<string>();
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0 || row.Count > 0)
        {
            row.Add(current.ToString());
            records.Add(row);
        }

        return records;
    }
}
