using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NovelTranslator.Core.Glossary;
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;
using NovelTranslator.Core.Translation;

namespace NovelTranslator.Core.Summary;

public class SummaryPipeline
{
    private readonly ILlmClient _llmClient;
    private readonly AppSettings _settings;

    internal int SinglePassMaxWords { get; set; } = 3500;
    internal int SinglePassMaxChars { get; set; } = 14000;
    internal int MapChunkMaxWords { get; set; } = 2000;

    public SummaryPipeline(ILlmClient llmClient, AppSettings settings)
    {
        _llmClient = llmClient;
        _settings = settings;
    }

    public async Task<string> SummarizeChapterAsync(
        Chapter chapter,
        string contentToSummarize,
        Story story,
        IReadOnlyList<GlossaryEntry> allGlossary,
        IReadOnlyList<Chapter> previousSummaries,
        SummaryStyle style,
        IProgress<(int Percent, string Status)>? progress = null,
        Action<string>? onStreamUpdate = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(contentToSummarize))
        {
            throw new ArgumentException("ไม่มีเนื้อหาสำหรับสรุป", nameof(contentToSummarize));
        }

        string chapterTitle = string.IsNullOrWhiteSpace(chapter.Title) ? $"ตอนที่ {chapter.Ordinal}" : chapter.Title;
        var relevantGlossary = FindRelevantGlossary(contentToSummarize, allGlossary);
        string? modelOverride = string.IsNullOrWhiteSpace(_settings.SummaryModelName)
            ? null
            : _settings.SummaryModelName.Trim();
        float temperature = Math.Clamp(_settings.Temperature, 0.0f, 0.4f);
        string systemPrompt = SummaryPromptBuilder.BuildSystemPrompt(style, story.StyleNotes, _settings.CustomSummaryPrompt);

        int estimatedWords = Chunker.EstimateWordCount(contentToSummarize);
        bool useMapReduce = estimatedWords > SinglePassMaxWords || contentToSummarize.Length > SinglePassMaxChars;

        if (!useMapReduce)
        {
            progress?.Report((10, $"กำลังสรุป {chapterTitle}..."));
            string userPrompt = SummaryPromptBuilder.BuildUserPrompt(
                chapterTitle, contentToSummarize, relevantGlossary, previousSummaries, style);

            string summary = await StreamWithRetryAsync(
                systemPrompt,
                userPrompt,
                temperature,
                modelOverride,
                onStreamUpdate,
                cancellationToken).ConfigureAwait(false);

            progress?.Report((100, $"สรุป {chapterTitle} เสร็จสิ้น"));
            return summary;
        }

        var chunks = Chunker.SplitIntoChunks(contentToSummarize, MapChunkMaxWords);
        if (chunks.Count <= 1)
        {
            progress?.Report((10, $"กำลังสรุป {chapterTitle}..."));
            string userPrompt = SummaryPromptBuilder.BuildUserPrompt(
                chapterTitle, contentToSummarize, relevantGlossary, previousSummaries, style);

            string summary = await StreamWithRetryAsync(
                systemPrompt,
                userPrompt,
                temperature,
                modelOverride,
                onStreamUpdate,
                cancellationToken).ConfigureAwait(false);

            progress?.Report((100, $"สรุป {chapterTitle} เสร็จสิ้น"));
            return summary;
        }

        var partSummaries = new List<string>(chunks.Count);
        string mapSystemPrompt = SummaryPromptBuilder.BuildSystemPrompt(
            SummaryStyle.ConciseBullet, story.StyleNotes, _settings.CustomSummaryPrompt);

        for (int i = 0; i < chunks.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int pct = 5 + (int)Math.Round((i / (double)chunks.Count) * 70.0);
            progress?.Report((pct, $"กำลังสรุปช่วงที่ {i + 1}/{chunks.Count} ของ {chapterTitle}..."));

            var chunkGlossary = FindRelevantGlossary(chunks[i], allGlossary);
            string mapUserPrompt = SummaryPromptBuilder.BuildMapUserPrompt(
                chapterTitle,
                chunks[i],
                i + 1,
                chunks.Count,
                chunkGlossary,
                i == 0 ? previousSummaries : Array.Empty<Chapter>());

            string partSummary = await StreamWithRetryAsync(
                mapSystemPrompt,
                mapUserPrompt,
                temperature,
                modelOverride,
                onStreamUpdate: null,
                cancellationToken).ConfigureAwait(false);

            partSummaries.Add(partSummary);
        }

        progress?.Report((80, $"กำลังรวมบทสรุปทั้งตอน ({chapterTitle})..."));
        string reduceUserPrompt = SummaryPromptBuilder.BuildReduceUserPrompt(
            chapterTitle,
            partSummaries,
            relevantGlossary,
            previousSummaries,
            style);

        string finalSummary = await StreamWithRetryAsync(
            systemPrompt,
            reduceUserPrompt,
            temperature,
            modelOverride,
            onStreamUpdate,
            cancellationToken).ConfigureAwait(false);

        progress?.Report((100, $"สรุป {chapterTitle} เสร็จสิ้น"));
        return finalSummary;
    }

    private async Task<string> StreamWithRetryAsync(
        string systemPrompt,
        string userPrompt,
        float temperature,
        string? modelOverride,
        Action<string>? onStreamUpdate,
        CancellationToken cancellationToken)
    {
        int maxAttempts = 1 + Math.Clamp(_settings.MaxRetryAttempts, 0, 5);
        Exception? lastError = null;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var messages = new[]
                {
                    new ChatMessage("system", systemPrompt),
                    new ChatMessage("user", userPrompt)
                };

                var sb = new StringBuilder();
                long lastUiTick = 0;

                await foreach (var delta in _llmClient.StreamChatAsync(
                    messages,
                    temperature,
                    modelOverride,
                    _settings.ReasoningEffort,
                    cancellationToken).ConfigureAwait(false))
                {
                    if (string.IsNullOrEmpty(delta)) continue;
                    sb.Append(delta);

                    if (onStreamUpdate != null)
                    {
                        long now = Environment.TickCount64;
                        if (now - lastUiTick >= 80)
                        {
                            lastUiTick = now;
                            string liveClean = OutputValidator.CleanPreamble(
                                sb.ToString(), _settings.StripThinkTags, _settings.CustomStripPrefixes);
                            onStreamUpdate(liveClean);
                        }
                    }
                }

                string cleaned = OutputValidator.CleanPreamble(
                    sb.ToString(), _settings.StripThinkTags, _settings.CustomStripPrefixes);

                if (string.IsNullOrWhiteSpace(cleaned))
                {
                    throw new InvalidOperationException("AI ไม่ได้ส่งข้อความสรุปกลับมา");
                }

                onStreamUpdate?.Invoke(cleaned);
                return cleaned;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new InvalidOperationException("ไม่สามารถสรุปเนื้อหาได้");
    }

    private static List<GlossaryEntry> FindRelevantGlossary(string contentText, IReadOnlyList<GlossaryEntry> allGlossary)
    {
        if (allGlossary.Count == 0 || string.IsNullOrWhiteSpace(contentText))
        {
            return new List<GlossaryEntry>();
        }

        var matched = GlossaryService.FindMatchingEntries(contentText, allGlossary);
        var seenIds = new HashSet<string>(matched.Select(e => e.SourceTerm), StringComparer.OrdinalIgnoreCase);

        // กรณีผู้ใช้สรุปจากคำแปลภาษาไทย ให้จับคู่จาก TargetTerm ด้วยเพื่อยังคงอ้างอิง Glossary ได้
        var unmatchedTargetEntries = allGlossary
            .Where(e => !seenIds.Contains(e.SourceTerm) && !string.IsNullOrWhiteSpace(e.TargetTerm))
            .Select(e => new GlossaryEntry
            {
                Id = e.Id,
                StoryId = e.StoryId,
                SourceTerm = e.TargetTerm,
                TargetTerm = e.SourceTerm,
                Category = e.Category,
                Notes = e.Notes
            })
            .ToList();

        if (unmatchedTargetEntries.Count > 0)
        {
            var originalBySource = allGlossary
                .Where(e => !seenIds.Contains(e.SourceTerm) && !string.IsNullOrWhiteSpace(e.TargetTerm))
                .GroupBy(e => e.TargetTerm, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var targetMatch in GlossaryService.FindMatchingEntries(contentText, unmatchedTargetEntries))
            {
                if (originalBySource.TryGetValue(targetMatch.SourceTerm, out var orig) && seenIds.Add(orig.SourceTerm))
                {
                    matched.Add(orig);
                }
            }
        }

        return matched;
    }
}
