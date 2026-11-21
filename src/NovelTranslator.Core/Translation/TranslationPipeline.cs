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
        bool preserveExistingTranslation = !forceRetranslate && (!needsResplit || isPureAppend) && completedCount > 0 && isContiguousPrefix && !string.IsNullOrWhiteSpace(chapter.TranslatedText);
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

        var allGlossary = await _repository.GetGlossaryByStoryAsync(story.Id);

        // ตั้งสถานะเป็นกำลังแปล
        chapter.Status = ChapterStatus.Translating;
        await _repository.UpdateChapterAsync(chapter);

        string? previousSourceContext = null;
        string? previousTranslationContext = null;

        // เชื่อมโยงบริบทข้ามตอน (Cross-Chapter Continuity): ถ้าชิ้นแรกยังไม่มีบริบท ดึงตอนก่อนหน้าที่แปลแล้วมาต่อทันที
        if (_settings.EnableCrossChapterContext && _settings.ContextParagraphCount > 0)
        {
            var prevChapter = await _repository.GetPreviousTranslatedChapterAsync(story.Id, chapter.Ordinal);
            if (prevChapter != null && !string.IsNullOrWhiteSpace(prevChapter.OriginalText) && !string.IsNullOrWhiteSpace(prevChapter.TranslatedText))
            {
                previousSourceContext = GetLastParagraphs(prevChapter.OriginalText, _settings.ContextParagraphCount);
                previousTranslationContext = GetLastParagraphs(prevChapter.TranslatedText, _settings.ContextParagraphCount);
            }
        }

        Task? pendingSaveTask = null;
        try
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

                // ชิ้นนี้ต้องแปล
                var matchedGlossary = GlossaryService.FindMatchingEntries(chunk.SourceText, allGlossary);
                string translatedChunk = string.Empty;
                string? retryHint = null;
                bool validated = false;
                int maxAttempts = 1 + Math.Clamp(_settings.MaxRetryAttempts, 0, 5);
                int attempt = 0;

                while (attempt < maxAttempts && !validated)
                {
                    attempt++;
                    var messages = PromptBuilder.BuildMessages(
                        story,
                        chunk.SourceText,
                        matchedGlossary,
                        previousSourceContext,
                        previousTranslationContext,
                        retryHint,
                        _settings.CustomSystemPrompt,
                        nextSourceContext,
                        _settings.PovMode);

                    progress.Report(new TranslationProgressInfo
                    {
                        CurrentChunkIndex = i + 1,
                        TotalChunks = chunks.Count,
                        StatusMessage = $"กำลังแปลส่วนที่ {i + 1}/{chunks.Count} (รอบที่ {attempt})..."
                    });

                    string rawResult = await StreamChunkWithProgressAsync(
                        messages,
                        modelOverride: null,
                        statusPrefix: $"กำลังแปลส่วนที่ {i + 1}/{chunks.Count}",
                        chunks,
                        chunkIndex: i,
                        chapter,
                        preserveExistingTranslation,
                        appendedParts,
                        progress,
                        cancellationToken);

                    var validation = OutputValidator.Validate(
                        chunk.SourceText,
                        rawResult,
                        matchedGlossary,
                        _settings.StripThinkTags,
                        _settings.MaxEnglishRatioPercent,
                        _settings.CustomStripPrefixes);

                    if (validation.IsValid)
                    {
                        translatedChunk = validation.CleanedText;
                        chunk.HasWarning = validation.HasParagraphMismatchWarning;
                        chunk.WarningMessage = validation.RetryHint ?? string.Empty;
                        validated = true;
                    }
                    else
                    {
                        retryHint = validation.RetryHint;
                        if (attempt >= maxAttempts)
                        {
                            // ถ้าลองครบตามจำนวนครั้งแล้วยังไม่ผ่าน ให้ใช้ข้อความที่ Cleaned แล้ว เพื่อไม่ให้สะดุด
                            translatedChunk = validation.CleanedText;
                            chunk.HasWarning = true;
                            chunk.WarningMessage = $"ตรวจพบข้อผิดพลาดหลังลองแปล {maxAttempts} ครั้ง: {validation.RetryHint}";
                        }
                    }
                }

                if (_settings.EnablePolishMode && !string.IsNullOrWhiteSpace(translatedChunk))
                {
                    string? polishModel = string.IsNullOrWhiteSpace(_settings.PolishModelName)
                        ? null
                        : _settings.PolishModelName.Trim();

                    var polishMessages = PromptBuilder.BuildPolishMessages(
                        story,
                        chunk.SourceText,
                        translatedChunk,
                        matchedGlossary,
                        previousTranslationContext,
                        _settings.CustomPolishSystemPrompt,
                        _settings.PovMode);

                    progress.Report(new TranslationProgressInfo
                    {
                        CurrentChunkIndex = i + 1,
                        TotalChunks = chunks.Count,
                        StatusMessage = $"กำลังเกลาคำส่วนที่ {i + 1}/{chunks.Count}..."
                    });

                    string rawPolished = await StreamChunkWithProgressAsync(
                        polishMessages,
                        modelOverride: polishModel,
                        statusPrefix: $"กำลังเกลาคำส่วนที่ {i + 1}/{chunks.Count}",
                        chunks,
                        chunkIndex: i,
                        chapter,
                        preserveExistingTranslation,
                        appendedParts,
                        progress,
                        cancellationToken);

                    var polishValidation = OutputValidator.Validate(
                        chunk.SourceText,
                        rawPolished,
                        matchedGlossary,
                        _settings.StripThinkTags,
                        _settings.MaxEnglishRatioPercent,
                        _settings.CustomStripPrefixes);
                    if (polishValidation.IsValid)
                    {
                        translatedChunk = polishValidation.CleanedText;
                        chunk.HasWarning = polishValidation.HasParagraphMismatchWarning;
                        chunk.WarningMessage = polishValidation.RetryHint ?? string.Empty;
                    }
                }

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
    /// แปลซ้ำเฉพาะย่อหน้าที่ผู้ใช้เลือก
    /// </summary>
    public async Task<string> RetranslateParagraphAsync(
        Story story,
        string selectedSourceParagraph,
        string? surroundingSourceContext,
        CancellationToken cancellationToken = default,
        string? surroundingTranslationContext = null)
    {
        var allGlossary = await _repository.GetGlossaryByStoryAsync(story.Id);
        var matchedGlossary = GlossaryService.FindMatchingEntries(selectedSourceParagraph, allGlossary);

        var messages = PromptBuilder.BuildMessages(
            story,
            selectedSourceParagraph,
            matchedGlossary,
            surroundingSourceContext,
            surroundingTranslationContext,
            null,
            _settings.CustomSystemPrompt,
            null,
            _settings.PovMode);

        var sb = new StringBuilder();
        await foreach (var delta in _llmClient.StreamChatAsync(messages, _settings.Temperature, cancellationToken))
        {
            sb.Append(delta);
        }

        string draft = OutputValidator.CleanPreamble(sb.ToString(), _settings.StripThinkTags, _settings.CustomStripPrefixes);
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
                null,
                _settings.CustomPolishSystemPrompt,
                _settings.PovMode);

            var polishSb = new StringBuilder();
            await foreach (var delta in _llmClient.StreamChatAsync(polishMessages, _settings.Temperature, polishModel, cancellationToken))
            {
                polishSb.Append(delta);
            }

            string polished = OutputValidator.CleanPreamble(polishSb.ToString(), _settings.StripThinkTags, _settings.CustomStripPrefixes);
            if (!string.IsNullOrWhiteSpace(polished))
            {
                return polished;
            }
        }

        return draft;
    }

    private async Task<string> StreamChunkWithProgressAsync(
        List<ChatMessage> messages,
        string? modelOverride,
        string statusPrefix,
        List<ChapterChunk> chunks,
        int chunkIndex,
        Chapter chapter,
        bool preserveExistingTranslation,
        List<string> appendedParts,
        IProgress<TranslationProgressInfo> progress,
        CancellationToken cancellationToken)
    {
        var chunkSb = new StringBuilder();
        long lastReportTick = Environment.TickCount64 - 80;
        bool isWordByWord = _settings.TranslationAppearance == TranslationAppearanceMode.WordByWord;
        int wordCount = 0;
        bool inWord = false;

        await foreach (var delta in _llmClient.StreamChatAsync(messages, _settings.Temperature, modelOverride, cancellationToken))
        {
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

        return chunkSb.ToString();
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
