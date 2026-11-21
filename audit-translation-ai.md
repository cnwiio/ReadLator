# Translation & AI Deep Audit (v7.14)

> **ขอบเขตการตรวจสอบ:** ช่องโหว่ บั๊กข้อมูลสูญหาย Race Condition โปรโตคอล AI ความเข้ากันได้ของโมเดล คุณภาพคำแปล และการปรับจูนประสิทธิภาพในส่วนการแปลและ AI ทั้งหมด (`LlmClient`, `TranslationPipeline`, `Chunker`, `PromptBuilder`, `OutputValidator`, `GlossaryExtractor`, `GlossaryService`, `NovelDatabase`, `NovelRepository`, `MainViewModel`, `SearchReplaceViewModel`, `SettingsViewModel`, `MainWindow`) ณ เวอร์ชัน **v7.14** (`34493aa`)
> **เป้าหมาย:** เอกสารอ้างอิงแบบ Agent-actionable สำหรับหยิบไปแก้ไขต่อได้ทันทีโดยไม่ต้องไล่สแกนใหม่

---

## สถานะสิ่งที่แก้ไขเสร็จแล้วใน v7.14 – v7.17

| รายการ | เวอร์ชันที่แก้ | สถานะ |
|---|---|---|
| Mid-stream idle timeout, in-stream SSE `error`/`finish_reason: "length"`, Transient Retry, EOF drain | v7.14 | ✅ แก้ไขแล้ว (`LlmClient.cs`) |
| `IsCompleted` check mismatch (`!IsNullOrWhiteSpace`) | v7.14 | ✅ แก้ไขแล้ว (`TranslationPipeline.cs`) |
| Parallel Chapters + `PRAGMA busy_timeout = 5000` + `isPipelineActive` guard | v7.14 | ✅ แก้ไขแล้ว (`MainViewModel.cs`, `NovelDatabase.cs`, `AppSettings.cs`) |
| **Must Fix #1–#12** (Close flush/recovery, Translation guards, Save lock guard, Parallel Glossary dedup, Cancel background scan, Settings snapshot, Mid-stream 0-token retry, Auto-split on `finish_reason: length`, Non-streaming JSON, Reasoning 400 fallback + `reasoning_content`, Versioned endpoint URL, Search & Replace `ChapterChunks` sync) | **v7.15** | ✅ แก้ไข & ตรวจผ่าน 12/12 ([audit-baseline-v7.14.md](file:///d:/Work/Other/ReadLator/audit-baseline-v7.14.md)) |
| **Should Fix #13–#21 + Test Settings Isolation + Designer Report** (Repetition loop check, Retry Temp nudge, `Chunker` single-`\n`/CJK/unclosed quote/abbreviations, `OutputValidator` multi-lang/CJK/case-insensitive Glossary, `<thought>`/trailing note/single-line fence, Context Echo strip + Glossary missing warning, UI Chunk Warnings, `RetranslateParagraph` upgrade + Chunk sync, Balanced Thai Glossary truncation + robust JSON array, แยก settings ของชุดทดสอบไม่ให้ทับ `%APPDATA%`) | **v7.16** | ✅ แก้ไข & ตรวจผ่าน 21/21 + Live AI Benchmark ([test-report.md](file:///d:/Work/Other/ReadLator/test-report.md)) |
| **Pro Opt #22–#26** (Local Two-Pass Polish Mode, ±20% Jitter + Shared 429 Cooldown, Single-call `TestConnectionWithModelsAsync`, Multi-language CJK POV + `127.0.0.1` hint + Truncated payload debug preview, Windows DPAPI `ApiKey` encryption + Ollama `keep_alive: "15m"`) | **v7.17** | ✅ แก้ไขครบทั้งหมด **26/26** รายการ & ตรวจผ่าน 177/177 ([test-report.md](file:///d:/Work/Other/ReadLator/test-report.md)) |

---

## ตารางสรุปช่องโหว่และวิธีอัปเกรดที่ยังค้างอยู่ / สถานะล่าสุด (ทั้งหมด 26 รายการ — แก้ไขครบ 100%)

| ระดับ | # | หัวข้อ | ไฟล์หลัก | สถานะ / รายละเอียด |
|---|---|---|---|---|
| **✅ Fixed (v7.15)** | **1** | ปิดแอปกลางคันระหว่างแปล/บันทึก | `MainWindow.axaml.cs` / `MainViewModel.cs` | ✅ เพิ่ม `HasPendingCloseWork` / `PrepareForCloseAsync()` + กู้คืนสถานะ `Translating` อัตโนมัติตอนโหลดเรื่อง |
| **✅ Fixed (v7.15)** | **2** | ลบเรื่อง/ตอน/สลับเรื่อง/กู้ DB ขณะแปล | `MainViewModel.cs` / `MainWindow.axaml` | ✅ บล็อก `DeleteStoryAsync`, `DeleteChapterAsync`, `UndoDeleteChapterAsync`, `ReorderChaptersAsync`, `RestoreDatabaseAsync` และสลับเรื่องขณะแปล |
| **✅ Fixed (v7.15)** | **3** | `Ctrl+S` หรือสร้างตอนใหม่ขณะกำลังแปล | `MainViewModel.cs` | ✅ เพิ่ม guard `IsChapterTranslating(SelectedChapter)` ใน `SaveCurrentChapterInternalAsync` และ `CreateChapterAsync` |
| **✅ Fixed (v7.15)** | **4** | Glossary ซ้ำเมื่อรัน Parallel Chapters | `MainViewModel.cs` / `NovelRepository.cs` | ✅ Serialize ด้วย `GlossaryWriteLock` + dedup แบบ case-insensitive ใน `BulkInsertUniqueGlossaryEntriesAsync` |
| **✅ Fixed (v7.15)** | **5** | สแกน Glossary มือชน Auto-Glossary พื้นหลัง | `MainViewModel.cs` | ✅ เรียก `CancelBackgroundGlossaryScan()` ทั้งใน `ScanNewTermsAsync` และ `StopTranslation` |
| **✅ Fixed (v7.15)** | **6** | แก้ Settings ระหว่างกำลังแปลทับค่ากลางคัน | `MainViewModel.cs` / `AppSettings.cs` | ✅ ใช้ `AppSettings.Clone()` snapshot ต้นงานแปล/สแกนทุกครั้ง |
| **✅ Fixed (v7.15)** | **7** | เน็ตหลุด/Reset กลาง Stream ไม่มี Retry | `LlmClient.cs` | ✅ Retry ทั้ง transient `HttpRequestException` (เว้น localhost refused) และ mid-stream drop ที่ยังได้ 0 token |
| **✅ Fixed (v7.15)** | **8** | `finish_reason: "length"` พังทั้ง Batch แทนที่จะแตก Chunk | `LlmClient.cs` / `TranslationPipeline.cs` | ✅ แบ่งครึ่งอัตโนมัติแบบ recursive (สูงสุด depth 2) พร้อมรักษา Polish fallback |
| **✅ Fixed (v7.15)** | **9** | ไม่รองรับ Response แบบ Non-Streaming JSON | `LlmClient.cs` | ✅ รองรับ `Content-Type: application/json` อ่าน `choices[0].message.content` + check `finish_reason` |
| **✅ Fixed (v7.15)** | **10** | Reasoning Models (`o1`/`o3`/`gpt-5`/`R1`/`QwQ`) | `LlmClient.cs` | ✅ HTTP 400 fallback (`max_tokens` → `max_completion_tokens`, ตัด `temperature`) และข้าม `reasoning_content`/`reasoning` โดยไม่ปนคำแปล |
| **✅ Fixed (v7.15)** | **11** | `BuildEndpointUrl` พังกับ URL ที่มี Version อื่น | `LlmClient.cs` | ✅ ตัด `/chat/completions` & `/models` ท้ายและตรวจ version path (`/v4`, `/v1beta/openai`, ฯลฯ) ด้วย regex |
| **✅ Fixed (v7.15)** | **12** | Search & Replace ไม่อัปเดต `ChapterChunks` | `SearchReplaceViewModel.cs` / `NovelRepository.cs` | ✅ อัปเดตทั้ง `Chapters` และ `ChapterChunks` ใน transaction เดียวกันผ่าน `ReplaceTranslatedTextInChapterAndChunksAsync` |
| **✅ Fixed (v7.16)** | **13** | ไม่มีตัวตรวจจับ AI วนลูปคำซ้ำ (Repetition Loop) | `OutputValidator.cs` | ✅ ตรวจจับประโยค/บรรทัด (`>= 15` ตัวอักษร) ซ้ำติดกัน `>= 4` รอบ พร้อม regex timeout กัน ReDoS |
| **✅ Fixed (v7.16)** | **14** | Retry ใช้ `Temperature` ต่ำเท่าเดิม | `TranslationPipeline.cs` | ✅ ขยับ temp ขึ้นทีละ `+0.15f` ต่อรอบ Retry (เพดาน `0.8f`) ทั้งแปลทั้งตอนและแปลย่อหน้า |
| **✅ Fixed (v7.16)** | **15** | `Chunker` พังกับนิยาย `\n` เดี่ยว, CJK, และ Quote ไม่ปิด | `Chunker.cs` | ✅ รักษาบรรทัด `\n` เดี่ยว, นับคำ CJK (`(cjkChars+1)/2`), fallback เมื่อเปิด quote ค้าง, ข้ามคำย่อ (`Mr.`, `Dr.`, `St.`, `...`) และจบประโยค CJK (`。！？`) |
| **✅ Fixed (v7.16)** | **16** | `OutputValidator` English Ratio และ CJK Leftover | `OutputValidator.cs` | ✅ ข้าม Latin ratio เมื่อ `TargetLang` เป็นอักษรละติน, จับ CJK ค้างเมื่อ `TargetLang` ไม่ใช่ CJK, และยกเว้น Glossary แบบ case-insensitive |
| **✅ Fixed (v7.16)** | **17** | `CleanPreamble` พลาด Tag อื่น, Note ท้ายเรื่อง, Fence บรรทัดเดียว | `OutputValidator.cs` | ✅ ตัด `<thought>`/`<reasoning>`/`<|thought|>`, แก้ single-line ` ```...``` `, และตัด `หมายเหตุ:`/`Note:` ต่อท้ายเรื่อง |
| **✅ Fixed (v7.16)** | **18** | ไม่ตรวจ Context Echo และ Glossary ตกหล่น | `OutputValidator.cs` / `TranslationPipeline.cs` | ✅ ตัดย่อหน้าแรกที่ซ้ำท้าย `[คำแปลก่อนหน้า]` อัตโนมัติ และบันทึกคำศัพท์ Glossary ที่ตกหล่นลง Warning โดยไม่เสียโควตา Retry |
| **✅ Fixed (v7.16)** | **19** | Warning ของ Chunk ถูกเก็บลง DB แต่ไม่โชว์ใน UI | `MainViewModel.cs` | ✅ สรุป `(มีข้อควรตรวจสอบ N ส่วน)` บน `ProgressText` ทั้งตอนแปลเดี่ยว, Parallel, และหลัง Auto-Glossary |
| **✅ Fixed (v7.16)** | **20** | `RetranslateParagraphAsync` ขาด Validate/Retry/Look-Ahead | `TranslationPipeline.cs` / `NovelRepository.cs` / `MainViewModel.cs` | ✅ ผ่าน Validate + Retry + Look-Ahead + บริบท Polish พร้อมซิงก์ `Chapters` + `ChapterChunks` ใน Transaction เดียว |
| **✅ Fixed (v7.16)** | **21** | `GlossaryExtractor` ตัดข้อความไทยไม่สมดุล & Parse `[` แรกพลาด | `GlossaryExtractor.cs` | ✅ `ExtractFirstJsonArray` ข้าม `[หมายเหตุ]` หา JSON Array จริง และตัดฝั่งไทยตามสัดส่วนต้นฉบับ |
| **✅ Fixed (v7.17)** | **22** | Two-Pass Polish Mode ลด VRAM Swap บน Local LLM | `TranslationPipeline.cs` | ✅ แปลร่างครบทุกส่วนก่อนแล้วค่อยเกลาคำรวดเดียวบน Local LLM เมื่อตั้ง `PolishModelName != ModelName` |
| **✅ Fixed (v7.17)** | **23** | Jitter & Shared Cooldown สำหรับ 429 ในโหมด Parallel | `LlmClient.cs` | ✅ เพิ่ม random jitter `±20%` และ `HostRateLimitUntilUtc` cooldown ระดับ host กัน Parallel 429 ซ้ำซ้อน |
| **✅ Fixed (v7.17)** | **24** | `TestConnectionAsync` เรียก `/v1/models` ซ้ำ 2 รอบ | `SettingsViewModel.cs` / `ILlmClient.cs` / `LlmClient.cs` | ✅ เพิ่ม `TestConnectionWithModelsAsync` ดึงรายชื่อโมเดลและตรวจเชื่อมต่อใน HTTP call เดียว |
| **✅ Fixed (v7.17)** | **25** | POV Auto-Detect หลายภาษา + Hint `127.0.0.1` + ตัด Payload Error | `PromptBuilder.cs` / `LlmClient.cs` | ✅ เพิ่มสรรพนามจีน/ญี่ปุ่น/เกาหลีใน `DetectPovHint`, รองรับ `127.0.0.1`, และย่อ Payload Error ไม่เกิน `2000` อักขระ |
| **✅ Fixed (v7.17)** | **26** | ความปลอดภัย API Key & Ollama `keep_alive` | `AppSettings.cs` / `LlmClient.cs` | ✅ เข้ารหัส `ApiKey` บน Windows ด้วย DPAPI (`dpapi:...`) พร้อมอ่านไฟล์เดิมอัตโนมัติ และส่ง `OllamaKeepAlive` (`15m`) |

---

## 🔴 Section 1: Critical / Must Fix (บั๊ก ความปลอดภัยข้อมูล และโปรโตคอล AI)

> **สถานะใน v7.15:** ✅ แก้ไขครบทั้ง 12 รายการและผ่านชุดทดสอบ `AuditMustFixVerificationTests` (12/12) + Regression Suite รวม 163/163 แล้ว (ดูรายละเอียด Before/After ใน [audit-baseline-v7.14.md](file:///d:/Work/Other/ReadLator/audit-baseline-v7.14.md))

### 1. ปิดแอปกลางคันระหว่างแปลทิ้งสถานะค้าง `กำลังแปล` และตัดตอน DB Save
- **ตำแหน่ง:** [MainWindow.axaml.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/Views/MainWindow.axaml.cs#L68-L80), [TranslationPipeline.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/TranslationPipeline.cs#L304-L335), [MainViewModel.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/MainViewModel.cs#L680-L735)
- **ปัญหา:**
  1. `OnClosing` ตรวจเฉพาะ `HasPendingAutoSave` เท่านั้น ไม่ได้ยกเลิก `_translationCts` / `_backgroundGlossaryCts` และไม่รอให้งานแปลที่กำลังทำ `SaveChunkProgressAsync` ใน background ปิด transaction ให้เรียบร้อย
  2. ถ้าแอปปิดหรือแครชกลางคัน ตอนนั้นจะค้าง `Status = ChapterStatus.Translating` (`"กำลังแปล"`) ใน SQLite และตอนเปิดแอปใหม่ (`LoadInitialDataAsync` / `OnSelectedStoryChanged`) ไม่มี logic รีเซ็ตตอนที่ค้าง `Translating` ให้กลับเป็น `Edited` หรือ `NotTranslated`
- **วิธีแก้:**
  1. เพิ่มเมธอด `PrepareForCloseAsync()` ใน `MainViewModel` ที่ยกเลิก `_translationCts` + `_backgroundGlossaryCts`, รอ active batch task (bounded wait 2–3 วินาที) ให้ `PersistInterruptedChapterStatusAsync` จบ แล้วค่อยปิดหน้าต่างใน `OnClosing`
  2. ตอนโหลดตอนจาก DB ใน `OnSelectedStoryChanged` หาก `!IsTranslating` แต่พบตอนที่ค้าง `ChapterStatus.Translating` ให้แปลงสถานะตาม `TranslatedText` (`Edited` / `NotTranslated`) และอัปเดตลง DB อัตโนมัติ
- **ผลกระทบถ้าข้าม:** ข้อมูล Chunk สุดท้ายเสี่ยงหายเมื่อปิดโปรแกรมขณะแปล และมี badge `"กำลังแปล"` ค้างตลอดกาลหลังเปิดใหม่

### 2. ลบเรื่อง / ลบตอน / สลับเรื่อง / กู้คืนฐานข้อมูล ขณะกำลังแปลทำให้พังหรือข้อมูลเพี้ยน
- **ตำแหน่ง:** [MainViewModel.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/MainViewModel.cs#L749-L805), [L1757-L1781](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/MainViewModel.cs#L1757-L1781), [L1974-L2028](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/MainViewModel.cs#L1974-L2028), [L2839-L2853](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/MainViewModel.cs#L2839-L2853)
- **ปัญหา:**
  - `DeleteStoryAsync`, `DeleteChapterAsync`, `UndoDeleteChapterAsync`, `ReorderChaptersAsync`, `OnSelectedStoryChanged` และ `RestoreDatabaseAsync` **ไม่มี `if (IsTranslating)` guard** และไม่ได้ยกเลิก `_backgroundGlossaryCts`
  - หากลบเรื่องหรือลบตอนที่กำลังแปลอยู่ `TranslationPipeline` ที่รันเบื้องหลังจะบันทึก Chunk/Chapter ลง ID ที่ถูกลบไปแล้ว (ชน Foreign Key error หรือเกิด exception) หรือหากสลับ Story ระหว่างสแกน Auto-Glossary คำแปล/รายการคำศัพท์จะชนกัน
- **วิธีแก้:** บล็อกคำสั่งทำลาย/สลับโครงสร้าง (`DeleteStoryAsync`, `DeleteChapterAsync`, `RestoreDatabaseAsync`, และการสลับ `SelectedStory` ใน UI) ด้วย `if (IsTranslating) return;` หรือแสดงแจ้งเตือนให้หยุดแปลก่อน และเรียก `CancelBackgroundGlossaryScan()` ในทุกจุดที่ลบเรื่อง/กู้คืน DB
- **ผลกระทบถ้าข้าม:** แอป Crash ด้วย SQLite Foreign Key error หรือเขียนข้อมูลผิดเรื่องเมื่อผู้ใช้กดลบ/สลับเรื่องระหว่างแปล

### 3. กด `Ctrl+S` หรือสร้างตอนใหม่ขณะกำลังแปล เขียนข้อความจากหน้าจอทับคำแปลที่กำลังเดินอยู่
- **ตำแหน่ง:** [MainViewModel.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/MainViewModel.cs#L1791-L1794), [L2158-L2171](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/MainViewModel.cs#L2158-L2171)
- **ปัญหา:** `SaveCurrentChapterInternalAsync` ทำการเขียน `SelectedChapter.OriginalText = OriginalText; SelectedChapter.TranslatedText = TranslatedText;` และยิง `UpdateChapterAsync` ทันทีโดยไม่เช็ก `IsChapterTranslating(SelectedChapter)` หากผู้ใช้กด `Ctrl+S` หรือ `CreateChapterAsync` ระหว่างแปลตอนนั้นๆ (โดยเฉพาะในโหมด `PerChunk` ที่ `TranslatedText` บนหน้าจอยังเป็นค่าเก่า) จะเขียนทับข้อมูลใหม่ที่เพิ่งบันทึกจาก pipeline
- **วิธีแก้:** เพิ่ม `if (IsChapterTranslating(SelectedChapter)) return;` ใน `SaveCurrentChapterInternalAsync` (รวมถึงข้าม `SelectedChapter` ตอน `CreateChapterAsync` เรียกบันทึกก่อนสร้างตอนใหม่)
- **ผลกระทบถ้าข้าม:** กด `Ctrl+S` ระหว่างแปลตอนที่ยังสตรีมไม่ครบจะทับ `Chapters.TranslatedText` ด้วยข้อความเปล่า/เก่า

### 4. โหมด Parallel Chapters สแกน Auto-Glossary ชนกันและบันทึกคำซ้ำลง SQLite
- **ตำแหน่ง:** [MainViewModel.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/MainViewModel.cs#L2660-L2710), [NovelRepository.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Data/NovelRepository.cs#L301-L313), [NovelDatabase.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Data/NovelDatabase.cs#L76-L84)
- **ปัญหา:** ใน Parallel Chapters แต่ละ worker เรียก `AutoExtractAndSaveGlossaryAsync` อิสระต่อกัน:
  1. Worker ตอนที่ 1 และ 2 อ่าน `GetGlossaryByStoryAsync(story.Id)` พร้อมกันก่อนที่อีกฝั่งจะ insert ทำให้ถ้าทั้ง 2 ตอนพบคำว่า `"Valoria"` ทั้งคู่ จะบันทึก `"Valoria"` ซ้ำ 2 แถวในตาราง `GlossaryEntries` (และส่งซ้ำเข้า Prompt ของตอนที่ 3 เปลือง token)
  2. ตาราง `GlossaryEntries` ไม่มี `UNIQUE(StoryId, SourceTerm COLLATE NOCASE)` และ `BulkInsertGlossaryEntriesAsync` ไม่มี lock/dedup เช็กก่อน insert
- **วิธีแก้:**
  1. Serialize ขั้นตอน `existingGlossary` + `BulkInsertGlossaryEntriesAsync` (เฉพาะช่วง DB write ไม่ใช่ช่วงรอ LLM) ด้วย `SemaphoreSlim` ต่อเรื่อง หรือให้ `BulkInsertGlossaryEntriesAsync` เช็กคำซ้ำแบบ case-insensitive ภายใน SQLite transaction เดียวก่อน `INSERT`
  2. เพิ่ม `UNIQUE` constraint หรือ dedup query เพื่อกันข้อมูลซ้ำระดับฐานข้อมูล
- **ผลกระทบถ้าข้าม:** เปิดโหมดแปลหลายตอนพร้อมกัน + Auto-Glossary แล้ว Glossary เต็มไปด้วยคำซ้ำ

### 5. ปุ่มสแกนศัพท์มือ (`ScanNewTermsAsync`) ชนกับ Auto-Glossary พื้นหลัง
- **ตำแหน่ง:** [MainViewModel.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/MainViewModel.cs#L1642-L1646), [L2713-L2773](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/MainViewModel.cs#L2713-L2773)
- **ปัญหา:**
  1. `ScanNewTermsAsync` ไม่เรียก `CancelBackgroundGlossaryScan()` ก่อนเริ่ม ทำให้หากผู้ใช้เพิ่งแปลตอนเดียวจบแล้วกดสแกนซ้ำ จะยิง AI 2 รอบซ้อนและได้คำซ้ำ
  2. `StopTranslation()` ยกเลิกเฉพาะ `_translationCts` และ `_webImportCts` แต่ไม่ยกเลิก `_backgroundGlossaryCts`
- **วิธีแก้:** เรียก `CancelBackgroundGlossaryScan()` ทั้งใน `ScanNewTermsAsync()` และ `StopTranslation()`
- **ผลกระทบถ้าข้าม:** เปลือง API request ซ้ำซ้อน, ใส่คำซ้ำเข้า DB, และปุ่มหยุดไม่หยุดสแกนศัพท์เบื้องหลัง

### 6. เปิดหน้าต่าง Settings แล้วกด Save ระหว่างกำลังแปล แก้ค่า `_settings` สดกลางคิว
- **ตำแหน่ง:** [MainWindow.axaml.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/Views/MainWindow.axaml.cs#L109-L121), [MainViewModel.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/MainViewModel.cs#L505-L545)
- **ปัญหา:** `MainViewModel.ReloadSettings()` แก้ไข property บน object `_settings` ตัวเดิมที่ `TranslationPipeline` และ `LlmClient` กำลังถือ reference อ้างอิงอยู่ — ทำให้ `ModelName`, `BaseUrl`, `ApiKey`, `MaxChunkWords`, `EnablePolishMode` เปลี่ยนกลางตอนระหว่าง chunk 1 กับ chunk 2 (หรือ `SettingsViewModel` เองก็ใช้ `_settings` reference เดียวกันใน `SaveSettings()`)
- **วิธีแก้:** สร้าง snapshot ของ `AppSettings` (clone ค่าการแปล) ส่งให้ `TranslationPipeline` / `LlmClient` ในแต่ละรอบงานแปล หรือปิดการแก้ไขค่ากลุ่ม AI/Pipeline เมื่อ `IsTranslating == true`
- **ผลกระทบถ้าข้าม:** เปลี่ยนโมเดลหรือ Prompt ระหว่างแปลค้างอยู่จะทำให้ครึ่งตอนแรกกับครึ่งตอนหลังใช้โมเดล/BaseUrl/API Key คนละตัวกัน

### 7. เน็ตหลุดหรือ Socket Reset กลาง Stream (`IOException` / `HttpRequestException`) ไม่มี Retry
- **ตำแหน่ง:** [LlmClient.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs#L245), [L350-L375](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs#L350-L375)
- **ปัญหา:** `SendChatWithTransientRetryAsync` retry เฉพาะสถานะ HTTP `408/429/5xx` ก่อนเริ่มอ่าน stream เท่านั้น — หากได้ `200 OK` มาแล้วและกำลังอ่าน `ReadLineAsync` แล้วเน็ตกระตุก/TCP reset (`IOException` / `HttpRequestException` หรือ Stream Idle Timeout เมื่อยังไม่ได้ข้อความ) หรือเกิด `HttpRequestException` (DNS/Connection reset ชั่วคราว) ตอนส่ง request แรก โค้ดโยน Error ทิ้งทันทีโดยไม่ Retry
- **วิธีแก้:**
  1. ใน `SendChatWithTransientRetryAsync` เพิ่ม retry กับ transient `HttpRequestException` (ที่ไม่ใช่ connection refused localhost) และ Stream Timeout/IOException กรณีที่ยังไม่ได้ yield token ใดๆ ออกมาเลย (retry ได้อย่างปลอดภัยโดยไม่ทำข้อความซ้ำ!)
  2. ถ้าได้รับ token มาแล้วบางส่วนแล้ว stream ขาดก่อน `[DONE]` สามารถ Retry ชิ้นนั้นใหม่ตั้งแต่ต้นได้ (ผ่าน Chunk retry) แทนที่จะหยุดทั้งคิวทันที
- **ผลกระทบถ้าข้าม:** เน็ต Wi-Fi กระตุกหรือ Proxy ตัด connection ระหว่างสตรีม 1 วินาที ทำให้ batch 100 ตอนหยุดทั้งหมด

### 8. `finish_reason: "length"` โยน Error หยุดทั้งคิว แทนที่จะแตก Chunk อัตโนมัติหรือจัดการต่อได้
- **ตำแหน่ง:** [LlmClient.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs#L311-L314), [TranslationPipeline.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/TranslationPipeline.cs#L176-L214)
- **ปัญหา:** ตอนนี้เมื่อเจอ `finish_reason == "length"` `LlmClient` โยน `InvalidOperationException` ออกมาจาก pipeline ทันที ทำให้ทั้งตอน/ทั้ง batch หยุดพังแม้จะแปลมาถึงตอนที่ 49 แล้ว และในกรณีที่โมเดลชน `max_tokens` เพราะ `MaxChunkWords` ใหญ่ไปสำหรับโมเดลนั้น ระบบไม่ได้ลองแบ่ง chunk หรือบันทึกส่วนที่แปลได้พร้อม warning
- **วิธีแก้:** สร้าง typed exception (เช่น `LlmOutputTruncatedException` ที่มี `PartialText`) ให้ `TranslationPipeline` จับได้: หากยังมีโควต้า Retry หรือสามารถแจ้ง Hint/Warning ให้ผู้ใช้ตรวจสอบ (หรือตัวเลือก auto-split sub-chunks) แทนการหยุด batch โดยไม่จำเป็น และไม่บันทึก Chunk นั้นเป็น `IsCompleted = true` แบบเงียบๆ
- **ผลกระทบถ้าข้าม:** เจอตอนที่ยาวหรือโมเดลพูดซ้ำจนชน `max_tokens` เพียงจุดเดียว พังทั้ง batch หลายสิบตอน

### 9. โมเดลหรือ Proxy ที่ตอบ Non-Streaming JSON (`choices[0].message.content`) กลายเป็นผลลัพธ์ว่าง
- **ตำแหน่ง:** [LlmClient.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs#L238-L316)
- **ปัญหา:** `StreamChatAsync` ส่ง `"stream": true` เสมอ แต่มี API Proxy, Local Server, หรือโมเดลบางตัว (เช่น OpenAI `o1` รุ่นเก่า หรือ gateway ที่ปิด SSE) ตอบกลับเป็น `Content-Type: application/json` ก้อนเดียว (`{"choices":[{"message":{"content":"..."}}]}`) ซึ่งไม่มีคำว่า `data:` เลย ทำให้ `while` loop อ่านจบโดยไม่ได้ yield อะไรแม้แต่ตัวเดียว -> Validator มองว่า "ผลการแปลว่างเปล่า"
- **วิธีแก้:** เช็ก `response.Content.Headers.ContentType?.MediaType` หากไม่ใช่ `text/event-stream` (เช่นเป็น `application/json`) ให้อ่านทั้ง body แล้วรองรับทั้ง `choices[0].message.content` (และ `error.message`)
- **ผลกระทบถ้าข้าม:** ใช้กับ Proxy/โมเดลบางเจ้าที่ปิด SSE แล้วแปลไม่ออกเลยโดยไม่แจ้งสาเหตุที่แท้จริง

### 10. ความเข้ากันได้กับ Reasoning Models (`o1` / `o3` / `gpt-5` / `DeepSeek-R1` / `QwQ`)
- **ตำแหน่ง:** [LlmClient.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs#L183-L210), [L289-L295](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs#L289-L295)
- **ปัญหา:**
  1. `BuildRequestPayload` ส่ง `"temperature"` เสมอ และส่ง `"max_tokens"` เมื่อตั้ง `MaxTokens > 0` — โมเดลตระกูล Reasoning ของ OpenAI (`o1`, `o3`, `o4-mini`, `gpt-5`) ปฏิเสธ `"max_tokens"` (บังคับใช้ `"max_completion_tokens"`) และหลายตัวปฏิเสธ `temperature != 1` (ได้ HTTP 400 Bad Request)
  2. โมเดลอย่าง DeepSeek-R1 / QwQ / OpenRouter reasoning models ส่งความคิดมาทางฟิลด์ `delta.reasoning_content` หรือ `delta.reasoning` ก่อนส่ง `delta.content` — ตอนนี้โค้ดอ่านเฉพาะ `delta.content` ทำให้ระหว่างที่โมเดลคิด 20–60 วินาที ไม่มี signal บอกว่ากำลังคิดอยู่ (Progress ค้าง 0 คำ และอาจชน Idle Timeout ได้ถ้า timeout สั้น)
- **วิธีแก้:**
  1. ตรวจชื่อโมเดลกลุ่ม reasoning หรือเพิ่ม fallback อัตโนมัติเมื่อได้ HTTP 400 ที่มีข้อความเกี่ยวกับ `max_tokens`/`temperature` ให้สลับเป็น `max_completion_tokens` / ตัด `temperature` อัตโนมัติ
  2. อ่าน `delta.reasoning_content` / `delta.reasoning` เพื่อ reset idle timeout และแจ้งสถานะ `(กำลังคิด...)` (โดยไม่นำ reasoning text มาปนในคำแปล)
- **ผลกระทบถ้าข้าม:** โมเดล OpenAI reasoning ใช้ไม่ได้เลย (400 Error) และ DeepSeek-R1/QwQ ดูเหมือนแอปค้างขณะคิด

### 11. `BuildEndpointUrl` พังกับ URL ที่มี Version Prefix อื่นหรือถูกวาง Full URL
- **ตำแหน่ง:** [LlmClient.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs#L143-L156)
- **ปัญหา:**
  ```csharp
  if (baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return $"{baseUrl}{suffix}";
  return $"{baseUrl}/v1{suffix}";
  ```
  - Gemini OpenAI-compatible URL (`https://generativelanguage.googleapis.com/v1beta/openai`) → กลายเป็น `.../v1beta/openai/v1/chat/completions` (**404 Not Found**)
  - Zhipu GLM (`https://open.bigmodel.cn/api/paas/v4`) หรือ ByteDance Ark (`.../api/v3`) → กลายเป็น `.../v4/v1/chat/completions` (**404**)
  - ผู้ใช้ก๊อป full endpoint มาวาง (`.../v1/chat/completions`) → กลายเป็น `.../chat/completions/v1/chat/completions` (**404**)
- **วิธีแก้:** หาก `baseUrl` ลงท้ายด้วย `/chat/completions` ให้ใช้ตรงๆ (และตัดออกเมื่อสร้าง `/models`), หากลงท้ายด้วย `/v\d+` หรือ `/openai` หรือ `/v\d+beta\d*/openai` (เช็ก regex version path ท้าย URL) ไม่ต้องยัด `/v1` ซ้ำ (หรือตรวจสอบเฉพาะที่ลงท้ายด้วย `/openai`, `/v1`–`/v9`)
- **ผลกระทบถ้าข้าม:** ต่อ Google Gemini OpenAI endpoint หรือ Zhipu/Ark ไม่ได้เลย

### 12. Search & Replace แทนที่เฉพาะ `Chapters` แต่ปล่อย `ChapterChunks` เก่าค้าง (Undo เองเงียบๆ)
- **ตำแหน่ง:** [SearchReplaceViewModel.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/SearchReplaceViewModel.cs#L125-L141), [TranslationPipeline.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/TranslationPipeline.cs#L64-L82)
- **ปัญหา:** เมื่อใช้ Search & Replace แก้คำผิด (เช่น แก้ชื่อตัวละครทั้งเรื่อง) โค้ดบันทึกเฉพาะ `Chapters.TranslatedText` ไม่ได้อัปเดต `ChapterChunks.TranslatedText` หากผู้ใช้แก้ไขต้นฉบับบางส่วนของตอนนั้นแล้วกดแปลต่อ (ไม่ใช่ pure append) `TranslationPipeline` จะประกอบคำแปลใหม่จาก `ChapterChunks` เก่า ทำให้คำที่ผู้ใช้แทนที่ไว้หายกลับเป็นคำเดิมหมด!
- **วิธีแก้:** ใน `SearchReplaceViewModel.ApplyReplaceAsync()` ให้อัปเดต `ChapterChunks.TranslatedText` ของตอนที่ถูกแทนที่ด้วย (หรือบันทึกใน `NovelRepository` ภายใต้ transaction เดียวกัน)
- **ผลกระทบถ้าข้าม:** งานที่ผู้ใช้ใช้ Search & Replace แก้ไว้ทั้งเรื่องย้อนกลับเป็นคำแปลเก่าเมื่อมีการแก้ต้นฉบับแล้วแปลซ้ำ

---

## 🟡 Section 2: Should Fix (คุณภาพคำแปล การตรวจสอบ และความทนทาน)

> **สถานะใน v7.16:** ✅ แก้ไขครบทั้ง 9 รายการ (#13–#21) และผ่านชุดทดสอบ `AuditShouldFixVerificationTests` (9/9) + Live AI Benchmark (`google/gemma-4-e4b`) + Regression Suite รวม 172/172 แล้ว (ดูรายงานฉบับ Designer ได้ที่ [test-report.md](file:///d:/Work/Other/ReadLator/test-report.md))

### 13. ไม่มีตัวตรวจจับอาการ AI วนลูปคำซ้ำ (Repetition Loop / Degeneration)
- **ตำแหน่ง:** [OutputValidator.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/OutputValidator.cs#L122-L218)
- **ปัญหา:** โมเดลขนาดกลาง-เล็ก (7B–32B) รวมถึง Cloud บางครั้งเกิดอาการพิมพ์ประโยคหรือวลีเดิมซ้ำติดกัน 5–30 รอบจนจบ Chunk ซึ่งผ่านเกณฑ์ความยาว (`< 4.5x`) และเกณฑ์ภาษาอังกฤษได้ทั้งหมด ทำให้ถูกบันทึกเป็น `Translated`
- **วิธีแก้:** เพิ่มตัวตรวจจับประโยค/บรรทัด (ความยาว ≥ 15 อักขระที่ไม่ใช่ช่องว่าง) ที่ซ้ำติดกัน ≥ 4 รอบใน `OutputValidator.Validate` แล้วสั่ง `IsValid = false` พร้อม `RetryHint = "พบประโยคซ้ำวนลูปผิดปกติ กรุณาแปลต่อเนื่องตามต้นฉบับโดยไม่พิมพ์ซ้ำ"` (ตั้งเกณฑ์ ≥ 15 ตัวอักษรเพื่อไม่กระทบเสียงอุทานสั้นๆ เช่น `"ไม่! ไม่! ไม่!"`)

### 14. Retry เมื่อ Validation ไม่ผ่าน ยังใช้ `Temperature` เดิมซ้ำ
- **ตำแหน่ง:** [TranslationPipeline.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/TranslationPipeline.cs#L155-L214)
- **ปัญหา:** ค่าเริ่มต้น `Temperature = 0.3` (หรือผู้ใช้ตั้ง `0.0–0.2`) เมื่อโมเดลตอบผิดพลาด (เช่น ลืมแปล, วนลูป, หรือหลุดภาษาอังกฤษ) การส่งรอบ retry ด้วย temperature เดิมแทบจะสุ่มได้ output ผิดแบบเดิมซ้ำ
- **วิธีแก้:** เมื่อ `attempt > 1` ใน validation loop ให้ขยับ temperature ขึ้นทีละ `+0.15f` ต่อรอบ (เพดานไม่เกิน `0.8f`) เพื่อให้หลุดจาก local loop

### 15. `Chunker` พังกับนิยายที่ขึ้นบรรทัดด้วย `\n` เดี่ยว, ภาษาจีน/ญี่ปุ่น (CJK), และ Quote ไม่ปิด
- **ตำแหน่ง:** [Chunker.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/Chunker.cs#L10-L175)
- **ปัญหา 5 จุด:**
  1. **Single-`\n` novels:** นิยายจากหลายเว็บคั่นย่อหน้าด้วย `\n` เดียว `Split("\n\n")` มองเป็น 1 ย่อหน้าใหญ่ แล้วส่งเข้า `SplitLongParagraphBySentences` ซึ่งเชื่อมกลับด้วย `currentPiece.Append(" ")` → **ทำลายการขึ้นบรรทัดใหม่ของทั้งตอนทิ้งหมด**
  2. **CJK (จีน/ญี่ปุ่น) ไม่มีเว้นวรรค:** `EstimateWordCount` นับเฉพาะช่องว่าง ทำให้นิยายจีน 5,000 ตัวอักษรถูกนับเป็นไม่กี่คำ และอัดลง Chunk เดียวจนล้น context/output
  3. **Quote ไม่ปิดในต้นฉบับ:** ถ้าผู้เขียนต้นฉบับพิมพ์ `"` เปิดแล้วลืมปิด (หรือข้ามย่อหน้า) `inDoubleQuotes` / `inCurlyQuotes` ใน `ExtractSentencesSafe` จะค้างเป็น `true` ทั้งย่อหน้า ทำให้แตกประโยคไม่ได้เลย → Chunk ใหญ่เกิน limit ถาวร
  4. **คำย่อภาษาอังกฤษ & จุดไข่ปลา:** `Mr. John`, `Dr. Smith`, `St. James`, `U.S.A.`, `"Wait..."` ถูกมองเป็นจุดจบประโยคกลางคัน
  5. **เครื่องหมายจบประโยค CJK:** `ExtractSentencesSafe` เช็กเฉพาะ `. ! ?` ไม่เช็ก `。！？` ทำให้ย่อหน้า CJK ยาวๆ แตกประโยคไม่ได้
- **วิธีแก้:**
  1. ใน `SplitIntoChunks` ถ้าย่อหน้ายาวเกิน `maxWords` และมี `\n` ให้ลองแบ่งตาม `\n` (รักษา `\n`) ก่อนจะลงไปตัดระดับประโยค
  2. ปรับ `EstimateWordCount` ให้ประมาณคำจากตัวอักษร CJK/Thai (เช่น CJK ~2 ตัวอักษร = 1 คำ) หรือให้ Chunker มี character fallback cap
  3. ใน `ExtractSentencesSafe` รีเซ็ตสถานะ quote หรือ fallback แตกตาม `. ! ? 。 ！ ？` หากประโยคเดียวเกิน `maxWords`, และข้ามคำย่อทั่วไป (`Mr.`, `Mrs.`, `Ms.`, `Dr.`, `Prof.`, `Sr.`, `Jr.`, `St.`, `vs.`, `etc.`, `...`)

### 16. `OutputValidator` เช็กภาษาอังกฤษไม่สน `TargetLang`, ไม่จับ CJK ค้าง, และตัด Glossary แบบ Case-Sensitive
- **ตำแหน่ง:** [OutputValidator.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/OutputValidator.cs#L170-L201)
- **ปัญหา:**
  1. ถ้าผู้ใช้ตั้งเรื่อง `TargetLang = "English"` (เช่น แปลจีน/ญี่ปุ่น → อังกฤษ) `OutputValidator` ยังจับ `latinRatio > 25%` ว่า "มีข้อความภาษาอังกฤษค้างอยู่มากเกินไป" และ retry ซ้ำจนเตือนผิด!
  2. ถ้านิยายต้นฉบับเป็นจีน/ญี่ปุ่น (`SourceLang` CJK) แล้ว AI ลืมแปลทิ้งอักษรจีน/คานะไว้กลางประโยคไทย ตัวตรวจเช็กเฉพาะ `A–Z / a–z` จึงปล่อยผ่าน 100%
  3. `textForRatio.Replace(g.TargetTerm, "")` เป็นแบบ case-sensitive (เช่น Glossary เก็บ `"EXCALIBUR"` แต่ AI พิมพ์ `"Excalibur"` ก็ไม่ถูกหักออก)
- **วิธีแก้:** รับ `targetLang` (และ `sourceLang`) ใน `OutputValidator.Validate`: ข้ามการตรวจ Latin ratio เมื่อ `TargetLang` เป็นภาษาใช้อักษรละติน (เช่น English), เพิ่มตรวจอัตราส่วน CJK ค้างเมื่อ `TargetLang` เป็น Thai, และใช้ `StringComparison.OrdinalIgnoreCase` ตอนหัก `TargetTerm`

### 17. `CleanPreamble` พลาด `<thought>`/`<reasoning>`, คำลงท้าย Note, และ Code Fence บรรทัดเดียว
- **ตำแหน่ง:** [OutputValidator.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/OutputValidator.cs#L39-L117)
- **ปัญหา:**
  1. ตัดเฉพาะ `<think>...</think>` แต่โมเดลบางตระกูลใช้ `<thought>...</thought>`, `<reasoning>...</reasoning>`, หรือ `<|thought|>`
  2. ลบเฉพาะ "คำเกริ่นต้นข้อความ" (`PreamblePrefixes`) ไม่ลบ "หมายเหตุ/คำอธิบายต่อท้าย" ที่ AI ชอบแถมท้าย (`หมายเหตุ:`, `Note:`, `---`, `คำอธิบายเพิ่มเติม:`)
  3. กรณี ```` ```ข้อความ...``` ```` อยู่บรรทัดเดียวกัน (`firstNewline < 0`) โค้ดตัดเฉพาะ ` ``` ` ท้ายแต่ทิ้ง ` ``` ` นำหน้าไว้
- **วิธีแก้:** ขยาย regex ครอบคลุม `<think>`, `<thought>`, `<reasoning>`; แก้ตัด single-line code fence; และตรวจจับ/ตัดบรรทัดหมายเหตุต่อท้ายที่ชัดเจน

### 18. ไม่ตรวจการแปลซ้ำ Context (Context Echo) และ Glossary ที่บังคับใช้
- **ตำแหน่ง:** [OutputValidator.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/OutputValidator.cs#L122-L218), [TranslationPipeline.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/TranslationPipeline.cs#L188)
- **ปัญหา:**
  1. Prompt ส่งทั้ง `[ต้นฉบับก่อนหน้า]`, `[คำแปลก่อนหน้า]` และ `บริบทย่อหน้าถัดไป (Look-Ahead)` พร้อมคำสั่ง `"ห้ามแปลซ้ำ"` — แต่โมเดลเล็ก/กลางมักเผลอใส่คำแปลของ context ก่อนหน้า/ถัดไปติดมาในผลลัพธ์ด้วย ทำให้ตอนต่อ Chunk เนื้อหาซ้ำกันเบิ้ลในตอน!
  2. แม้จะส่ง Glossary แบบ `"บังคับใช้ตามนี้"` ไปแล้ว แต่ `OutputValidator` ไม่ได้ตรวจว่าเมื่อต้นฉบับมีคำใน Glossary แล้วในคำแปลมี `TargetTerm` อยู่หรือไม่ (หรืออย่างน้อยบันทึก Warning)
- **วิธีแก้:** เช็ก Overlap ระหว่างขึ้นต้นคำแปลที่ได้กับท้าย `[คำแปลก่อนหน้า]` (ถ้าตรงกันทั้งย่อหน้าให้ตัดหรือ Retry พร้อม Hint) และบันทึกคำศัพท์ Glossary ที่ตกหล่นลงใน `WarningMessage` (หรือ Retry เมื่อตกคำสำคัญ)

### 19. คำเตือนระดับ Chunk (`HasWarning` / `WarningMessage`) บันทึกเงียบลง DB แต่ไม่เคยแสดงให้ผู้ใช้เห็น
- **ตำแหน่ง:** [TranslationPipeline.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/TranslationPipeline.cs#L199-L211), [MainViewModel.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/MainViewModel.cs#L1512-L1580)
- **ปัญหา:** `ChapterChunk.HasWarning` และ `WarningMessage` (เช่น ย่อหน้าไม่ตรง หรือลองแปลครบโควต้าแล้วยังไม่ผ่านเกณฑ์) ถูกเขียนลง SQLite แต่ `MainViewModel` ไม่เคยอ่านขึ้นมาแสดงใน `ProgressText` / Badge / Banner เลย ผู้ใช้จึงไม่รู้ว่ามีส่วนที่ต้องตรวจทาน
- **วิธีแก้:** สรุปจำนวน Chunk ที่มี Warning หลังจบตอนใน `ProgressText` / Status Bar (เช่น `"แปลเสร็จสิ้น (มีข้อควรตรวจสอบ 1 ส่วน)"`) และไฮไลต์ในโหมดจับคู่รายย่อหน้า

### 20. แปลซ้ำเฉพาะย่อหน้า (`RetranslateParagraphAsync`) ข้าม Validation, Retry, Look-Ahead และไม่ซิงก์ `ChapterChunks`
- **ตำแหน่ง:** [TranslationPipeline.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/TranslationPipeline.cs#L349-L406), [MainViewModel.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/MainViewModel.cs#L1674-L1733)
- **ปัญหา:**
  1. `RetranslateParagraphAsync` ไม่เรียก `OutputValidator.Validate` และไม่มี retry loop — ถ้า AI ตอบว่าง, ตอบเป็นภาษาอังกฤษล้วน, หรือพัง ก็เอาผลเสียๆ นั้นมาแสดงทันที
  2. ไม่ส่ง `nextPair` (Look-Ahead Context ของย่อหน้าถัดไป) และใน Polish pass ส่ง `previousTranslationContext: null` (ไม่ส่งคำแปลย่อหน้าก่อนหน้าให้ Polish)
  3. ไม่อัปเดต `ChapterChunks` เมื่อแก้ย่อหน้าเดียว (หากมีการแบ่ง/แปลต่อภายหลังอาจชน chunk เก่า)
- **วิธีแก้:** ใช้ validation + retry loop เดียวกับ `TranslateChapterAsync` ใน `RetranslateParagraphAsync`, ส่ง `nextPair?.SourceText` และ `surroundingTranslationContext` เข้า Polish pass ด้วย

### 21. `GlossaryExtractor` ตัดความยาวฝั่งไทยไม่สมดุล และล้มเหลวเมื่อมี `[` นำหน้า JSON Array
- **ตำแหน่ง:** [GlossaryExtractor.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Glossary/GlossaryExtractor.cs#L94-L100), [L185-L218](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Glossary/GlossaryExtractor.cs#L185-L218)
- **ปัญหา:**
  1. `TruncateWords(translatedText, 1500)` นับช่องว่าง ทำให้ฝั่งอังกฤษถูกตัดที่ ~1,500 คำ แต่ฝั่งไทย (ไม่มีเว้นวรรคระหว่างคำ) ถูกส่งไปมากกว่าหลายเท่า — เปลือง token และหัวท้ายไม่ตรงกัน
  2. `ExtractFirstJsonArray` หาตัวอักษร `'['` ตัวแรกสุด หาก LLM พิมพ์ `[ต้นฉบับ]` หรือ `[Note]` มาก่อน JSON Array ระบบจะพยายาม parse ส่วนที่ไม่ใช่ JSON แล้วคืนผลลัพธ์ว่างทั้งหมด
  3. นอกจากนี้ `ExtractNewTermsAsync` ยอมให้ตอบแบบ `"stream": true` โดยไม่จำเป็น (และถ้าเจอ `MaxTokens` ต่ำอาจได้ JSON แหว่งกลางคัน)
- **วิธีแก้:** ตัดฝั่งคำแปลตามสัดส่วนความยาว/ย่อหน้าให้สอดคล้องกับฝั่งต้นฉบับที่ถูกตัด และให้ `ExtractFirstJsonArray` วนหา `'['` ที่มี `{` ตามหลัง (หรือ parse สำเร็จจริง) แทนการหยุดที่ `'['` แรก

---

## 🟢 Section 3: Pro-Level Optimizations & Hardening (ประสิทธิภาพ, UX และความปลอดภัย)

> **สถานะใน v7.17:** ✅ แก้ไขครบทั้ง 5 รายการ (#22–#26) และผ่านชุดทดสอบ `AuditProOptVerificationTests` (5/5) + Live AI Benchmark + Regression Suite รวม 177/177 แล้ว (**ครบทั้งหมด 26/26 รายการ**, ดูผลทดสอบฉบับ Designer ที่ [test-report.md](file:///d:/Work/Other/ReadLator/test-report.md))

### 22. Two-Pass Polish Mode บน Local LLM เพื่อลดการสลับโมเดลใน VRAM (`2×N` → `2` รอบ)
- **ตำแหน่ง:** [TranslationPipeline.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/TranslationPipeline.cs#L216-L263)
- **ปัญหา:** เมื่อเปิด `EnablePolishMode` โดยตั้ง `PolishModelName` เป็นคนละโมเดลกับ `ModelName` บนเครื่อง Local (Ollama / LM Studio) โค้ดปัจจุบันสลับเรียก Model A → Model B → Model A → Model B ทุกๆ Chunk ทำให้เซิร์ฟเวอร์ต้องโหลด-ถอดโมเดลใน VRAM ซ้ำ `2 × N` ครั้งต่อตอน (เสียเวลาครั้งละหลายวินาทีถึงสิบวินาทีต่อ Chunk)
- **วิธีแก้:** เมื่อ `Backend != Custom` (หรือตั้งค่า Local) และ `!string.IsNullOrWhiteSpace(PolishModelName)` ที่ต่างจาก `ModelName` ให้รัน Pass 1 (แปลร่าง) ครบทุก Chunk ก่อน แล้วค่อยรัน Pass 2 (เกลาคำ) ครบทุก Chunk — ลดการโหลด VRAM เหลือแค่ **2 ครั้งต่อตอน** (พร้อมเก็บสถานะระหว่างร่างกับเกลาได้)

### 23. กัน Thundering Herd เมื่อชน Rate Limit `429` ในโหมด Parallel Chapters
- **ตำแหน่ง:** [LlmClient.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs#L377-L394)
- **ปัญหา:** เมื่อแปลพร้อมกัน 4 ตอนแล้วชน HTTP `429` พร้อมกัน ทุกตอนจะรอ `2s → 4s → 8s` เป๊ะๆ แล้วกลับมายิงพร้อมกันใหม่อีกครั้ง ทำให้ชน `429` ซ้ำเป็นระลอก
- **วิธีแก้:** เพิ่ม Random Jitter `±20%` ใน `GetTransientRetryDelay` และเก็บ `_rateLimitUntilUtc` ระดับ host/client เพื่อให้ worker อื่นที่กำลังจะยิงใหม่ชะลอตัวพร้อมกันแทนที่จะพุ่งชนกำแพง `429`

### 24. `TestConnectionAsync` ใน Settings ดึง `/v1/models` ซ้ำ 2 รอบติดกัน
- **ตำแหน่ง:** [SettingsViewModel.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.App/ViewModels/SettingsViewModel.cs#L614-L621)
- **ปัญหา:** `client.TestConnectionAsync()` เรียก `GetModelsAsync()` ข้างในแล้ว 1 ครั้ง แต่ `SettingsViewModel` เอาแค่จำนวนโมเดลมาโชว์ แล้วเรียก `await client.GetModelsAsync()` ซ้ำอีกรอบเพื่อเอา list มาเติม Dropdown — บน OpenRouter ที่มี 300+ โมเดล จะดาวน์โหลด JSON ใหญ่ซ้ำ 2 เท่าทุกครั้งที่กดทดสอบการเชื่อมต่อ
- **วิธีแก้:** เพิ่ม `TestConnectionWithModelsAsync()` หรือคืน `(bool Success, string Message, List<ModelInfo> Models)` ในการเรียกครั้งเดียว

### 25. POV Auto-Detect หลายภาษา, `FormatConnectionError` รองรับ `127.0.0.1`, และจำกัดความยาว Payload ใน Error
- **ตำแหน่ง:** [PromptBuilder.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Translation/PromptBuilder.cs#L106-L138), [LlmClient.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs#L235), [L429](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs#L429), [L500-L511](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs#L500-L511)
- **ปัญหา:**
  1. `DetectPovHint` ตรวจจับเฉพาะสรรพนามภาษาอังกฤษ (`I/me/my` vs `he/she/they`) นิยายจีน (我 vs 他/她) หรือญี่ปุ่น (私/俺/僕 vs 彼/彼女) ไม่ได้อานิสงส์ของ `PovMode = Auto`
  2. `FormatConnectionError` เช็กเฉพาะ `"localhost:11434"` และ `"localhost:1234"` หากผู้ใช้กรอก `"127.0.0.1:11434"` หรือ `"127.0.0.1:1234"` จะไม่ได้ข้อความแนะนำเปิด Ollama/LM Studio ที่เป็นมิตร
  3. Debug Info ใน Exception แนบ Payload JSON เต็มความยาว 100% หาก Prompt ยาวมาก Dialog แสดง Error / Copy จะอืด
- **วิธีแก้:** เพิ่มชุดสรรพนาม CJK/Korean ใน `DetectPovHint`, เช็ก `"127.0.0.1"` ร่วมกับ `"localhost"`, และจำกัดความยาว Payload preview ใน exception (เช่น 2,000 อักขระแรกพร้อมระบุขนาดจริง)

### 26. ความปลอดภัยของ API Key ใน `settings.json` และ `keep_alive` สำหรับ Local Ollama
- **ตำแหน่ง:** [AppSettings.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Settings/AppSettings.cs#L80), [L228](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Settings/AppSettings.cs#L228), [LlmClient.cs](file:///d:/Work/Other/ReadLator/src/NovelTranslator.Core/Llm/LlmClient.cs#L183-L210)
- **ปัญหา/โอกาส:**
  1. `ApiKey` ถูกเซฟเป็น Plaintext ใน `%AppData%\NovelTranslator\settings.json` (หากส่งไฟล์/แชร์เครื่องอาจรั่วไหลได้)
  2. Ollama มีค่าเริ่มต้นถอดโมเดลออกจาก VRAM หลังว่าง 5 นาที (`keep_alive: "5m"`) หากผู้ใช้นั่งอ่านทวนตอนนึงเกิน 5 นาทีแล้วกดแปลตอนต่อไปจะต้องรอโหลดโมเดลใหม่
- **วิธีแก้:**
  1. บน Windows สามารถเข้ารหัส `ApiKey` ด้วย `ProtectedData.Protect` (DPAPI `DataProtectionScope.CurrentUser`) พร้อมรองรับ migration จาก plaintext เก่าอัตโนมัติ
  2. เมื่อ `Backend == BackendType.Ollama` อาจรองรับค่า `keep_alive` (เช่น `"15m"` หรือตั้งค่าได้) ใน payload เพื่อรักษาโมเดลให้อยู่ใน VRAM ระหว่างนั่งอ่าน

---

## แนวทางทยอยแก้ไขที่แนะนำ (Roadmap)

1. **Wave 1 — ความปลอดภัยของข้อมูล & Lifecycle (Must Fix #1–#6, #12):** ป้องกันปิดโปรแกรม/ลบตอน/สลับเรื่อง/กดเซฟ/แก้ Settings ชนงานแปล, แก้ Auto-Glossary ซ้ำใน Parallel Chapters, และซิงก์ `ChapterChunks` ใน Search & Replace
2. **Wave 2 — โปรโตคอล AI & รองรับโมเดลทุกค่าย (Must Fix #7–#11):** Retry เมื่อสตรีมหลุดกลางคัน (ตอนยังไม่ได้ข้อความ), จัดการ `finish_reason: "length"` แบบกู้คืนได้, รองรับ Non-streaming JSON + Reasoning models (`o1/o3/R1`) + URL version ทุกรูปแบบ (`/v1beta/openai`, `/v4`)
3. **Wave 3 — คุณภาพคำแปล & การตรวจสอบ (Should Fix #13–#21):** ตัวตรวจจับ Repetition Loop, Retry temperature nudge, อัปเกรด `Chunker` (`\n` เดี่ยว, CJK, Quote ไม่ปิด, คำย่อ), `OutputValidator` หลายภาษา + Context Echo + โชว์ Chunk Warnings ใน UI, และอัปเกรด `RetranslateParagraphAsync` + `GlossaryExtractor`
4. **Wave 4 — ปรับจูนความเร็วระดับ Pro (Pro Opt #22–#26):** Two-pass Polish ลด VRAM thrashing บน Local LLM, Jitter กัน 429 ชนกัน, ตัด `GetModelsAsync` ซ้ำ, CJK POV auto-detect, และ API Key DPAPI / Ollama `keep_alive`
