using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;
using NovelTranslator.Core.Translation;

namespace NovelTranslator.Core.Glossary;

public class ExtractedTerm
{
    public string SourceTerm { get; set; } = string.Empty;
    public string TargetTerm { get; set; } = string.Empty;
    public GlossaryCategory Category { get; set; } = GlossaryCategory.Term;
    public string Notes { get; set; } = string.Empty;
}

public class GlossaryExtractor
{
    public const string DefaultGlossaryPromptTemplate = @"คุณคือผู้เชี่ยวชาญการจัดทำพจนานุกรมชื่อเฉพาะในนิยาย (Glossary)
จากเนื้อหานิยายต้นฉบับและคำแปลด้านล่างนี้ ให้สกัดเฉพาะ ""ชื่อเฉพาะ (Proper Nouns)"" ที่สำคัญ ได้แก่:
1. ชื่อตัวละคร หรือฉายาเฉพาะ (Person)
2. ชื่อสถานที่ เมือง ดันเจี้ยน อาณาจักร (Location)
3. ชื่อสกิล วิชา ไอเทมสำคัญ หรือองค์กรเฉพาะเรื่อง (Term)

กฎเหล็ก:
- ห้ามดึงคำนามทั่วไป คำกริยา หรือคำสามัญ (เช่น guards, sword, room, father)
- ห้ามดึงทั้งประโยค ให้ดึงเฉพาะตัวชื่อสั้นๆ เท่านั้น
- ตอบกลับเป็น JSON Array เท่านั้น ห้ามมีข้อความอื่นปน ในรูปแบบ:
[
  {
    ""source"": ""ชื่อเฉพาะในภาษาต้นฉบับ"",
    ""target"": ""คำแปลภาษาไทยที่ใช้ในเรื่อง"",
    ""category"": ""Person"" | ""Location"" | ""Term"",
    ""notes"": ""คำอธิบายสั้นๆ เช่น ตัวเอก, เมืองหลวง, สกิลดาบ""
  }
]

[ต้นฉบับ]
{SourceText}

[คำแปล]
{TranslatedText}";

    private static readonly JsonDocumentOptions LenientJsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    private readonly ILlmClient _llmClient;
    private readonly AppSettings _settings;

    public GlossaryExtractor(ILlmClient llmClient, AppSettings settings)
    {
        _llmClient = llmClient;
        _settings = settings;
    }

    public static string BuildExtractionPrompt(string? customPrompt, string sourceText, string translatedText)
    {
        string template = string.IsNullOrWhiteSpace(customPrompt)
            ? DefaultGlossaryPromptTemplate
            : customPrompt.Trim();

        // Single-pass token replacement prevents literal `{TranslatedText}` in sourceText from being substituted (#128)
        bool hasSource = false;
        bool hasTrans = false;
        var sb = new StringBuilder(template.Length + sourceText.Length + translatedText.Length);
        int pos = 0;

        while (pos < template.Length)
        {
            int srcIdx = template.IndexOf("{SourceText}", pos, StringComparison.OrdinalIgnoreCase);
            int transIdx = template.IndexOf("{TranslatedText}", pos, StringComparison.OrdinalIgnoreCase);

            int nextIdx;
            int tokenLen;
            string? replacement;

            if (srcIdx >= 0 && (transIdx < 0 || srcIdx <= transIdx))
            {
                nextIdx = srcIdx;
                tokenLen = "{SourceText}".Length;
                replacement = sourceText;
                hasSource = true;
            }
            else if (transIdx >= 0)
            {
                nextIdx = transIdx;
                tokenLen = "{TranslatedText}".Length;
                replacement = translatedText;
                hasTrans = true;
            }
            else
            {
                sb.Append(template, pos, template.Length - pos);
                break;
            }

            if (nextIdx > pos)
            {
                sb.Append(template, pos, nextIdx - pos);
            }
            sb.Append(replacement);
            pos = nextIdx + tokenLen;
        }

        if (!hasSource || !hasTrans)
        {
            string current = sb.ToString().TrimEnd();
            return $"{current}\n\n[ต้นฉบับ]\n{sourceText}\n\n[คำแปล]\n{translatedText}";
        }

        return sb.ToString();
    }

    /// <summary>
    /// สแกนหาชื่อเฉพาะและคำศัพท์ใหม่จากต้นฉบับและคำแปล แล้วคัดกรองคำที่มีใน Glossary อยู่แล้วออก
    /// </summary>
    public async Task<List<ExtractedTerm>> ExtractNewTermsAsync(
        string sourceText,
        string translatedText,
        IEnumerable<GlossaryEntry> existingGlossary,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceText) || string.IsNullOrWhiteSpace(translatedText))
        {
            return new();
        }

        (string truncatedSource, string truncatedTrans) = _settings.GlossaryScanMaxWords > 0
            ? TruncateTextBalanced(sourceText, translatedText, _settings.GlossaryScanMaxWords)
            : (sourceText, translatedText);

        var existingSet = new HashSet<string>(
            existingGlossary.Select(g => g.SourceTerm.Trim().ToLowerInvariant())
        );

        string prompt = BuildExtractionPrompt(_settings.CustomGlossaryPrompt, truncatedSource, truncatedTrans);

        var messages = new List<ChatMessage>
        {
            new ChatMessage { Role = "system", Content = "ตอบกลับเป็น JSON Array ของคำศัพท์เท่านั้น ห้ามมีบทเกริ่นหรือ Markdown ปิดกั้นอื่นใด" },
            new ChatMessage { Role = "user", Content = prompt }
        };

        string? modelOverride = string.IsNullOrWhiteSpace(_settings.GlossaryModelName)
            ? null
            : _settings.GlossaryModelName.Trim();

        var sb = new StringBuilder();
        try
        {
            // Force ReasoningEffortMode.Off during JSON term extraction to avoid 10-30s thinking waste (#34)
            await foreach (var delta in _llmClient.StreamChatAsync(
                messages,
                0.1f,
                modelOverride,
                ReasoningEffortMode.Off,
                cancellationToken))
            {
                sb.Append(delta);
            }
        }
        catch (InvalidOperationException ex) when (LlmClient.IsLengthTruncationException(ex) && sb.Length > 0)
        {
            // Recover any complete objects received before hitting max_tokens (#34)
        }

        string rawResponse = sb.ToString().Trim();
        return ParseAndFilterResults(rawResponse, existingSet);
    }

    public static List<ExtractedTerm> ParseAndFilterResults(string jsonText, HashSet<string> existingLowerTerms)
    {
        var results = new List<ExtractedTerm>();
        if (string.IsNullOrWhiteSpace(jsonText)) return results;

        // ตัด <think>...</think> ออกก่อนเผื่อ reasoning trace มีวงเล็บ [...]
        string cleanedText = OutputValidator.CleanPreamble(jsonText, stripThinkTags: true);

        using JsonDocument? parsedDoc = TryExtractFirstJsonArrayDocument(cleanedText)
            ?? TryRecoverPartialObjectsDocument(cleanedText);
        if (parsedDoc == null || parsedDoc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        var seen = new HashSet<string>(existingLowerTerms, StringComparer.OrdinalIgnoreCase);

        foreach (var element in parsedDoc.RootElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object) continue;

            string source = TryGetStringProperty(element, "source");
            string target = TryGetStringProperty(element, "target");
            string catStr = TryGetStringProperty(element, "category");
            string notes = TryGetStringProperty(element, "notes");

            source = source.Trim();
            target = target.Trim();

            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target)) continue;
            if (source.Length > 60 || target.Length > 80) continue;
            if (source.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length > 5) continue;
            if (source.EndsWith('.') || source.EndsWith('!') || source.EndsWith('?') ||
                source.EndsWith('。') || source.EndsWith('！') || source.EndsWith('？')) continue;

            // กรองคำที่มีใน Glossary อยู่แล้วหรือซ้ำภายในชุดเดียวกันออก
            if (!seen.Add(source.ToLowerInvariant())) continue;

            var category = catStr.Equals("Person", StringComparison.OrdinalIgnoreCase) ? GlossaryCategory.Person
                         : catStr.Equals("Location", StringComparison.OrdinalIgnoreCase) ? GlossaryCategory.Location
                         : GlossaryCategory.Term;

            results.Add(new ExtractedTerm
            {
                SourceTerm = source,
                TargetTerm = target,
                Category = category,
                Notes = notes.Trim()
            });
        }

        return results;
    }

    private static string TryGetStringProperty(JsonElement obj, string propName)
        => obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? (prop.GetString() ?? string.Empty)
            : string.Empty;

    private static JsonDocument? TryExtractFirstJsonArrayDocument(string text)
    {
        JsonDocument? fallbackEmptyDoc = null;
        int searchFrom = 0;

        while (searchFrom < text.Length)
        {
            int start = text.IndexOf('[', searchFrom);
            if (start < 0) break;

            int depth = 0;
            bool inQuotes = false;
            bool escape = false;
            string? candidate = null;

            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                if (escape)
                {
                    escape = false;
                    continue;
                }
                if (inQuotes)
                {
                    if (c == '\\') escape = true;
                    else if (c == '"') inQuotes = false;
                    continue;
                }

                if (c == '"') inQuotes = true;
                else if (c == '[') depth++;
                else if (c == ']' && --depth == 0)
                {
                    candidate = text.Substring(start, i - start + 1);
                    break;
                }
            }

            if (candidate != null)
            {
                JsonDocument? doc = null;
                try
                {
                    doc = JsonDocument.Parse(candidate, LenientJsonOptions);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        if (doc.RootElement.GetArrayLength() == 0)
                        {
                            fallbackEmptyDoc ??= doc;
                            doc = null;
                        }
                        else if (doc.RootElement.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.Object))
                        {
                            fallbackEmptyDoc?.Dispose();
                            var resultDoc = doc;
                            doc = null;
                            return resultDoc;
                        }
                    }
                }
                catch
                {
                    // Not a valid JSON array (e.g. [หมายเหตุ]); continue scanning
                }
                finally
                {
                    doc?.Dispose();
                }
            }

            searchFrom = start + 1;
        }

        return fallbackEmptyDoc;
    }

    private static JsonDocument? TryRecoverPartialObjectsDocument(string text)
    {
        int arrayStart = text.IndexOf('[');
        if (arrayStart < 0) return null;

        var completedObjects = new List<string>();
        int depth = 0;
        int objStart = -1;
        bool inQuotes = false;
        bool escape = false;

        for (int i = arrayStart + 1; i < text.Length; i++)
        {
            char c = text[i];
            if (escape)
            {
                escape = false;
                continue;
            }
            if (inQuotes)
            {
                if (c == '\\') escape = true;
                else if (c == '"') inQuotes = false;
                continue;
            }

            if (c == '"') inQuotes = true;
            else if (c == '{')
            {
                if (depth++ == 0) objStart = i;
            }
            else if (c == '}' && depth > 0 && --depth == 0 && objStart >= 0)
            {
                completedObjects.Add(text.Substring(objStart, i - objStart + 1));
                objStart = -1;
            }
        }

        if (completedObjects.Count == 0) return null;
        try
        {
            return JsonDocument.Parse($"[{string.Join(",", completedObjects)}]", LenientJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static (string Source, string Translated) TruncateTextBalanced(string sourceText, string translatedText, int maxWords)
    {
        string truncatedSource = TruncateWords(sourceText, maxWords);
        double keepRatio = sourceText.Length > 0
            ? Math.Clamp((double)truncatedSource.Length / sourceText.Length, 0.0, 1.0)
            : 1.0;

        int hardCap = Math.Max(250, maxWords * 12);
        int maxTransChars = keepRatio < 0.999
            ? Math.Min((int)Math.Ceiling(translatedText.Length * keepRatio * 1.1), hardCap)
            : hardCap;
        maxTransChars = Math.Max(100, maxTransChars);

        string truncatedTrans = translatedText.Length <= maxTransChars
            ? translatedText
            : TrimAtBoundary(translatedText, maxTransChars);

        return (truncatedSource, truncatedTrans);
    }

    private static string TrimAtBoundary(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        int minBoundary = Math.Max(0, maxChars - 80);
        for (int i = maxChars; i >= minBoundary; i--)
        {
            if (text[i] == '\n' || text[i] == ' ')
            {
                return text.Substring(0, i).TrimEnd();
            }
        }
        return text.Substring(0, maxChars);
    }

    private static string TruncateWords(string text, int maxWords)
    {
        if (string.IsNullOrEmpty(text) || maxWords <= 0) return string.Empty;

        // Walk characters directly to preserve newlines while bounding CJK/SEA/Latin word budget (#33)
        int maxChars = Math.Max(250, maxWords * 12);
        int limit = Math.Min(text.Length, maxChars);

        int words = 0;
        bool inToken = false;
        int seaCharsInToken = 0;
        int cutPos = -1;

        for (int i = 0; i < limit; i++)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                if (inToken)
                {
                    if (seaCharsInToken > 10)
                    {
                        words += (seaCharsInToken + 4) / 5 - 1;
                    }
                    inToken = false;
                    seaCharsInToken = 0;
                    if (words >= maxWords)
                    {
                        cutPos = i;
                        break;
                    }
                }
            }
            else if (Chunker.IsCjkChar(c))
            {
                if (inToken)
                {
                    if (seaCharsInToken > 10) words += (seaCharsInToken + 4) / 5 - 1;
                    inToken = false;
                    seaCharsInToken = 0;
                }
                words++;
                if (words >= maxWords * 2)
                {
                    cutPos = i + 1;
                    break;
                }
            }
            else
            {
                if (!inToken)
                {
                    inToken = true;
                    words++;
                }
                if (Chunker.IsSoutheastAsianSpacelessChar(c))
                {
                    seaCharsInToken++;
                    int effectiveWords = words + (seaCharsInToken <= 10 ? 0 : (seaCharsInToken + 4) / 5 - 1);
                    if (effectiveWords > maxWords)
                    {
                        cutPos = i;
                        break;
                    }
                }
                if (words > maxWords && seaCharsInToken == 0)
                {
                    cutPos = i;
                    break;
                }
            }
        }

        if (cutPos >= 0)
        {
            return TrimAtBoundary(text, cutPos);
        }

        return text.Length <= maxChars ? text : TrimAtBoundary(text, maxChars);
    }
}
