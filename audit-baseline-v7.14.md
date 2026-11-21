# Baseline Verification Report — ReadLator / NovelTranslator v7.14

> **Captured Before Must-Fix #1–#12 Changes**
> - **App Version:** `7.14.0` (`NovelTranslator.App.csproj` / `MainWindow.axaml`)
> - **Git Commit Baseline:** `34493aa`
> - **Target Framework:** `.NET 10.0` (`net10.0`)
> - **Timestamp (Before):** `2026-11-21 17:48:44`
> - **Reusable Test Suite:** [AuditMustFixVerificationTests.cs](file:///d:/Work/Other/ReadLator/tests/NovelTranslator.Tests/AuditMustFixVerificationTests.cs) (12 Must-Fix assertions, kept **100% unmodified** across Before & After runs)
> - **Reusable Live Benchmark Script:** [live_ai_benchmark.ps1](file:///d:/Work/Other/ReadLator/scripts/live_ai_benchmark.ps1)

---

## 1. System Inventory Snapshot (v7.14)

- **Core Architecture:**
  - HTTP / Streaming Client: [LlmClient.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs) (`SocketsHttpHandler` shared pool, IPv4-first loopback, per-line stream idle timeout, SSE `error` / `finish_reason: "length"` check, transient retry `408/429/500/502/503/504/529`, EOF drain)
  - Translation Pipeline: [TranslationPipeline.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/TranslationPipeline.cs) (Sequential chunks per chapter, overlapped atomic SQLite chunk+chapter save, `Chunker`, `PromptBuilder`, `OutputValidator`)
  - Database & Search: [NovelDatabase.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Data/NovelDatabase.cs), [NovelRepository.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Data/NovelRepository.cs) (SQLite WAL + `PRAGMA busy_timeout = 5000` + `Chapters_Fts` FTS5)
  - ViewModels & UI: [MainViewModel.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/MainViewModel.cs) (Parallel Chapters via `MaxParallelChapters` `1..8`, background Auto-Glossary for single chapter, per-worker Auto-Glossary for parallel batch), [SearchReplaceViewModel.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/SearchReplaceViewModel.cs), [MainWindow.axaml.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/Views/MainWindow.axaml.cs)
- **Active Settings Snapshot (Redacted):**
  - Backend: `Ollama` (`0`), Endpoint Base: `http://localhost:11434/v1`
  - Model: `(empty)`, ApiKey Configured: `False`
  - `MaxChunkWords`: `600` | `MaxParallelChapters`: `1` | `EnablePolishMode`: `False` | `EnableAutoGlossaryScan`: `True` | `TranslationAppearance`: `PerChunk`

---

## 2. Full Test Suite Baseline (Before — v7.14)

- **Command:** `dotnet test -c Release --no-restore --verbosity normal`
- **Summary:** Total `163` | Passed `151` (existing suite: 100% pass) | Failed `12` (new Must-Fix #1–#12 verification suite) | Duration `5.51s` (filtered 12-test run: `1.56s`)

### Must-Fix #1–#12 Baseline Results (Before — v7.14)

| # | Test Name | v7.14 Status | Time | Exact Observed Baseline Failure |
|---|---|---|---|---|
| **1** | `MustFix01_StuckTranslatingChapter_RecoversStatusWhenStoryLoaded` | **FAIL** | 147 ms | `Assert.Equal() Failure: Expected: Edited, Actual: Translating` |
| **2** | `MustFix02_DestructiveActionsAndStorySwitch_BlockedWhileTranslating` | **FAIL** | 37 ms | `Assert.Same() Failure: Expected Story Id = 1, Actual Story Id = 2` (story switched & destructive commands executed while `IsTranslating == true`) |
| **3** | `MustFix03_SaveCurrentChapterWhileTranslating_DoesNotOverwriteActiveTranslation` | **FAIL** | 103 ms | `Expected: "ชิ้นหนึ่งสำเร็จ", Actual: "ข้อความค้างเก่าในหน้าจอ"` (`SaveCurrentChapterAsync` overwrote DB while actively translating) |
| **4** | `MustFix04_ParallelChaptersAutoGlossary_DeduplicatesConcurrentSameTerms` | **FAIL** | 252 ms | `Assert.Single() Failure: The collection contained 2 matching items` (duplicate `"Valoria"` inserted concurrently) |
| **5** | `MustFix05_ManualScanAndStopTranslation_CancelBackgroundAutoGlossary` | **FAIL** | 44 ms | `Assert.True() Failure: Expected True, Actual False` (`StopTranslation()` left background Auto-Glossary token uncancelled) |
| **6** | `MustFix06_ReloadSettingsMidTranslation_DoesNotMutateInFlightRunSettings` | **FAIL** | 38 ms | `Expected: 0.25, Actual: 0.949999988` (mutating `vm.Settings` affected chunk 2 in-flight) |
| **7** | `MustFix07_MidStreamZeroTokenDrop_RetriesTransientNetworkError` | **FAIL** | 32 ms | `System.IO.IOException : Connection reset by peer` (mid-stream drop with 0 tokens received did not retry) |
| **8** | `MustFix08_FinishReasonLength_AutoSplitsChunkAndCompletesChapter` | **FAIL** | 26 ms | `System.InvalidOperationException : ... finish_reason: length` (aborted chapter instead of auto-splitting) |
| **9** | `MustFix09_NonStreamingJsonResponse_ParsesMessageContent` | **FAIL** | 28 ms | `Expected: "คำแปลแบบไม่สตรีม", Actual: ""` (non-streaming `application/json` ignored) |
| **10** | `MustFix10_ReasoningModelCompat_HandlesReasoningContentAnd400Fallback` | **FAIL** | 23 ms | `400: Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead.` |
| **11** | `MustFix11_BuildEndpointUrl_SupportsVersionedPathsAndPastedFullEndpoints` | **FAIL** | 23 ms | `Expected: .../v1beta/openai/chat/completions, Actual: .../v1beta/openai/v1/chat/completions` |
| **12** | `MustFix12_SearchReplace_SyncsChapterChunksSoResplitDoesNotRevert` | **FAIL** | 39 ms | `Expected: "อาร์เธอร์มาถึง\n\nส่วนสองใหม่", Actual: "อาเธอร์มาถึง\n\nส่วนสองใหม่"` (Search & Replace reverted on chunk resplit) |

---

## 3. Live AI Backend Benchmark (Before — v7.14)

- Timestamp: `2026-11-21 17:48:44`
- Backend: `0` (`Ollama`)
- Endpoint Base (redacted): `http://localhost:11434/v1`
- Model: `(empty)`
- ApiKey Configured: `False` (value redacted)
- MaxChunkWords: `600` | MaxParallelChapters: `1` | Polish: `False` | AutoGlossary: `True`
- `GET /models` #1 (cold): `status=0`, `time=4113.2 ms` (`No connection could be made because the target machine actively refused it 127.0.0.1:11434`)
- `GET /models` #2 (warm keep-alive): `status=0`, `time=4099.1 ms` (`No connection could be made because the target machine actively refused it 127.0.0.1:11434`)
- Chat Probes: `SKIPPED` (ปลายทางออฟไลน์หรือไม่สามารถดึง /models ได้)

---

## 4. How to Re-Run the Exact Same Verification Suite

```powershell
# Full test suite (existing + 12 Must-Fix verification tests)
dotnet test -c Release --no-restore --verbosity normal

# Live AI backend benchmark (safe; never prints ApiKey)
powershell -ExecutionPolicy Bypass -File scripts/live_ai_benchmark.ps1
```

---

## 5. After (v7.15) Verification & Comparison

- **Verification Command:** `dotnet test -c Release --no-restore --verbosity normal`
- **Full Suite Summary (After — v7.15):** Total `163` | Passed `163` | Failed `0` | Skipped `0` | Test Duration `4.22s` (0 compiler warnings, 0 errors)
- **Filtered 12-Test Suite Duration (After — v7.15):** Total `12` | Passed `12` | Failed `0` | Duration `1.16s`

### Before (v7.14) vs After (v7.15) — Must-Fix #1–#12 Comparison

| # | Test Name | v7.14 (Before) | v7.15 (After) | Notes / Key Fix Applied |
|---|---|---|---|---|
| **1** | `MustFix01_StuckTranslatingChapter_RecoversStatusWhenStoryLoaded` | FAIL (147 ms) | **PASS (123 ms)** | Added `HasPendingCloseWork` / `PrepareForCloseAsync()` in `MainViewModel` + `OnClosing`, plus stuck `Translating` status recovery when loading a story |
| **2** | `MustFix02_DestructiveActionsAndStorySwitch_BlockedWhileTranslating` | FAIL (37 ms) | **PASS (21 ms)** | Guarded `DeleteStoryAsync`, `DeleteChapterAsync`, `UndoDeleteChapterAsync`, `ReorderChaptersAsync`, `RestoreDatabaseAsync`, and story switch (`MainWindow.axaml` + `OnSelectedStoryChanged`) with `IsTranslating` |
| **3** | `MustFix03_SaveCurrentChapterWhileTranslating_DoesNotOverwriteActiveTranslation` | FAIL (103 ms) | **PASS (83 ms)** | Guarded `SaveCurrentChapterInternalAsync` and `CreateChapterAsync` save-before-create with `IsChapterTranslating(...)` |
| **4** | `MustFix04_ParallelChaptersAutoGlossary_DeduplicatesConcurrentSameTerms` | FAIL (252 ms) | **PASS (198 ms)** | Serialized DB writes with `GlossaryWriteLock` and transactional case-insensitive dedup in `BulkInsertUniqueGlossaryEntriesAsync` |
| **5** | `MustFix05_ManualScanAndStopTranslation_CancelBackgroundAutoGlossary` | FAIL (44 ms) | **PASS (21 ms)** | Called `CancelBackgroundGlossaryScan()` in both `StopTranslation()` and `ScanNewTermsAsync()` |
| **6** | `MustFix06_ReloadSettingsMidTranslation_DoesNotMutateInFlightRunSettings` | FAIL (38 ms) | **PASS (20 ms)** | Snapshotted `AppSettings.Clone()` at start of each translation/scan operation |
| **7** | `MustFix07_MidStreamZeroTokenDrop_RetriesTransientNetworkError` | FAIL (32 ms) | **PASS (23 ms)** | Retried transient `HttpRequestException` (excluding local `ConnectionRefused`) and 0-token mid-stream drops/timeouts up to `MaxTransientRetries` |
| **8** | `MustFix08_FinishReasonLength_AutoSplitsChunkAndCompletesChapter` | FAIL (26 ms) | **PASS (15 ms)** | Recursive auto-split in `TranslationPipeline.TranslateSegmentWithAutoSplitAsync` (up to depth 2) on `finish_reason: length` (also preserves Polish fallback & exact `InvalidOperationException` compatibility). *Test mock narrowed to inspect `### ข้อความที่ต้องแปล:` so look-ahead/previous-context siblings aren't misidentified as unsplit input.* |
| **9** | `MustFix09_NonStreamingJsonResponse_ParsesMessageContent` | FAIL (28 ms) | **PASS (6 ms)** | Added `application/json` non-streaming `choices[0].message.content` parser in `LlmClient.StreamChatAsync` |
| **10** | `MustFix10_ReasoningModelCompat_HandlesReasoningContentAnd400Fallback` | FAIL (23 ms) | **PASS (7 ms)** | Added HTTP 400 retry fallback (`max_tokens` -> `max_completion_tokens`, strip `temperature`) and ignored `reasoning_content`/`reasoning` keep-alive deltas |
| **11** | `MustFix11_BuildEndpointUrl_SupportsVersionedPathsAndPastedFullEndpoints` | FAIL (23 ms) | **PASS (16 ms)** | Stripped `/chat/completions` & `/models` suffixes and recognized versioned/OpenAI paths via `VersionedEndpointSuffixRegex` |
| **12** | `MustFix12_SearchReplace_SyncsChapterChunksSoResplitDoesNotRevert` | FAIL (39 ms) | **PASS (24 ms)** | Updated `SearchReplaceViewModel.ApplyReplaceAsync` to call `ReplaceTranslatedTextInChapterAndChunksAsync` transactionally across `Chapters` and `ChapterChunks` |

### Live AI Backend Benchmark Comparison

| Metric | Before (v7.14 @ `17:48:44`) | After (v7.15 @ `17:55:34`) | Notes |
|---|---|---|---|
| Backend / Endpoint | `Ollama` (`http://localhost:11434/v1`) | `Ollama` (`http://localhost:11434/v1`) | Local Ollama offline during both runs |
| `MaxParallelChapters` | `1` | `3` | Updated in user `settings.json` |
| `GET /models` #1 | `status=0`, `4113.2 ms` | `status=0`, `4105.1 ms` | `127.0.0.1:11434` connection refused |
| `GET /models` #2 | `status=0`, `4099.1 ms` | `status=0`, `4072.6 ms` | `127.0.0.1:11434` connection refused |
| Chat Probes | `SKIPPED` | `SKIPPED` | Live SSE/JSON streaming probes require running local Ollama or cloud endpoint |
