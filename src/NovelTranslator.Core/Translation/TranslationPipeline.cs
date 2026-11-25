using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NovelTranslator.Core.Data;
using NovelTranslator.Core.Glossary;
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;

namespace NovelTranslator.Core.Translation;

public class TranslationProgressInfo
{
    public int CurrentChunkIndex { get; set; }
    public int TotalChunks { get; set; }
    public string StreamingDelta { get; set; } = string.Empty;
    public string FullCurrentChunkText { get; set; } = string.Empty;
    public string CombinedTranslatedTextSoFar { get; set; } = string.Empty;
    public string? StatusMessage { get; set; }
    public int StreamedWordCount { get; set; }
}

public class TranslationPipeline
{
    private const int MaxContextChars = 1200;

    private readonly NovelRepository _repository;
    private readonly ILlmClient _llmClient;
    private readonly AppSettings _settings;

    public TranslationPipeline(NovelRepository repository, ILlmClient llmClient, AppSettings settings)
    {
        _repository = repository;
        _llmClient = llmClient;
        _settings = settings;
    }

    /// <summary>
    /// แปลทั้งตอน พร้อมรองรับการ Resume ต่อจากส่วนที่ค้างไว้
    /// </summary>
    public async Task<bool> TranslateChapterAsync(
        Story story,
        Chapter chapter,
        IProgress<TranslationProgressInfo> progress,
        bool forceRetranslate = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(chapter.OriginalText)) return false;

        // ดึง Chunks เดิมจาก DB หรือสร้างใหม่ถ้ายังไม่มีหรือเนื้อหาเปลี่ยน
        var chunks = await _repository.GetChunksByChapterAsync(chapter.Id);
        var splitTexts = Chunker.SplitIntoChunks(chapter.OriginalText, _settings.MaxChunkWords);

        bool needsResplit = forceRetranslate || chunks.Count != splitTexts.Count ||
            !chunks.Select(c => c.SourceText).SequenceEqual(splitTexts);
        bool isPureAppend = !forceRetranslate
            && chunks.Count > 0
            && chunks.Count < splitTexts.Count
            && chunks.All(c => c.IsCompleted && !string.IsNullOrWhiteSpace(c.TranslatedText))
            && chunks.Select(c => c.SourceText).SequenceEqual(splitTexts.Take(chunks.Count));

        if (needsResplit)
        {
            await _repository.SaveChunksAsync(chapter.Id, splitTexts, forceRetranslate);
            chunks = await _repository.GetChunksByChapterAsync(chapter.Id);
        }

        int completedCount = chunks.Count(c => c.IsCompleted && !string.IsNullOrWhiteSpace(c.TranslatedText));
        bool isContiguousPrefix = chunks.Take(completedCount).All(c => c.IsCompleted && !string.IsNullOrWhiteSpace(c.TranslatedText));
        bool hasUncompletedDrafts = !forceRetranslate && chunks.Any(c => !c.IsCompleted && !string.IsNullOrWhiteSpace(c.TranslatedText));
        bool preserveExistingTranslation = !forceRetranslate && (!needsResplit || isPureAppend) && completedCount > 0 && isContiguousPrefix && !hasUncompletedDrafts && !string.IsNullOrWhiteSpace(chapter.TranslatedText);
        var appendedParts = new List<string>();
        if (preserveExistingTranslation)
        {
            appendedParts.Add(chapter.TranslatedText);
        }
        else
        {
            chapter.TranslatedText = string.Join("\n\n", chunks.Select(c => c.TranslatedText).Where(t => !string.IsNullOrEmpty(t)));
        }

        progress.Report(new TranslationProgressInfo
        {
            CurrentChunkIndex = completedCount,
            TotalChunks = chunks.Count,
            CombinedTranslatedTextSoFar = chapter.TranslatedText,
            StatusMessage = completedCount == chunks.Count
                ? "เนื้อหาทั้งหมดแปลเสร็จเรียบร้อยแล้ว"
                : $"กำลังเตรียมแปล {chunks.Count - completedCount} ส่วนที่เหลือ (จากทั้งหมด {chunks.Count} ส่วน)..."
        });

        if (!forceRetranslate && chunks.Count > 0 && completedCount == chunks.Count)
        {
            if (chapter.Status != ChapterStatus.Edited && chapter.Status != ChapterStatus.Translated)
            {
                chapter.Status = ChapterStatus.Translated;
                await _repository.UpdateChapterAsync(chapter);
            }
            return false;
        }

        bool needPrevChapter = _settings.EnableCrossChapterContext
            && _settings.ContextParagraphCount > 0
            && !(chunks.Count > 0 && chunks[0].IsCompleted && !string.IsNullOrWhiteSpace(chunks[0].TranslatedText));

        var glossaryTask = _repository.GetGlossaryByStoryAsync(story.Id);
        Task<Chapter?> prevChapterTask = needPrevChapter
            ? _repository.GetPreviousTranslatedChapterAsync(story.Id, chapter.Ordinal)
            : Task.FromResult<Chapter?>(null);

        await Task.WhenAll(glossaryTask, prevChapterTask);
        var allGlossary = glossaryTask.Result;
        var glossaryMatcher = new GlossaryMatcher(allGlossary);
        var matchedGlossaryCache = new Dictionary<int, List<GlossaryEntry>>();
        var povHintCache = new Dictionary<int, string>();

        chapter.Status = ChapterStatus.Translating;
        await _repository.UpdateChapterAsync(chapter);

        string? previousSourceContext = null;
        string? previousTranslationContext = null;

        var prevChapter = prevChapterTask.Result;
        if (prevChapter != null && !string.IsNullOrWhiteSpace(prevChapter.OriginalText) && !string.IsNullOrWhiteSpace(prevChapter.TranslatedText))
        {
            previousSourceContext = GetLastParagraphs(prevChapter.OriginalText, _settings.ContextParagraphCount);
            previousTranslationContext = GetLastParagraphs(prevChapter.TranslatedText, _settings.ContextParagraphCount);
        }

        string? initialPreviousTranslationContext = previousTranslationContext;
        int incompleteCount = chunks.Count(c => !c.IsCompleted || string.IsNullOrWhiteSpace(c.TranslatedText));
        bool useTwoPassPolish = _settings.EnablePolishMode
            && (incompleteCount >= 2 || hasUncompletedDrafts);

        Task? pendingSaveTask = null;
        bool bodyFaulted = false;
        try
        {
            if (useTwoPassPolish)
            {
                await RunTwoPassPolishAsync(
                    story,
                    chapter,
                    chunks,
                    glossaryMatcher,
                    matchedGlossaryCache,
                    povHintCache,
                    preserveExistingTranslation,
                    appendedParts,
                    previousSourceContext,
                    initialPreviousTranslationContext,
                    progress,
                    cancellationToken);
            }
            else
            {
                for (int i = 0; i < chunks.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var chunk = chunks[i];

                    if (chunk.IsCompleted && !string.IsNullOrWhiteSpace(chunk.TranslatedText))
                    {
                        previousSourceContext = GetLastParagraphs(chunk.SourceText, _settings.ContextParagraphCount);
                        previousTranslationContext = GetLastParagraphs(chunk.TranslatedText, _settings.ContextParagraphCount);
                        continue;
                    }

                    string? nextSourceContext = null;
                    if (_settings.EnableLookAheadContext && _settings.ContextParagraphCount > 0 && i + 1 < chunks.Count)
                    {
                        nextSourceContext = GetFirstParagraphs(chunks[i + 1].SourceText, Math.Min(2, _settings.ContextParagraphCount));
                    }

                    var matchedGlossary = GetOrComputeMatchedGlossary(chunk.SourceText, i, glossaryMatcher, matchedGlossaryCache);
                    string povHint = GetOrComputePovHint(chunk.SourceText, i, _settings.PovMode, povHintCache);

                    var (translatedChunk, chunkHasWarning, chunkWarningMessage) = await TranslateSegmentWithAutoSplitAsync(
                        story,
                        chunk.SourceText,
                        glossaryMatcher,
                        matchedGlossary,
                        povHint,
                        previousSourceContext,
                        previousTranslationContext,
                        nextSourceContext,
                        chunkIndex: i,
                        replaceSlotIndex: -1,
                        chunks,
                        chapter,
                        preserveExistingTranslation,
                        appendedParts,
                        progress,
                        cancellationToken);

                    chunk.HasWarning = chunkHasWarning;
                    chunk.WarningMessage = chunkWarningMessage;

                    if (pendingSaveTask != null)
                    {
                        await pendingSaveTask;
                        pendingSaveTask = null;
                    }

                    chunk.TranslatedText = translatedChunk;
                    chunk.IsCompleted = true;

                    if (preserveExistingTranslation)
                    {
                        if (!string.IsNullOrEmpty(chunk.TranslatedText))
                        {
                            appendedParts.Add(chunk.TranslatedText);
                        }
                        chapter.TranslatedText = string.Join("\n\n", appendedParts);
                    }
                    else
                    {
                        chapter.TranslatedText = string.Join("\n\n", chunks.Select(c => c.TranslatedText).Where(t => !string.IsNullOrEmpty(t)));
                    }

                    bool isLastChunk = i == chunks.Count - 1;
                    if (isLastChunk)
                    {
                        chapter.Status = ChapterStatus.Translated;
                    }

                    long snapshotChunkId = chunk.Id;
                    string snapshotChunkText = chunk.TranslatedText;
                    bool snapshotWarning = chunk.HasWarning;
                    string snapshotWarningMsg = chunk.WarningMessage;
                    long snapshotChapterId = chapter.Id;
                    string snapshotChapterText = chapter.TranslatedText;
                    ChapterStatus snapshotStatus = chapter.Status;

                    pendingSaveTask = _repository.SaveChunkProgressAsync(
                        snapshotChunkId,
                        snapshotChunkText,
                        isCompleted: true,
                        snapshotWarning,
                        snapshotWarningMsg,
                        snapshotChapterId,
                        snapshotChapterText,
                        snapshotStatus);

                    previousSourceContext = GetLastParagraphs(chunk.SourceText, _settings.ContextParagraphCount);
                    previousTranslationContext = GetLastParagraphs(chunk.TranslatedText, _settings.ContextParagraphCount);

                    progress.Report(new TranslationProgressInfo
                    {
                        CurrentChunkIndex = i + 1,
                        TotalChunks = chunks.Count,
                        StreamingDelta = "",
                        FullCurrentChunkText = chunk.TranslatedText,
                        CombinedTranslatedTextSoFar = chapter.TranslatedText,
                        StatusMessage = $"แปลส่วนที่ {i + 1}/{chunks.Count} เสร็จสิ้น"
                    });
                }
            }
        }
        catch
        {
            bodyFaulted = true;
            throw;
        }
        finally
        {
            if (pendingSaveTask != null)
            {
                if (bodyFaulted)
                {
                    try { await pendingSaveTask; } catch { }
                }
                else
                {
                    await pendingSaveTask;
                }
            }
        }

        if (chapter.Status != ChapterStatus.Translated)
        {
            chapter.Status = ChapterStatus.Translated;
            await _repository.UpdateChapterAsync(chapter);
        }
        return true;
    }

    private static List<GlossaryEntry> GetOrComputeMatchedGlossary(
        string sourceText,
        int chunkIndex,
        GlossaryMatcher matcher,
        Dictionary<int, List<GlossaryEntry>> cache)
    {
        if (!cache.TryGetValue(chunkIndex, out var list))
        {
            list = matcher.Match(sourceText);
            cache[chunkIndex] = list;
        }
        return list;
    }

    private static string GetOrComputePovHint(
        string sourceText,
        int chunkIndex,
        PovDetectionMode povMode,
        Dictionary<int, string> cache)
    {
        if (!cache.TryGetValue(chunkIndex, out string? hint))
        {
            hint = PromptBuilder.ResolvePovHint(sourceText, povMode);
            cache[chunkIndex] = hint;
        }
        return hint;
    }

    /// <summary>
    /// แปลซ้ำเฉพาะย่อหน้าที่ผู้ใช้เลือก (ผ่าน Validation + Retry + Auto-Split + Look-Ahead + Polish พร้อมบริบท)
    /// </summary>
    public async Task<string> RetranslateParagraphAsync(
        Story story,
        string selectedSourceParagraph,
        string? surroundingSourceContext,
        CancellationToken cancellationToken = default,
        string? surroundingTranslationContext = null,
        string? nextSourceContext = null)
    {
        var allGlossary = await _repository.GetGlossaryByStoryAsync(story.Id);
        var matcher = new GlossaryMatcher(allGlossary);
        return await RetranslateParagraphCoreAsync(
            story,
            selectedSourceParagraph,
            matcher,
            surroundingSourceContext,
            surroundingTranslationContext,
            nextSourceContext,
            splitDepth: 0,
            cancellationToken);
    }

    private async Task<string> RetranslateParagraphCoreAsync(
        Story story,
        string selectedSourceParagraph,
        GlossaryMatcher matcher,
        string? surroundingSourceContext,
        string? surroundingTranslationContext,
        string? nextSourceContext,
        int splitDepth,
        CancellationToken cancellationToken)
    {
        var matchedGlossary = matcher.Match(selectedSourceParagraph);
        string povHint = PromptBuilder.ResolvePovHint(selectedSourceParagraph, _settings.PovMode);

        int maxAttempts = 1 + Math.Clamp(_settings.MaxRetryAttempts, 0, 5);
        string? retryHint = null;
        string draft = string.Empty;
        string? bestFallback = null;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            float attemptTemp = attempt == 1
                ? _settings.Temperature
                : Math.Min(0.8f, _settings.Temperature + 0.15f * (attempt - 1));

            var messages = PromptBuilder.BuildMessages(
                story,
                selectedSourceParagraph,
                matchedGlossary,
                surroundingSourceContext,
                surroundingTranslationContext,
                retryHint,
                _settings.CustomSystemPrompt,
                nextSourceContext,
                _settings.PovMode,
                povHint);

            string rawAttempt;
            try
            {
                var sb = new StringBuilder();
                await foreach (var delta in _llmClient.StreamChatAsync(messages, attemptTemp, null, _settings.ReasoningEffort, null, cancellationToken))
                {
                    sb.Append(delta);
                }
                rawAttempt = sb.ToString();
            }
            catch (InvalidOperationException ex) when (LlmClient.IsLengthTruncationException(ex)
                && splitDepth < 2
                && TrySplitInHalf(selectedSourceParagraph, out string firstHalf, out string secondHalf))
            {
                string? midLookAhead = _settings.EnableLookAheadContext && _settings.ContextParagraphCount > 0
                    ? GetFirstParagraphs(secondHalf, Math.Min(2, _settings.ContextParagraphCount))
                    : null;

                string firstRes = await RetranslateParagraphCoreAsync(
                    story, firstHalf, matcher, surroundingSourceContext, surroundingTranslationContext, midLookAhead, splitDepth + 1, cancellationToken);

                string midPrevSource = GetLastParagraphs(firstHalf, _settings.ContextParagraphCount);
                string midPrevTrans = GetLastParagraphs(firstRes, _settings.ContextParagraphCount);

                string secondRes = await RetranslateParagraphCoreAsync(
                    story, secondHalf, matcher, midPrevSource, midPrevTrans, nextSourceContext, splitDepth + 1, cancellationToken);

                return string.Join("\n\n", new[] { firstRes, secondRes }.Where(t => !string.IsNullOrWhiteSpace(t)));
            }

            var validation = OutputValidator.Validate(
                selectedSourceParagraph,
                rawAttempt,
                matchedGlossary,
                _settings.StripThinkTags,
                _settings.MaxEnglishRatioPercent,
                _settings.CustomStripPrefixes,
                story.TargetLang,
                surroundingTranslationContext);

            if (validation.IsValid)
            {
                draft = validation.CleanedText;
                break;
            }

            if (!string.IsNullOrWhiteSpace(validation.CleanedText) &&
                !OutputValidator.HasRepetitionLoop(validation.CleanedText))
            {
                bestFallback ??= validation.CleanedText;
            }

            retryHint = validation.RetryHint;
            if (attempt >= maxAttempts)
            {
                bool finalAcceptable = !string.IsNullOrWhiteSpace(validation.CleanedText) &&
                    !OutputValidator.HasRepetitionLoop(validation.CleanedText);
                draft = finalAcceptable ? validation.CleanedText : (bestFallback ?? validation.CleanedText);
            }
        }

        if (_settings.EnablePolishMode && !string.IsNullOrWhiteSpace(draft) && !OutputValidator.HasRepetitionLoop(draft))
        {
            string? polishModel = string.IsNullOrWhiteSpace(_settings.PolishModelName)
                ? null
                : _settings.PolishModelName.Trim();

            var polishMessages = PromptBuilder.BuildPolishMessages(
                story,
                selectedSourceParagraph,
                draft,
                matchedGlossary,
                surroundingTranslationContext,
                _settings.CustomPolishSystemPrompt,
                _settings.PovMode,
                povHint);

            try
            {
                var polishSb = new StringBuilder();
                await foreach (var delta in _llmClient.StreamChatAsync(polishMessages, _settings.Temperature, polishModel, _settings.PolishReasoningEffort, null, cancellationToken))
                {
                    polishSb.Append(delta);
                }

                var polishValidation = OutputValidator.Validate(
                    selectedSourceParagraph,
                    polishSb.ToString(),
                    matchedGlossary,
                    _settings.StripThinkTags,
                    _settings.MaxEnglishRatioPercent,
                    _settings.CustomStripPrefixes,
                    story.TargetLang,
                    surroundingTranslationContext);
                if (polishValidation.IsValid && !string.IsNullOrWhiteSpace(polishValidation.CleanedText))
                {
                    return polishValidation.CleanedText;
                }
            }
            catch (InvalidOperationException ex) when (LlmClient.IsLengthTruncationException(ex))
            {
                // คืนค่าร่างแรกที่ผ่านแล้วหากรอบเกลาคำยาวเกิน max_tokens
            }
        }

        return draft;
    }

    private async Task<string> StreamChunkWithProgressAsync(
        List<ChatMessage> messages,
        float temperature,
        string? modelOverride,
        string statusPrefix,
        List<ChapterChunk> chunks,
        int chunkIndex,
        int replaceSlotIndex,
        string? activeSubPrefix,
        Chapter chapter,
        bool preserveExistingTranslation,
        List<string> appendedParts,
        IProgress<TranslationProgressInfo> progress,
        CancellationToken cancellationToken,
        ReasoningEffortMode? reasoningEffortOverride = null)
    {
        var chunkSb = new StringBuilder();
        long lastReportTick = Environment.TickCount64 - 80;
        long lastThinkingTick = Environment.TickCount64 - 120;
        bool isWordByWord = _settings.TranslationAppearance == TranslationAppearanceMode.WordByWord;
        int wordCount = 0;
        bool inWord = false;
        int seaCharsInToken = 0;
        bool hasContentDelta = false;

        // Pre-compute prefix and suffix strings ONCE before streaming instead of rebuilding every token (#24, #129)
        string streamPrefix = string.Empty;
        string streamSuffix = string.Empty;
        if (isWordByWord)
        {
            (streamPrefix, streamSuffix) = BuildStreamSurroundingParts(
                chunks, chunkIndex, replaceSlotIndex, activeSubPrefix, preserveExistingTranslation, appendedParts);
        }

        Action<int>? onReasoningProgress = thinkingCount =>
        {
            if (hasContentDelta) return;

            long now = Environment.TickCount64;
            if (now - lastThinkingTick >= 120)
            {
                lastThinkingTick = now;
                progress.Report(new TranslationProgressInfo
                {
                    CurrentChunkIndex = chunkIndex + 1,
                    TotalChunks = chunks.Count,
                    StatusMessage = $"{statusPrefix} (AI กำลังคิดวิเคราะห์ {thinkingCount} โทเค็น)..."
                });
            }
        };

        await foreach (var delta in _llmClient.StreamChatAsync(messages, temperature, modelOverride, reasoningEffortOverride, onReasoningProgress, cancellationToken))
        {
            if (!string.IsNullOrEmpty(delta))
            {
                hasContentDelta = true;
            }
            chunkSb.Append(delta);

            for (int j = 0; j < delta.Length; j++)
            {
                char c = delta[j];
                if (char.IsWhiteSpace(c))
                {
                    inWord = false;
                    seaCharsInToken = 0;
                }
                else if (Chunker.IsCjkChar(c))
                {
                    wordCount++;
                    inWord = true;
                    seaCharsInToken = 0;
                }
                else
                {
                    if (!inWord)
                    {
                        inWord = true;
                        wordCount++;
                    }
                    if (Chunker.IsSoutheastAsianSpacelessChar(c))
                    {
                        seaCharsInToken++;
                        if (seaCharsInToken > 10 && (seaCharsInToken - 10) % 5 == 1)
                        {
                            wordCount++;
                        }
                    }
                }
            }

            long now = Environment.TickCount64;
            if (now - lastReportTick >= 80)
            {
                lastReportTick = now;
                string currentText = isWordByWord ? chunkSb.ToString() : string.Empty;
                string liveCombined = isWordByWord
                    ? ComposeCombinedStreamText(streamPrefix, currentText, streamSuffix, _settings.StripThinkTags, _settings.CustomStripPrefixes, chapter.TranslatedText)
                    : string.Empty;
                progress.Report(new TranslationProgressInfo
                {
                    CurrentChunkIndex = chunkIndex + 1,
                    TotalChunks = chunks.Count,
                    StreamingDelta = isWordByWord ? delta : string.Empty,
                    FullCurrentChunkText = currentText,
                    CombinedTranslatedTextSoFar = liveCombined,
                    StreamedWordCount = wordCount,
                    StatusMessage = $"{statusPrefix} (สตรีมสด {wordCount} คำ)..."
                });
            }
        }

        return chunkSb.ToString();
    }

    private static (string Prefix, string Suffix) BuildStreamSurroundingParts(
        List<ChapterChunk> chunks,
        int currentIndex,
        int replaceSlotIndex,
        string? activeSubPrefix,
        bool preserveExistingTranslation,
        List<string> appendedParts)
    {
        var preParts = new List<string>();
        var postParts = new List<string>();

        if (preserveExistingTranslation)
        {
            if (replaceSlotIndex >= 0 && replaceSlotIndex < appendedParts.Count)
            {
                for (int i = 0; i < replaceSlotIndex; i++)
                {
                    if (!string.IsNullOrEmpty(appendedParts[i])) preParts.Add(appendedParts[i]);
                }
                for (int i = replaceSlotIndex + 1; i < appendedParts.Count; i++)
                {
                    if (!string.IsNullOrEmpty(appendedParts[i])) postParts.Add(appendedParts[i]);
                }
            }
            else
            {
                foreach (var part in appendedParts)
                {
                    if (!string.IsNullOrEmpty(part)) preParts.Add(part);
                }
            }
        }
        else
        {
            for (int i = 0; i < chunks.Count; i++)
            {
                if (i < currentIndex && !string.IsNullOrEmpty(chunks[i].TranslatedText))
                {
                    preParts.Add(chunks[i].TranslatedText);
                }
                else if (i > currentIndex && !string.IsNullOrEmpty(chunks[i].TranslatedText))
                {
                    postParts.Add(chunks[i].TranslatedText);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(activeSubPrefix))
        {
            preParts.Add(activeSubPrefix);
        }

        return (string.Join("\n\n", preParts), string.Join("\n\n", postParts));
    }

    private static string ComposeCombinedStreamText(
        string prefix,
        string currentStreamingText,
        string suffix,
        bool stripThinkTags,
        string? customStripPrefixes,
        string fallbackText)
    {
        string cleanedActive = string.IsNullOrEmpty(currentStreamingText)
            ? string.Empty
            : OutputValidator.CleanPreamble(currentStreamingText, stripThinkTags, customStripPrefixes);

        if (string.IsNullOrEmpty(prefix) && string.IsNullOrEmpty(cleanedActive) && string.IsNullOrEmpty(suffix))
        {
            return fallbackText;
        }

        var parts = new List<string>(3);
        if (!string.IsNullOrEmpty(prefix)) parts.Add(prefix);
        if (!string.IsNullOrEmpty(cleanedActive)) parts.Add(cleanedActive);
        if (!string.IsNullOrEmpty(suffix)) parts.Add(suffix);
        return string.Join("\n\n", parts);
    }

    private async Task RunTwoPassPolishAsync(
        Story story,
        Chapter chapter,
        List<ChapterChunk> chunks,
        GlossaryMatcher glossaryMatcher,
        Dictionary<int, List<GlossaryEntry>> matchedGlossaryCache,
        Dictionary<int, string> povHintCache,
        bool preserveExistingTranslation,
        List<string> appendedParts,
        string? previousSourceContext,
        string? initialPreviousTranslationContext,
        IProgress<TranslationProgressInfo> progress,
        CancellationToken cancellationToken)
    {
        string? previousTranslationContext = initialPreviousTranslationContext;
        var draftedItems = new List<(int ChunkIndex, int AppendedSlotIndex)>();
        Task? pendingSaveTask = null;
        bool bodyFaulted = false;

        try
        {
            // Pass 1: แปลร่างทุกส่วนให้จบเร็วก่อนด้วย ReasoningEffort
            for (int i = 0; i < chunks.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunk = chunks[i];

                if (chunk.IsCompleted && !string.IsNullOrWhiteSpace(chunk.TranslatedText))
                {
                    previousSourceContext = GetLastParagraphs(chunk.SourceText, _settings.ContextParagraphCount);
                    previousTranslationContext = GetLastParagraphs(chunk.TranslatedText, _settings.ContextParagraphCount);
                    continue;
                }

                // กู้คืนร่างจาก Pass 1 ที่บันทึกไว้แล้วหลังโดนหยุด/ขัดจังหวะกลาง Pass 2 โดยไม่แปลซ้ำ
                if (!string.IsNullOrWhiteSpace(chunk.TranslatedText))
                {
                    int reusedSlotIdx = -1;
                    if (preserveExistingTranslation)
                    {
                        reusedSlotIdx = appendedParts.Count;
                        appendedParts.Add(chunk.TranslatedText);
                    }
                    draftedItems.Add((i, reusedSlotIdx));
                    previousSourceContext = GetLastParagraphs(chunk.SourceText, _settings.ContextParagraphCount);
                    previousTranslationContext = GetLastParagraphs(chunk.TranslatedText, _settings.ContextParagraphCount);
                    continue;
                }

                string? nextSourceContext = null;
                if (_settings.EnableLookAheadContext && _settings.ContextParagraphCount > 0 && i + 1 < chunks.Count)
                {
                    nextSourceContext = GetFirstParagraphs(chunks[i + 1].SourceText, Math.Min(2, _settings.ContextParagraphCount));
                }

                var matchedGlossary = GetOrComputeMatchedGlossary(chunk.SourceText, i, glossaryMatcher, matchedGlossaryCache);
                string povHint = GetOrComputePovHint(chunk.SourceText, i, _settings.PovMode, povHintCache);

                var (draftText, draftWarn, draftWarnMsg) = await TranslateSegmentWithAutoSplitAsync(
                    story,
                    chunk.SourceText,
                    glossaryMatcher,
                    matchedGlossary,
                    povHint,
                    previousSourceContext,
                    previousTranslationContext,
                    nextSourceContext,
                    chunkIndex: i,
                    replaceSlotIndex: -1,
                    chunks,
                    chapter,
                    preserveExistingTranslation,
                    appendedParts,
                    progress,
                    cancellationToken,
                    splitDepth: 0,
                    skipPolishPass: true);

                if (pendingSaveTask != null)
                {
                    await pendingSaveTask;
                    pendingSaveTask = null;
                }

                chunk.TranslatedText = draftText;
                chunk.HasWarning = draftWarn;
                chunk.WarningMessage = draftWarnMsg;
                chunk.IsCompleted = false;

                int slotIdx = -1;
                if (preserveExistingTranslation && !string.IsNullOrEmpty(chunk.TranslatedText))
                {
                    slotIdx = appendedParts.Count;
                    appendedParts.Add(chunk.TranslatedText);
                }
                draftedItems.Add((i, slotIdx));

                chapter.TranslatedText = preserveExistingTranslation
                    ? string.Join("\n\n", appendedParts)
                    : string.Join("\n\n", chunks.Select(c => c.TranslatedText).Where(t => !string.IsNullOrEmpty(t)));

                pendingSaveTask = _repository.SaveChunkProgressAsync(
                    chunk.Id,
                    chunk.TranslatedText,
                    isCompleted: false,
                    chunk.HasWarning,
                    chunk.WarningMessage,
                    chapter.Id,
                    chapter.TranslatedText,
                    ChapterStatus.Translating);

                previousSourceContext = GetLastParagraphs(chunk.SourceText, _settings.ContextParagraphCount);
                previousTranslationContext = GetLastParagraphs(chunk.TranslatedText, _settings.ContextParagraphCount);

                progress.Report(new TranslationProgressInfo
                {
                    CurrentChunkIndex = i + 1,
                    TotalChunks = chunks.Count,
                    StreamingDelta = "",
                    FullCurrentChunkText = chunk.TranslatedText,
                    CombinedTranslatedTextSoFar = chapter.TranslatedText,
                    StatusMessage = $"แปลร่างส่วนที่ {i + 1}/{chunks.Count} เสร็จสิ้น"
                });
            }

            if (pendingSaveTask != null)
            {
                await pendingSaveTask;
                pendingSaveTask = null;
            }

            if (draftedItems.Count == 0) return;

            // Pass 2: เกลาคำต่อเนื่องรวดเดียวด้วย PolishReasoningEffort
            foreach (var (chunkIdx, slotIdx) in draftedItems)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunk = chunks[chunkIdx];
                var matchedGlossary = GetOrComputeMatchedGlossary(chunk.SourceText, chunkIdx, glossaryMatcher, matchedGlossaryCache);
                string povHint = GetOrComputePovHint(chunk.SourceText, chunkIdx, _settings.PovMode, povHintCache);

                // Recompute context from preceding chunk every step so completed middle chunks are never skipped (#75)
                string? polishPrevTrans = chunkIdx > 0
                    ? GetLastParagraphs(chunks[chunkIdx - 1].TranslatedText, _settings.ContextParagraphCount)
                    : initialPreviousTranslationContext;

                var polishRes = await PolishSegmentAsync(
                    story,
                    chunk.SourceText,
                    chunk.TranslatedText,
                    glossaryMatcher,
                    matchedGlossary,
                    povHint,
                    polishPrevTrans,
                    chunkIdx,
                    slotIdx,
                    chunks,
                    chapter,
                    preserveExistingTranslation,
                    appendedParts,
                    progress,
                    cancellationToken,
                    splitDepth: 0,
                    activeSubPrefix: null);

                if (pendingSaveTask != null)
                {
                    await pendingSaveTask;
                    pendingSaveTask = null;
                }

                if (polishRes.Applied)
                {
                    chunk.TranslatedText = polishRes.TranslatedText;
                    chunk.HasWarning = polishRes.HasWarning;
                    chunk.WarningMessage = polishRes.WarningMessage;
                    if (preserveExistingTranslation && slotIdx >= 0 && slotIdx < appendedParts.Count)
                    {
                        appendedParts[slotIdx] = chunk.TranslatedText;
                    }
                }
                chunk.IsCompleted = true;

                chapter.TranslatedText = preserveExistingTranslation
                    ? string.Join("\n\n", appendedParts)
                    : string.Join("\n\n", chunks.Select(c => c.TranslatedText).Where(t => !string.IsNullOrEmpty(t)));

                if (chunkIdx == chunks.Count - 1)
                {
                    chapter.Status = ChapterStatus.Translated;
                }

                pendingSaveTask = _repository.SaveChunkProgressAsync(
                    chunk.Id,
                    chunk.TranslatedText,
                    isCompleted: true,
                    chunk.HasWarning,
                    chunk.WarningMessage,
                    chapter.Id,
                    chapter.TranslatedText,
                    chapter.Status);

                progress.Report(new TranslationProgressInfo
                {
                    CurrentChunkIndex = chunkIdx + 1,
                    TotalChunks = chunks.Count,
                    StreamingDelta = "",
                    FullCurrentChunkText = chunk.TranslatedText,
                    CombinedTranslatedTextSoFar = chapter.TranslatedText,
                    StatusMessage = $"เกลาคำส่วนที่ {chunkIdx + 1}/{chunks.Count} เสร็จสิ้น"
                });
            }
        }
        catch
        {
            bodyFaulted = true;
            throw;
        }
        finally
        {
            if (pendingSaveTask != null)
            {
                if (bodyFaulted)
                {
                    try { await pendingSaveTask; } catch { }
                }
                else
                {
                    await pendingSaveTask;
                }
            }
        }
    }

    private async Task<(string TranslatedText, bool HasWarning, string WarningMessage)> TranslateSegmentWithAutoSplitAsync(
        Story story,
        string sourceText,
        GlossaryMatcher glossaryMatcher,
        List<GlossaryEntry>? prematchedGlossary,
        string? precomputedPovHint,
        string? previousSourceContext,
        string? previousTranslationContext,
        string? nextSourceContext,
        int chunkIndex,
        int replaceSlotIndex,
        List<ChapterChunk> chunks,
        Chapter chapter,
        bool preserveExistingTranslation,
        List<string> appendedParts,
        IProgress<TranslationProgressInfo> progress,
        CancellationToken cancellationToken,
        int splitDepth = 0,
        bool skipPolishPass = false,
        string? activeSubPrefix = null)
    {
        var matchedGlossary = prematchedGlossary ?? glossaryMatcher.Match(sourceText);
        string povHint = precomputedPovHint ?? PromptBuilder.ResolvePovHint(sourceText, _settings.PovMode);
        string translatedChunk = string.Empty;
        bool hasWarning = false;
        string warningMessage = string.Empty;
        string? retryHint = null;
        bool validated = false;
        int maxAttempts = 1 + Math.Clamp(_settings.MaxRetryAttempts, 0, 5);
        int attempt = 0;
        string? bestFallbackText = null;
        bool bestFallbackWarning = false;
        string bestFallbackWarnMsg = string.Empty;

        while (attempt < maxAttempts && !validated)
        {
            attempt++;
            var messages = PromptBuilder.BuildMessages(
                story,
                sourceText,
                matchedGlossary,
                previousSourceContext,
                previousTranslationContext,
                retryHint,
                _settings.CustomSystemPrompt,
                nextSourceContext,
                _settings.PovMode,
                povHint);

            progress.Report(new TranslationProgressInfo
            {
                CurrentChunkIndex = chunkIndex + 1,
                TotalChunks = chunks.Count,
                StatusMessage = $"กำลังแปลส่วนที่ {chunkIndex + 1}/{chunks.Count} (รอบที่ {attempt})..."
            });

            float attemptTemp = attempt == 1
                ? _settings.Temperature
                : Math.Min(0.8f, _settings.Temperature + 0.15f * (attempt - 1));

            string rawResult;
            try
            {
                rawResult = await StreamChunkWithProgressAsync(
                    messages,
                    attemptTemp,
                    modelOverride: null,
                    statusPrefix: $"กำลังแปลส่วนที่ {chunkIndex + 1}/{chunks.Count}",
                    chunks,
                    chunkIndex,
                    replaceSlotIndex,
                    activeSubPrefix,
                    chapter,
                    preserveExistingTranslation,
                    appendedParts,
                    progress,
                    cancellationToken,
                    reasoningEffortOverride: _settings.ReasoningEffort);
            }
            catch (InvalidOperationException ex) when (LlmClient.IsLengthTruncationException(ex) && splitDepth < 2 && TrySplitInHalf(sourceText, out string firstHalf, out string secondHalf))
            {
                string? midLookAhead = _settings.EnableLookAheadContext && _settings.ContextParagraphCount > 0
                    ? GetFirstParagraphs(secondHalf, Math.Min(2, _settings.ContextParagraphCount))
                    : null;

                progress.Report(new TranslationProgressInfo
                {
                    CurrentChunkIndex = chunkIndex + 1,
                    TotalChunks = chunks.Count,
                    StatusMessage = $"ส่วนที่ {chunkIndex + 1}/{chunks.Count} ยาวเกินขีดจำกัด กำลังแบ่งครึ่งแปลอัตโนมัติ..."
                });

                var firstRes = await TranslateSegmentWithAutoSplitAsync(
                    story,
                    firstHalf,
                    glossaryMatcher,
                    glossaryMatcher.Match(firstHalf),
                    PromptBuilder.ResolvePovHint(firstHalf, _settings.PovMode),
                    previousSourceContext,
                    previousTranslationContext,
                    midLookAhead,
                    chunkIndex,
                    replaceSlotIndex,
                    chunks,
                    chapter,
                    preserveExistingTranslation,
                    appendedParts,
                    progress,
                    cancellationToken,
                    splitDepth + 1,
                    skipPolishPass,
                    activeSubPrefix);

                string midPrevSource = GetLastParagraphs(firstHalf, _settings.ContextParagraphCount);
                string midPrevTrans = GetLastParagraphs(firstRes.TranslatedText, _settings.ContextParagraphCount);
                string combinedSubPrefix = string.IsNullOrEmpty(activeSubPrefix)
                    ? firstRes.TranslatedText
                    : string.IsNullOrEmpty(firstRes.TranslatedText)
                        ? activeSubPrefix
                        : $"{activeSubPrefix}\n\n{firstRes.TranslatedText}";

                var secondRes = await TranslateSegmentWithAutoSplitAsync(
                    story,
                    secondHalf,
                    glossaryMatcher,
                    glossaryMatcher.Match(secondHalf),
                    PromptBuilder.ResolvePovHint(secondHalf, _settings.PovMode),
                    midPrevSource,
                    midPrevTrans,
                    nextSourceContext,
                    chunkIndex,
                    replaceSlotIndex,
                    chunks,
                    chapter,
                    preserveExistingTranslation,
                    appendedParts,
                    progress,
                    cancellationToken,
                    splitDepth + 1,
                    skipPolishPass,
                    combinedSubPrefix);

                string combined = string.Join("\n\n", new[] { firstRes.TranslatedText, secondRes.TranslatedText }
                    .Where(t => !string.IsNullOrWhiteSpace(t)));
                bool combinedWarn = firstRes.HasWarning || secondRes.HasWarning;
                string combinedWarnMsg = string.Join(" | ", new[] { firstRes.WarningMessage, secondRes.WarningMessage }
                    .Where(m => !string.IsNullOrWhiteSpace(m)));
                return (combined, combinedWarn, combinedWarnMsg);
            }

            var validation = OutputValidator.Validate(
                sourceText,
                rawResult,
                matchedGlossary,
                _settings.StripThinkTags,
                _settings.MaxEnglishRatioPercent,
                _settings.CustomStripPrefixes,
                story.TargetLang,
                previousTranslationContext);

            if (validation.IsValid)
            {
                translatedChunk = validation.CleanedText;
                hasWarning = validation.HasWarning;
                warningMessage = validation.WarningMessage ?? validation.RetryHint ?? string.Empty;
                validated = true;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(validation.CleanedText) &&
                    !OutputValidator.HasRepetitionLoop(validation.CleanedText))
                {
                    bestFallbackText ??= validation.CleanedText;
                    bestFallbackWarning = validation.HasWarning;
                    bestFallbackWarnMsg = validation.WarningMessage ?? validation.RetryHint ?? string.Empty;
                }

                retryHint = validation.RetryHint;
                if (attempt >= maxAttempts)
                {
                    bool finalAcceptable = !string.IsNullOrWhiteSpace(validation.CleanedText) &&
                        !OutputValidator.HasRepetitionLoop(validation.CleanedText);
                    translatedChunk = finalAcceptable ? validation.CleanedText : (bestFallbackText ?? validation.CleanedText);
                    hasWarning = true;
                    string reasonText = finalAcceptable
                        ? (validation.RetryHint ?? string.Empty)
                        : (!string.IsNullOrEmpty(bestFallbackWarnMsg) ? bestFallbackWarnMsg : (validation.RetryHint ?? string.Empty));
                    warningMessage = $"ตรวจพบข้อผิดพลาดหลังลองแปล {maxAttempts} ครั้ง: {reasonText}";
                }
            }
        }

        if (!skipPolishPass && _settings.EnablePolishMode && !string.IsNullOrWhiteSpace(translatedChunk))
        {
            var polishRes = await PolishSegmentAsync(
                story,
                sourceText,
                translatedChunk,
                glossaryMatcher,
                matchedGlossary,
                povHint,
                previousTranslationContext,
                chunkIndex,
                replaceSlotIndex,
                chunks,
                chapter,
                preserveExistingTranslation,
                appendedParts,
                progress,
                cancellationToken,
                splitDepth: 0,
                activeSubPrefix: activeSubPrefix);
            if (polishRes.Applied)
            {
                translatedChunk = polishRes.TranslatedText;
                hasWarning = polishRes.HasWarning;
                warningMessage = polishRes.WarningMessage;
            }
        }

        return (translatedChunk, hasWarning, warningMessage);
    }

    private async Task<(bool Applied, string TranslatedText, bool HasWarning, string WarningMessage)> PolishSegmentAsync(
        Story story,
        string sourceText,
        string draftTranslation,
        GlossaryMatcher glossaryMatcher,
        List<GlossaryEntry>? prematchedGlossary,
        string? precomputedPovHint,
        string? previousTranslationContext,
        int chunkIndex,
        int replaceSlotIndex,
        List<ChapterChunk> chunks,
        Chapter chapter,
        bool preserveExistingTranslation,
        List<string> appendedParts,
        IProgress<TranslationProgressInfo> progress,
        CancellationToken cancellationToken,
        int splitDepth = 0,
        string? activeSubPrefix = null)
    {
        if (string.IsNullOrWhiteSpace(draftTranslation))
        {
            return (false, draftTranslation, false, string.Empty);
        }

        var matchedGlossary = prematchedGlossary ?? glossaryMatcher.Match(sourceText);
        string povHint = precomputedPovHint ?? PromptBuilder.ResolvePovHint(sourceText, _settings.PovMode);

        string? polishModel = string.IsNullOrWhiteSpace(_settings.PolishModelName)
            ? null
            : _settings.PolishModelName.Trim();

        var polishMessages = PromptBuilder.BuildPolishMessages(
            story,
            sourceText,
            draftTranslation,
            matchedGlossary,
            previousTranslationContext,
            _settings.CustomPolishSystemPrompt,
            _settings.PovMode,
            povHint);

        progress.Report(new TranslationProgressInfo
        {
            CurrentChunkIndex = chunkIndex + 1,
            TotalChunks = chunks.Count,
            StatusMessage = $"กำลังเกลาคำส่วนที่ {chunkIndex + 1}/{chunks.Count}..."
        });

        try
        {
            string rawPolished = await StreamChunkWithProgressAsync(
                polishMessages,
                _settings.Temperature,
                modelOverride: polishModel,
                statusPrefix: $"กำลังเกลาคำส่วนที่ {chunkIndex + 1}/{chunks.Count}",
                chunks,
                chunkIndex,
                replaceSlotIndex,
                activeSubPrefix,
                chapter,
                preserveExistingTranslation,
                appendedParts,
                progress,
                cancellationToken,
                reasoningEffortOverride: _settings.PolishReasoningEffort);

            var polishValidation = OutputValidator.Validate(
                sourceText,
                rawPolished,
                matchedGlossary,
                _settings.StripThinkTags,
                _settings.MaxEnglishRatioPercent,
                _settings.CustomStripPrefixes,
                story.TargetLang,
                previousTranslationContext);
            if (polishValidation.IsValid)
            {
                return (
                    true,
                    polishValidation.CleanedText,
                    polishValidation.HasWarning,
                    polishValidation.WarningMessage ?? polishValidation.RetryHint ?? string.Empty);
            }
        }
        catch (InvalidOperationException ex) when (LlmClient.IsLengthTruncationException(ex)
            && splitDepth < 2
            && TrySplitPairInHalf(sourceText, draftTranslation, out string src1, out string src2, out string dft1, out string dft2))
        {
            // Auto-split oversized Pass-2 Polish pair just like Pass 1 (#17)
            var res1 = await PolishSegmentAsync(
                story, src1, dft1, glossaryMatcher, glossaryMatcher.Match(src1), PromptBuilder.ResolvePovHint(src1, _settings.PovMode),
                previousTranslationContext, chunkIndex, replaceSlotIndex, chunks, chapter,
                preserveExistingTranslation, appendedParts, progress, cancellationToken, splitDepth + 1, activeSubPrefix);
            string text1 = res1.Applied ? res1.TranslatedText : dft1;

            string? midPrevTrans = GetLastParagraphs(text1, _settings.ContextParagraphCount);
            string combinedSubPrefix = string.IsNullOrEmpty(activeSubPrefix) ? text1 : $"{activeSubPrefix}\n\n{text1}";

            var res2 = await PolishSegmentAsync(
                story, src2, dft2, glossaryMatcher, glossaryMatcher.Match(src2), PromptBuilder.ResolvePovHint(src2, _settings.PovMode),
                midPrevTrans, chunkIndex, replaceSlotIndex, chunks, chapter,
                preserveExistingTranslation, appendedParts, progress, cancellationToken, splitDepth + 1, combinedSubPrefix);
            string text2 = res2.Applied ? res2.TranslatedText : dft2;

            string combined = string.Join("\n\n", new[] { text1, text2 }.Where(t => !string.IsNullOrWhiteSpace(t)));
            bool applied = res1.Applied || res2.Applied;
            bool warn = res1.HasWarning || res2.HasWarning;
            string warnMsg = string.Join(" | ", new[] { res1.WarningMessage, res2.WarningMessage }.Where(m => !string.IsNullOrWhiteSpace(m)));
            return (applied, combined, warn, warnMsg);
        }
        catch (InvalidOperationException ex) when (LlmClient.IsLengthTruncationException(ex))
        {
            // Preserve valid first-pass draft if polish pair cannot split further
        }

        return (false, draftTranslation, false, string.Empty);
    }

    private static bool TrySplitPairInHalf(
        string sourceText,
        string draftText,
        out string src1,
        out string src2,
        out string dft1,
        out string dft2)
    {
        src1 = src2 = dft1 = dft2 = string.Empty;
        string normSrc = Chunker.NormalizeParagraphBreaks(sourceText).Trim();
        string normDft = Chunker.NormalizeParagraphBreaks(draftText).Trim();

        var srcParas = normSrc.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries);
        var dftParas = normDft.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries);
        if (srcParas.Length >= 2 && srcParas.Length == dftParas.Length)
        {
            int splitIdx = FindBalancedSplitIndex(srcParas);
            src1 = string.Join("\n\n", srcParas.Take(splitIdx));
            src2 = string.Join("\n\n", srcParas.Skip(splitIdx));
            dft1 = string.Join("\n\n", dftParas.Take(splitIdx));
            dft2 = string.Join("\n\n", dftParas.Skip(splitIdx));
            return !string.IsNullOrWhiteSpace(src1) && !string.IsNullOrWhiteSpace(src2)
                && !string.IsNullOrWhiteSpace(dft1) && !string.IsNullOrWhiteSpace(dft2);
        }

        if (!TrySplitInHalf(normSrc, out src1, out src2) || !TrySplitInHalf(normDft, out dft1, out dft2))
        {
            return false;
        }
        return true;
    }

    internal static bool TrySplitInHalf(string text, out string firstHalf, out string secondHalf)
    {
        firstHalf = string.Empty;
        secondHalf = string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return false;

        string normalized = Chunker.NormalizeParagraphBreaks(text).Trim();

        var paragraphs = normalized.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrEmpty(p))
            .ToArray();
        if (paragraphs.Length >= 2)
        {
            int splitIdx = FindBalancedSplitIndex(paragraphs);
            firstHalf = string.Join("\n\n", paragraphs.Take(splitIdx));
            secondHalf = string.Join("\n\n", paragraphs.Skip(splitIdx));
            return !string.IsNullOrWhiteSpace(firstHalf) && !string.IsNullOrWhiteSpace(secondHalf);
        }

        var lines = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l))
            .ToArray();
        if (lines.Length >= 2)
        {
            int splitIdx = FindBalancedSplitIndex(lines);
            firstHalf = string.Join("\n", lines.Take(splitIdx));
            secondHalf = string.Join("\n", lines.Skip(splitIdx));
            return !string.IsNullOrWhiteSpace(firstHalf) && !string.IsNullOrWhiteSpace(secondHalf);
        }

        int halfWords = Math.Max(15, Chunker.EstimateWordCount(normalized) / 2);
        var sentencePieces = Chunker.SplitIntoChunks(normalized, halfWords);
        if (sentencePieces.Count >= 2)
        {
            int splitIdx = FindBalancedSplitIndex(sentencePieces);
            firstHalf = JoinPiecesSmart(sentencePieces.Take(splitIdx));
            secondHalf = JoinPiecesSmart(sentencePieces.Skip(splitIdx));
            return !string.IsNullOrWhiteSpace(firstHalf) && !string.IsNullOrWhiteSpace(secondHalf);
        }

        // Secondary punctuation or midpoint fallback for unpunctuated CJK/Thai (#87)
        if (normalized.Length >= 20)
        {
            int mid = normalized.Length / 2;
            int bestDel = -1;
            for (int offset = 0; offset < mid - 2; offset++)
            {
                if (IsClauseOrSpaceBreak(normalized, mid + offset, out int lenRight))
                {
                    bestDel = mid + offset + lenRight;
                    break;
                }
                if (IsClauseOrSpaceBreak(normalized, mid - offset, out int lenLeft))
                {
                    bestDel = mid - offset + lenLeft;
                    break;
                }
            }

            if (bestDel <= 0 || bestDel >= normalized.Length)
            {
                bestDel = mid;
                while (bestDel < normalized.Length && (char.IsLowSurrogate(normalized[bestDel]) || IsThaiCombiningMark(normalized[bestDel])))
                {
                    bestDel++;
                }
            }

            if (bestDel > 0 && bestDel < normalized.Length)
            {
                firstHalf = normalized.Substring(0, bestDel).Trim();
                secondHalf = normalized.Substring(bestDel).Trim();
                return !string.IsNullOrWhiteSpace(firstHalf) && !string.IsNullOrWhiteSpace(secondHalf);
            }
        }

        return false;
    }

    private static bool IsClauseOrSpaceBreak(string text, int idx, out int consumeLength)
    {
        consumeLength = 0;
        if (idx <= 0 || idx >= text.Length - 1) return false;
        char c = text[idx];
        if (c == '，' || c == '、' || c == '；' || c == ',' || c == ';')
        {
            consumeLength = 1;
            return true;
        }
        if (char.IsWhiteSpace(c))
        {
            consumeLength = 1;
            return true;
        }
        return false;
    }

    private static bool IsThaiCombiningMark(char c)
        => (c >= '\u0E31' && c <= '\u0E3A') || (c >= '\u0E47' && c <= '\u0E4E');

    private static string JoinPiecesSmart(IEnumerable<string> pieces)
    {
        var sb = new StringBuilder();
        foreach (string piece in pieces)
        {
            if (string.IsNullOrEmpty(piece)) continue;
            if (sb.Length > 0)
            {
                char prev = sb[^1];
                char next = piece[0];
                if (!IsNoSpaceBoundary(prev) && !IsNoSpaceBoundary(next))
                {
                    sb.Append(' ');
                }
            }
            sb.Append(piece);
        }
        return sb.ToString();
    }

    private static bool IsNoSpaceBoundary(char c)
        => Chunker.IsCjkChar(c)
            || Chunker.IsSoutheastAsianSpacelessChar(c)
            || c == '。' || c == '！' || c == '？' || c == '，' || c == '、' || c == '”' || c == '」' || c == '』';

    private static int FindBalancedSplitIndex(IReadOnlyList<string> items)
    {
        int totalLen = items.Sum(x => x.Length);
        int running = 0;
        int bestIdx = 1;
        int bestDiff = int.MaxValue;
        for (int i = 1; i < items.Count; i++)
        {
            running += items[i - 1].Length;
            int diff = Math.Abs(running - (totalLen - running));
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private static string GetLastParagraphs(string text, int count)
    {
        if (string.IsNullOrWhiteSpace(text) || count <= 0) return string.Empty;
        string normalized = Chunker.NormalizeParagraphBreaks(text);
        var pList = normalized.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries);
        string separator = "\n\n";
        if (pList.Length <= 1 && normalized.Contains('\n'))
        {
            pList = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            separator = "\n";
        }

        var selected = pList.TakeLast(count).ToArray();
        string joined = string.Join(separator, selected);
        if (joined.Length <= MaxContextChars) return joined;

        // Trim oldest paragraphs/lines first while keeping at least the most recent line bounded
        var sb = new StringBuilder();
        for (int i = selected.Length - 1; i >= 0; i--)
        {
            string item = selected[i];
            int needed = sb.Length == 0 ? item.Length : item.Length + separator.Length;
            if (sb.Length + needed <= MaxContextChars)
            {
                if (sb.Length > 0) sb.Insert(0, separator);
                sb.Insert(0, item);
            }
            else if (sb.Length == 0)
            {
                return item.Substring(item.Length - MaxContextChars).TrimStart();
            }
            else
            {
                break;
            }
        }
        return sb.ToString();
    }

    private static string GetFirstParagraphs(string text, int count)
    {
        if (string.IsNullOrWhiteSpace(text) || count <= 0) return string.Empty;
        string normalized = Chunker.NormalizeParagraphBreaks(text);
        var pList = normalized.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries);
        string separator = "\n\n";
        if (pList.Length <= 1 && normalized.Contains('\n'))
        {
            pList = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            separator = "\n";
        }

        var selected = pList.Take(count).ToArray();
        string joined = string.Join(separator, selected);
        if (joined.Length <= MaxContextChars) return joined;

        var sb = new StringBuilder();
        foreach (string item in selected)
        {
            int needed = sb.Length == 0 ? item.Length : item.Length + separator.Length;
            if (sb.Length + needed <= MaxContextChars)
            {
                if (sb.Length > 0) sb.Append(separator);
                sb.Append(item);
            }
            else if (sb.Length == 0)
            {
                return item.Substring(0, MaxContextChars).TrimEnd();
            }
            else
            {
                break;
            }
        }
        return sb.ToString();
    }
}
