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

        // ตรวจสอบว่า chunks เดิมสอดคล้องกับ splitTexts ปัจจุบันหรือไม่ หรือมีการสั่ง forceRetranslate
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
            // ประกอบคำแปลรวมล่าสุดที่มีอยู่แล้ว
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

        var glossaryTask = _repository.GetGlossaryByStoryAsync(story.Id);
        Task<Chapter?> prevChapterTask = (_settings.EnableCrossChapterContext && _settings.ContextParagraphCount > 0)
            ? _repository.GetPreviousTranslatedChapterAsync(story.Id, chapter.Ordinal)
            : Task.FromResult<Chapter?>(null);

        await Task.WhenAll(glossaryTask, prevChapterTask);
        var allGlossary = glossaryTask.Result;

        // ตั้งสถานะเป็นกำลังแปล
        chapter.Status = ChapterStatus.Translating;
        await _repository.UpdateChapterAsync(chapter);

        string? previousSourceContext = null;
        string? previousTranslationContext = null;

        // เชื่อมโยงบริบทข้ามตอน (Cross-Chapter Continuity): ถ้าชิ้นแรกยังไม่มีบริบท ดึงตอนก่อนหน้าที่แปลแล้วมาต่อทันที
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
        try
        {
            if (useTwoPassPolish)
            {
                await RunTwoPassPolishAsync(
                    story,
                    chapter,
                    chunks,
                    allGlossary,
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

                    // ถ้าชิ้นนี้แปลเสร็จแล้ว ให้ใช้เป็น context แล้วข้ามไปยังชิ้นถัดไป (Resume)
                    if (chunk.IsCompleted && !string.IsNullOrWhiteSpace(chunk.TranslatedText))
                    {
                        previousSourceContext = GetLastParagraphs(chunk.SourceText, _settings.ContextParagraphCount);
                        previousTranslationContext = GetLastParagraphs(chunk.TranslatedText, _settings.ContextParagraphCount);
                        continue;
                    }

                    // Look-Ahead Context: ดึงย่อหน้าแรกของชิ้นถัดไปเพื่อช่วยคาดเดาผู้พูด/ทิศทางฉาก
                    string? nextSourceContext = null;
                    if (_settings.EnableLookAheadContext && _settings.ContextParagraphCount > 0 && i + 1 < chunks.Count)
                    {
                        nextSourceContext = GetFirstParagraphs(chunks[i + 1].SourceText, Math.Min(2, _settings.ContextParagraphCount));
                    }

                    // ชิ้นนี้ต้องแปล (รองรับ auto-split อัตโนมัติสูงสุด 2 ระดับหากชน finish_reason: length)
                    var (translatedChunk, chunkHasWarning, chunkWarningMessage) = await TranslateSegmentWithAutoSplitAsync(
                        story,
                        chunk.SourceText,
                        allGlossary,
                        previousSourceContext,
                        previousTranslationContext,
                        nextSourceContext,
                        chunkIndex: i,
                        chunks,
                        chapter,
                        preserveExistingTranslation,
                        appendedParts,
                        progress,
                        cancellationToken);

                    chunk.HasWarning = chunkHasWarning;
                    chunk.WarningMessage = chunkWarningMessage;

                    // รอการบันทึก chunk ก่อนหน้า (ถ้ายังทำงานอยู่) เพื่อไม่ให้เขียน SQLite ซ้อนกัน
                    if (pendingSaveTask != null)
                    {
                        await pendingSaveTask;
                        pendingSaveTask = null;
                    }

                    chunk.TranslatedText = translatedChunk;
                    chunk.IsCompleted = true;

                    // ประกอบคำแปลรวมล่าสุดของทั้งตอน (คงคำแปลที่ผู้ใช้แก้เองไว้เมื่อ resume)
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

                    // บันทึก chunk + chapter ใน transaction เดียวแบบ overlap ระหว่างเริ่มส่ง HTTP chunk ถัดไป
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

                    // เตรียม context สำหรับชิ้นถัดไป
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
        finally
        {
            if (pendingSaveTask != null)
            {
                await pendingSaveTask;
            }
        }

        // กรณีชิ้นท้ายถูกข้ามจาก Resume ให้บันทึกสถานะเสร็จสิ้น
        if (chapter.Status != ChapterStatus.Translated)
        {
            chapter.Status = ChapterStatus.Translated;
            await _repository.UpdateChapterAsync(chapter);
        }
        return true;
    }

    /// <summary>
    /// แปลซ้ำเฉพาะย่อหน้าที่ผู้ใช้เลือก (ผ่าน Validation + Retry + Look-Ahead + Polish พร้อมบริบท)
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
        var matchedGlossary = GlossaryService.FindMatchingEntries(selectedSourceParagraph, allGlossary);

        int maxAttempts = 1 + Math.Clamp(_settings.MaxRetryAttempts, 0, 5);
        string? retryHint = null;
        string draft = string.Empty;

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
                _settings.PovMode);

            var sb = new StringBuilder();
            await foreach (var delta in _llmClient.StreamChatAsync(messages, attemptTemp, null, _settings.ReasoningEffort, cancellationToken))
            {
                sb.Append(delta);
            }

            var validation = OutputValidator.Validate(
                selectedSourceParagraph,
                sb.ToString(),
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

            retryHint = validation.RetryHint;
            if (attempt >= maxAttempts)
            {
                draft = validation.CleanedText;
            }
        }

        if (_settings.EnablePolishMode && !string.IsNullOrWhiteSpace(draft))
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
                _settings.PovMode);

            try
            {
                var polishSb = new StringBuilder();
                await foreach (var delta in _llmClient.StreamChatAsync(polishMessages, _settings.Temperature, polishModel, _settings.PolishReasoningEffort, cancellationToken))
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
        bool hasContentDelta = false;

        LlmClient? concreteClient = _llmClient as LlmClient;
        Action<int>? prevReasoningHandler = concreteClient?.OnReasoningProgress;
        if (concreteClient != null)
        {
            concreteClient.OnReasoningProgress = thinkingCount =>
            {
                prevReasoningHandler?.Invoke(thinkingCount);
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
        }

        try
        {
            await foreach (var delta in _llmClient.StreamChatAsync(messages, temperature, modelOverride, reasoningEffortOverride, cancellationToken))
            {
                if (!string.IsNullOrEmpty(delta))
                {
                    hasContentDelta = true;
                }
                chunkSb.Append(delta);
                bool hasNewline = false;
                for (int j = 0; j < delta.Length; j++)
                {
                    char c = delta[j];
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n')
                    {
                        inWord = false;
                        if (c == '\n') hasNewline = true;
                    }
                    else if (!inWord)
                    {
                        inWord = true;
                        wordCount++;
                    }
                }

                long now = Environment.TickCount64;
                if (now - lastReportTick >= 80 || hasNewline)
                {
                    lastReportTick = now;
                    string currentText = isWordByWord ? chunkSb.ToString() : string.Empty;
                    string liveCombined = isWordByWord
                        ? (preserveExistingTranslation
                            ? (currentText.Length == 0
                                ? chapter.TranslatedText
                                : string.Join("\n\n", appendedParts.Concat(new[] { OutputValidator.CleanPreamble(currentText, _settings.StripThinkTags, _settings.CustomStripPrefixes) })))
                            : BuildCombinedTextSoFar(chunks, chunkIndex, currentText, _settings.StripThinkTags, _settings.CustomStripPrefixes))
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
        }
        finally
        {
            if (concreteClient != null)
            {
                concreteClient.OnReasoningProgress = prevReasoningHandler;
            }
        }

        return chunkSb.ToString();
    }

    private async Task RunTwoPassPolishAsync(
        Story story,
        Chapter chapter,
        List<ChapterChunk> chunks,
        List<GlossaryEntry> allGlossary,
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

        try
        {
            // Pass 1: แปลร่างทุกส่วนให้จบเร็วก่อนด้วย ReasoningEffort (ลดเวลาจอรอ + ลดการสลับโมเดล)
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

                var (draftText, draftWarn, draftWarnMsg) = await TranslateSegmentWithAutoSplitAsync(
                    story,
                    chunk.SourceText,
                    allGlossary,
                    previousSourceContext,
                    previousTranslationContext,
                    nextSourceContext,
                    chunkIndex: i,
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

            // Pass 2: เกลาคำต่อเนื่องรวดเดียวด้วย PolishReasoningEffort (ผู้ใช้มีร่างอ่านเต็มตอนแล้ว)
            int firstDraftIdx = draftedItems[0].ChunkIndex;
            string? polishPrevTrans = firstDraftIdx > 0
                ? GetLastParagraphs(chunks[firstDraftIdx - 1].TranslatedText, _settings.ContextParagraphCount)
                : initialPreviousTranslationContext;

            foreach (var (chunkIdx, slotIdx) in draftedItems)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunk = chunks[chunkIdx];
                var matchedGlossary = GlossaryService.FindMatchingEntries(chunk.SourceText, allGlossary);
                List<string> streamAppended = preserveExistingTranslation && slotIdx >= 0
                    ? appendedParts.Take(slotIdx).ToList()
                    : appendedParts;

                var polishRes = await PolishSegmentAsync(
                    story,
                    chunk.SourceText,
                    chunk.TranslatedText,
                    matchedGlossary,
                    polishPrevTrans,
                    chunkIdx,
                    chunks,
                    chapter,
                    preserveExistingTranslation,
                    streamAppended,
                    progress,
                    cancellationToken);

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

                polishPrevTrans = GetLastParagraphs(chunk.TranslatedText, _settings.ContextParagraphCount);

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
        finally
        {
            if (pendingSaveTask != null)
            {
                await pendingSaveTask;
            }
        }
    }

    private async Task<(string TranslatedText, bool HasWarning, string WarningMessage)> TranslateSegmentWithAutoSplitAsync(
        Story story,
        string sourceText,
        List<GlossaryEntry> allGlossary,
        string? previousSourceContext,
        string? previousTranslationContext,
        string? nextSourceContext,
        int chunkIndex,
        List<ChapterChunk> chunks,
        Chapter chapter,
        bool preserveExistingTranslation,
        List<string> appendedParts,
        IProgress<TranslationProgressInfo> progress,
        CancellationToken cancellationToken,
        int splitDepth = 0,
        bool skipPolishPass = false)
    {
        var matchedGlossary = GlossaryService.FindMatchingEntries(sourceText, allGlossary);
        string translatedChunk = string.Empty;
        bool hasWarning = false;
        string warningMessage = string.Empty;
        string? retryHint = null;
        bool validated = false;
        int maxAttempts = 1 + Math.Clamp(_settings.MaxRetryAttempts, 0, 5);
        int attempt = 0;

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
                _settings.PovMode);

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
                    allGlossary,
                    previousSourceContext,
                    previousTranslationContext,
                    midLookAhead,
                    chunkIndex,
                    chunks,
                    chapter,
                    preserveExistingTranslation,
                    appendedParts,
                    progress,
                    cancellationToken,
                    splitDepth + 1,
                    skipPolishPass);

                string midPrevSource = GetLastParagraphs(firstHalf, _settings.ContextParagraphCount);
                string midPrevTrans = GetLastParagraphs(firstRes.TranslatedText, _settings.ContextParagraphCount);

                var secondRes = await TranslateSegmentWithAutoSplitAsync(
                    story,
                    secondHalf,
                    allGlossary,
                    midPrevSource,
                    midPrevTrans,
                    nextSourceContext,
                    chunkIndex,
                    chunks,
                    chapter,
                    preserveExistingTranslation,
                    appendedParts,
                    progress,
                    cancellationToken,
                    splitDepth + 1,
                    skipPolishPass);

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
                retryHint = validation.RetryHint;
                if (attempt >= maxAttempts)
                {
                    // ถ้าลองครบตามจำนวนครั้งแล้วยังไม่ผ่าน ให้ใช้ข้อความที่ Cleaned แล้ว เพื่อไม่ให้สะดุด
                    translatedChunk = validation.CleanedText;
                    hasWarning = true;
                    warningMessage = $"ตรวจพบข้อผิดพลาดหลังลองแปล {maxAttempts} ครั้ง: {validation.RetryHint}";
                }
            }
        }

        if (!skipPolishPass && _settings.EnablePolishMode && !string.IsNullOrWhiteSpace(translatedChunk))
        {
            var polishRes = await PolishSegmentAsync(
                story,
                sourceText,
                translatedChunk,
                matchedGlossary,
                previousTranslationContext,
                chunkIndex,
                chunks,
                chapter,
                preserveExistingTranslation,
                appendedParts,
                progress,
                cancellationToken);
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
        List<GlossaryEntry> matchedGlossary,
        string? previousTranslationContext,
        int chunkIndex,
        List<ChapterChunk> chunks,
        Chapter chapter,
        bool preserveExistingTranslation,
        List<string> appendedParts,
        IProgress<TranslationProgressInfo> progress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(draftTranslation))
        {
            return (false, draftTranslation, false, string.Empty);
        }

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
            _settings.PovMode);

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
        catch (InvalidOperationException ex) when (LlmClient.IsLengthTruncationException(ex))
        {
            // Preserve valid first-pass draft if polish pass exceeds max_tokens
        }

        return (false, draftTranslation, false, string.Empty);
    }

    private static bool TrySplitInHalf(string text, out string firstHalf, out string secondHalf)
    {
        firstHalf = string.Empty;
        secondHalf = string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return false;

        string normalized = text.Replace("\r\n", "\n").Replace("\r", "\n").Trim();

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
            firstHalf = string.Join(" ", sentencePieces.Take(splitIdx));
            secondHalf = string.Join(" ", sentencePieces.Skip(splitIdx));
            return !string.IsNullOrWhiteSpace(firstHalf) && !string.IsNullOrWhiteSpace(secondHalf);
        }

        if (normalized.Length >= 40)
        {
            int mid = normalized.Length / 2;
            int bestSpace = -1;
            for (int offset = 0; offset < mid; offset++)
            {
                if (mid + offset < normalized.Length && char.IsWhiteSpace(normalized[mid + offset]))
                {
                    bestSpace = mid + offset;
                    break;
                }
                if (mid - offset > 0 && char.IsWhiteSpace(normalized[mid - offset]))
                {
                    bestSpace = mid - offset;
                    break;
                }
            }
            if (bestSpace > 0)
            {
                firstHalf = normalized.Substring(0, bestSpace).Trim();
                secondHalf = normalized.Substring(bestSpace + 1).Trim();
                return !string.IsNullOrWhiteSpace(firstHalf) && !string.IsNullOrWhiteSpace(secondHalf);
            }
        }

        return false;
    }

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
        var pList = text.Replace("\r\n", "\n").Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries);
        var take = pList.TakeLast(count);
        return string.Join("\n\n", take);
    }

    private static string GetFirstParagraphs(string text, int count)
    {
        if (string.IsNullOrWhiteSpace(text) || count <= 0) return string.Empty;
        var pList = text.Replace("\r\n", "\n").Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries);
        var take = pList.Take(count);
        return string.Join("\n\n", take);
    }

    private static string BuildCombinedTextSoFar(
        List<ChapterChunk> chunks,
        int currentIndex,
        string currentStreamingText,
        bool stripThinkTags,
        string? customStripPrefixes)
    {
        var parts = new List<string>();
        for (int i = 0; i < chunks.Count; i++)
        {
            if (i < currentIndex)
            {
                if (!string.IsNullOrEmpty(chunks[i].TranslatedText))
                    parts.Add(chunks[i].TranslatedText);
            }
            else if (i == currentIndex)
            {
                if (!string.IsNullOrEmpty(currentStreamingText))
                    parts.Add(OutputValidator.CleanPreamble(currentStreamingText, stripThinkTags, customStripPrefixes));
            }
        }
        return string.Join("\n\n", parts);
    }
}
