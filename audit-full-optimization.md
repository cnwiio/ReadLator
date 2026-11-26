# ReadLator Full-Codebase Audit & Optimization Masterplan (v7.18)

> **ขอบเขตการตรวจสอบ:** วิเคราะห์เชิงลึกแบบอ่านโค้ดจริงทุกไฟล์ (43 ไฟล์หลักใน `NovelTranslator.Core` และ `NovelTranslator.App`) ณ เวอร์ชัน **v7.18** (`a184586`) หลังแก้ชุด AI/Translation audit (v7.14–v7.17) และ TTFT + Reasoning Split (v7.18) ครบแล้ว
> **ความคืบหน้าล่าสุด:** แก้ไขครบทั้ง **6 Waves — 140 / 140 รายการ (100%)** · **Wave 1 (v7.19)** **15 / 15** (`0/15` → `15/15`, [wave1-test-report.md](file:///d:/Work/Other/ReadLator/wave1-test-report.md)) · **Wave 2 (v7.20)** **6 / 6** (`1/18` → `18/18`, [wave2-test-report.md](file:///d:/Work/Other/ReadLator/wave2-test-report.md)) · **Wave 3 (v7.21)** **12 / 12** (`0/10` → `10/10`, [wave3-test-report.md](file:///d:/Work/Other/ReadLator/wave3-test-report.md)) · **Wave 4 (v7.22)** **42 / 42** (`0/16` → `16/16`, [wave4-test-report.md](file:///d:/Work/Other/ReadLator/wave4-test-report.md)) · **Wave 5 (v7.23)** **38 / 38** (`0/14` → `14/14`, [wave5-test-report.md](file:///d:/Work/Other/ReadLator/wave5-test-report.md)) · **Wave 6 (v7.24)** **27 / 27** (`0/12` → `12/12`, [wave6-test-report.md](file:///d:/Work/Other/ReadLator/wave6-test-report.md))
> **เป้าหมาย:** รวบรวม **ทุกช่องโหว่ด้านความปลอดภัย, บั๊กข้อมูลสูญหาย/ไฟล์พัง, Race Condition/Crash, คอขวดความเร็ว/แรม/TTFT, ความเสถียรเมื่อรองรับนิยายขนาดใหญ่ (500–2,000 ตอน / 1,000+ Glossary), และจุดปรับจูน UI** แบบครบจบในไฟล์เดียวสำหรับหยิบไปแก้เป็น Wave ได้ทันที

---

## สรุปภาพรวม (Scorecard)

| ระดับความรุนแรง | จำนวน (รายการ) | ลักษณะปัญหาหลัก |
|---|---:|---|
| 🔴 **Critical** | **16** | ข้อมูลสูญหาย/ซ้ำซ้อน, แอปแครช (`async void` / Cross-thread / `SQLITE_BUSY` / Disposed CTS), ช่องโหว่ SSRF & WebView2 Sandbox, Wi-Fi LAN DoS, จอค้างจากไร้ UI Virtualization |
| 🟠 **High** | **58** | จอหน่วง/กินแรมระดับร้อย MB กับนิยาย 500–2,000 ตอน, KV-cache & Token พุ่ง, TTFT/SSE allocation, Auto-save ชนกัน, UI leak, Startup ช้า, Web scrape encoding เพี้ยน |
| 🟡 **Medium** | **50** | ขอบเขตคุณภาพการแปล (CJK/POV/Retry/Glossary/Context), Data validation, Error handling ในคำสั่ง UI, Scroll sync jitter, Font/Settings edge cases |
| 🟢 **Low** | **16** | Micro-allocations, Keep-alive prewarm บน Azure/query URL, HTTP verb handling, XAML/startup cleanup |
| **รวมทั้งหมด** | **140** | ครอบคลุมครบทั้ง Core Data/Export/Web, AI/Pipeline/LLM/Glossary, ViewModels, และ Avalonia Views/Startup/WebView2 |

---

## ตารางสรุปรวมทั้งหมด (#1–#140)

| # | ระดับ | หมวด | หัวข้อ | ไฟล์หลัก |
|---:|---|---|---|---|
| **1** | ✅ Fixed (v7.19) | Reliability / Data | Two-Pass Polish Resume ซ้ำซ้อนและทิ้ง Draft รอบ 1 | `TranslationPipeline.cs` |
| **2** | ✅ Fixed (v7.21) | Data / Scalability | SQLite FTS5 `DELETE` ทำ Full-Table Scan ทุก Chunk + DB โต 2 เท่า | `NovelDatabase.cs`, `NovelRepository.cs` |
| **3** | ✅ Fixed (v7.19) | Concurrency / Data | SQLite `BEGIN DEFERRED` เกิด `SQLITE_BUSY` Deadlock ระหว่างแปล Parallel | `NovelRepository.cs` |
| **4** | ✅ Fixed (v7.19) | Data Safety | `RestoreFrom` เขียนทับ DB จริงด้วยไฟล์เปล่า/พังได้ ไร้ Integrity Check | `NovelDatabase.cs` |
| **5** | ✅ Fixed (v7.20) | Security (SSRF) | `WebChapterImportService` SSRF Bypass (DNS, Auto-Redirect ก่อนตรวจ, `[::ffff:127.0.0.1]`, CGNAT) | `WebChapterImportService.cs` |
| **6** | ✅ Fixed (v7.20) | Security (Sandbox) | WebView2 Bypass (`NewWindowRequested`, `FrameNavigationStarting`, `DownloadStarting`, `fetch()` Redirect, Uncapped IPC) | `BrowserImportWindow.axaml.cs`, `WebView2Host.cs` |
| **7** | ✅ Fixed (v7.20) | Security / DoS | `LocalWifiServer` เปิด `0.0.0.0` ไร้ Auth + DoS (Async Timeout ถูกเมิน, Header ไร้เพดาน OOM) | `LocalWifiServer.cs` |
| **8** | ✅ Fixed (v7.24) | Reliability (Mobile) | หน้าเว็บออฟไลน์/มือถือจอดำเมื่อ `localStorage` ถูกบล็อก (iOS Private / WebView) | `MobileExportService.cs` |
| **9** | ✅ Fixed (v7.19) | Reliability / Data | `MainWindow.OnClosing` กดปิดซ้ำปิดทันทีกลาง Flush + `async void` ไร้ `try/catch` | `MainWindow.axaml.cs` |
| **10** | ✅ Fixed (v7.19) | Concurrency / Crash | `OnSelectedStoryChanged` `async void` ไร้ `try/catch` + สลับเรื่องไวแล้วตอนปนข้ามเรื่อง | `MainViewModel.cs` |
| **11** | ✅ Fixed (v7.19) | Data / Crash | `_autoSaveTimer.Tick` `async void` ไร้ `try/catch` + Fire-and-Forget Save ข้อมูลหาย | `MainViewModel.cs` |
| **12** | ✅ Fixed (v7.19) | Concurrency / Crash | Cross-Thread `INotifyPropertyChanged` & Data Race บน `Chapter` ใน `Task.Run` | `MainViewModel.cs`, `TranslationPipeline.cs`, `DomainModels.cs` |
| **13** | ✅ Fixed (v7.19) | Concurrency / UI | `RefreshActiveGlossaryAsync` แก้ Collection นอก UI Thread + Stale Overwrite + Glossary ผิดตอน | `EditorViewModel.cs`, `MainViewModel.cs` |
| **14** | ✅ Fixed (v7.22) | UI Virtualization | Paragraph Mode ใช้ `ScrollViewer` ครอบ `ItemsControl` สร้าง TextBox นับร้อยพร้อมกัน | `MainWindow.axaml` |
| **15** | ✅ Fixed (v7.22) | UI Perf / OOM | `SearchReplaceViewModel.PreviewMatchesAsync` สแกนทั้งเรื่องบน UI Thread ไร้เพดาน + Add ทีละตัว | `SearchReplaceViewModel.cs`, `SearchReplaceWindow.axaml` |
| **16** | ✅ Fixed (v7.19) | Concurrency / Crash | `CancellationTokenSource` Dispose ชนกัน (`ObjectDisposedException`) ใน Scan & Stop | `MainViewModel.cs` |
| **17** | ✅ Fixed (v7.23) | AI Reliability | Pass-2 Polish ชน `finish_reason: length` กับ Chunk ที่ถูก Auto-Split ใน Pass 1 | `TranslationPipeline.cs` |
| **18** | ✅ Fixed (v7.23) | AI Reliability / TTFT | Default `ReasoningEffort=Off` ส่ง uncached `"reasoning_effort":"none"` ทุก Chunk & พังบน HTTP 422 | `LlmClient.cs`, `AppSettings.cs` |
| **19** | ✅ Fixed (v7.23) | AI Reliability | ขาด Timeout ตอนอ่าน Body ของ Non-Streaming JSON และ Error Response (ค้างถาวร) | `LlmClient.cs` |
| **20** | ✅ Fixed (v7.23) | TTFT & Tokens | Chunk แบบ `\n` เดี่ยวส่ง Context ยาว 4 เท่า (`GetLastParagraphs`/`GetFirstParagraphs`) | `TranslationPipeline.cs` |
| **21** | ✅ Fixed (v7.23) | Perf / Scalability | `GlossaryService.FindMatchingEntries` O(G×N) + Double-Scan + Re-Scan ซ้ำใน Pass 2 | `GlossaryService.cs`, `TranslationPipeline.cs` |
| **22** | ✅ Fixed (v7.23) | Perf / Quality | `OutputValidator.RepetitionLoopRegex` Backtracking ช้าและพลาดประโยคซ้ำยาว > 80 ตัว | `OutputValidator.cs` |
| **23** | ✅ Fixed (v7.23) | Perf / Memory | `LlmClient.StreamChatAsync` สร้าง Linked CTS + Timer + `JsonDocument.Parse(string)` ทุกบรรทัด SSE | `LlmClient.cs` |
| **24** | ✅ Fixed (v7.23) | Memory / UI Quality | `WordByWord` Allocates 85KB+ LOH strings ทุก `\n` + เนื้อหาครึ่งล่างหายกระพริบใน Pass 2 | `TranslationPipeline.cs` |
| **25** | ✅ Fixed (v7.23) | AI Concurrency | `HostRateLimitUntilUtc` ถูกลบ Cooldown ทิ้งเมื่อ Worker อื่นได้ HTTP 200 ระหว่าง Parallel | `LlmClient.cs` |
| **26** | ✅ Fixed (v7.23) | AI Concurrency | Shared mutable `LlmClient.OnReasoningProgress` เสี่ยง Callback ชนกัน | `LlmClient.cs`, `TranslationPipeline.cs` |
| **27** | ✅ Fixed (v7.23) | Quality / Reliability | `Chunker.EstimateWordCount` & Streaming `wordCount` นับภาษาไทย/ลาว/เขมร/พม่าต่ำกว่าจริงมาก | `Chunker.cs`, `TranslationPipeline.cs` |
| **28** | ✅ Fixed (v7.23) | TTFT & Tokens | `retryHint` อยู่หน้า `chunkText` พัง KV-Cache ตอน Retry และวาง Glossary ก่อน POV | `PromptBuilder.cs` |
| **29** | ✅ Fixed (v7.23) | TTFT & Streaming | `DecompressionMethods.All` บน SSE ทำให้ Proxy บัฟเฟอร์คำแปลจนกระตุก | `LlmClient.cs` |
| **30** | ✅ Fixed (v7.23) | Quality / Multi-Lang | `OutputValidator.Validate` Hardcode ภาษาไทยและไม่รู้จักชื่อภาษาที่เป็นภาษาไทย (`อังกฤษ`, `ญี่ปุ่น`) | `OutputValidator.cs` |
| **31** | ✅ Fixed (v7.23) | Quality / Tokens | เพดานความยาว `sourceLen * 4.5` ทำให้ CJK → ไทย โดน Retry เท็จบ่อย | `OutputValidator.cs` |
| **32** | ✅ Fixed (v7.23) | Data Loss / Quality | `CleanPreamble` ลบทั้งย่อหน้าแรกเมื่อเกริ่นบรรทัดเดียว และลบ `"Note:"`/`"หมายเหตุ:"` ท้ายนิยาย | `OutputValidator.cs` |
| **33** | ✅ Fixed (v7.23) | Tokens / Quality | `GlossaryExtractor.TruncateWords` ทำลาย `\n` และส่งได้ถึง 35k+ Tokens สำหรับ CJK/ไทย | `GlossaryExtractor.cs` |
| **34** | ✅ Fixed (v7.23) | TTFT / Reliability | `GlossaryExtractor.ExtractNewTermsAsync` สืบทอด `ReasoningEffort` และพังบน `length` | `GlossaryExtractor.cs` |
| **35** | ✅ Fixed (v7.23) | Reliability / Quality | `GlossaryExtractor.ParseAndFilterResults` ทิ้งทั้ง Array เมื่อเจอ Item เพี้ยน 1 ตัว & พลาด Trailing Comma | `GlossaryExtractor.cs` |
| **36** | ✅ Fixed (v7.21) | Perf / Memory | `GetChaptersByStoryAsync` โหลดข้อความเต็มทั้ง 500–2,000 ตอนพร้อมกัน (160–350 MB RAM) | `NovelRepository.cs`, `DomainModels.cs` |
| **37** | ✅ Fixed (v7.21) | Perf / Reliability | `SearchFtsAsync` ตกไปใช้ Full-Table `LIKE` แทบทุกครั้ง + Bug quotes/`%`/`_`/case snippet | `NovelRepository.cs` |
| **38** | ✅ Fixed (v7.21) | Performance | `PRAGMA synchronous = NORMAL` หลุดหายทุก Connection เพราะตั้งแค่ตอน `Initialize` | `NovelDatabase.cs` |
| **39** | ✅ Fixed (v7.24) | Memory / Scalability | `BuildMobileHtml` & `LocalWifiServer` LOH พุ่ง 5–6 เท่า ไร้ Streaming/Pagination/Gzip | `MobileExportService.cs`, `LocalWifiServer.cs` |
| **40** | ✅ Fixed (v7.20) | Security | `ProtectApiKey` ตกกลับไปเก็บ API Key แบบ Plaintext เงียบๆ และไม่ Zero Unmanaged Buffer | `AppSettings.cs` |
| **41** | ✅ Fixed (v7.24) | Data / Reliability | `ExportEpubAsync` ปล่อย XML Control Char ผิดสเปก & Truncate ไฟล์ปลายทางทันที | `MobileExportService.cs` |
| **42** | ✅ Fixed (v7.24) | Data / Reliability | `WebChapterImportService` ทำเว็บ non-UTF8 (`windows-874`/`gbk`/`shift_jis`) เพี้ยนเงียบ | `WebChapterImportService.cs` |
| **43** | ✅ Fixed (v7.24) | Perf / Memory | `WebChapterImportService` Parse HTML หน้าเดิม 4–6 รอบต่อ 1 ตอน | `WebChapterImportService.cs` |
| **44** | ✅ Fixed (v7.20) | Security / Quality | `ExtractNextChapterUrl` ไม่ตรวจ Same-Domain ทำให้ Batch Import หลุดไปเว็บอื่นได้ | `WebChapterImportService.cs` |
| **45** | ✅ Fixed (v7.24) | Perf / Race | `CustomFontService.GetCustomFonts` อ่านดิสก์ซ้ำ O(N²) + `/fonts/{i}` เปลี่ยน Index ระหว่าง Cache | `CustomFontService.cs`, `LocalWifiServer.cs` |
| **46** | ✅ Fixed (v7.24) | Concurrency / Leak | `LocalWifiServer` Socket Leak + Use-after-Dispose `_cts` + Cross-Thread ViewModel Read | `LocalWifiServer.cs` |
| **47** | ✅ Fixed (v7.21) | UI Perf / UX | `RefreshFilteredChapters` ล้างและเพิ่มทีละตัว ทำ Editor ว่าง/เขียนดิสก์/หลุด Caret/หลุด Select | `StoryListViewModel.cs`, `MainViewModel.cs`, `MainWindow.axaml.cs` |
| **48** | ✅ Fixed (v7.22) | UI Perf | กดคีย์ & สตรีม `WordByWord` รัน `EstimateWordCount`/`Split`/`UpdateStoryProgress` บน UI Thread รัวๆ | `MainViewModel.cs`, `EditorViewModel.cs` |
| **49** | ✅ Fixed (v7.19) | Data Safety | แก้ชื่อตอน (`Title`) ระหว่างกำลังแปลถูกข้ามตอน Save แล้วไม่เคยถูกบันทึกลง DB | `MainViewModel.cs` |
| **50** | ✅ Fixed (v7.19) | Data Safety | เรียก `_autoSaveTimer.Stop()` โดยไม่ Flush ทำให้แก้ไขที่ค้างบน `SelectedChapter` หายเงียบ | `MainViewModel.cs` |
| **51** | ✅ Fixed (v7.19) | Reliability / Crash | `PersistInterruptedChapterStatusAsync` โยน Exception ออกจาก `catch` ทำ Batch แครช | `MainViewModel.cs` |
| **52** | ✅ Fixed (v7.22) | UI Perf / Disk | เขียนไฟล์ + DPAPI `_settings.Save()` แบบ Sync บน UI Thread ระหว่างลาก Slider / สลับตอน / Reload | `MainViewModel.cs`, `AppSettings.cs` |
| **53** | ✅ Fixed (v7.22) | State Corruption | `MainViewModel.ReloadSettings()` ลืมคัดลอก `ReasoningEffort`, `PolishReasoningEffort`, `OllamaKeepAlive` & Mmb Notify | `MainViewModel.cs` |
| **54** | ✅ Fixed (v7.19) | Data / UX | `UndoDeleteChapterAsync` ล้าง Undo Buffer ทิ้งเมื่อกดผิดเรื่อง + `IsSelected` ค้าง | `MainViewModel.cs` |
| **55** | ✅ Fixed (v7.19) | Concurrency / Data | `RetranslateParagraphInPlaceAsync` & `ScanNewTermsAsync` ข้าม Close Track, Lock และ Reset Status ผิด | `MainViewModel.cs` |
| **56** | ✅ Fixed (v7.22) | Concurrency / Perf | `OpenSearchReplaceAsync` ชนการแปลที่กำลังวิ่ง + Reload ทั้งเรื่องแม้กด Esc ปิด | `MainViewModel.cs`, `MainWindow.axaml.cs` |
| **57** | ✅ Fixed (v7.22) | Data / UI Perf | `ApplyReplaceAsync` เปิด N Transaction, Regex ซ้ำ 2 รอบ, ไร้ `try/catch` & ไร้ `IsBusy` | `SearchReplaceViewModel.cs` |
| **58** | ✅ Fixed (v7.22) | Concurrency / Leak | `SettingsViewModel.RefreshModelsSilentAsync` Race ข้าม Backend + เมิน Factory + Window ค้างในแรม | `SettingsViewModel.cs`, `SettingsWindow.axaml.cs` |
| **59** | ✅ Fixed (v7.22) | UI Perf / Crash | `GlossaryViewModel` ลูป O(N²), แจ้งเตือน Collection 1,000+ ครั้ง, CSV Import N-Transaction & `async void` แครช | `GlossaryViewModel.cs`, `GlossaryWindow.axaml.cs` |
| **60** | ✅ Fixed (v7.22) | Data Safety / Perf | `CombineSourceParagraphs` ลบช่องว่างไม่สมมาตรกับฝั่งแปล ทำย่อหน้าเยื้องถาวร + Rebuild ทุกคีย์ | `EditorViewModel.cs`, `MainViewModel.cs` |
| **61** | ✅ Fixed (v7.21) | Perf / Scalability | `ImportWebChapterInternalAsync` โหลด 500–2,000 ตอนซ้ำทุกตอนที่นำเข้าเมื่อเปลี่ยนเรื่อง + Sync ซ้ำ 2 รอบ | `MainViewModel.cs` |
| **62** | ✅ Fixed (v7.22) | WebView2 Bug | `UnlockCopyProtectionScript` Capture-Phase `stopPropagation()` พัง `mousedown`/`mouseup` บนเว็บ (Cloudflare/เมนู) | `WebView2Host.cs`, `BrowserImportWindow.axaml.cs` |
| **63** | ✅ Fixed (v7.22) | Leak / Crash | `BrowserImportWindow` ไม่ Unsubscribe Event + อ่าน `CoreWebView2` หลังปิดหน้าต่างแล้วแครช | `BrowserImportWindow.axaml.cs` |
| **64** | ✅ Fixed (v7.22) | Leak / Stability | `WebView2Host` รั่วโฟลเดอร์ `%TEMP%` 5–20MB, Init/Destroy Race, ขาด `ProcessFailed` & Multi-DPI | `WebView2Host.cs` |
| **65** | ✅ Fixed (v7.22) | UI Perf / UX | `MainWindow` Scroll Sync เกิด Feedback Loop สั่น + เดิน Visual Tree ทุกเฟรม | `MainWindow.axaml.cs` |
| **66** | ✅ Fixed (v7.22) | UI Perf / UX | Streaming Auto-Scroll ทำงานทุก Token โดยไม่สนว่าผู้ใช้เลื่อนขึ้นไปอ่าน + `ReadingContentTextBlock` อัปเดตขณะซ่อน | `MainWindow.axaml.cs`, `MainWindow.axaml` |
| **67** | ✅ Fixed (v7.22) | UI Perf | `PointerMoved` / `PointerReleased` ผูก `Tunnel \| Bubble` ทำทั้ง MMB และ Drag รันซ้ำ 2 รอบทุก Pixel | `MainWindow.axaml.cs` |
| **68** | ✅ Fixed (v7.22) | Memory / Handle Leak | `MainWindow` รั่ว Event `PropertyChanged`, `DispatcherTimer` และ Win32 `Cursor` Handle | `MainWindow.axaml.cs` |
| **69** | ✅ Fixed (v7.22) | Startup Perf | สแกน & Parse ไฟล์ฟอนต์แบบ Sync 3 รอบซ้อนบน UI Thread ก่อน `SplashWindow` โผล่ | `App.axaml.cs`, `CustomFontRegistry.cs`, `MainViewModel.cs` |
| **70** | ✅ Fixed (v7.22) | Startup Race | Startup Lifecycle Race (ปิด Splash ก่อนเวลา, Error หลังปิด Splash หาย, ตอนแรกไม่ถูก Select) | `App.axaml.cs`, `MainViewModel.cs`, `MainWindow.axaml.cs` |
| **71** | ✅ Fixed (v7.19) | Reliability / Crash | ขาด Global Unhandled Exception Handler + มี ~20 `async void` ใน View ที่ไร้ `try/catch` | `Program.cs`, `MainWindow.axaml.cs`, `GlossaryWindow.axaml.cs` |
| **72** | ✅ Fixed (v7.22) | UI Perf | Parse HTML (AngleSharp + SmartReader) แบบ Sync บน UI Thread ใน `BrowserImportWindow` | `BrowserImportWindow.axaml.cs` |
| **73** | ✅ Fixed (v7.22) | UI Perf | `SettingsWindow` สร้าง Visual Tree ทั้ง 4 หมวดพร้อมกันทันทีที่เปิดหน้าต่าง (TextBox/Combo/Slider นับสิบ) | `SettingsWindow.axaml` |
| **74** | ✅ Fixed (v7.22) | UI Bug | Drag-and-Drop จัดเรียงตอนขาด Pointer Capture & Edge Auto-Scroll + Leftover Local `Cursor` | `MainWindow.axaml.cs` |
| **75** | ✅ Fixed (v7.23) | Quality | `RunTwoPassPolishAsync` ส่งบริบทผิดชิ้นเมื่อข้าม Chunk กลางตอนที่เสร็จแล้ว | `TranslationPipeline.cs` |
| **76** | ✅ Fixed (v7.23) | Quality / Reliability | Retry รอบสุดท้ายที่ได้ค่าว่างหรือวนลูป เขียนทับคำแปลรอบก่อนหน้าที่มีข้อความใช้ได้ | `TranslationPipeline.cs` |
| **77** | ✅ Fixed (v7.23) | Reliability | `RetranslateParagraphAsync` ไม่มี Auto-Split fallback เมื่อชน `finish_reason: length` | `TranslationPipeline.cs` |
| **78** | ✅ Fixed (v7.23) | Reliability | Header-Wait Timeout ไม่มี Retry + `ConnectFastAsync` พัง Fast-Fail บน IPv4/IPv6 + ขาด Retry Jitter | `LlmClient.cs` |
| **79** | ✅ Fixed (v7.23) | Quality / Reliability | เงียบหายเมื่อเจอ `finish_reason: "content_filter"` หรือ `"max_tokens"` | `LlmClient.cs` |
| **80** | ✅ Fixed (v7.23) | Quality | `Chunker` ตัดบทพูด CJK `「」`/`『』`, ตัดกลาง `！？`, แยก `...` + speaker tag & ขาด Hard-Split | `Chunker.cs` |
| **81** | ✅ Fixed (v7.23) | Quality | บรรทัดว่างที่มี space/tab (`\n \n`) ทำโครงสร้างย่อหน้าพังทั้ง Chunker/Validator/Pipeline | `Chunker.cs`, `OutputValidator.cs`, `TranslationPipeline.cs` |
| **82** | ✅ Fixed (v7.23) | Quality | `GlossaryService` พลาดรูปพหูพจน์อังกฤษ, ภาษาละตินมี Accent/จุด และปล่อยคำศัพท์ซ้ำ | `GlossaryService.cs` |
| **83** | ✅ Fixed (v7.23) | Quality / Reliability | `GlossaryService.ParseCsvRecords` พังเมื่อเจอ `"` กลางคำ (เช่น `12"`) & นำเข้า `TargetTerm` ว่าง | `GlossaryService.cs` |
| **84** | ✅ Fixed (v7.23) | Quality | `IsFullPromptTemplate` เช็กแค่ความยาว `>= 100` ตัว ลบกฎหลักทิ้ง + Hardcode `"ภาษาไทย"` | `PromptBuilder.cs` |
| **85** | ✅ Fixed (v7.23) | Quality / Perf | `DetectPovHint` Regex ข้ามย่อหน้า, มี Branch ตาย (`I` ก่อน `I'm`) & Re-Match ทุกครั้ง | `PromptBuilder.cs` |
| **86** | ✅ Fixed (v7.23) | Quality | `OutputValidator` ตัด Glossary สั้นแบบ Substring บังอังกฤษตกหล่น + ข้ามประโยคสั้น ≤ 40 ตัว | `OutputValidator.cs` |
| **87** | ✅ Fixed (v7.23) | Quality / Reliability | `TrySplitInHalf` แทรกช่องว่างใส่ข้อความ CJK และแบ่งไม่ได้ถ้าเป็นข้อความ CJK/ไทยไร้จุด | `TranslationPipeline.cs` |
| **88** | ✅ Fixed (v7.23) | Reliability / Perf | `finally` ใน Pipeline ทับ Error จริงถ้า `pendingSaveTask` พัง + Query ตอนก่อนหน้าเกินจำเป็น | `TranslationPipeline.cs` |
| **89** | ✅ Fixed (v7.21) | Resource Leak | `NovelDatabase.BackupTo` เปิด Pooling ค้าง ล็อกไฟล์ Backup จนกว่าจะปิดโปรแกรม | `NovelDatabase.cs` |
| **90** | ✅ Fixed (v7.20) | Security / Reliability | ต่อ Connection String แบบ String Interpolation พังถ้า Path มีเครื่องหมาย `;` | `NovelDatabase.cs` |
| **91** | ✅ Fixed (v7.21) | Perf / UI Freeze | `CreateConnection` & SQLite Sync-over-Async บล็อก UI Thread สูงสุด 5 วิเมื่อเกิด Lock | `NovelDatabase.cs`, `NovelRepository.cs` |
| **92** | ✅ Fixed (v7.24) | Data Safety | `AppSettings` Load/Save เสี่ยงหาย (`.tmp` ตายตัว, ไม่ Flush ลงดิสก์, JSON พังแล้วลบทิ้ง, `Shortkeys==null`, ไร้ Bounds Check) | `AppSettings.cs` |
| **93** | ✅ Fixed (v7.21) | Data Safety | `SyncParagraphTranslationAsync` แก้ Chunk แรกที่ซ้ำแทน Chunk จริงเมื่อย่อหน้าซ้ำกัน | `NovelRepository.cs` |
| **94** | ✅ Fixed (v7.21) | Perf / Data | `SaveChunksAsync` สแกน O(M²) & `ReplaceTranslatedText...` ใช้ Regex ไม่ Compile + Case ตายตัว | `NovelRepository.cs` |
| **95** | ✅ Fixed (v7.24) | Quality / Perf | `MobileExportService.SplitParagraphs` รวมนิยายขึ้นบรรทัดเดียว `\n` เป็นก้อนเดียว & Alloc ซ้ำ | `MobileExportService.cs` |
| **96** | ✅ Fixed (v7.24) | Perf / ReDoS | `SmartChapterNaming` Split ทั้งตอนเพื่ออ่าน 5 บรรทัด + Regex ไร้ Timeout + Thrash Cache | `SmartChapterNaming.cs` |
| **97** | ✅ Fixed (v7.24) | Memory / Data | `TextExportImportService` ต่อข้อความทั้งเรื่องใน `StringBuilder`, นำเข้า `.txt` ไร้เพดาน & เพี้ยน ANSI | `TextExportImportService.cs` |
| **98** | ✅ Fixed (v7.24) | Reliability (Bug) | `FetchRawHtmlAsync` ห่อ Exception ของตัวเองซ้ำ 2 ชั้น ทำให้ Error 403/404 อ่านยาก | `WebChapterImportService.cs` |
| **99** | ✅ Fixed (v7.24) | Reliability | `WebChapterImportService` Redirect วนซ้ำตอนสุดท้าย & `EffectiveCount` ไม่ตรงกับจำนวนจริง | `WebChapterImportService.cs` |
| **100** | ✅ Fixed (v7.24) | Performance | `WebChapterImportService` สแกน `doc.All.ToList()` ทั้ง DOM & ใช้ Regex ไม่ Compile ในลูป | `WebChapterImportService.cs` |
| **101** | ✅ Fixed (v7.24) | Reliability / Data | `CustomFontService` เมิน `encodingId`, ทับไฟล์ฟอนต์ชื่อชนกัน & ลบไม่ครบเมื่อไฟล์โดนล็อก | `CustomFontService.cs` |
| **102** | ✅ Fixed (v7.24) | Security / Offline | `MobileExportService` แทรก `DEFAULT_FONT_KEY`/CSS ไม่ Escape & โหลด Google Fonts จากเน็ต | `MobileExportService.cs` |
| **103** | ✅ Fixed (v7.21) | Data Safety | `NovelDatabase.Initialize` Drop/Create Trigger นอก Transaction & Backfill ไม่ซ่อม Drift | `NovelDatabase.cs` |
| **104** | ✅ Fixed (v7.22) | Concurrency / State | `ParallelBatchContext` แครชถ้ามี Chapter ID ซ้ำ & นับตอน Error/Cancel เป็น "เสร็จ" | `MainViewModel.cs` |
| **105** | ✅ Fixed (v7.22) | State Corruption | `OnSelectedChapterChanged(null)` ไม่ล้าง `Editor.ParagraphPairs` & `ActiveGlossary` | `MainViewModel.cs` |
| **106** | ✅ Fixed (v7.22) | Concurrency / Data | `InsertChapterBeforeAsync`/`AfterAsync` ขาด Guard `IsTranslating` & ไม่ Flush Save ก่อนสลับ | `MainViewModel.cs` |
| **107** | ✅ Fixed (v7.22) | UI Perf / State | `ReorderChaptersAsync` O(N×M), คืน `IsSelected` ให้ตอนที่ถูกกรองซ่อน & ไม่แจ้ง Update นับจำนวน | `MainViewModel.cs` |
| **108** | ✅ Fixed (v7.22) | Perf / Crash | `DeleteChapterAsync` & `ImportTxtFilesAsync` ยิง N Transaction, ไร้ `try/catch` & ไม่จำ Story ก่อน Await | `MainViewModel.cs` |
| **109** | ✅ Fixed (v7.22) | Data / Crash | Export/Backup/Restore/Wi-Fi ขาด `try/catch`, ขาด `SanitizeFileName`, และ `Restore` ไม่ล้าง Cache/Server | `MainViewModel.cs` |
| **110** | ✅ Fixed (v7.21) | Crash / Perf | `LoadInitialDataAsync` ไร้ `try/catch` + โหลดเรื่องใส่ 2,000 ตอนทีละตัว (4,000+ Events) | `MainViewModel.cs` |
| **111** | ✅ Fixed (v7.22) | UI Performance | `SelectedChaptersCount` สแกน LINQ ซ้ำ 4–7 รอบ/คลิก & `ReadingChapterPositionText` รันทุกคีย์ | `MainViewModel.cs` |
| **112** | ✅ Fixed (v7.22) | Crash / Data | `SettingsViewModel`: ลบฟอนต์ไร้ `try/catch`, ขาด Clamp `Temperature`/`AutoSaveDelay`, ยอม Save Key พัง | `SettingsViewModel.cs` |
| **113** | ✅ Fixed (v7.22) | Crash / Perf | `GlossaryViewModel`: NRE ถ้าคอลัมน์เป็น NULL, Cast Enum `-1` ลง DB, แก้ 1 ตัวโหลดใหม่ทั้งตาราง | `GlossaryViewModel.cs` |
| **114** | ✅ Fixed (v7.22) | Startup | โหลดแพ็กเกจ `Avalonia.Fonts.Inter` และ `.WithInterFont()` ทั้งที่แอปไม่เคยใช้ฟอนต์ Inter | `Program.cs`, `NovelTranslator.App.csproj` |
| **115** | ✅ Fixed (v7.22) | UI Bug / Perf | MMB Auto-Scroll ลบ `Cursor="Hand"` เดิมถาวร, เรียก Resource 4×/MouseMove & ความเร็วขึ้นกับ FPS | `MainWindow.axaml.cs` |
| **116** | ✅ Fixed (v7.22) | UI Perf | `CheckAndShowGlossaryPopup` โพสต์ Dispatcher ทุกคีย์ที่ปล่อยแม้ไม่ได้คลุมคำ + คำนวณ Rect ทิ้งเปล่า | `MainWindow.axaml.cs` |
| **117** | ✅ Fixed (v7.22) | UI Perf / Race | `ChapterListBox` สร้าง `TextBox` ซ่อนทุกแถว + ใช้ `async void` `Task.Delay(30)` โฟกัส | `MainWindow.axaml`, `MainWindow.axaml.cs` |
| **118** | ✅ Fixed (v7.22) | UI Bug | `MainWindow` Layout ชนกัน (`ApplyEditorFont` ทับ Binding, Header กับ Splitter แยก Grid, ความกว้าง Sidebar หาย) | `MainWindow.axaml`, `MainWindow.axaml.cs` |
| **119** | ✅ Fixed (v7.22) | Validation / UX | `SettingsWindow` ผูก TextBox กับ `float/int` ตรงๆ (เลขทศนิยมเพี้ยน/Error เงียบ) & Shortcut อัดปุ่มเดี่ยวได้ | `SettingsWindow.axaml`, `SettingsWindow.axaml.cs` |
| **120** | ✅ Fixed (v7.22) | UI Perf / Leak | `OnUploadFontClicked` บล็อก UI ทีละไฟล์ & `CustomFontRegistry` โหลดฟอนต์ซ้ำโดยไม่ Dedup | `SettingsWindow.axaml.cs`, `CustomFontRegistry.cs` |
| **121** | ✅ Fixed (v7.22) | UI Perf / Leak | `GlossaryWindow`: ลูป `Ctrl+A`, Sync CSV Export, ไม่ Unsubscribe Event & DataGrid ขาด `x:DataType` | `GlossaryWindow.axaml`, `GlossaryWindow.axaml.cs` |
| **122** | ✅ Fixed (v7.22) | Crash / Leak | ใช้ `IStorageFile.Path.LocalPath` แทน `TryGetLocalPath()` และไม่ `Dispose` ไฟล์ Picker Handle | `MainWindow.axaml.cs`, `GlossaryWindow.axaml.cs` |
| **123** | ✅ Fixed (v7.22) | UI Bug | เรียก `BeginMoveDrag(e)` บนหัว Dialog 4 หน้าต่างโดยไม่เช็ก `IsLeftButtonPressed` | `MainWindow.axaml.cs`, `SettingsWindow.axaml.cs`, ฯลฯ |
| **124** | ✅ Fixed (v7.22) | Validation / Crash | `FirstRunWindow` ขาดตรวจรูปแบบ URL, `_settings.Save()` ไร้ `try/catch` & กด Esc/Enter ไม่ได้ | `FirstRunWindow.axaml.cs` |
| **125** | ✅ Fixed (v7.23) | Memory / Perf | `LlmClient` Re-Serialize JSON ซ้ำใน Retry และถือ `currentJson` ก้อนใหญ่ไว้ตลอด Stream | `LlmClient.cs` |
| **126** | ✅ Fixed (v7.23) | Reliability | `BuildEndpointUrl` ทำ URL ที่มี Query String (เช่น Azure OpenAI) พัง & `PrewarmConnectionAsync` ไม่ใส่ Auth Header | `LlmClient.cs` |
| **127** | ✅ Fixed (v7.23) | Perf / Memory | `CleanPreamble` รัน Regex `<think>` แม้ไม่มี `<`, Split Prefix ซ้ำ & Normalize `\r\n` 2 รอบ | `OutputValidator.cs` |
| **128** | ✅ Fixed (v7.23) | Quality / Perf | `GlossaryExtractor`: แทนที่ placeholder 2 รอบชนกัน, Parse JSON ซ้ำ 2 รอบ & `using` ส่วนเกิน | `GlossaryExtractor.cs`, `GlossaryService.cs` |
| **129** | ✅ Fixed (v7.23) | Perf / Quality | Streaming `WordByWord` ตอน Auto-Split ซ่อนครึ่งแรกระหว่างแปลครึ่งหลัง + ต่อ `\n\n` เกินตอนคิด | `TranslationPipeline.cs` |
| **130** | ✅ Fixed (v7.24) | HTTP Compliance | `LocalWifiServer` เมิน HTTP Verb (`POST`/`HEAD`) & แตก `UriFormatException` เมื่อ Query `%` ผิดรูป | `LocalWifiServer.cs` |
| **131** | ✅ Fixed (v7.24) | Data Safety | ตาราง `GlossaryEntries` ขาด `UNIQUE(StoryId, SourceTerm COLLATE NOCASE)` & `Insert` ไม่ Trim | `NovelDatabase.cs`, `NovelRepository.cs` |
| **132** | ✅ Fixed (v7.24) | Memory / Stability | `WebChapterImportService` `HttpClientHandler` ขาด `PooledConnectionLifetime` และสะสม Cookie ไม่จำกัด | `WebChapterImportService.cs` |
| **133** | ✅ Fixed (v7.24) | Perf / UX | `MobileExportService` Alloc `UTF8Encoding` ซ้ำ 2,000+ ครั้งและไม่รับ `CancellationToken` | `MobileExportService.cs` |
| **134** | ✅ Fixed (v7.24) | Reliability (LAN) | `LocalWifiServer.GetLocalLanIp` อาจหยิบ IP ของ Docker/VMware/Tailscale/WireGuard แทน Wi-Fi จริง | `LocalWifiServer.cs` |
| **135** | ✅ Fixed (v7.24) | Memory / Leak | `_fakeProgressTimer` สร้าง Instance ใหม่ทุก Chunk และไม่ถูกสั่งหยุดเมื่อ Close Timeout | `MainViewModel.cs` |
| **136** | ✅ Fixed (v7.24) | Code Quality | `StoryListViewModel` เรียก `c.Title.Contains` แบบไม่กัน null & `ParagraphPairViewModel` ขาด `CanExecute` | `StoryListViewModel.cs`, `ParagraphPairViewModel.cs` |
| **137** | ✅ Fixed (v7.24) | Concurrency / UX | `AutoExtractAndSaveGlossaryAsync` โชว์แบนเนอร์แจ้งเตือนแม้ผู้ใช้สลับเรื่องหรือกดหยุดแล้ว | `MainViewModel.cs` |
| **138** | ✅ Fixed (v7.24) | UI / Accessibility | Style ซ่อน `ScrollBar` (`Opacity="0"`) ถาวรจนกว่าจะเอาเมาส์ชี้ ทำให้ไม่เห็นตำแหน่งเลื่อน | `App.axaml` |
| **139** | ✅ Fixed (v7.24) | Startup / Safety | `App.axaml.cs` สร้าง SolidColorBrush ซ้ำเมื่อเป็นธีม Light & `SplashWindow` ไม่เช็ก UI Thread | `App.axaml.cs`, `SplashWindow.axaml.cs` |
| **140** | ✅ Fixed (v7.24) | UX & Build Hygiene | URL bar บน Browser ไม่แจ้งเหตุผลเมื่อโดนบล็อก, `Grid.RowSpan="2"` เกิน, `LogToTrace()` ใน Release & Skew แพ็กเกจ | `BrowserImportWindow.axaml.cs`, `MainWindow.axaml`, `Program.cs` |

---

## Tier 1: 🔴 Critical (#1–#16) — ต้องแก้ก่อนสุด (ข้อมูลพัง / แครช / ช่องโหว่ร้ายแรง)

### #1. Two-Pass Polish Resume ซ้ำซ้อนและทิ้ง Draft รอบ 1
- **ไฟล์ & บรรทัด:** `src/NovelTranslator.Core/Translation/TranslationPipeline.cs:70-82, 128-129, 200-211, 506-646` (`TranslateChapterAsync`, `RunTwoPassPolishAsync`)
- **สาเหตุ:** Pass 1 บันทึกร่างทุก chunk ลง DB โดยตั้ง `IsCompleted = false` แต่ยัดร่างทั้งหมดลง `chapter.TranslatedText` ไปแล้ว เมื่อถูกยกเลิก/Error หลัง Pass 2 จบไปบางส่วน แล้วมากดแปลต่อ (Resume): (1) `preserveExistingTranslation = true` หยิบ `chapter.TranslatedText` ทั้งก้อน (ที่มีทั้ง `[P0, D1, D2]`) ใส่ `appendedParts[0]`, (2) Pass 1 ข้ามเฉพาะ `IsCompleted = true` จึง **แปล D1, D2 ใหม่อีกครั้ง** แล้วต่อท้าย `appendedParts` ทำให้ DB เก็บ `[P0, D1, D2, P1, P2]` ซ้ำซ้อน, และ (3) ทิ้ง Draft รอบ 1 ที่มีอยู่แล้วทุกครั้งเมื่อ `completedCount == 0`
- **ผลกระทบ:** คำแปลในตอนซ้ำเบิ้ลถาวรเมื่อหยุดแล้วแปลต่อในโหมดเกลาคำ และเสียเวลา/Token แปลร่างรอบ 1 ใหม่หมด
- **แนวทางแก้:** ปิด `preserveExistingTranslation` หากพบ chunk ที่ `!c.IsCompleted` แต่มี `TranslatedText` อยู่แล้ว (หรือประกอบ `appendedParts` จากเฉพาะ chunk ที่เสร็จสมบูรณ์ต้นตอนเท่านั้น) และใน `RunTwoPassPolishAsync` ถ้า `!chunk.IsCompleted && !string.IsNullOrWhiteSpace(chunk.TranslatedText)` ให้นำเข้าคิว Pass 2 (`draftedItems`) โดยไม่ต้องแปล Pass 1 ซ้ำ

### #2. SQLite FTS5 `DELETE` ทำ Full-Table Scan ทุก Chunk + เก็บข้อความซ้ำ 2 เท่า
- **ไฟล์ & บรรทัด:** `src/NovelTranslator.Core/Data/NovelDatabase.cs:94-121` (`Initialize`), `NovelRepository.cs:58-62, 106-116, 252-292`
- **สาเหตุ:** `Chapters_Fts` สร้างเป็น Standalone content table (ซ้ำซ้อนข้อมูลข้อความเต็มใน DB เป็น 2 เท่า) และ Trigger `trg_chapters_au`/`trg_chapters_ad` สั่ง `DELETE FROM Chapters_Fts WHERE ChapterId = old.Id` โดย `ChapterId` เป็น `UNINDEXED` (ตรวจด้วย SQLite `EXPLAIN QUERY PLAN` พบว่าเป็น `SCAN F VIRTUAL TABLE` เต็มตารางทุกครั้ง แทนที่จะอิง `rowid`) แถม `SaveChunkProgressAsync` อัปเดต `Chapters.TranslatedText` ทุก chunk ทำให้ re-tokenize ทั้งตอนซ้ำทุก chunk (O(K²))
- **ผลกระทบ:** ไฟล์ DB โต 2 เท่า; แปล Parallel ช้าลงและยึด Writer Lock นาน; ลบนิยาย 2,000 ตอนทำให้ค้างเป็นนาที (2,000 × Full-Table Scan)
- **แนวทางแก้:** ย้าย `Chapters_Fts` เป็น external-content (`content='Chapters', content_rowid='Id'`) หรืออย่างน้อย `INSERT` ระบุ `rowid = new.Id` แล้ว `DELETE ... WHERE rowid = old.Id` (O(log N)) และพิจารณาย้าย FTS update ไปตอนจบตอน

### #3. SQLite `BEGIN DEFERRED` เกิด `SQLITE_BUSY` Deadlock ระหว่างแปล Parallel
- **ไฟล์ & บรรทัด:** `src/NovelTranslator.Core/Data/NovelRepository.cs:121-197, 263-291, 359-488`
- **สาเหตุ:** `conn.BeginTransaction()` ใน `Microsoft.Data.Sqlite` เป็น `BEGIN DEFERRED`; เมื่อ 2 Thread เริ่มอ่านก่อนแล้วค่อยอัปเกรดเป็น Write Lock พร้อมกันในโหมด WAL, SQLite จะปฏิเสธและโยน `SQLITE_BUSY` ทันทีโดย **ไม่รอ `busy_timeout`** ส่วน `GlossaryWriteLock` ก็คลุมเฉพาะ `BulkInsertUniqueGlossaryEntriesAsync` เท่านั้น
- **ผลกระทบ:** เปิดแปลพร้อมกัน 2–8 ตอน (หรือ Auto-Save ชน Pipeline) แล้วหลุด `SQLite Error 5: 'database is locked'` กลางคัน
- **แนวทางแก้:** เปลี่ยน Write Transaction ทั้งหมดเป็น `conn.BeginTransaction(deferred: false)` (`BEGIN IMMEDIATE`) เพื่อให้เข้าคิวรอ Writer Lock ตาม `busy_timeout = 5000` ได้จริง

### #4. `NovelDatabase.RestoreFrom` เขียนทับฐานข้อมูลจริงด้วยไฟล์เปล่า/พังได้
- **ไฟล์ & บรรทัด:** `src/NovelTranslator.Core/Data/NovelDatabase.cs:160-171` (`RestoreFrom`)
- **สาเหตุ:** ใช้ `new SqliteConnection($"Data Source={sourceBackupPath}")` ซึ่ง Default เป็น `ReadWriteCreate` หากไฟล์หาย/พิมพ์ผิดจะสร้าง DB เปล่าขึ้นมาแล้ว `BackupDatabase` ทับ `novels.db` จริงทันที และไม่มีการตรวจ `File.Exists`, `PRAGMA integrity_check`, หรือเช็กตารางหลัก (`Stories`, `Chapters`)
- **ผลกระทบ:** เลือกไฟล์ผิดหรือไฟล์เสีย = ล้างนิยายทั้งคลังหายถาวร
- **แนวทางแก้:** ตรวจสอบ `File.Exists` + เปิด Source ด้วย `Mode = SqliteOpenMode.ReadOnly, Pooling = false` + เช็ก `PRAGMA integrity_check = 'ok'` และตารางหลักก่อน `BackupDatabase` (พร้อมสำรองไฟล์เดิมก่อนทับ)

### #5. `WebChapterImportService` SSRF Bypass หลายช่องทาง
- **ไฟล์ & บรรทัด:** `src/NovelTranslator.Core/Export/WebChapterImportService.cs:47-61, 290-344, 1094-1125`
- **สาเหตุ:** (1) ไม่ Resolve DNS เช็ก IP ก่อนเชื่อมต่อ (`http://127.0.0.1.nip.io:11434/`, `http://localtest.me:8765/`, `http://localhost./` ผ่านหมด), (2) เปิด `AllowAutoRedirect = true` ทำให้ Redirect 302 พุ่งเข้า `127.0.0.1` / `169.254.169.254` **ก่อน** ถึงบรรทัดเช็ก `IsBlockedUri(finalUri)`, และ (3) `IsBlockedUri` ไม่แปลง `IsIPv4MappedToIPv6` (`[::ffff:127.0.0.1]`), ไม่บล็อก `[::]` และ `100.64.0.0/10` (CGNAT/Tailscale)
- **ผลกระทบ:** ลิงก์นิยายหรือ `<a rel="next">` ที่มีเจตนาร้ายสามารถยิงทะลุไปพอร์ตภายในเครื่อง (Ollama, LM Studio, LocalWifiServer) หรือ LAN/Cloud Metadata
- **แนวทางแก้:** ใช้ `SocketsHttpHandler` ที่ `AllowAutoRedirect = false` (วนเช็ก Redirect ทีละ Hop สูงสุด 5 ครั้ง) พร้อม `ConnectCallback` ที่ Resolve DNS, แปลง `MapToIPv4()`, บล็อก Loopback/Private/Link-local/Unspecified/CGNAT/ULA/Multicast ทุก IP แล้ว Connect ตรงไป IP นั้น (กัน DNS Rebinding ด้วย)

### #6. WebView2 Security Sandbox Bypass
- **ไฟล์ & บรรทัด:** `src/NovelTranslator.App/Views/BrowserImportWindow.axaml.cs:92-150`, `Controls/WebView2Host.cs:132-138, 198-280`
- **สาเหตุ:** (1) ไม่ดัก `NewWindowRequested` (`window.open` เปิดป๊อปอัปเข้า `localhost`/`file://` ได้ไร้การตรวจ), (2) ไม่ดัก `FrameNavigationStarting` (`<iframe src="http://127.0.0.1:...">` ทะลุหมด), (3) ไม่ปิด `DownloadStarting` และ `PermissionRequested`, (4) `FetchHtmlViaBrowserSessionAsync` เรียก `fetch()` ซึ่งตาม Redirect ได้โดยไม่ตรวจ `r.url` และส่ง `html` กลับผ่าน `postMessage` โดยไม่จำกัดขนาด 5MB, (5) `OnWebMessageReceived` ไม่ตรวจ Origin และเปิด `IsWebMessageEnabled = true` กับทุกเว็บ
- **ผลกระทบ:** หน้าเว็บภายนอกเปิดป๊อปอัป/iframe ยิงเข้า LAN/Localhost, สั่งดาวน์โหลดไฟล์, ขอสิทธิ์กล้อง/ไมค์, หรืออัด IPC จนโปรแกรม OOM
- **แนวทางแก้:** ดัก `NewWindowRequested`, `FrameNavigationStarting`, `DownloadStarting` (`Cancel = true`), `PermissionRequested` (`Deny`), เช็ก `r.url` + จำกัดขนาด 5MB ใน `fetch()` และตรวจ `e.Source` ใน `OnWebMessageReceived`

### #7. `LocalWifiServer` เปิด `0.0.0.0` ไร้ Auth + DoS ง่ายมาก
- **ไฟล์ & บรรทัด:** `src/NovelTranslator.Core/Export/LocalWifiServer.cs:56-62, 109-209`
- **สาเหตุ:** เปิดรับทุกเครื่องบนเครือข่าย (`0.0.0.0`) แบบ HTTP เปลือยไม่มี PIN/Token; ตั้ง `client.ReceiveTimeout`/`SendTimeout` ซึ่งไม่มีผลกับ Async `ReadLineAsync`/`WriteAsync`; อ่าน Header ไม่จำกัดความยาวและจำนวนบรรทัด; และไม่จำกัดจำนวน Connection พร้อมกัน (`Task.Run` อิสระ)
- **ผลกระทบ:** ใครก็ตามบน Wi-Fi/สาธารณะเดียวกันดึงนิยายทั้งคลังได้หมด หรือยิงคำขอค้าง/บรรทัดยาวเพื่อกินแรมจน ReadLator แครช
- **แนวทางแก้:** เพิ่ม Random Session PIN/Token ใน URL, จำกัด Concurrency ด้วย `SemaphoreSlim`, ใช้ linked timeout CTS สำหรับ Read/Write, และจำกัด Header สูงสุด 8 KB / 64 บรรทัด

### #8. `MobileExportService` หน้าเว็บออฟไลน์จอดำเมื่อ `localStorage` ถูกบล็อก
- **ไฟล์ & บรรทัด:** `src/NovelTranslator.Core/Export/MobileExportService.cs:551, 561, 565, 587, 599, 624, 632, 642`
- **สาเหตุ:** `init()` ใน JS อ่าน/เขียน `localStorage` ตรงๆ โดยไม่มี `try/catch` ซึ่งบน iOS Safari Private หรือ Android WebView (`content://` จาก Files/LINE/Drive) จะโยน `SecurityError` ตั้งแต่อยู่บรรทัดแรกก่อนโหลดสารบัญและเนื้อหาตอน
- **ผลกระทบ:** เปิดไฟล์ HTML ที่ Export ไปแล้วขึ้นจอว่างเปล่าบนมือถือ
- **แนวทางแก้:** ห่อ `localStorage.getItem`/`setItem` ด้วย helper `safeGet`/`safeSet` ที่มี `try { ... } catch {}`

### #9. `MainWindow.OnClosing` กดปิดซ้ำปิดทันทีกลาง Flush + `async void` ไร้ `try/catch`
- **ไฟล์ & บรรทัด:** `src/NovelTranslator.App/Views/MainWindow.axaml.cs:68-80` (`OnClosing`)
- **สาเหตุ:** ตั้ง `_isClosingAfterFlush = true` ทันทีตอนเริ่ม Flush (ซึ่งรอได้สูงสุด 3 วินาที) หากผู้ใช้กดปิด (X / Alt+F4) ซ้ำครั้งที่ 2 ระหว่างรอก็จะผ่านเงื่อนไข `!_isClosingAfterFlush` ปิดหน้าต่างทันที และ `OnClosing` เป็น `async void` ไร้ `try/catch`
- **ผลกระทบ:** คำแปล/การแก้ไขอัตโนมัติที่กำลัง Flush สูญหาย หรือแครชเมื่อ DB เขียนไม่สำเร็จตอนปิดโปรแกรม
- **แนวทางแก้:** ใช้สถานะ 3 ขั้น (`None`, `Flushing`, `ReadyToClose`), ห่อ `PrepareForCloseAsync` ใน `try/finally` + ปิด `WifiServer` ก่อน `Close()`

### #10. `OnSelectedStoryChanged` `async void` ไร้ `try/catch` + Race สลับเรื่องแล้วตอนปนข้ามเรื่อง
- **ไฟล์ & บรรทัด:** `src/NovelTranslator.App/ViewModels/MainViewModel.cs:773-855`
- **สาเหตุ:** สลับ Story A → B เร็วๆ ทำให้ Task ของ A และ B วิ่ง DB ทับกัน Task ที่เสร็จทีหลังจับตอนของ A ไป `Chapters.Add` ใส่ list ของ B; และไม่มี `try/catch` คลุม `async void`
- **ผลกระทบ:** รายชื่อตอนจาก 2 เรื่องปนกัน (เซฟ/เรียงตอนผิดเรื่อง) หรือโปรแกรมเด้งปิดเมื่อ SQLite Error
- **แนวทางแก้:** ใช้ Version Counter `_storyLoadVersion` + ตรวจหลังทุก `await` และห่อ `try/catch` แจ้งสถานะ

### #11. `_autoSaveTimer.Tick` `async void` ไร้ `try/catch` + Fire-and-Forget Save ข้อมูลหาย
- **ไฟล์ & บรรทัด:** `src/NovelTranslator.App/ViewModels/MainViewModel.cs:44-48, 483-520, 650-654, 891-901`
- **สาเหตุ:** (1) `_autoSaveTimer.Tick` มี `await Editor.RefreshActiveGlossaryAsync` ที่ไร้ `try/catch`, (2) `OnSelectedChapterChanging` และ `ToggleFocusMode` ยิง `_ = Save...Async(...)` แบบไม่เก็บ Task ไว้รอ ทำให้ `HasPendingCloseWork` / `PrepareForCloseAsync` นึกว่าไม่มีงานค้างแล้วปิดแอปกลางการเขียน DB
- **ผลกระทบ:** แอปเด้งจาก error ใน Auto-save หรือข้อความที่เพิ่งแก้หายเมื่อสลับตอน/เข้า Focus Mode แล้วปิดแอปทันที
- **แนวทางแก้:** เก็บ Reference `_activeSaveTask` ให้ `HasPendingCloseWork` และ `PrepareForCloseAsync` รอจนเสร็จจริง และห่อ `Tick` ใน `try/catch`

### #12. Cross-Thread `INotifyPropertyChanged` & Data Race บน `Chapter` ใน `Task.Run`
- **ไฟล์ & บรรทัด:** `src/NovelTranslator.App/ViewModels/MainViewModel.cs:1523-1591`, `TranslationPipeline.cs:81-265`, `DomainModels.cs:89-102`
- **สาเหตุ:** `TranslationPipeline` รันใน `Task.Run` แต่แก้ `chapter.Status` (ยิง `PropertyChanged` บน UI model ทันทีจาก Background Thread) และเขียน `chapter.TranslatedText` แข่งกับ `Progress<T>` บน UI Thread
- **ผลกระทบ:** เสี่ยง Cross-thread UI binding crash ใน Avalonia และข้อมูลใน `Chapter` ถูกเขียนแข่งกัน
- **แนวทางแก้:** อัปเดต Property ของ UI-bound `Chapter` เฉพาะบน `Dispatcher.UIThread` ผ่าน `Progress<T>` และหลัง `await Task.Run` จบ

### #13. `RefreshActiveGlossaryAsync` แก้ Collection นอก UI Thread + Stale Overwrite + Glossary ผิดตอน
- **ไฟล์ & บรรทัด:** `src/NovelTranslator.App/ViewModels/EditorViewModel.cs:52, 142-154`, `MainViewModel.cs:926-933, 2819`
- **สาเหตุ:** (1) `RefreshActiveGlossaryAsync` ใช้ `lock` แก้ `ActiveGlossary` แต่ไม่ Dispatch กลับ UI Thread, (2) `SyncParagraphPairs` อ่าน `ActiveGlossary.ToList()` นอก `lock` (`Collection was modified`), (3) ไม่มี generation check ทำให้กดเปลี่ยนตอนเร็วๆ แล้วได้คำศัพท์ตอนเก่ามาทับ, (4) ใน `OnSelectedChapterChanged`, `SyncParagraphPairs` รัน **ก่อน** `RefreshActiveGlossaryAsync` จะดึง DB เสร็จ ทำให้จับคู่ศัพท์ของ **ตอนก่อนหน้า** ค้างไว้, (5) `FindMatchingEntries` รันซิงโครนัสบน UI Thread
- **ผลกระทบ:** Crash นอก UI Thread, แสดง Glossary ผิดตอนใน Paragraph Mode, และ UI ค้างเมื่อมี Glossary 1,000+ คำ
- **แนวทางแก้:** เพิ่ม Generation token, รัน `FindMatchingEntries` ใน `Task.Run`, ย้ายการแก้ `ObservableCollection` เข้า `Dispatcher.UIThread`, และรีเฟรช `MatchedGlossary` ของ `ParagraphPairs` หลังโหลดเสร็จ

### #14. Paragraph Mode ไร้ UI Virtualization (`ScrollViewer` ครอบ `ItemsControl`)
- **ไฟล์ & บรรทัด:** `src/NovelTranslator.App/Views/MainWindow.axaml:601-659`
- **สาเหตุ:** วาง `ItemsControl` (Default เป็น `StackPanel` ไม่ Virtualize) ไว้ใน `<ScrollViewer>` (ให้ความสูงเป็น `∞`) ทำให้ตอนที่มี 200–500 ย่อหน้าต้องสร้าง `TextBox` สด 400–1,000+ ตัว, ContextMenu, SVG และ Binding `$parent[Window]` นับพันจุดพร้อมกัน
- **ผลกระทบ:** กดสลับเข้าโหมดเทียบย่อหน้าหรือเปิดตอนยาวแล้วแอปค้างหลายวินาที กินแรมสูง เลื่อนหน้ากระตุก
- **แนวทางแก้:** ลบ `<ScrollViewer>` ชั้นนอกแล้วเปลี่ยน `<ItemsControl>` เป็น `<ListBox>` (ใช้ `VirtualizingStackPanel` อัตโนมัติ, ปรับ Style `ListBoxItem` ให้โปร่งใส/ไร้ padding/focus frame) และลด Binding `$parent[Window]`

### #15. `SearchReplaceViewModel.PreviewMatchesAsync` สแกนทั้งเรื่องบน UI Thread ไร้เพดาน + Add ทีละตัว
- **ไฟล์ & บรรทัด:** `src/NovelTranslator.App/ViewModels/SearchReplaceViewModel.cs:52-102`, `SearchReplaceWindow.axaml:63-72`
- **สาเหตุ:** ค้นหาคำทั้งเรื่อง (500–2,000 ตอน) แบบ Sync บน UI Thread โดยไม่จำกัดจำนวน Preview และเรียก `Previews.Add(...)` ทีละรายการ (50,000+ `CollectionChanged` Events เมื่อค้นคำสามัญอย่าง `"เขา"`, `"the"`)
- **ผลกระทบ:** หน้าต่างค้าง/แฮงก์หรือ OOM เมื่อค้นคำที่เจอบ่อยในนิยายเรื่องยาว
- **แนวทางแก้:** ย้าย Loop สแกนเข้า `Task.Run`, จำกัดรายการแสดงผล Preview (เช่น 500–1,000 รายการแรก พร้อมเก็บยอดรวมจริงในตัวนับ) และแทนที่ Collection รวดเดียว

### #16. `CancellationTokenSource` Dispose ชนกัน (`ObjectDisposedException`) ใน Scan & Stop
- **ไฟล์ & บรรทัด:** `src/NovelTranslator.App/ViewModels/MainViewModel.cs:1429-1480, 1729-1734`
- **สาเหตุ:** `CancelBackgroundGlossaryScan` สั่ง `Dispose()` ทันทีทั้งที่ `RunBackgroundGlossaryScanAsync` ยังใช้งาน `bgCts.Token` / `bgCts.IsCancellationRequested` อยู่ (และ `finally` ก็จะ Dispose ซ้ำ); ส่วน `StopTranslation` เรียก `Cancel()` โดยไม่ดัก `ObjectDisposedException`
- **ผลกระทบ:** แครชเป็นระยะเมื่อกดปุ่มหยุดแปลหรือสลับเรื่องระหว่างสแกนคำศัพท์เบื้องหลัง
- **แนวทางแก้:** ให้ Task เจ้าของเป็นคน `Dispose()` ใน `finally` เท่านั้น (ฝ่าย Cancel แค่ `Interlocked.Exchange` เป็น `null` แล้วเรียก `.Cancel()` ใน `try/catch (ObjectDisposedException)`)

---

## Tier 2: 🟠 High (#17–#74)

### 2A. AI, LLM Client & Glossary (#17–#35)

- **#17 Pass-2 Polish ชน `finish_reason: length` กับ Chunk ที่ Auto-Split ใน Pass 1** — `TranslationPipeline.cs:524-540, 602-641, 752-945`
  Pass 1 แตก chunk ยาวเป็นส่วนย่อยจนผ่าน แต่ Pass 2 (`PolishSegmentAsync`) ส่งต้นฉบับ+ร่างเต็มก้อนกลับไปเกลาโดยไม่มี fallback แตกครึ่ง ทำให้ชน `max_tokens` แล้วทิ้งผลเกลาฟรี — **แนวทางแก้:** เพิ่ม Auto-split fallback แบบเดียวกับ Pass 1 ใน `PolishSegmentAsync` (หรือจำคู่ sub-chunk จาก Pass 1 ไว้เกลาตามส่วนย่อย)
- **#18 Default `ReasoningEffort=Off` ส่ง uncached `"reasoning_effort":"none"` ทุก Chunk & พังบน HTTP 422** — `LlmClient.cs:265-284, 565-670`
  Fallback ปัจจุบันจับแค่ HTTP `400 BadRequest` จึงพังทันทีบนเซิร์ฟเวอร์ตระกูล FastAPI/vLLM/LiteLLM ที่คืน `422 UnprocessableEntity` และไม่จำ Capability ระดับ `(hostKey, model)` ทำให้เสีย 1 Round-Trip Error ทุก chunk ในตอน 50 chunk — **แนวทางแก้:** รองรับ HTTP `422` ร่วมกับ `400` และแคช flag ความสามารถต่อ `(hostKey, model)`
- **#19 ขาด Timeout อ่าน Body ของ Non-Streaming JSON และ Error Response** — `LlmClient.cs:32-35, 316, 610, 621, 674, 730-735`
  `SharedHttpClient.Timeout` เป็น `Infinite` และ `timeoutCts` ใน `SendChatRequestAsync` จบแค่ตอนได้ Header ทำให้ `ReadAsStringAsync(cancellationToken)` ค้างถาวรได้ถ้าเน็ตนิ่งหลัง Header — **แนวทางแก้:** สร้าง helper `ReadStringWithTimeoutAsync` ห่อทุกจุดอ่าน body ด้วย timeout (`GetRequestTimeout()` / 15s สำหรับ Error drain)
- **#20 Chunk `\n` เดี่ยวส่ง Context ยาว 4 เท่า** — `TranslationPipeline.cs:158-168, 239-240, 513-522, 1036-1050`
  `GetLastParagraphs`/`GetFirstParagraphs` split แค่ `\n\n` พอเจอตอนที่แบ่งด้วย `\n` เดี่ยว (เช่นเว็บนิยาย/CJK) ย่อหน้าเดียวคือทั้ง 600 คำ ทำให้ส่ง Context ไปกลับเกือบ 4,000 Tokens เพิ่ม TTFT/ค่า API 4 เท่า — **แนวทางแก้:** ถ้า split `\n\n` ได้ <= 1 ส่วนให้ fallback split `\n` และใส่เพดานตัวอักษร (~1,200 chars)
- **#21 `GlossaryService.FindMatchingEntries` O(G×N) + Double-Scan + Re-Scan ใน Pass 2** — `GlossaryService.cs:16-66`, `TranslationPipeline.cs:606, 701`
  ไล่ `.Contains` ทุกคำใน Glossary (1,000+ คำ) × ทุก Chunk แล้ว `ContainsWholeWordIgnoreCase` สแกนตั้งแต่ตัวแรกซ้ำอีกรอบ แถม Pass 2 คำนวณใหม่ทั้งหมด — **แนวทางแก้:** สร้าง Chapter-scoped `GlossaryMatcher` (Index คำ ASCII + `SearchValues`/Trie สำหรับ CJK รอบเดียว O(N)) และแคชผลจับคู่จาก Pass 1 ให้ Pass 2
- **#22 `OutputValidator.RepetitionLoopRegex` ช้าและพลาดประโยคซ้ำ > 80 ตัว** — `OutputValidator.cs:68-71, 380-413`
  Regex `(.{15,80}?)(?:\s*\1){3,}` ลอง backreference ~200,000 ครั้ง/chunk จนมักชน timeout 250ms และพลาดลูปประโยคยาว — **แนวทางแก้:** แทนด้วย Sliding-window / Consecutive-sentence hashing เชิงเส้น O(N)
- **#23 `StreamChatAsync` สร้าง Linked CTS + Timer + `JsonDocument.Parse(string)` ทุกบรรทัด SSE** — `LlmClient.cs:333-446, 517-534`
  Allocate `CancellationTokenSource`, ลงทะเบียน `TimerQueue`, แปลง string แล้วถอด/เข้ารหัส UTF-16 ↔ UTF-8 ใหม่ ~2,000 รอบต่อ 1 chunk — **แนวทางแก้:** ใช้ CTS ตัวเดียวต่อ Stream (`CancelAfter` + `TryReset`), Parse จาก UTF-8 / `ReadOnlyMemory<char>`, และเทียบ UTF-8 literal (`ValueEquals("length"u8)`) แทน `.GetString()`
- **#24 LOH Churn + ทะลุ Throttle `\n` + ครึ่งล่างหายกระพริบใน Pass 2 `WordByWord`** — `TranslationPipeline.cs:451-473, 607-623, 1052-1074`
  `|| hasNewline` สั่งต่อสตริงทั้งตอน + `CleanPreamble` ทุกบรรทัดใหม่ (100–200 MB LOH/ตอน) และใน Pass 2 `BuildCombinedTextSoFar` ตัด draft ของ chunk ถัดไปทิ้งระหว่างกำลังเกลา chunk ปัจจุบัน — **แนวทางแก้:** Pre-compute `prefixText` และ `suffixText` ครั้งเดียวก่อน loop stream และคุม Throttle ให้เข้มงวด
- **#25 `HostRateLimitUntilUtc` ถูก Worker ที่ได้ 200 ลบทิ้งระหว่าง Parallel** — `LlmClient.cs:39, 572-580, 602-617, 680`
  Worker ที่ออกก่อนหน้าและได้ 200 ไป `TryRemove` cooldown ของ Worker ที่เพิ่งชน 429 แถมเช็ก Cooldown เฉพาะ `attempt == 0` และไม่บันทึกเมื่อชนรอบสุดท้าย — **แนวทางแก้:** ห้าม `TryRemove` ผลีผลาม (ปล่อยหมดอายุตามเวลา) และเช็ก Cooldown ทุกรอบ retry
- **#26 Shared Mutable `LlmClient.OnReasoningProgress` เสี่ยง Race** — `LlmClient.cs:68, 410`, `TranslationPipeline.cs:403-424, 478-481`
  การ mutate property บน `LlmClient` ชนกันได้หากมีการแชร์ instance ข้ามหลาย task — **แนวทางแก้:** ส่ง `Action<int>? onReasoningProgress = null` เป็น parameter ใน `ILlmClient.StreamChatAsync`
- **#27 `Chunker.EstimateWordCount` & Streaming `wordCount` นับไทย/ลาว/เขมร/พม่าต่ำกว่าจริงมาก** — `Chunker.cs:17-58`, `TranslationPipeline.cs:436-449`
  นับเฉพาะช่องว่าง + CJK ทำให้ข้อความไทย 2,000 ตัวอักษรที่มี 8 ช่องว่างถูกนับเป็น "8 คำ" Chunk ใหญ่จนเกิน `max_tokens` และ progress bar ไทยค้างต่ำ — **แนวทางแก้:** นับตัวอักษรไทย/ลาว/เขมร/พม่าที่อัตรา ~5 ตัวอักษร = 1 คำ ทั้งสองจุด
- **#28 KV-Cache Invalidation ตอน Retry (`retryHint` อยู่หน้า `chunkText`) & ลำดับ Glossary/POV** — `PromptBuilder.cs:153-190, 229-256`
  ใส่ `retryHint` ก่อน `chunkText` ทำให้ LLM ต้อง Re-prefill ใหม่ทั้ง 600–1,200 Tokens ทุกครั้งที่ Retry และสลับ `Glossary` (เปลี่ยนทุก chunk) มาก่อน `POV Hint` — **แนวทางแก้:** ย้าย `retryHint` ไปท้าย `chunkText` และวาง `POV` ก่อน `Glossary`
- **#29 `DecompressionMethods.All` บน SSE ทำให้ Proxy บัฟเฟอร์คำแปล** — `LlmClient.cs:76, 140-147, 583`
  ส่ง `Accept-Encoding: gzip, deflate, br` ไปกับ streaming request ทำให้ Nginx/Cloudflare/Envoy บัฟเฟอร์ก้อน 4–8KB ก่อนปล่อยคำแปลแรก (เพิ่ม TTFT) — **แนวทางแก้:** ตั้ง `Accept-Encoding: identity` สำหรับ Streaming Chat (คง compression ไว้กับ `/models`)
- **#30 `OutputValidator` Hardcode ภาษาไทยและไม่รู้จักชื่อภาษาที่เป็นภาษาไทย** — `OutputValidator.cs:271-285, 415-440`
  สั่ง `"เป็นภาษาไทย"` ตายตัวใน retry hint และไม่รู้จัก `"อังกฤษ"`, `"ญี่ปุ่น"`, `"จีน"`, `"เกาหลี"` ทำให้แปลไปภาษาเหล่านี้แล้วตก Validation — **แนวทางแก้:** ใช้ `targetLang` จริงใน Hint และเพิ่มชื่อภาษาไทยลง `IsLatinTargetLanguage`/`IsCjkTargetLanguage`
- **#31 เพดานความยาว `sourceLen * 4.5` ทำให้ CJK → ไทย โดน Retry เท็จบ่อย** — `OutputValidator.cs:230-253`
  อักษรจีน 1 ตัวแปลเป็นไทยพร้อมสระ/วรรณยุกต์มักยาว 3.5–5.5 UTF-16 chars — **แนวทางแก้:** ปรับเพดานเป็น `6.5x` เมื่อต้นฉบับเป็น CJK หนาแน่น (`> 0.3`) หรือไม่นับ Non-Spacing Mark
- **#32 `CleanPreamble` ลบทั้งย่อหน้าแรกเมื่อเกริ่นบรรทัดเดียว & ลบ `"Note:"`/`"หมายเหตุ:"` ในเรื่อง** — `OutputValidator.cs:135-177`
  `lines.RemoveAt(0)` ลบเนื้อหานิยายทิ้งทั้งบรรทัดเมื่อ AI พิมพ์ `"คำแปล: เขาเดิน..."` และลบย่อหน้าสุดท้ายถ้ามีคำว่า `"หมายเหตุ:"` — **แนวทางแก้:** ตัดเฉพาะตัวคำนำหน้า `:` ถ้ามีข้อความต่อท้าย และลบ Note ท้ายเฉพาะกรณีมีบรรทัดว่าง/เส้นคั่นหรือขึ้นต้นชัดเจนว่าเป็นของนักแปล (`TL Note:`, `หมายเหตุผู้แปล:`)
- **#33 `GlossaryExtractor.TruncateWords` ทำลาย `\n` และส่งได้ถึง 35k+ Tokens สำหรับ CJK/ไทย** — `GlossaryExtractor.cs:250-290`
  Split ช่องว่างแล้ว join ด้วย `" "` ทิ้ง `\n` หมด และ fallback คูณ 12–35 บนข้อความไร้ช่องว่าง — **แนวทางแก้:** นับแบบเดียวกับ `Chunker.EstimateWordCount` โดยเดินตัวอักษรตรงๆ รักษา `\n`
- **#34 `GlossaryExtractor.ExtractNewTermsAsync` สืบทอด `ReasoningEffort` และพังบน `length`** — `GlossaryExtractor.cs:115`
  ไม่ได้บังคับปิด Reasoning ทำให้สแกน Glossary ช้าลง 10–30 วินาทีและเปลือง Thinking Token — **แนวทางแก้:** ส่ง `ReasoningEffortMode.Off` ผ่าน 5-arg overload และดักกู้ Object ที่สมบูรณ์แล้วเมื่อโดนตัดจาวจาก `length`
- **#35 `GlossaryExtractor.ParseAndFilterResults` ทิ้งทั้ง Array เมื่อเจอ Item เพี้ยน 1 ตัว & พลาด Trailing Comma** — `GlossaryExtractor.cs:136-177, 223-241`
  ไม่อนุญาต Trailing Comma/Comment และไม่ตรวจ `ValueKind == String/Object` รายตัว ทำให้ `"notes": [...]` ตัวเดียวทำศัพท์ทั้งตอนหาย — **แนวทางแก้:** ใช้ `AllowTrailingCommas = true`, `CommentHandling = Skip`, เช็ก `ValueKind` ทีละ Item และกรองประโยคเต็มแบบ CJK (`。！？`)

---

### 2B. Data, Settings, Export & Web Import (#36–#46)

- **#36 `GetChaptersByStoryAsync` โหลดข้อความเต็มทั้ง 500–2,000 ตอนพร้อมกัน (160–350 MB RAM)** — `NovelRepository.cs:66-73`, `DomainModels.cs:44-131`
  `SELECT *` ดึง `OriginalText`/`TranslatedText` ของทุกตอนทุกครั้งที่สลับเรื่อง, นำเข้าเว็บ, เปิด Search/Replace หรือเข้า Wi-Fi — **แนวทางแก้:** แยก `GetChapterSummariesByStoryAsync` (ดึงเฉพาะ metadata ไม่เอาข้อความเต็ม) และโหลดข้อความเต็มเฉพาะตอนที่เลือก
- **#37 `SearchFtsAsync` ตกไปใช้ Full-Table `LIKE` แทบทุกครั้ง + Bug quotes/`%`/`_`/case snippet** — `NovelRepository.cs:493-563`
  เงื่อนไข `if (list.Count >= limit) return list;` ทำให้ทุกคำค้นที่เจอน้อยกว่า 50 ตอนวิ่ง Full-Table `LIKE` เสมอ, `""""` กลายเป็น `%%`, ไม่ escape `%`/`_`, และ `INSTR` แยกพิมพ์เล็ก-ใหญ่ต่างจาก `LIKE` — **แนวทางแก้:** เรียก `LIKE` fallback เฉพาะเมื่อคำค้นมีไทย/CJK หรือ FTS Error, คืนว่างเมื่อ cleanQuery ว่าง, escape `%`/`_`, และใช้ `INSTR(LOWER(...))`
- **#38 `PRAGMA synchronous = NORMAL` หลุดหายทุก Connection** — `NovelDatabase.cs:26-34, 44`
  SQLite ตั้ง `synchronous` ต่อ Connection จึงต้องตั้งใน `CreateConnection()` ไม่ใช่ `Initialize()` มิฉะนั้นทุก commit จะ `fsync` หนัก (`FULL`) — **แนวทางแก้:** ใส่ `PRAGMA synchronous = NORMAL;` ใน `CreateConnection()`
- **#39 `BuildMobileHtml` & `LocalWifiServer` LOH พุ่ง 5–6 เท่า ไร้ Pagination/Gzip** — `MobileExportService.cs:43-48, 114-148, 719-736`, `LocalWifiServer.cs:176-209`
  ต่อสตริง 2,000 ตอน + `Replace` 4 ทอด (300–600 MB LOH), สร้าง `JsonSerializerOptions` ใหม่ทุกครั้ง, อ่านฟอนต์ Sync บน UI Thread, ส่ง HTML ก้อน 50MB เปลือยไร้ gzip ทุก Request — **แนวทางแก้:** Cache `JsonSerializerOptions`, Stream HTML export ใน `Task.Run`, ให้ Wi-Fi Server แยก API `/api/chapter/{id}` + `GZipStream` และใช้ `DocumentFragment` ใน JS
- **#40 `ProtectApiKey` ตกกลับไปเก็บ Plaintext เงียบๆ & ไม่ Zero Unmanaged Buffer** — `AppSettings.cs:298-314, 364-396`
  จับ Exception แล้วคืน `rawKey` แบบไม่เข้ารหัสลง `settings.json` และไม่ `Marshal.ZeroFree...` / ล้าง Buffer ที่เก็บคีย์ดิบหลัง `CryptProtectData` — **แนวทางแก้:** อย่าเงียบเมื่อ DPAPI ล้มเหลว, ตั้ง permission `0600` บน Unix และ Zero Buffer ใน `finally`
- **#41 `ExportEpubAsync` ปล่อย XML Control Char ผิดสเปก & Truncate ไฟล์ทันที** — `MobileExportService.cs:738-867, 911-963`
  `WebUtility.HtmlEncode` ไม่ตัด control char `0x00–0x1F` ทำให้ Apple Books/Kindle/Calibre เปิดไม่ได้หากมีอักขระติดมาจากเว็บ, เปิดไฟล์ด้วย `FileMode.Create` ทำลายไฟล์เก่าก่อนเสมอกรณี Error, และ Hardcode `lang="en"` สำหรับจีน/ญี่ปุ่น — **แนวทางแก้:** กรอง XML illegal chars, เขียนลง Temp แล้ว Move, ป้องกัน 0 ตอน และ Map `targetLang` ครบทุกภาษา
- **#42 `WebChapterImportService` ทำเว็บ non-UTF8 (`windows-874`/`tis-620`/`gbk`/`shift_jis`) เพี้ยนเงียบ** — `WebChapterImportService.cs:1148-1163`
  .NET Core ไม่โหลด `CodePagesEncodingProvider.Instance` อัตโนมัติ ทำให้ `GetEncoding` โยน Exception แล้ว fallback เป็น UTF-8 ทันที และไม่อ่าน `<meta charset>` — **แนวทางแก้:** Register `CodePagesEncodingProvider.Instance` และดม BOM / `<meta charset>` จาก 4KB แรกเมื่อ Header ไม่มี CharSet
- **#43 `WebChapterImportService` Parse HTML หน้าเดิม 4–6 รอบต่อ 1 ตอน** — `WebChapterImportService.cs:233-234, 375-630, 976`
  สร้าง `HtmlParser` ใหม่และ parse DOM 5MB ซ้ำถึง 5–6 ครั้งต่อ 1 หน้าเว็บ — **แนวทางแก้:** Parse ครั้งเดียวต่อหน้า ดึง Title/Next/TOC ก่อนแล้วค่อย Trim DOM หาเนื้อหา (และใช้ `SmartReader` เฉพาะเมื่อจำเป็น)
- **#44 `ExtractNextChapterUrl` ไม่ตรวจ Same-Domain ทำให้ Batch Import หลุดไปเว็บอื่น** — `WebChapterImportService.cs:617-698, 821-838`
  ปุ่มโฆษณาหรือแบนเนอร์ที่มีคำว่า `Next` สามารถพาการดูดอัตโนมัติหลุดออกนอกโดเมนเว็บนิยาย — **แนวทางแก้:** บังคับ Same-Host / Registrable Domain ใน `ResolveSafeUrl`
- **#45 `CustomFontService.GetCustomFonts` อ่านดิสก์ซ้ำ O(N²) + `/fonts/{i}` เปลี่ยน Index ระหว่าง Cache** — `CustomFontService.cs:36-66`, `LocalWifiServer.cs:180, 218-245`
  เปิด Parse ทุกไฟล์ฟอนต์ทุก Request แถมใช้อ้างอิงแบบ Index `/fonts/0` คู่ `max-age=3600` พอลง/ลบฟอนต์ เบราว์เซอร์มือถือได้ฟอนต์ผิดตัว และไม่มี Cap ขนาดตอน `ReadAllBytesAsync` — **แนวทางแก้:** แคชผลตาม snapshot ดิสก์, สตรีมไฟล์โดยตรวจขนาด และอ้างอิงด้วย hash/ชื่อไฟล์
- **#46 `LocalWifiServer` Socket Leak + Use-after-Dispose `_cts` + Cross-Thread ViewModel Read** — `LocalWifiServer.cs:50-111, 162, 203`
  ส่ง `ct` ให้ `Task.Run` ทำให้ `TcpClient` รั่วถ้าโดน Cancel ก่อนเริ่ม, `Stop()` Dispose `_cts` ทันทีระหว่าง `AcceptLoopAsync` ใช้อยู่, และ Thread ของ Server อ่าน property ViewModel โดยตรง — **แนวทางแก้:** Guard Start/Stop ด้วย `lock`, ส่ง `CancellationToken.None` ให้ `Task.Run` และใช้ backing field ที่ Thread-Safe

---

### 2C. ViewModels, Avalonia UI, Startup & WebView2 (#47–#74)

- **#47 `RefreshFilteredChapters` ล้างและเพิ่มทีละตัว ทำ Editor ว่าง/เขียนดิสก์/หลุด Caret/หลุด Select** — `StoryListViewModel.cs:28-53`, `MainViewModel.cs:99-125, 857-874`, `MainWindow.axaml.cs:619-638`
  `FilteredChapters.Clear()` ยิง Event ทำให้ `SelectedChapter` วูบเป็น `null` แล้วคืนค่าใหม่: สั่งเขียน `settings.json` ลงดิสก์, คำนวณคำใหม่, ล้าง Multi-selection และรีเซ็ตตำแหน่งเคอร์เซอร์ทุกคีย์ค้นหา/แก้ชื่อตอน — **แนวทางแก้:** Batch-replace Collection + Debounce Filter 150–200ms + ระงับการรีเซ็ต `SelectedChapter` ระหว่างรีเฟรชรายการ
- **#48 กดคีย์ & สตรีม `WordByWord` รัน `EstimateWordCount`/`Split`/`UpdateStoryProgress` บน UI Thread รัวๆ** — `MainViewModel.cs:969-1014, 1527-1534`, `EditorViewModel.cs:42-106`
  ทุกคีย์ที่พิมพ์และทุก Token สตรีม ทำ `Replace("\r\n").Split("\n\n")`, สแกนนับคำทั้งตอน, และไล่นับจำนวนตอนที่เสร็จทั้ง 2,000 ตอน — **แนวทางแก้:** Debounce ตัวนับ 150–250ms, แคช `doneCount`, และ Throttle การอัปเดตฝั่ง UI ViewModel
- **#49 แก้ชื่อตอน (`Title`) ระหว่างกำลังแปลถูกข้ามตอน Save แล้วหายเงียบ** — `MainViewModel.cs:960-967, 1598, 2280`
  Auto-save คืนกลับก่อนเมื่อ `IsChapterTranslating` เป็น true แต่ Pipeline บันทึกเฉพาะ `TranslatedText`/`Status` ไม่บันทึก `Title` ทว่า UI ขึ้นตัวเขียวว่า "บันทึกอัตโนมัติ" — **แนวทางแก้:** เพิ่ม `UpdateChapterTitleAsync` เบาๆ หรือห้ามแก้ชื่อระหว่างแปล
- **#50 เรียก `_autoSaveTimer.Stop()` โดยไม่ Flush ทำให้แก้ไขที่ค้างหายเงียบ** — `MainViewModel.cs:1170, 2092, 2121, 2337`
  การกดแปลหลายตอน, ลบตอนอื่น, หรือนำเข้า TXT หยุด Timer โดยไม่บันทึกของเก่าที่แก้ค้างไว้ — **แนวทางแก้:** เรียก `await FlushPendingSaveAsync()` แทน `.Stop()` เปล่าๆ
- **#51 `PersistInterruptedChapterStatusAsync` โยน Exception ออกจาก `catch` ทำ Batch แครช** — `MainViewModel.cs:1672-1707`
  ตอน SQLite Error/Lock, `catch` เรียก `UpdateChapterAsync` ซ้ำโดยไร้ `try/catch` ทำให้หลุดออกจาก `Task.WhenAll` — **แนวทางแก้:** ห่อ `try/catch` ภายใน `PersistInterruptedChapterStatusAsync`
- **#52 เขียนไฟล์ + DPAPI `_settings.Save()` แบบ Sync บน UI Thread ระหว่างลาก Slider / สลับตอน / Reload** — `MainViewModel.cs:250, 275, 350, 570-593, 807, 915`, `AppSettings.cs:267-296`
  ลาก Slider ความสว่างหรือสลับตอนยิง `CryptProtectData` + Write `.tmp` + `File.Move` ซ้อนหลายสิบครั้งต่อวินาที; `ReloadSettings` ยิงซ้ำ 3–4 รอบติดทันทีหลังโหลด — **แนวทางแก้:** เพิ่ม flag `_isReloadingSettings` และ Debounce `Save()` 300–500ms สำหรับ UI sliders/selection
- **#53 `MainViewModel.ReloadSettings()` ลืมคัดลอก Setting รุ่นใหม่ & ไม่แจ้งเตือน MmbScrollSensitivity** — `MainViewModel.cs:335, 529-614`
  ลืมคัดลอก `ReasoningEffort`, `PolishReasoningEffort`, `OllamaKeepAlive` และไม่เรียก `OnPropertyChanged(nameof(MmbScrollSensitivity))` — **แนวทางแก้:** คัดลอกฟิลด์ให้ครบและแจ้ง PropertyChanged
- **#54 `UndoDeleteChapterAsync` ล้าง Undo Buffer ทิ้งเมื่อกดผิดเรื่อง + `IsSelected` ค้าง** — `MainViewModel.cs:791-798, 2138-2175`
  สลับเรื่องแล้วยังกด Undo ได้ พอกดข้ามเรื่องกลับล้าง `_lastDeletedChapters` ทิ้งก่อนเช็ก `StoryId` ทำให้กู้คืนไม่ได้อีกเลย — **แนวทางแก้:** ล้าง `_lastDeletedChapters` เมื่อเปลี่ยนเรื่อง หรือเช็กให้ตรงเรื่องก่อนล้าง และรีเซ็ต `IsSelected = false`
- **#55 `RetranslateParagraphInPlaceAsync` & `ScanNewTermsAsync` ข้าม Close Track, Lock & Status** — `MainViewModel.cs:1762-1830, 2834-2896`
  `IsTranslating = true` อยู่หน้า `try` (Error ก่อนเข้า `try` ล็อกปุ่มแปลถาวร), ไม่ลง `_activeTranslationTask`, ไม่ Mark chapter lock และ `RetranslateParagraphInPlaceAsync` สั่ง `MarkUnsavedChanges()` ทับทั้งที่เพิ่งเซฟ DB เสร็จ — **แนวทางแก้:** รวบเข้า `try/finally`, ลงทะเบียน `_activeTranslationTask`, และล็อกตอนระหว่างทำงาน
- **#56 `OpenSearchReplaceAsync` ชนการแปลที่กำลังวิ่ง + Reload ทั้งเรื่องแม้กด Esc ปิด** — `MainViewModel.cs:2899-2942`, `MainWindow.axaml.cs:132-137`
  เปลี่ยนข้อความ + Chunk ใน DB ระหว่างที่ Pipeline กำลังเขียน, ไม่เช็ก `OnReplaceCompleted` จึงโหลดข้อมูล 2,000 ตอนใหม่ทุกครั้งแม้ไม่ได้กดแทนที่, และไม่รีเฟรช Filter — **แนวทางแก้:** บล็อกขณะ `IsTranslating`, โหลดใหม่เฉพาะเมื่อ `didReplace == true` และเรียก `RefreshFilteredChapters()`
- **#57 `ApplyReplaceAsync` เปิด N Transaction, Regex ซ้ำ 2 รอบ, ไร้ `try/catch` & ไร้ `IsBusy`** — `SearchReplaceViewModel.cs:104-146`
  นิยาย 1,000 ตอนเกิด Commit แยก 1,000 รอบบน UI Thread, ไม่มี lock กดซ้ำได้, เขียน DB + เปลี่ยนเป็น `Edited` แม้คำไม่เปลี่ยน และไม่ Sync `_currentChapter` — **แนวทางแก้:** Compile Regex, ข้ามตอนที่ข้อความไม่เปลี่ยน, รวมเป็น 1 Transaction ใน `Task.Run` และเพิ่ม `IsBusy`/`try/catch`
- **#58 `SettingsViewModel.RefreshModelsSilentAsync` Race ข้าม Backend + เมิน Factory + Window ค้างในแรม** — `SettingsViewModel.cs:459, 581-645`, `SettingsWindow.axaml.cs:26`
  สลับ Backend เร็วๆ แล้วคำตอบเก่ามาเขียนทับใหม่, เมิน `LlmClientFactory` (ยิงเน็ตจริงใน Unit Test) และไม่ Cancel/Clear `RequestClose` ตอนปิดหน้าต่าง — **แนวทางแก้:** เพิ่ม `_modelsCts` ยกเลิกเมื่อสลับหรือปิดหน้าต่าง, เคลียร์ `RequestClose`, และเรียก `LlmClientFactory`
- **#59 `GlossaryViewModel` ลูป O(N²), Event 1,000+ ครั้ง, CSV N-Transaction & `async void` แครช** — `GlossaryViewModel.cs:72-108, 229-259, 287-348`, `GlossaryWindow.axaml.cs:43, 89, 122, 145`
  `Entries.Contains` ในลูป 1,000 รายการ, ลบทีละตัว O(N²), Import CSV commit แยกแถวละ Transaction บน UI Thread, และไม่มี `try/catch` จากปุ่ม/คีย์ — **แนวทางแก้:** ใช้ `HashSet` + Batch Update + Bulk Transaction ใน `Task.Run` + `try/catch`
- **#60 `CombineSourceParagraphs` ลบช่องว่างไม่สมมาตรทำย่อหน้าเยื้องถาวร + Rebuild ทุกคีย์** — `EditorViewModel.cs:108-119`, `MainViewModel.cs:470-474, 1743-1760`
  ลบเนื้อหาย่อหน้า #2 ฝั่งต้นฉบับแล้วช่องว่างหายทำให้ #3 ขยับขึ้น #2 สลับคู่กับคำแปล #3 ถาวร; แถมทุกคีย์สร้างทั้ง 2 ฝั่งใหม่หมด และตอนปิด Paragraph mode ไม่ยอมอัปเดตถ้าข้อความถูกลบจนว่าง — **แนวทางแก้:** รักษาตำแหน่งช่องว่างให้สมมาตร, ส่งฝั่งที่เปลี่ยนแทน rebuild ทั้งคู่, และอนุญาตอัปเดตเมื่อตั้งใจลบจนว่าง
- **#61 `ImportWebChapterInternalAsync` โหลด 500–2,000 ตอนซ้ำทุกตอนเมื่อเปลี่ยนเรื่อง** — `MainViewModel.cs:2534-2623`
  ถ้าย้ายไปดูเรื่องอื่นระหว่างดูด 200 ตอน จะโหลด `GetChaptersByStoryAsync` เต็มๆ ทุก 1 ตอนที่ดูดเสร็จเพื่อหา `Max(Ordinal)` เท่านั้น + เรียก `RefreshFilteredChapters()` ทุกตอน + Sync ช่องซ้ำ 2 รอบ — **แนวทางแก้:** เพิ่ม Query `SELECT COALESCE(MAX(Ordinal),0)` แทน, เปิด `_isLoadingChapter` ตอนแทนที่ตอนเปล่า, และเช็ก Filter เฉพาะตอนที่เพิ่มใหม่
- **#62 `UnlockCopyProtectionScript` Capture-Phase `stopPropagation()` พัง `mousedown`/`mouseup` บนเว็บ** — `WebView2Host.cs:28-32`, `BrowserImportWindow.axaml.cs:133`
  ดัก `mousedown`/`mouseup` บน `window` (Capture Phase) แล้ว `stopPropagation()` ทำให้ปุ่ม/Captcha/Dropdown/React/Vue บนเว็บไม่ทำงาน — **แนวทางแก้:** ตัด `'mousedown'` และ `'mouseup'` ออก เหลือเฉพาะ `copy`/`cut`/`selectstart`/`contextmenu` และไม่ต้องรันซ้ำใน `NavigationCompleted`
- **#63 `BrowserImportWindow` Event Handler รั่ว & อ่าน `CoreWebView2` หลังปิดหน้าต่างแล้วแครช** — `BrowserImportWindow.axaml.cs:75-150`
  ไม่ Unsubscribe handler ทั้ง 4 จุดตอนปิดหน้าต่าง และ Callback `SourceChanged`/`NavigationCompleted` ไปอ่าน `core.Source`/`core.DocumentTitle` ใน `Dispatcher.Post` หลัง `_controller.Close()` ไปแล้ว (`ObjectDisposedException`) — **แนวทางแก้:** Unsubscribe ตอน `Closing` และดึง `Source`/`DocumentTitle` มาเก็บในตัวแปร local ก่อน Post
- **#64 `WebView2Host` รั่วโฟลเดอร์ `%TEMP%` 5–20MB, Init Race, ขาด `ProcessFailed` & Multi-DPI** — `WebView2Host.cs:60-150, 282-312`
  ปิดหน้าต่างระหว่าง `InitializeAsync` ทำตัวแปร `_tempUserDataDir` เป็น `null` ก่อนลบเสร็จ หรือ Edge ล็อกไฟล์เกิน 2 วิทำให้โฟลเดอร์ค้างถาวรใน `%TEMP%`; ไม่ฟัง `ScalingChanged` และ `ProcessFailed` — **แนวทางแก้:** Capture Path ใน Local variable, กวาดล้าง `NovelTranslator_WebView2_*` ค้างเก่าตอนเปิดแอป, ฟัง `ScalingChanged` และจัดการ `ProcessFailed`
- **#65 `MainWindow` Scroll Sync Feedback Loop สั่น & เดิน Visual Tree ทุกเฟรม** — `MainWindow.axaml.cs:961-993`
  `_isSyncingScroll = false` ใน `finally` เร็วเกินไปก่อน Event จัดวางหน้าของ `ScrollViewer` อีกฝั่งจะเด้งกลับมา ทำให้จอสั่นไปมาระหว่างเลื่อน/พิมพ์ และสแกน `GetVisualDescendants()` 60+ ครั้ง/วิ — **แนวทางแก้:** Cache `_originalScrollViewer`/`_translatedScrollViewer`, เช็ก `OffsetDelta.Y != 0`, และปลด flag ผ่าน `Dispatcher.Post(..., Loaded)`
- **#66 Streaming Auto-Scroll ทำงานทุก Token + `ReadingContentTextBlock` อัปเดตขณะซ่อน** — `MainWindow.axaml.cs:608-618`, `MainWindow.axaml:720-729`
  โพสต์ Delegate สแกน Visual Tree + `ScrollToEnd()` ทุก Token ที่สตรีม (ดึงกลับล่างสุดแม้ผู้ใช้เลื่อนขึ้นไปอ่าน) และ `ReadingContentTextBlock` ผูก `{Binding TranslatedText}` ตลอดเวลาแม้ไม่ได้เปิดโหมดอ่าน — **แนวทางแก้:** Coalesce Post 1 งาน/เฟรม, เลื่อนเฉพาะเมื่ออยู่ใกล้ขอบล่าง (`< 80px`), และเชื่อม Text โหมดอ่านเฉพาะตอน `IsFocusMode == true`
- **#67 `PointerMoved` / `PointerReleased` ผูก `Tunnel | Bubble` รันซ้ำ 2 รอบทุก Pixel** — `MainWindow.axaml.cs:682-683, 1541-1682`
  MMB Scroll และ Drag-and-Drop ทำงานซ้ำสองเท่าทุกครั้งที่ขยับเมาส์ (ทั้งขาลงและขาขึ้น) — **แนวทางแก้:** ใช้ `RoutingStrategies.Tunnel` อย่างเดียว
- **#68 `MainWindow` รั่ว Event `PropertyChanged`, `DispatcherTimer` และ Win32 `Cursor`** — `MainWindow.axaml.cs:51-55, 82-100, 606-686, 1307-1309, 1368`
  สมัคร `ViewModel.PropertyChanged` 2 รอบ (เป็น Lambda 1 อันที่ไม่เคยถอด), ไม่ Dispose `_mmbCursorIdle/_Up/_Down` (`IDisposable` Win32 HCURSOR), และไม่หยุด `_mmbScrollTimer` ตอน `OnClosed` — **แนวทางแก้:** รวมเป็น Handler เดียว, ถอด Subscription, หยุด Timer และ `Dispose()` Cursor ใน `OnClosed`
- **#69 Startup สแกนและ Parse ไฟล์ฟอนต์แบบ Sync 3 รอบซ้อนบน UI Thread ก่อน `SplashWindow` โผล่** — `App.axaml.cs:29-37, 51, 65`, `CustomFontRegistry.cs:45-56`, `MainViewModel.cs:254`
  เปิดอ่าน-Parse ไฟล์ฟอนต์ทุกรายการ 3 รอบก่อน Splash จะปรากฏ และ `Task.Delay(20)` — **แนวทางแก้:** โชว์ Splash ก่อน, สแกน+Register ฟอนต์รอบเดียวใน `InitializeMainWindowAsync` แล้วส่งรายชื่อเข้า `MainViewModel`
- **#70 Startup Lifecycle Race (ปิด Splash ก่อนเวลา, Error หลังปิด Splash หาย, ตอนแรกไม่ Select)** — `App.axaml.cs:35-89`, `MainViewModel.cs:737-773`, `MainWindow.axaml.cs:82-686, 1151-1171`
  ปิด Splash ก่อนเปิด FirstRun/ReloadSettings (หาก Error จะเรียก ShowError ใส่หน้าต่างที่ปิดแล้ว), ไม่เช็ก Splash ถูกปิดก่อนเวลา, และไม่ `SyncListBoxSelectionFromViewModel()` ใน `MainWindow_Loaded` — **แนวทางแก้:** ติดตาม `splashClosed`, แยก try/catch หลังปิด Splash, `await` การโหลดตอนแรกให้ครบ, และ Sync ListBox selection หลังโหลด
- **#71 ขาด Global Unhandled Exception Handler + ~20 `async void` ใน View ไร้ `try/catch`** — `Program.cs:13-17`, `MainWindow.axaml.cs` (14 จุด), `GlossaryWindow.axaml.cs` (4 จุด), `SettingsWindow.axaml.cs:142`
  Clipboard Lock (`COMException` บน Windows) หรือ IO/DB Error ในปุ่ม View ทำโปรแกรมดับทันทีโดยไม่มี Crash Log — **แนวทางแก้:** ลงทะเบียน `Dispatcher.UIThread.UnhandledException` + `TaskScheduler.UnobservedTaskException` + `AppDomain` เขียนลง `crash.log` และห่อ `async void` Views ด้วย `try/catch`
- **#72 Parse HTML (AngleSharp + SmartReader) แบบ Sync บน UI Thread ใน `BrowserImportWindow`** — `BrowserImportWindow.axaml.cs:302, 320, 332, 405, 419, 427`
  ระหว่างดูดหลายตอน ปุ่ม "หยุด" กดไม่ติดเพราะ HTML parse รันบน UI Thread ทีละ 100–500ms/ตอน — **แนวทางแก้:** โยนเข้า `Task.Run`
- **#73 `SettingsWindow` สร้าง Visual Tree ทั้ง 4 หมวดพร้อมกันทันที** — `SettingsWindow.axaml:115, 296, 481, 690`
  สร้างทั้ง 4 หน้าซ้อนและแค่ซ่อนด้วย `IsVisible` ทำให้เปิดหน้าตั้งค่าหน่วง — **แนวทางแก้:** โหลดเฉพาะ Tab ที่เลือกผ่าน `ContentControl` / `DataTemplate`
- **#74 Drag-and-Drop ขาด Pointer Capture & Edge Auto-Scroll + Leftover Local `Cursor`** — `MainWindow.axaml.cs:1173-1203, 1567-1724`
  ลากออกนอกหน้าต่างแล้วปล่อยเมาส์ทำให้ Ghost Card ค้าง, เลื่อนอัตโนมัติขอบบน/ล่างรายการไม่ได้, และ `Cursor = Cursor.Default` ทับ LocalValue — **แนวทางแก้:** Capture Pointer ระหว่างลาก, เพิ่ม Edge Scroll Timer 28px, และใช้ `ClearValue(CursorProperty)`

---

## Tier 3: 🟡 Medium (#75–#124)

| # | หัวข้อ & ตำแหน่ง | สาเหตุ & แนวทางแก้สั้น |
|---:|---|---|
| **75** | `RunTwoPassPolishAsync` Context ข้ามชิ้นที่เสร็จแล้ว (`TranslationPipeline.cs:597-662`) | ไม่อัปเดต `polishPrevTrans` จาก `chunks[chunkIdx - 1]` ที่เสร็จอยู่ก่อน → คำนวณ `chunks[chunkIdx - 1]` ใหม่ทุกรอบ Pass 2 |
| **76** | Retry รอบสุดท้ายทับคำแปลที่ใช้ได้ด้วย `""`/ลูป (`TranslationPipeline.cs:196-197, 329-336, 828-837`) | เก็บ candidate ที่ไม่ว่าง/ไม่วนลูปที่ดีที่สุดไว้ fallback และห้ามส่งร่างที่วนลูปไปเกลาใน `RetranslateParagraphAsync` |
| **77** | `RetranslateParagraphAsync` ขาด Auto-Split เมื่อชน `length` (`TranslationPipeline.cs:289-333`) | เพิ่ม `TrySplitInHalf` fallback บน `IsLengthTruncationException` เช่นเดียวกับแปลทั้งตอน |
| **78** | Header Timeout ไร้ Retry, IPv6 Loopback ทำลาย Fast-Fail & ขาด Jitter (`LlmClient.cs:94-104, 452, 548-600`) | Retry timeout header ชั่วคราว, คงสถานะ `ConnectionRefused` จาก IPv4 และใส่ ±20% Jitter ตอนหน่วง retry |
| **79** | ตัดจบบน `content_filter` / `max_tokens` เงียบๆ (`LlmClient.cs:426-431, 506-511`) | รองรับ `max_tokens` เท่ากับ `length` และแจ้งเตือน/โยน Error เมื่อโดน `content_filter` |
| **80** | `Chunker` ตัดกลาง `「」`/`『』`, `！？`, Speaker Tag & ไร้ Hard-Split (`Chunker.cs:168-291`) | นับเปิด/ปิดวงเล็บมุมญี่ปุ่น-จีน, ห้ามตัดกลาง `！？` / `..." he said.` และ fallback ตัดตาม `，`/`,`/ความยาว |
| **81** | บรรทัดว่างมี Space (`\n \n`) ทำย่อหน้าพัง (`Chunker.cs:71`, `OutputValidator.cs:351`, `TranslationPipeline.cs:955`) | Normalize `\n[ \t]+\n` → `\n\n` ในจุดแยกย่อหน้าร่วมกัน |
| **82** | `GlossaryService` พลาดพหูพจน์, ชื่อ Accent (`Éclair`), จุด (`Dr.`) & คำซ้ำ (`GlossaryService.cs:21-66`) | เช็กขอบคำแยกซ้าย-ขวา, รองรับ suffix `s`/`es` อังกฤษ และ Deduplicate `SourceTerm` |
| **83** | `ParseCsvRecords` พังกับ `"` กลางคำ (`12"`) & นำเข้า `TargetTerm` ว่าง (`GlossaryService.cs:110-168`) | เข้าโหมด Quote เฉพาะอักขระแรกของคอลัมน์ (RFC 4180) และข้ามแถวที่คำแปลว่าง |
| **84** | `IsFullPromptTemplate` เช็ก `>= 100` ตัวทิ้งกฎหลัก + Hardcode `"ภาษาไทย"` (`PromptBuilder.cs:19-87`) | นับเป็น Full Template เฉพาะเมื่อมี `{SourceLang}`/`{TargetLang}`/`\n` และแทนที่ `"ภาษาไทย"` ด้วย `{TargetLang}` |
| **85** | `DetectPovHint` Regex ข้ามย่อหน้า + Dead Branch + Re-Match ซ้ำ (`PromptBuilder.cs:106-135, 209, 236`) | จำกัด Regex ไม่ข้าม `\r\n`, เรียง `I'm\|I` ให้ถูก, ใช้ `Regex.Count` (0 alloc) และส่งต่อ POV ให้ Pass 2 |
| **86** | `OutputValidator` ตัดคำศัพท์ 1–2 ตัวแบบ Substring บังอังกฤษ & ข้ามประโยคสั้น ≤ 40 (`OutputValidator.cs:256-334`) | ใช้ขอบคำกับศัพท์ละติน, ลดเกณฑ์เป็น `> 20` และรวมลูปนับ char เป็นลูปเดียว |
| **87** | `TrySplitInHalf` แทรกเว้นวรรคใส่ CJK & แบ่ง CJK/ไทยไร้จุดไม่ได้ (`TranslationPipeline.cs:979-1014`) | เชื่อมประโยคแบบไม่ใส่ `" "` สำหรับ CJK และ fallback ตัดที่ `,`/`、` หรือกึ่งกลางอักขระ |
| **88** | `finally` ทับ Error หลักเมื่อ `pendingSaveTask` พัง + Query ตอนก่อนเกินจำเป็น (`TranslationPipeline.cs:105, 254, 675`) | ไม่ให้ fault ของ `pendingSaveTask` บดบัง Cancellation/LLM Exception และข้าม query ตอนก่อนถ้า `chunks[0]` เสร็จแล้ว |
| **89** | `BackupTo` ล็อกไฟล์ Backup จนปิดแอป (`NovelDatabase.cs:152-158`) | ตั้ง `Pooling = false` ใน `SqliteConnectionStringBuilder` |
| **90** | String Interpolation ใน Connection String พังถ้า Path มี `;` (`NovelDatabase.cs:23, 155, 162`) | ใช้ `SqliteConnectionStringBuilder` ทั้งหมด |
| **91** | Sync-over-Async SQLite บล็อก UI Thread สูงสุด 5 วิ (`NovelDatabase.cs:26-34`, `NovelRepository.cs`) | ห่อ Heavy DB calls และ Backup/Restore ด้วย `Task.Run` |
| **92** | `AppSettings` Load/Save เสี่ยงหาย (`.tmp` ชน, ไม่ `Flush(true)`, ลบ JSON พัง, `Shortkeys==null`, ไร้ Clamp) (`AppSettings.cs:182-296`) | Temp file ใส่ GUID + `Flush(true)`, สำรอง `.corrupt.bak`, `Shortkeys ??= new()` และ Clamp ค่าตอน `Load()` |
| **93** | `SyncParagraphTranslationAsync` ทับ Chunk แรกที่ซ้ำแทน Chunk จริง (`NovelRepository.cs:446-489`) | ส่งดัชนีย่อหน้า/offset แทนการหา `IndexOf` ตัวแรก และ Normalize `\n` |
| **94** | `SaveChunksAsync` สแกน O(M²) & `ReplaceTranslatedText...` ใช้ Regex ไม่ Compile (`NovelRepository.cs:203-224, 417-441`) | Map existing chunks ด้วย Dictionary/Queue และเปลี่ยนเป็น `string.Replace(..., OrdinalIgnoreCase)` |
| **95** | `MobileExportService.SplitParagraphs` รวม `\n` เดี่ยวเป็นก้อนเดียว (`MobileExportService.cs:965-973`) | Fallback แยกด้วย `\n` เมื่อไม่มี `\n\n` เพื่อคงย่อหน้าและจับคู่ Bilingual ได้ |
| **96** | `SmartChapterNaming` Split ทั้งตอนเพื่ออ่าน 5 บรรทัด + ReDoS + Cache Thrash (`SmartChapterNaming.cs:41-93, 173-295`) | อ่านแค่ 5 บรรทัดแรก, จำกัดความยาว title + ใส่ timeout ใน `[GeneratedRegex]`, และใช้ `StartsWith`/`EndsWith` |
| **97** | `TextExportImportService` ต่อข้อความใน RAM, Import `.txt` ไร้เพดาน & เพี้ยน ANSI (`TextExportImportService.cs:17-64`) | Stream ลง `StreamWriter` (via temp), จำกัดขนาด `.txt` Import และกัน `Title == null` |
| **98** | `FetchRawHtmlAsync` ห่อ HTTP Error Exception ซ้ำ 2 ชั้น (`WebChapterImportService.cs:307-343`) | ใช้ `new HttpRequestException(msg, null, response.StatusCode)` เพื่อให้ Filter แยกออก |
| **99** | `WebChapterImportService` Redirect วนซ้ำตอนสุดท้าย & `EffectiveCount` เพี้ยน (`WebChapterImportService.cs:30-32, 90-96, 172-215`) | บันทึก URL หลัง Redirect ลง `visited` และ Normalize `Math.Min`/`Max` ใน `EffectiveCount` |
| **100** | สแกน `doc.All.ToList()` ทั้ง DOM & Regex ไม่ Compile ในลูป (`WebChapterImportService.cs:520-537, 885, 1081-1092`) | ใช้ `doc.QuerySelectorAll("[style]")` และ Precompile 4 Regex |
| **101** | `CustomFontService` เมิน `encodingId`, ทับไฟล์ชื่อชน & ลบไม่ครบเมื่อถูกล็อก (`CustomFontService.cs:121-150, 221-294`) | เช็ก `encodingId` 0/1/10, แยกชื่อไฟล์ถ้า Family ต่างกัน, ลบ `.tmp` ใน `catch` และจัดการ `IOException` รายไฟล์ |
| **102** | `MobileExportService` แทรก JS/CSS ไม่ Escape & โหลด Google Fonts จากเน็ต (`MobileExportService.cs:186-190, 506`) | Serialize `defaultFontKey` ด้วย `JsonSerializer`, กรอง `</style` และไม่บังคับโหลด Google Fonts ในไฟล์ออฟไลน์ |
| **103** | `NovelDatabase.Initialize` Trigger นอก Transaction & Backfill ไม่ซ่อม Drift (`NovelDatabase.cs:108-133`) | ห่อ DDL ใน Transaction และ Backfill `WHERE Id NOT IN (SELECT rowid FROM Chapters_Fts)` |
| **104** | `ParallelBatchContext` แครชหาก ID ซ้ำ & นับตอน Cancel/Error เป็น "เสร็จ" (`MainViewModel.cs:1350-1427`) | Deduplicate ก่อนสร้าง Dictionary และนับ `_finishedChapters` เฉพาะเมื่อ `completedSuccessfully` |
| **105** | `OnSelectedChapterChanged(null)` ไม่ล้าง `ParagraphPairs` & `ActiveGlossary` (`MainViewModel.cs:935-943`) | ล้างคู่ย่อหน้าและ Glossary ใน Editor เมื่อ `SelectedChapter == null` |
| **106** | `InsertChapterBeforeAsync`/`AfterAsync` ขาด Guard `IsTranslating` & ไม่ Flush Save (`MainViewModel.cs:1888-1994`) | บล็อกขณะแปล, Flush Save ก่อนสลับ, และอย่าล้าง `ProgressText` ขณะแปล |
| **107** | `ReorderChaptersAsync` O(N×M), คืน Selected ให้ตอนซ่อน & ไม่ Notify Count (`MainViewModel.cs:2177-2228`) | ใช้ `HashSet`, คืน Selection เฉพาะใน `FilteredChapters` และเรียก `NotifyChapterSelectionChanged()` |
| **108** | `DeleteChapterAsync` & `ImportTxtFilesAsync` N Transaction, ไร้ `try/catch` & ไม่จับ Story ก่อน (`MainViewModel.cs:2076-2136, 2318-2383`) | จับ `targetStory` ก่อน `await`, กัน `IsTranslating`, ห่อ `try/catch` และ Batch DB/UI |
| **109** | Export/Backup/Restore/Wi-Fi ขาด `try/catch`, ขาด `SanitizeFileName` & Restore ไม่ล้าง Cache (`MainViewModel.cs:44-48, 510-520, 2625-2725, 2944-2982`) | ห่อ `try/catch`, ใส่ `SanitizeFileName` + `Flush`, หยุด Wi-Fi/Web-Import + ล้าง Undo/Editor ก่อน Restore และ Cancel `_webImportCts` ตอนปิดแอป |
| **110** | `LoadInitialDataAsync` ไร้ `try/catch` + โหลด 2,000 ตอนทีละตัว (4,000+ Events) (`MainViewModel.cs:495, 737-771, 809-820`) | ห่อ `try/catch` ตอน Startup และ Batch เติม `Chapters`/`FilteredChapters` |
| **111** | `SelectedChaptersCount` สแกน LINQ 4–7 รอบ/คลิก & `ReadingChapterPositionText` รันทุกคีย์ (`MainViewModel.cs:161-193, 881`) | แคช `_selectedChaptersCount` ใน `NotifyChapterSelectionChanged()` และอัปเดตตำแหน่งตอนเฉพาะตอนสลับ/เพิ่มลดตอน |
| **112** | `SettingsViewModel`: ลบฟอนต์ไร้ `try/catch`, ไม่ Clamp `Temperature`/`AutoSaveDelay`, Save Key เสีย (`SettingsViewModel.cs:344-830`) | ห่อ `DeleteCustomFont`/`Save` ใน `try/catch`, Clamp ค่า, กัน Save ถ้า `HasApiKeyError`, และใช้ `HashSet` Sync รายชื่อโมเดล |
| **113** | `GlossaryViewModel`: NRE ค่า NULL, Cast Enum `-1` ลง DB, แก้ 1 คำโหลดใหม่ทั้งหมด (`GlossaryViewModel.cs:88-222`) | กัน `null ?? ""`, ตรวจ `Enum.IsDefined`, และอัปเดต List ใน RAM แทนการโหลด DB ซ้ำ |
| **114** | โหลดแพ็กเกจ `Avalonia.Fonts.Inter` & `.WithInterFont()` ทั้งที่แอปไม่เคยใช้ (`Program.cs:26`, `NovelTranslator.App.csproj:23`) | ลบ PackageReference และ `.WithInterFont()` ลดเวลาเปิดแอปและขนาดแพ็กเกจ ~1+ MB |
| **115** | MMB Scroll ลบ `Cursor="Hand"` เดิมถาวร, เรียก Resource 4×/MouseMove & อิง FPS (`MainWindow.axaml.cs:1376-1539`) | จำค่า `LocalValue` เดิมแล้ว Restore คืน, แคช Brush ตอนเริ่ม, และคูณ Delta ด้วย `ElapsedSeconds` |
| **116** | `CheckAndShowGlossaryPopup` โพสต์ Dispatcher ทุกคีย์แม้ไม่คลุมคำ (`MainWindow.axaml.cs:1003-1066`) | Early-return ก่อน `Dispatcher.Post` เมื่อ `SelectionStart == SelectionEnd` และลบการคำนวณ Rect ที่ไม่ใช้ |
| **117** | `ChapterListBox` สร้าง `TextBox` ซ่อนทุกแถว + `async void` `Task.Delay(30)` (`MainWindow.axaml:262-270`, `MainWindow.axaml.cs:916-930`) | ใช้ `Dispatcher.Post(..., DispatcherPriority.Render)` เช็ก `IsAttachedToVisualTree()` แทน `Task.Delay(30)` |
| **118** | `MainWindow` Layout ชนกัน: `ApplyEditorFont` ทับ Binding, Header แยก Grid จาก Splitter (`MainWindow.axaml:540-581`, `.axaml.cs:692-744`) | ผูก `FontFamily` ผ่าน ViewModel, รวม Header+Editor Grid เดียวกัน และจำความกว้าง Sidebar ล่าสุด |
| **119** | `SettingsWindow` ผูก TextBox กับ `float/int` ตรงๆ + Shortcut อัดปุ่มเดี่ยวได้ (`SettingsWindow.axaml:242-803`, `.axaml.cs:98-110`) | ใช้ `NumericUpDown`/validated binding และบังคับ Modifier (`Ctrl`/`Alt`/`Shift`) ยกเว้น `F1`–`F12` |
| **120** | `OnUploadFontClicked` บล็อก UI ทีละไฟล์ & `CustomFontRegistry` ไม่ Dedup (`SettingsWindow.axaml.cs:142-166`, `CustomFontRegistry.cs:13-56`) | เก็บ `HashSet<string>` เส้นทางที่โหลดแล้ว, อัปโหลดใน `Task.Run` และรีเฟรชครั้งเดียวหลังจบลูป |
| **121** | `GlossaryWindow`: ลูป `Ctrl+A`, Sync CSV Export, Leak Event & ขาด `x:DataType` (`GlossaryWindow.axaml:4, 60-69`, `.axaml.cs:21-147`) | ใส่ `x:DataType="models:GlossaryEntry"`, รัน Export ใน `Task.Run`, และถอด Handler ตอน `OnClosed` |
| **122** | ใช้ `IStorageFile.Path.LocalPath` แทน `TryGetLocalPath()` & ไม่ `Dispose` Handle (`MainWindow.axaml.cs:364-519`, `GlossaryWindow.axaml.cs:119-146`) | เปลี่ยนเป็น `using var file` + `TryGetLocalPath()` และกันส่วนขยายว่าง (`"*."`) |
| **123** | เรียก `BeginMoveDrag(e)` บน Dialog 4 หน้าต่างโดยไม่เช็กคลิกซ้าย (`MainWindow.axaml.cs:1795`, `Settings/Glossary/SearchReplace`) | เช็ก `IsLeftButtonPressed` เหมือน `FirstRunWindow` |
| **124** | `FirstRunWindow` ขาดตรวจ `BaseUrl`, `_settings.Save()` ไร้ `try/catch` & ขาด Esc/Enter (`FirstRunWindow.axaml.cs:66-118`) | ตรวจ scheme `http`/`https`, ห่อ `Save()` ใน `try/catch` และรองรับคีย์ Esc/Enter |

---

## Tier 4: 🟢 Low (#125–#140)

- **#125** `LlmClient.cs:311, 582-584` — Serialize JSON ด้วย `SerializeToUtf8Bytes` ครั้งเดียว (เปลี่ยนเฉพาะเมื่อ adapted) และเก็บแค่ 2KB Preview แทนการถือ Request JSON ก้อนโตตลอด Stream
- **#126** `LlmClient.cs:152-200` — รักษา Query String ใน `BuildEndpointUrl` ด้วย `UriBuilder` (รองรับ Azure OpenAI `?api-version=`) และใส่ `ApplyHeaders` ใน `PrewarmConnectionAsync`
- **#127** `OutputValidator.cs:84-182` — ข้าม regex `<think>` ถ้าไม่มี `'<'`, แคช `customStripPrefixes`, และ normalize `\r\n` รอบเดียวใน `CleanPreamble`
- **#128** `GlossaryExtractor.cs:5, 68-70, 99, 138, 159, 225` & `GlossaryService.cs:6` — แทนที่ placeholder แบบ single-pass (กัน `{TranslatedText}` ในข้อความชนกัน), ลด Parse JSON ซ้ำรอบ 2, และลบ `using` ที่ไม่ใช้
- **#129** `TranslationPipeline.cs:458-460, 765-800` — คงครึ่งแรกไว้บนจอระหว่างแปลครึ่งหลังใน `WordByWord` Auto-split และกัน `\n\n` เกินระหว่างรอคิด
- **#130** `LocalWifiServer.cs:131-152, 260-261` — คืน `405` ให้ verb อื่นนอกจาก `GET`/`HEAD`, ไม่ส่ง body ให้ `HEAD`, และกัน `Uri.UnescapeDataString` แครชเมื่อเจอ `%` ผิดรูป
- **#131** `NovelDatabase.cs:79-91` & `NovelRepository.cs:305-314` — Trim `SourceTerm` ตอนแทรก/แก้ และพิจารณาเพิ่ม Index `UNIQUE(StoryId, SourceTerm COLLATE NOCASE)` หลังล้างคำซ้ำ
- **#132** `WebChapterImportService.cs:47-61` — เปลี่ยนเป็น `SocketsHttpHandler` ที่ตั้ง `PooledConnectionLifetime = 5m` และ `UseCookies = false`
- **#133** `MobileExportService.cs:719, 738, 975-981` — แคช `static readonly UTF8Encoding(false)` และรับ `CancellationToken` ใน Export HTML/EPUB
- **#134** `LocalWifiServer.cs:300-340` — กรอง Virtual Adapter เพิ่ม (Docker, VMware, VirtualBox, Tailscale, WireGuard, ZeroTier) ใน `GetLocalLanIp`
- **#135** `MainViewModel.cs:34, 510-520, 1122-1139` — ใช้ `_fakeProgressTimer` ตัวเดียวซ้ำแทนสร้างใหม่ทุก chunk และสั่งหยุดใน `PrepareForCloseAsync`
- **#136** `StoryListViewModel.cs:28-36` & `ParagraphPairViewModel.cs:22-53` — กัน `(c.Title ?? string.Empty)` และใส่ `CanExecute` ให้ `RetranslateCommand`
- **#137** `MainViewModel.cs:2817-2830` — เช็กว่ายังอยู่ Story เดิมและไม่ถูก Cancel ก่อนขึ้นแบนเนอร์ Auto-Glossary
- **#138** `App.axaml:27-41` — ใช้ `AllowAutoHide="True"` แทนการบังคับ `ScrollBar` เป็น `Opacity="0"` ตลอดเวลา
- **#139** `App.axaml.cs:30, 91-150` & `SplashWindow.axaml.cs:16-26` — ข้าม `ApplyTheme` ตอนเริ่มต้นหากเป็น `"Light"` อยู่แล้ว และเช็ก `Dispatcher.UIThread.CheckAccess()` ใน Splash
- **#140** `BrowserImportWindow.axaml.cs:174-181`, `MainWindow.axaml:900, 938, 1158-1161`, `Program.cs:27`, `.App.csproj:19-22` — แจ้งเตือนเมื่อ URL โดนบล็อก, ลบ `Grid.RowSpan="2"` เกิน, ย้าย `.LogToTrace()` เข้า `#if DEBUG`, อิง `FilteredChapters` ใน `SyncListBoxSelection`, และอัปเกรด `DataGrid` ให้ตรง `12.1.6`

---

## แผนจัดลำดับการแก้ไข (Recommended 6-Wave Roadmap)

| Wave | เป้าหมาย | รายการที่แนะนำให้ทำด้วยกัน |
|---|---|---|
| **✅ Wave 1 (v7.19)** | **กันแครช & ข้อมูลหาย (Critical Data/Race) — 15/15 ผ่าน ([wave1-test-report.md](file:///d:/Work/Other/ReadLator/wave1-test-report.md))** | `#1, #3, #4, #9, #10, #11, #12, #13, #16, #49, #50, #51, #54, #55, #71` |
| **✅ Wave 2 (v7.20)** | **อุดช่องโหว่ความปลอดภัย (Security) — 18/18 ผ่าน ([wave2-test-report.md](file:///d:/Work/Other/ReadLator/wave2-test-report.md))** | `#5, #6, #7, #40, #44, #90` |
| **✅ Wave 3 (v7.21)** | **ความเร็ว SQLite & นิยาย 500–2,000 ตอน (Scalability) — 10/10 ผ่าน ([wave3-test-report.md](file:///d:/Work/Other/ReadLator/wave3-test-report.md))** | `#2, #36, #37, #38, #47, #61, #89, #91, #93, #94, #103, #110` |
| **✅ Wave 4 (v7.22)** | **ลื่นไหลหน้าจอ UI, Virtualization, Streaming & Leaks — 16/16 ผ่าน ([wave4-test-report.md](file:///d:/Work/Other/ReadLator/wave4-test-report.md))** | `#14, #15, #48, #52, #53, #56–#70, #72–#74, #104–#124` |
| **✅ Wave 5 (v7.23)** | **เพิ่มความเร็ว AI (KV-Cache/SSE/TTFT) & คุณภาพคำแปล — 14/14 ผ่าน ([wave5-test-report.md](file:///d:/Work/Other/ReadLator/wave5-test-report.md))** | `#17–#35, #75–#88, #125–#129` |
| **✅ Wave 6 (v7.24)** | **ส่งออกมือถือ/ฟอนต์/เว็บ & เก็บงานละเอียด — 12/12 ผ่าน ([wave6-test-report.md](file:///d:/Work/Other/ReadLator/wave6-test-report.md))** | `#8, #39, #41–#43, #45, #46, #92, #95–#102, #130–#140` |
