# Translation & AI Audit (v7.13)

> **Scope:** Bugs, reliability holes, parallel execution edge cases, and AI translation quality issues in `LlmClient`, `TranslationPipeline`, `Chunker`, `OutputValidator`, `GlossaryExtractor`, `NovelDatabase`, and `MainViewModel` (verified at `578f16f` / v7.13).

---

## Summary Table

| Priority | # | Area | File | Core Issue |
|---|---|---|---|---|
| **Must Fix** | **1** | Mid-Stream Idle Timeout | `src/NovelTranslator.Core/Llm/LlmClient.cs` | `RequestTimeoutSeconds` only guards `ResponseHeadersRead`; `reader.ReadLineAsync` has no timeout and hangs forever if an API stalls mid-stream |
| **Must Fix** | **2** | In-Stream SSE Errors & Truncation | `src/NovelTranslator.Core/Llm/LlmClient.cs` | Swallows `{"error": ...}` sent inside HTTP 200 SSE streams (OpenRouter/proxies), ignores `finish_reason: "length"` truncation, and throws on metadata chunks missing `"delta"` |
| **Must Fix** | **3** | Transient 5xx / 408 Retry | `src/NovelTranslator.Core/Llm/LlmClient.cs` | Transient retry only handles `429/503`; a single `500/502/504/408/529` glitch aborts an entire multi-chapter batch |
| **Must Fix** | **4** | `IsCompleted` Whitespace Mismatch | `src/NovelTranslator.Core/Translation/TranslationPipeline.cs` | `completedCount` uses `!IsNullOrEmpty` while skip-chunk uses `!IsNullOrWhiteSpace`; whitespace-only chunks get retranslated and skew completion counts |
| **Must Fix** | **5** | Parallel + `WordByWord` & Progress Bar | `src/NovelTranslator.Core/Translation/TranslationPipeline.cs` / `MainViewModel.cs` | Parallel Chunks broke `WordByWord` live streaming, skewed the progress bar via cumulative `totalStreamedWords`, and lost intra-chapter `previousTranslationContext` — resolved by switching to **Parallel Chapters** (keeping every chapter 100% sequential internally) and adding SQLite `PRAGMA busy_timeout = 5000;` in `NovelDatabase.CreateConnection()` |
| **Should Fix** | **6** | Repetition Loop & Retry Temperature | `src/NovelTranslator.Core/Translation/OutputValidator.cs` / `TranslationPipeline.cs` | No detector for AI repetition loops (same sentence repeated 5–20x), and retries reuse identical `temperature` (often reproducing the exact same bad output) |
| **Should Fix** | **7** | Single-`\n` & CJK Chunker | `src/NovelTranslator.Core/Translation/Chunker.cs` | Single-newline novels lose paragraph breaks when split by sentences, and CJK (Chinese/Japanese) chapters without spaces undercount words and overflow a single chunk |
| **Should Fix** | **8** | Manual vs Background Glossary Race | `src/NovelTranslator.App/ViewModels/MainViewModel.cs` | Manual `ScanNewTermsAsync` does not cancel an in-flight background Auto-Glossary scan |
| **Should Fix** | **9** | GlossaryExtractor Thai Truncation | `src/NovelTranslator.Core/Glossary/GlossaryExtractor.cs` | Word-based truncation cuts English source far earlier than spaceless Thai translation, wasting tokens and misaligning term extraction |
| **Nice to Have** | **10** | Local Polish Two-Pass Batching | `src/NovelTranslator.Core/Translation/TranslationPipeline.cs` | With `EnablePolishMode` and a separate `PolishModelName` on local Ollama/LM Studio, interleaving per chunk swaps VRAM models `2 × N` times instead of `2` times |
| **Nice to Have** | **11** | TargetLang-Aware English Ratio Check | `src/NovelTranslator.Core/Translation/OutputValidator.cs` | `MaxEnglishRatioPercent` always runs even when `Story.TargetLang` is English |

---

## 🔴 Must Fix

### 1. Mid-Stream Read Hang (No Per-Read Idle Timeout)
- **Location:** [LlmClient.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs#L240-L244), [LlmClient.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs#L356-L360)
- **Problem:** `SendChatRequestAsync` applies `RequestTimeoutSeconds` only until response headers arrive (`HttpCompletionOption.ResponseHeadersRead`). Once `200 OK` arrives, `reader.ReadLineAsync(cancellationToken)` has no timeout — if a cloud provider stalls half-way through a chunk without closing the socket, translation hangs indefinitely until the user clicks Stop.
- **Fix:** Apply a per-line idle timeout (bounded by `RequestTimeoutSeconds`) around `reader.ReadLineAsync`, throwing a clear stream timeout exception if no line/token arrives within the window.

### 2. Swallowed In-Stream SSE Errors, Ignored `finish_reason: "length"`, and Missing-`delta` Exceptions
- **Location:** [LlmClient.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs#L258-L275)
- **Problem:**
  1. Cloud proxies (OpenRouter, Gemini gateways, DeepSeek) frequently return `HTTP 200 OK` and then emit `data: {"error": {"message": "..."}}` inside the SSE stream. Current code ignores it, producing an empty translation instead of surfacing the real error.
  2. `choices[0].finish_reason == "length"` is ignored — a translation cut off mid-sentence by `max_tokens` passes `OutputValidator` and gets saved as `IsCompleted = true`.
  3. `choices[0].GetProperty("delta")` throws `KeyNotFoundException` (caught and ignored) on metadata/usage chunks that omit `"delta"`.
- **Fix:**
  1. Parse JSON in a dedicated `try/catch (JsonException)` so intentional errors are never swallowed.
  2. Check `doc.RootElement.TryGetProperty("error", out var errorProp)` and throw an exception containing the error message.
  3. Use `choices[0].TryGetProperty("delta", out var delta)` and `TryGetProperty("content", out var contentProp)`.
  4. Inspect `choices[0].TryGetProperty("finish_reason", out var frProp)` — if `"length"`, throw a clear truncation error so cut-off chunks aren't silently accepted as complete.

### 3. Transient Retry Only Covers `429` and `503`
- **Location:** [LlmClient.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs#L296-L297)
- **Problem:** Cloud providers routinely return transient `408`, `500`, `502`, `504`, or `529` under load (especially in parallel mode or multi-chapter batches). Currently any single `502/504` aborts the entire translation queue.
- **Fix:** Expand transient status check to `408, 429, 500, 502, 503, 504, 529`.

### 4. `IsCompleted` Check Inconsistency (`IsNullOrEmpty` vs `IsNullOrWhiteSpace`)
- **Location:** [TranslationPipeline.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/TranslationPipeline.cs#L62-L72), [L154](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/TranslationPipeline.cs#L154)
- **Problem:** `isPureAppend`, `completedCount`, and `isContiguousPrefix` check `!string.IsNullOrEmpty(c.TranslatedText)`, whereas the chunk-skip check uses `!string.IsNullOrWhiteSpace(chunk.TranslatedText)`. A whitespace-only chunk is counted as already completed yet still scheduled for translation.
- **Fix:** Use `!string.IsNullOrWhiteSpace(c.TranslatedText)` consistently across all completion checks.

### 5. Parallel Chunks Breaks `WordByWord` Streaming & Skewed Progress Bar → Switch to Parallel Chapters
- **Location:** [TranslationPipeline.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/TranslationPipeline.cs#L520-L798), [NovelDatabase.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Data/NovelDatabase.cs#L26-L31), [MainViewModel.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/MainViewModel.cs#L1057-L1301)
- **Problem:**
  1. `TranslateChunksParallelAsync` never emitted `CombinedTranslatedTextSoFar` during streaming, breaking `WordByWord` live display.
  2. Cumulative `totalStreamedWords` across workers skewed `MainViewModel`'s per-chunk progress calculation to 95% immediately after chunk 1.
  3. Concurrent chunks in the same chapter lost intra-chapter `previousTranslationContext` for chunks running in parallel.
- **Fix:**
  1. Switch parallel execution to **Parallel Chapters** (`MaxParallelChapters` in `AppSettings`, 1..8, default 1) in `MainViewModel.TranslateBatchChaptersAsync`, keeping each chapter's chunks 100% sequential inside `TranslationPipeline` (preserving full Thai context, `WordByWord` streaming, and clean per-chapter progress).
  2. Keep `SelectedChapter` on the initial chapter without hijacking user selection; stream live updates whenever viewing any active translating chapter; run `AutoExtractAndSaveGlossaryAsync` per worker right after its chapter completes; fail-fast on fatal error while persisting completed chunks of sibling chapters.
  3. Add `PRAGMA busy_timeout = 5000;` in `NovelDatabase.CreateConnection()` so concurrent chapter/glossary SQLite writes never collide with `database is locked`.

---

## 🟡 Should Fix (Deferred until after Must Fix)

### 6. AI Repetition Loop Detection & Retry Temperature Nudge
- **Location:** [OutputValidator.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/OutputValidator.cs#L120-L216), [TranslationPipeline.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/TranslationPipeline.cs#L176-L235)
- **Problem:** Degenerate repetition loops (same sentence/line repeated 4+ times) pass length checks, and validation retries reuse the exact same low `temperature`, often reproducing the same failure.
- **Fix:** Detect repeated sentences/lines (length ≥ 15 chars repeated ≥ 4 times consecutively) and bump retry temperature by `+0.15` (capped at `0.8`).

### 7. Single-Newline Novels & CJK Word Counting in Chunker
- **Location:** [Chunker.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/Chunker.cs#L10-L60)
- **Problem:** Single-`\n` web novels collapse into one giant paragraph and lose line breaks during sentence splitting; CJK text without spaces grossly undercounts words and overflows a single chunk.
- **Fix:** Split oversized paragraphs on `\n` before falling back to sentence splitting, and estimate CJK/Thai character runs (~2.5 chars/word).

### 8. Manual vs Background Glossary Scan Race
- **Location:** [MainViewModel.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/MainViewModel.cs#L2486)
- **Problem:** Manual `ScanNewTermsAsync` does not cancel an in-flight background Auto-Glossary scan, risking duplicate extractions.
- **Fix:** Call `CancelBackgroundGlossaryScan()` at the start of `ScanNewTermsAsync`.

### 9. GlossaryExtractor Thai Truncation Misalignment
- **Location:** [GlossaryExtractor.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Glossary/GlossaryExtractor.cs#L94-L99)
- **Problem:** Truncating spaceless Thai by whitespace-word count sends far more of the Thai chapter than the truncated English source.
- **Fix:** Truncate translated text proportionally (matching paragraph count or character ratio of the truncated source).

---

## 🟢 Nice to Have (Deferred)

### 10. Two-Pass Local Polish Mode to Avoid VRAM Model Thrashing
- **Location:** [TranslationPipeline.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/TranslationPipeline.cs#L237-L284)
- **Problem:** On Ollama/LM Studio with a separate `PolishModelName`, interleaving draft + polish per chunk forces `2 × N` VRAM model swaps per chapter.
- **Fix:** On local backends when `PolishModelName` differs from `ModelName`, run all draft chunks first, then all polish chunks (2 model loads total).

### 11. Skip English Ratio Check When `TargetLang` Is English
- **Location:** [OutputValidator.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/OutputValidator.cs#L182-L199)
- **Problem:** `MaxEnglishRatioPercent` still flags valid translations when translating into English.
- **Fix:** Pass `story.TargetLang` and skip Latin-ratio rejection when target language is English.
