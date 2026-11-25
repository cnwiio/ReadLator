param(
    [ValidateSet("Before", "After", "Single")]
    [string]$Mode = "Single",
    [string]$OutReport = "test-report.md",
    [switch]$SkipLiveAi
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    $csprojPath = Join-Path $repoRoot "src\NovelTranslator.App\NovelTranslator.App.csproj"
    $csprojRaw = Get-Content -Path $csprojPath -Raw -Encoding UTF8
    $appVersion = "0.0"
    if ($csprojRaw -match '<Version>([^<]+)</Version>') {
        $verParts = $Matches[1].Trim().Split('.')
        if ($verParts.Length -ge 2) {
            $appVersion = "v$($verParts[0]).$($verParts[1])"
        } else {
            $appVersion = "v$($Matches[1].Trim())"
        }
    }

    $beforeSnapshotPath = Join-Path $PSScriptRoot "designer-benchmark-before.json"
    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("readlator_report_" + [System.Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
    $trxPath = Join-Path $tempRoot "suite.trx"
    $benchJsonPath = Join-Path $tempRoot "benchmark.json"

    Write-Host "[1/3] Running automated test suite ($appVersion)..." -ForegroundColor Cyan
    $null = dotnet build -c Release --no-restore --verbosity quiet
    if ($LASTEXITCODE -ne 0) { throw "Release build failed." }
    $null = dotnet test -c Release --no-build --blame-hang-timeout 30s --filter "Category!=LiveBenchmark" --results-directory $tempRoot --logger "trx;LogFileName=suite.trx" --verbosity minimal
    if (-not (Test-Path $trxPath)) {
        throw "Test run did not produce TRX output at $trxPath"
    }

    [xml]$trx = Get-Content -Path $trxPath -Raw -Encoding UTF8
    $nsMgr = New-Object System.Xml.XmlNamespaceManager($trx.NameTable)
    $nsMgr.AddNamespace("t", "http://microsoft.com/schemas/VisualStudio/TeamTest/2010")

    $summaryNode = $trx.SelectSingleNode("//t:ResultSummary", $nsMgr)
    $countersNode = $trx.SelectSingleNode("//t:ResultSummary/t:Counters", $nsMgr)
    $totalTests = [int]$countersNode.total
    $passedTests = [int]$countersNode.passed
    $failedTests = [int]$countersNode.failed
    if ($null -ne $summaryNode -and [string]$summaryNode.outcome -eq "Aborted") {
        throw "Automated test run aborted ($passedTests/$totalTests executed)."
    }

    $testOutcomes = @{}
    $resultNodes = $trx.SelectNodes("//t:UnitTestResult", $nsMgr)
    foreach ($node in $resultNodes) {
        $tName = [string]$node.testName
        $outcome = [string]$node.outcome
        $testOutcomes[$tName] = $outcome
    }

    $liveBench = $null
    if (-not $SkipLiveAi) {
        Write-Host "[2/3] Running live AI speed & translation benchmark..." -ForegroundColor Cyan
        $env:RUN_LIVE_BENCHMARK = "1"
        $env:BENCHMARK_OUT_JSON = $benchJsonPath
        try {
            $null = dotnet test -c Release --no-build --filter "Category=LiveBenchmark" --verbosity minimal
            if (Test-Path $benchJsonPath) {
                $liveBench = Get-Content -Path $benchJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
            }
        } finally {
            Remove-Item Env:\RUN_LIVE_BENCHMARK -ErrorAction SilentlyContinue
            Remove-Item Env:\BENCHMARK_OUT_JSON -ErrorAction SilentlyContinue
        }
    } else {
        Write-Host "[2/3] Live AI benchmark skipped (-SkipLiveAi)." -ForegroundColor Yellow
        $liveBench = [PSCustomObject]@{
            Timestamp = (Get-Date -Format "yyyy-MM-dd HH:mm:ss")
            Status = "SKIPPED"
            StatusDetail = "ข้ามการเชื่อม AI จริงตามตัวเลือก -SkipLiveAi"
            Backend = "-"
            RedactedEndpoint = "-"
            Model = "(ไม่ได้ทดสอบ)"
            ColdConnectMs = 0
            WarmConnectAvgMs = 0
            KeepAliveSpeedupPercent = 0
            AvgTtftMs = 0
            AvgWordsPerSec = 0
            AvgCharsPerSec = 0
            Samples = @()
        }
    }

    $currentSnapshot = [PSCustomObject]@{
        Version = $appVersion
        TotalTests = $totalTests
        PassedTests = $passedTests
        FailedTests = $failedTests
        Outcomes = $testOutcomes
        LiveBench = $liveBench
    }

    $beforeSnapshot = $null
    if ($Mode -eq "Before") {
        $currentSnapshot | ConvertTo-Json -Depth 10 | Set-Content -Path $beforeSnapshotPath -Encoding UTF8
    } elseif ($Mode -eq "After" -and (Test-Path $beforeSnapshotPath)) {
        $beforeSnapshot = Get-Content -Path $beforeSnapshotPath -Raw -Encoding UTF8 | ConvertFrom-Json
    }

    function Format-StatusBadge([string]$outcome) {
        if ($outcome -eq "Passed") { return "✅ ผ่าน" }
        if ($outcome -eq "Failed") { return "❌ ยังไม่ผ่าน" }
        return "⚪ ไม่ได้ตรวจ"
    }

    function Format-Seconds([double]$ms) {
        if ($ms -le 0) { return "-" }
        $sec = [Math]::Round($ms / 1000.0, 2)
        return "$ms ms ($sec วิ)"
    }

    function Format-CellText([string]$text) {
        if ([string]::IsNullOrWhiteSpace($text)) { return "*(ไม่มีผลลัพธ์)*" }
        $clean = $text.Replace("`r`n", "`n").Replace("`r", "`n").Trim()
        $clean = $clean.Replace("|", "\|").Replace("`n`n", "<br><br>").Replace("`n", "<br>")
        return $clean
    }

    $checklistRows = @(
        @{ Test = "MustFix01_StuckTranslatingChapter_RecoversStatusWhenStoryLoaded"; Label = "ปิดโปรแกรมกลางคันแล้วไม่ค้างสถานะ 'กำลังแปล'"; Group = "ความปลอดภัยหลัก" },
        @{ Test = "MustFix02_DestructiveActionsAndStorySwitch_BlockedWhileTranslating"; Label = "ล็อกปุ่มลบเรื่อง/ลบตอน/สลับเรื่อง/กู้ฐานข้อมูลระหว่างกำลังแปล"; Group = "ความปลอดภัยหลัก" },
        @{ Test = "MustFix03_SaveCurrentChapterWhileTranslating_DoesNotOverwriteActiveTranslation"; Label = "กดบันทึก (Ctrl+S) ระหว่างแปลไม่เขียนทับคำแปลที่กำลังไหล"; Group = "ความปลอดภัยหลัก" },
        @{ Test = "MustFix04_ParallelChaptersAutoGlossary_DeduplicatesConcurrentSameTerms"; Label = "แปลหลายตอนพร้อมกันแล้วไม่บันทึกคำศัพท์ Glossary ซ้ำซ้อน"; Group = "ความปลอดภัยหลัก" },
        @{ Test = "MustFix05_ManualScanAndStopTranslation_CancelBackgroundAutoGlossary"; Label = "กดหยุดแปลหรือสแกนคำศัพท์เองแล้วไม่ชนกับงานสแกนเบื้องหลัง"; Group = "ความปลอดภัยหลัก" },
        @{ Test = "MustFix06_ReloadSettingsMidTranslation_DoesNotMutateInFlightRunSettings"; Label = "เปลี่ยนการตั้งค่าระหว่างแปลแล้วไม่กระทบตอนที่กำลังแปลค้างอยู่"; Group = "ความปลอดภัยหลัก" },
        @{ Test = "MustFix07_MidStreamZeroTokenDrop_RetriesTransientNetworkError"; Label = "เน็ตหลุดหรือรีเซ็ตก่อนได้คำแรก โปรแกรมต่อคิวแปลใหม่ให้อัตโนมัติ"; Group = "ความเสถียร AI" },
        @{ Test = "MustFix08_FinishReasonLength_AutoSplitsChunkAndCompletesChapter"; Label = "ย่อหน้ายาวเกินลิมิต AI แล้วโปรแกรมแบ่งครึ่งแปลต่อให้จบเอง"; Group = "ความเสถียร AI" },
        @{ Test = "MustFix09_NonStreamingJsonResponse_ParsesMessageContent"; Label = "รองรับเซิร์ฟเวอร์ AI ที่ส่งคำแปลแบบก้อนเดียว (ไม่สตรีมทีละคำ)"; Group = "ความเสถียร AI" },
        @{ Test = "MustFix10_ReasoningModelCompat_HandlesReasoningContentAnd400Fallback"; Label = "ใช้งานร่วมกับโมเดลสายคิดวิเคราะห์ (o1/o3/R1) ได้โดยไม่ติดข้อความคิด"; Group = "ความเสถียร AI" },
        @{ Test = "MustFix11_BuildEndpointUrl_SupportsVersionedPathsAndPastedFullEndpoints"; Label = "วางลิงก์ API ได้หลากหลายรูปแบบ (Gemini / Zhipu / ลิงก์เต็ม)"; Group = "ความเสถียร AI" },
        @{ Test = "MustFix12_SearchReplace_SyncsChapterChunksSoResplitDoesNotRevert"; Label = "ค้นหาและแทนที่คำแล้วไม่ย้อนกลับเป็นคำเดิมเมื่อแปลต่อ"; Group = "ความปลอดภัยหลัก" },
        @{ Test = "ShouldFix13_RepetitionLoop_RejectedByOutputValidator"; Label = "ตรวจจับและแก้เมื่อ AI พิมพ์ประโยคเดิมซ้ำวนลูปผิดปกติ"; Group = "คุณภาพคำแปล" },
        @{ Test = "ShouldFix14_ValidationRetry_BumpsTemperatureOnSubsequentAttempts"; Label = "เมื่อ AI แปลพลาด รอบแก้จะปรับความหลากหลาย (Temp) เพื่อไม่ให้ซ้ำรอยเดิม"; Group = "คุณภาพคำแปล" },
        @{ Test = "ShouldFix15_Chunker_PreservesSingleNewlinesCountsCjkHandlesUnclosedQuotesAndAbbreviations"; Label = "คงย่อหน้าแบบขึ้นบรรทัดเดียว (\n), นับคำจีน-ญี่ปุ่น, และไม่ตัดคำกลาง Mr./Dr."; Group = "คุณภาพคำแปล" },
        @{ Test = "ShouldFix16_OutputValidator_RespectsTargetLangDetectsCjkLeftoverAndCaseInsensitiveGlossary"; Label = "รองรับการแปลเป็นอังกฤษ, จับอักษรจีน/ญี่ปุ่นที่ลืมแปล, และตรวจศัพท์ไม่สนพิมพ์เล็ก-ใหญ่"; Group = "คุณภาพคำแปล" },
        @{ Test = "ShouldFix17_CleanPreamble_StripsThoughtTagsTrailingNotesAndSingleLineFence"; Label = "ตัดแท็กความคิด (<thought>), โค้ดบล็อกบรรทัดเดียว และคำเกริ่น/หมายเหตุท้ายเรื่องออกหมด"; Group = "คุณภาพคำแปล" },
        @{ Test = "ShouldFix18_ContextEchoAndMissingGlossary_HandlesEchoAndWarnsMissingTerm"; Label = "ตัดย่อหน้าบริบทที่ AI เผลอแปลซ้ำ และเตือนเมื่อตกคำศัพท์สำคัญใน Glossary"; Group = "คุณภาพคำแปล" },
        @{ Test = "ShouldFix19_ChunkWarnings_DisplayedInMainViewModelProgressText"; Label = "แสดงคำเตือนให้ผู้ใช้เห็นชัดบนแถบสถานะเมื่อมีส่วนที่ควรตรวจทาน"; Group = "คุณภาพคำแปล" },
        @{ Test = "ShouldFix20_RetranslateParagraph_ValidatesRetriesAndSyncsChapterChunks"; Label = "ปุ่มแปลซ้ำเฉพาะย่อหน้าตรวจสอบคุณภาพ, ลองใหม่เมื่อพลาด, และจำค่าลงฐานข้อมูล"; Group = "คุณภาพคำแปล" },
        @{ Test = "ShouldFix21_GlossaryExtractor_BalancedThaiTruncationAndRobustJsonArray"; Label = "สกัดคำศัพท์ภาษาไทยในสัดส่วนที่พอดี และดึง JSON ศัพท์ได้แม้มีวงเล็บหมายเหตุนำหน้า"; Group = "คุณภาพคำแปล" },
        @{ Test = "ProOpt22_LocalTwoPassPolish_BatchesDraftsBeforePolishToMinimizeModelSwaps"; Label = "โหมดเกลาคำบน AI เครื่องตัวเองแปลร่างครบทั้งตอนก่อนค่อยเกลาคำ ลดการสลับโมเดลใน VRAM"; Group = "ประสิทธิภาพขั้นสูง" },
        @{ Test = "ProOpt23_RateLimit429_AppliesJitterAndSharesCooldownAcrossWorkers"; Label = "สุ่มระยะเวลาหน่วงและแชร์คิวพักอัตโนมัติระหว่างหลายตอนเมื่อชน Rate Limit 429"; Group = "ประสิทธิภาพขั้นสูง" },
        @{ Test = "ProOpt24_TestConnectionAsync_FetchesModelsEndpointOnlyOnce"; Label = "กดปุ่มทดสอบการเชื่อมต่อในหน้าตั้งค่าดึงข้อมูลรายชื่อโมเดลเพียงรอบเดียว"; Group = "ประสิทธิภาพขั้นสูง" },
        @{ Test = "ProOpt25_MultiLangPov127001HintAndPayloadErrorTruncation"; Label = "จับมุมมองตัวละคร (POV) หลายภาษา (จีน/ญี่ปุ่น/เกาหลี), รองรับ 127.0.0.1 และย่อ Error ยาวๆ"; Group = "ประสิทธิภาพขั้นสูง" },
        @{ Test = "ProOpt26_DpapiApiKeyEncryptionAndOllamaKeepAlive"; Label = "เข้ารหัส API Key บน Windows (DPAPI) อัตโนมัติ และส่ง keep_alive รักษาโมเดล Ollama ใน VRAM"; Group = "ประสิทธิภาพขั้นสูง" },
        @{ Test = "BuildRequestPayload_ReasoningEffortModes_SerializeExpectedFieldsPerBackend"; Label = "เลือกส่ง reasoning_effort / think ตามโหมดที่ตั้งค่าแยกสำหรับแปลและเกลาคำ"; Group = "ความเร็ว TTFT" },
        @{ Test = "StreamChatAsync_WhenServerRejectsReasoningEffortWith400_StripsAndRetriesCleanly"; Label = "ตัดพารามิเตอร์ reasoning_effort/think อัตโนมัติแล้วลองใหม่เมื่อเซิร์ฟเวอร์ไม่รองรับ (HTTP 400)"; Group = "ความเร็ว TTFT" },
        @{ Test = "TranslationPipeline_DuringReasoningStream_ReportsThinkingStatusBeforeContent"; Label = "แสดงสถานะ 'AI กำลังคิดวิเคราะห์ N โทเค็น...' ระหว่างรอโมเดลคิดก่อนขึ้นคำแปลจริง"; Group = "ความเร็ว TTFT" },
        @{ Test = "TranslationPipeline_UsesSeparateReasoningEffortForTranslateAndPolishPasses"; Label = "รอบแปลร่างปิดคิดซ่อนให้ขึ้นคำแปลแรกไว แล้วรอบเกลาคำเปิดคิดได้ลึกแยกอิสระ"; Group = "ความเร็ว TTFT" },
        @{ Test = "SettingsViewModel_ReasoningEffortProperties_LoadApplyAndReset"; Label = "หน้าตั้งค่าบันทึก โหลด และคืนค่าเริ่มต้นโหมดคิดวิเคราะห์ (Off / Auto) ได้ครบถ้วน"; Group = "ความเร็ว TTFT" }
    )

    $md = New-Object System.Collections.Generic.List[string]
    $nowText = Get-Date -Format "yyyy-MM-dd HH:mm:ss"

    $md.Add("# รายงานผลการทดสอบโปรแกรม ReadLator ($appVersion)")
    $md.Add("")
    $md.Add("> ออกแบบให้อ่านง่ายสำหรับทีมออกแบบและผู้ดูแลคุณภาพ (อัปเดตล่าสุด: **$nowText**)")
    $md.Add("")
    $md.Add("## 1. ภาพรวมสุขภาพโปรแกรม (Scorecard)")
    $md.Add("")
    $md.Add("| หัวข้อ | ผลลัพธ์ |")
    $md.Add("|---|---|")
    $md.Add("| เวอร์ชันโปรแกรม | **$appVersion** |")
    $md.Add("| การทดสอบอัตโนมัติรวมทั้งหมด | **$passedTests / $totalTests ผ่าน** (ไม่ผ่าน $failedTests ข้อ) |")

    if ($null -ne $liveBench) {
        $modelLabel = if ($liveBench.Model) { $liveBench.Model } else { "(ไม่ได้ระบุ)" }
        if ($liveBench.ModelAutoSelected) { $modelLabel = "$modelLabel *(เลือกอัตโนมัติ)*" }
        $md.Add("| เซิร์ฟเวอร์ AI ที่เชื่อมต่อ | $($liveBench.Backend) — ``$($liveBench.RedactedEndpoint)`` |")
        $md.Add("| โมเดล AI ที่ใช้วัดผล | ``$modelLabel`` |")

        if ($liveBench.Status -eq "OK") {
            $md.Add("| สถานะการทดสอบ AI จริง | ✅ เชื่อมต่อและแปลครบทั้ง $($liveBench.Samples.Count) สไตล์ |")
        } else {
            $md.Add("| สถานะการทดสอบ AI จริง | ⚠️ **$($liveBench.Status)** — $($liveBench.StatusDetail) |")
        }
    }
    $md.Add("")

    $md.Add("## 2. ค่าเฉลี่ยความเร็วเชื่อม AI & ความเร็วการแปล")
    $md.Add("")
    if ($null -ne $liveBench -and $liveBench.Status -eq "OK") {
        if ($null -ne $beforeSnapshot -and $null -ne $beforeSnapshot.LiveBench -and $beforeSnapshot.LiveBench.Status -eq "OK") {
            $b = $beforeSnapshot.LiveBench
            $md.Add("| ตัวชี้วัด | ก่อนแก้ไข ($($beforeSnapshot.Version)) | หลังแก้ไข ($appVersion) | คำอธิบาย |")
            $md.Add("|---|---|---|---|")
            $md.Add("| เชื่อมต่อครั้งแรก (Cold Connect) | $(Format-Seconds $b.ColdConnectMs) | **$(Format-Seconds $liveBench.ColdConnectMs)** | เวลาติดต่อ AI รอบแรกสุด |")
            $md.Add("| เชื่อมต่อซ้ำเฉลี่ย (Warm Keep-Alive) | $(Format-Seconds $b.WarmConnectAvgMs) | **$(Format-Seconds $liveBench.WarmConnectAvgMs)** | เชื่อมต่อต่อเนื่องโดยใช้ท่อเดิม (เร็วขึ้น $($liveBench.KeepAliveSpeedupPercent)%) |")
            $md.Add("| เวลาเริ่มขึ้นคำแรกเฉลี่ย (TTFT) | $(Format-Seconds $b.AvgTtftMs) | **$(Format-Seconds $liveBench.AvgTtftMs)** | เวลารอตั้งแต่กดแปลจนตัวอักษรแรกขึ้นจอ |")
            $md.Add("| ความเร็วแปลเฉลี่ย (คำต้นฉบับ/วินาที) | $($b.AvgWordsPerSec) คำ/วิ | **$($liveBench.AvgWordsPerSec) คำ/วิ** | ยิ่งสูงยิ่งแปลจบตอนไว |")
            $md.Add("| ความเร็วแปลเฉลี่ย (ตัวอักษรไทย/วินาที) | $($b.AvgCharsPerSec) ตัว/วิ | **$($liveBench.AvgCharsPerSec) ตัว/วิ** | อัตราผลิตคำแปลภาษาไทย |")
        } else {
            $md.Add("| ตัวชี้วัด | ค่าที่วัดได้ | คำอธิบาย |")
            $md.Add("|---|---|---|")
            $md.Add("| เชื่อมต่อครั้งแรก (Cold Connect) | **$(Format-Seconds $liveBench.ColdConnectMs)** | เวลาติดต่อ AI รอบแรกสุด |")
            $md.Add("| เชื่อมต่อซ้ำเฉลี่ย (Warm Keep-Alive) | **$(Format-Seconds $liveBench.WarmConnectAvgMs)** (เร็วขึ้น $($liveBench.KeepAliveSpeedupPercent)%) | เชื่อมต่อซ้ำด้วย Keep-Alive โดยไม่ต่อท่อ TCP ใหม่ |")
            $md.Add("| เวลาเริ่มขึ้นคำแรกเฉลี่ย (TTFT) | **$(Format-Seconds $liveBench.AvgTtftMs)** | เวลารอตั้งแต่กดแปลจนคำแรกปรากฏบนหน้าจอ |")
            $md.Add("| ความเร็วแปลเฉลี่ย (คำต้นฉบับ/วินาที) | **$($liveBench.AvgWordsPerSec) คำ/วิ** | อัตราการแปลเทียบจำนวนคำต้นฉบับ |")
            $md.Add("| ความเร็วแปลเฉลี่ย (ตัวอักษรไทย/วินาที) | **$($liveBench.AvgCharsPerSec) ตัว/วิ** | อัตราผลิตตัวอักษรภาษาไทย |")
        }

        $md.Add("")
        $md.Add("### ความเร็วแยกตามสไตล์ตัวอย่าง")
        $md.Add("")
        $md.Add("| ตัวอย่าง | เวลาขึ้นคำแรก (TTFT) | เวลาแปลรวม | ความเร็ว | ชิ้นที่แบ่ง | คำเตือน |")
        $md.Add("|---|---|---|---|---|---|")
        foreach ($s in $liveBench.Samples) {
            $warnCell = if ($s.Error) { "❌ $($s.Error)" } elseif ($s.HasWarning) { "⚠️ $($s.WarningMessage)" } else { "✅ ปกติ" }
            $md.Add("| **$($s.Title)** | $(Format-Seconds $s.TtftMs) | $(Format-Seconds $s.TotalMs) | $($s.WordsPerSec) คำ/วิ ($($s.CharsPerSec) ตัว/วิ) | $($s.ChunkCount) ชิ้น | $warnCell |")
        }
    } else {
        $detailMsg = if ($null -ne $liveBench) { $liveBench.StatusDetail } else { "ไม่มีข้อมูล" }
        $md.Add("> ⚠️ **ยังไม่ได้วัดความเร็วจริง:** $detailMsg")
        if ($null -ne $liveBench -and $liveBench.ColdConnectMs -gt 0) {
            $md.Add("> (เวลาลองเชื่อมครั้งแรก: $(Format-Seconds $liveBench.ColdConnectMs), เชื่อมซ้ำเฉลี่ย: $(Format-Seconds $liveBench.WarmConnectAvgMs))")
        }
    }
    $md.Add("")

    $md.Add("## 3. ตัวอย่างผลลัพธ์จริง: ต้นฉบับ เทียบ คำแปล")
    $md.Add("")
    if ($null -ne $liveBench -and $liveBench.Samples.Count -gt 0) {
        $beforeSamplesByIndex = @{}
        if ($null -ne $beforeSnapshot -and $null -ne $beforeSnapshot.LiveBench -and $null -ne $beforeSnapshot.LiveBench.Samples) {
            foreach ($bs in $beforeSnapshot.LiveBench.Samples) {
                $beforeSamplesByIndex[[int]$bs.Index] = $bs
            }
        }

        foreach ($s in $liveBench.Samples) {
            $md.Add("### ตัวอย่างที่ $($s.Index): $($s.Title)")
            $md.Add("")
            $beforeMatch = $beforeSamplesByIndex[[int]$s.Index]
            if ($null -ne $beforeMatch -and -not [string]::IsNullOrWhiteSpace([string]$beforeMatch.TranslatedText)) {
                $md.Add("| ต้นฉบับ ($($s.SourceWords) คำ) | คำแปลก่อนแก้ ($($beforeSnapshot.Version)) | คำแปลหลังแก้ ($appVersion) |")
                $md.Add("|---|---|---|")
                $md.Add("| $(Format-CellText $s.OriginalText) | $(Format-CellText $beforeMatch.TranslatedText) | $(Format-CellText $s.TranslatedText) |")
            } else {
                $md.Add("| ต้นฉบับ ($($s.SourceWords) คำ) | คำแปลที่ได้จากโปรแกรม ($appVersion) |")
                $md.Add("|---|---|")
                $outText = if ($s.Error) { "❌ เกิดข้อผิดพลาด: $($s.Error)" } else { $s.TranslatedText }
                $md.Add("| $(Format-CellText $s.OriginalText) | $(Format-CellText $outText) |")
            }
            if ($s.HasWarning) {
                $md.Add("")
                $md.Add("> 🔔 **ข้อควรตรวจสอบที่ระบบตรวจพบ:** $($s.WarningMessage)")
            }
            $md.Add("")
        }
    } else {
        $md.Add("> เปิด Ollama / LM Studio หรือใส่ API ในแอป แล้วรันคำสั่งด้านล่างเพื่อให้โปรแกรมแปลเทียบทั้ง 3 สไตล์จริง")
        $md.Add("")
    }

    $md.Add("## 4. เช็กลิสต์คุณภาพระบบ (ภาษาคน)")
    $md.Add("")
    $hasBeforeOutcomes = ($null -ne $beforeSnapshot -and $null -ne $beforeSnapshot.Outcomes)
    if ($hasBeforeOutcomes) {
        $md.Add("| # | หมวด | ความสามารถที่ตรวจสอบ | ก่อนแก้ ($($beforeSnapshot.Version)) | หลังแก้ ($appVersion) |")
        $md.Add("|---|---|---|---|---|")
    } else {
        $md.Add("| # | หมวด | ความสามารถที่ตรวจสอบ | สถานะ ($appVersion) |")
        $md.Add("|---|---|---|---|")
    }

    $idx = 1
    foreach ($row in $checklistRows) {
        $matchedAfterKey = $testOutcomes.Keys | Where-Object { $_ -like "*$($row.Test)" } | Select-Object -First 1
        $afterOut = if ($matchedAfterKey) { [string]$testOutcomes[$matchedAfterKey] } else { "Unknown" }
        $afterBadge = Format-StatusBadge $afterOut

        if ($hasBeforeOutcomes) {
            $beforeProp = $beforeSnapshot.Outcomes.PSObject.Properties | Where-Object { $_.Name -like "*$($row.Test)" } | Select-Object -First 1
            $beforeOut = if ($beforeProp) { [string]$beforeProp.Value } else { "Unknown" }
            $beforeBadge = Format-StatusBadge $beforeOut
            $md.Add("| $idx | $($row.Group) | $($row.Label) | $beforeBadge | **$afterBadge** |")
        } else {
            $md.Add("| $idx | $($row.Group) | $($row.Label) | $afterBadge |")
        }
        $idx++
    }
    $md.Add("")

    $md.Add("## 5. วิธีรันชุดทดสอบนี้ซ้ำ")
    $md.Add("")
    $md.Add('```powershell')
    $md.Add('powershell -ExecutionPolicy Bypass -File scripts/run_designer_report.ps1')
    $md.Add('```')
    $md.Add("")
    $md.Add("<details>")
    $md.Add("<summary>ข้อมูลเทคนิคสำหรับนักพัฒนา (คลิกเพื่อดูรายละเอียด)</summary>")
    $md.Add("")
    $md.Add("- Test Assembly: Release (``net10.0``) — ผ่าน ``$passedTests/$totalTests`` (ไม่ผ่าน ``$failedTests``)")
    $md.Add("- Verification Suites: ``AuditMustFixVerificationTests``, ``AuditShouldFixVerificationTests``, ``AuditProOptVerificationTests``, ``TtftAndReasoningTests``, ``Wave1CrashAndDataLossTests``, ``Wave2SecurityTests``, ``Wave3ScalabilityTests``, ``Wave4UiAndLeakTests``, ``Wave5AiAndQualityTests``, ``DesignerLiveBenchmarkTests``")
    $md.Add("")
    $md.Add("</details>")

    $outPathResolved = if ([System.IO.Path]::IsPathRooted($OutReport)) { $OutReport } else { Join-Path $repoRoot $OutReport }
    $utf8Bom = New-Object System.Text.UTF8Encoding($true)
    [System.IO.File]::WriteAllLines($outPathResolved, $md, $utf8Bom)
    Write-Host "[3/3] Report saved to: $outPathResolved" -ForegroundColor Green
} finally {
    if (Test-Path $tempRoot) {
        Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    Pop-Location
}
