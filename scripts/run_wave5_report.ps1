param(
    [ValidateSet("Before", "After")]
    [string]$Mode = "Before",
    [string]$OutReport = "wave5-test-report.md"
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

    $beforeSnapshotPath = Join-Path $PSScriptRoot "wave5-before.json"
    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("readlator_wave5_" + [System.Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
    $trxPath = Join-Path $tempRoot "wave5.trx"

    Write-Host "[1/2] Building Release ($appVersion)..." -ForegroundColor Cyan
    dotnet build -c Release --no-restore --verbosity quiet
    if ($LASTEXITCODE -ne 0) { throw "Release build failed." }

    Write-Host "[2/2] Running Wave 5 AI & quality exam suite ($Mode)..." -ForegroundColor Cyan
    $null = dotnet test -c Release --no-build --blame-hang-timeout 30s --filter "Category=Wave5" --results-directory $tempRoot --logger "trx;LogFileName=wave5.trx" --verbosity minimal
    if (-not (Test-Path $trxPath)) {
        throw "Wave 5 test run did not produce TRX output at $trxPath"
    }

    [xml]$trx = Get-Content -Path $trxPath -Raw -Encoding UTF8
    $nsMgr = New-Object System.Xml.XmlNamespaceManager($trx.NameTable)
    $nsMgr.AddNamespace("t", "http://microsoft.com/schemas/VisualStudio/TeamTest/2010")

    $countersNode = $trx.SelectSingleNode("//t:ResultSummary/t:Counters", $nsMgr)
    $totalTests = [int]$countersNode.total
    $passedTests = [int]$countersNode.passed
    $failedTests = [int]$countersNode.failed

    $testOutcomes = @{}
    foreach ($node in $trx.SelectNodes("//t:UnitTestResult", $nsMgr)) {
        $tName = [string]$node.testName
        $outcome = [string]$node.outcome
        $testOutcomes[$tName] = $outcome
    }

    $currentSnapshot = [PSCustomObject]@{
        Version = $appVersion
        TotalTests = $totalTests
        PassedTests = $passedTests
        FailedTests = $failedTests
        Outcomes = $testOutcomes
    }

    $beforeSnapshot = $null
    if ($Mode -eq "Before") {
        $currentSnapshot | ConvertTo-Json -Depth 10 | Set-Content -Path $beforeSnapshotPath -Encoding UTF8
    } elseif (Test-Path $beforeSnapshotPath) {
        $beforeSnapshot = Get-Content -Path $beforeSnapshotPath -Raw -Encoding UTF8 | ConvertFrom-Json
    }

    function Format-Badge([string]$outcome) {
        if ($outcome -eq "Passed") { return "✅ ผ่าน" }
        if ($outcome -eq "Failed") { return "❌ ไม่ผ่าน" }
        return "⚪ ไม่ได้ตรวจ"
    }

    $examRows = @(
        @{ Test = "Wave5_01_LlmClient_Handles422CachesCapabilitiesAndSetsIdentityEncoding"; AuditId = "#18 / #29 / #125 / #126"; Scenario = "รองรับ HTTP 422 + แคชความสามารถต่อรุ่น, ตั้ง Accept-Encoding: identity, ใช้ SerializeToUtf8Bytes, รักษา Query และส่ง Auth ตอน Prewarm" },
        @{ Test = "Wave5_02_LlmClient_EnforcesBodyTimeoutAndHandlesMaxTokensAndContentFilter"; AuditId = "#19 / #23 / #79"; Scenario = "บังคับ Body Timeout, จัดการ finish_reason max_tokens/content_filter และ parse SSE JSON แบบ Zero-Copy + CTS เดียว" },
        @{ Test = "Wave5_03_LlmClient_PreservesParallelRateLimitCooldownAndRetriesHeaderTimeout"; AuditId = "#25 / #78"; Scenario = "คง Cooldown 429 ระหว่าง Parallel Workers, บันทึกเมื่อชนรอบท้าย และ Retry Header Timeout พร้อม ±20% Jitter" },
        @{ Test = "Wave5_04_LlmClient_PerCallReasoningCallbackIsolatesParallelWorkers"; AuditId = "#26"; Scenario = "แยก Callback แจ้งความคืบหน้า AI คิดวิเคราะห์รายคำขอ ป้องกัน Shared Delegate ชนกันระหว่างแปลพร้อมกัน" },
        @{ Test = "Wave5_05_Chunker_CountsThaiWordsSplitsCjkQuotesSpeakerTagsAndBlankSpaces"; AuditId = "#27 / #80 / #81"; Scenario = "นับคำไทยไร้ช่องว่างแม่นยำ, คงบทพูด CJK 「」/！？ และ Speaker Tag พร้อม Normalize บรรทัดว่างที่มี Space" },
        @{ Test = "Wave5_06_GlossaryService_FastMatcherPluralsAccentsPunctuationAndRfc4180Csv"; AuditId = "#21 / #82 / #83 / #128"; Scenario = "ใช้ GlossaryMatcher เชิงเส้น, จับรูปพหูพจน์/Accent/จุดย่อ, กันคำซ้ำ และอ่าน CSV ตามมาตรฐาน RFC 4180" },
        @{ Test = "Wave5_07_GlossaryExtractor_PreservesNewlinesForcesOffReasoningAndRecoversLenientJson"; AuditId = "#33 / #34 / #35 / #128"; Scenario = "คง \n และคุมสัดส่วนคำไทยเมื่อสกัดศัพท์, ปิด Reasoning อัตโนมัติ, กู้ Object ที่ครบเมื่อโดนตัด และแทนที่ Prompt รอบเดียว" },
        @{ Test = "Wave5_08_PromptBuilder_KvCacheOrderStrictFullTemplateAndSafePovRegex"; AuditId = "#28 / #84 / #85"; Scenario = "จัดเรียง Prompt เพื่อ KV-Cache (POV ก่อน Glossary และ Retry ท้าย Chunk), รองรับหลายภาษา และ POV Regex แยกบรรทัดปลอดภัย" },
        @{ Test = "Wave5_09_OutputValidator_LinearRepetitionLoopMultiLangAndCjkLengthCeiling"; AuditId = "#22 / #30 / #31 / #86"; Scenario = "ตรวจจับประโยคซ้ำยาวด้วยอัลกอริทึมเชิงเส้น O(N), รองรับชื่อภาษาเป้าหมายเป็นไทย, ขยายเพดาน CJK 6.5x และตรวจศัพท์ขอบคำ" },
        @{ Test = "Wave5_10_OutputValidator_SurgicalCleanPreambleAndSafeTrailingNotes"; AuditId = "#32 / #81 / #127"; Scenario = "ตัดเฉพาะคำนำหน้า 'คำแปล:' โดยไม่ลบเนื้อหานิยาย, ไม่ลบหมายเหตุในเนื้อเรื่อง, นับย่อหน้าที่มีช่องว่าง และข้าม Regex เมื่อไม่มี '<'" },
        @{ Test = "Wave5_11_Pipeline_TwoPassPolishAutoSplitAndGapContext"; AuditId = "#17 / #75 / #21 / #85"; Scenario = "Pass-2 เกลาคำแตกครึ่งอัตโนมัติเมื่อชนความยาว และอัปเดตบริบทต่อเนื่องเมื่อข้ามชิ้นที่เสร็จแล้วระหว่างตอน" },
        @{ Test = "Wave5_12_Pipeline_SingleNewlineContextCapAndSmartCjkSplit"; AuditId = "#20 / #87"; Scenario = "จำกัดความยาวบริบทนิยายขึ้นบรรทัดเดียว (\n) ไม่ให้เกิน 1,200 ตัวอักษร และแตกข้อความ CJK/ไทยไร้จุดโดยไม่แทรกช่องว่างเกิน" },
        @{ Test = "Wave5_13_Pipeline_WordByWordThrottleSuffixPreservationAndAutoSplitVisibility"; AuditId = "#24 / #27 / #129"; Scenario = "สตรีมโหมดเกลาคำคง Draft ครึ่งล่างบนจอ, นับคำสตรีมไทย/CJK ตรงจริง และคุมความถี่ 80ms โดยไม่ Bypass ที่ '\n'" },
        @{ Test = "Wave5_14_Pipeline_BestRetryCandidateParagraphAutoSplitAndSafeFinally"; AuditId = "#76 / #77 / #88"; Scenario = "เก็บผลแปลดีสุดกัน Retry รอบสุดท้ายล้มเหลว, แปลย่อหน้าเดี่ยวแบ่งครึ่งอัตโนมัติ และไม่ให้ Error ใน Save ทับ Error หลัก" }
    )

    $md = New-Object System.Collections.Generic.List[string]
    $nowText = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
    $md.Add("# รายงานผลชุดข้อสอบ Wave 5: ความเร็ว AI (KV-Cache/SSE/TTFT) และคุณภาพคำแปล ($appVersion)")
    $md.Add("")
    $md.Add("> ออกแบบให้อ่านง่ายเปรียบเทียบ **ก่อนแก้ vs หลังแก้** (อัปเดตล่าสุด: **$nowText**)")
    $md.Add("")
    $md.Add("## 1. สรุปคะแนนชุดข้อสอบ (14 ข้อ)")
    $md.Add("")
    if ($null -ne $beforeSnapshot) {
        $md.Add("| รอบทดสอบ | เวอร์ชัน | สอบผ่าน | สอบไม่ผ่าน | สถานะ |")
        $md.Add("|---|---|---:|---:|---|")
        $md.Add("| **ก่อนแก้ไข (Baseline)** | $($beforeSnapshot.Version) | $($beforeSnapshot.PassedTests) / $($beforeSnapshot.TotalTests) | $($beforeSnapshot.FailedTests) | เก็บผลความเร็ว AI และคุณภาพคำแปลก่อนแก้ |")
        $md.Add("| **หลังแก้ไข (Fixed)** | **$appVersion** | **$passedTests / $totalTests** | **$failedTests** | $(if ($failedTests -eq 0) { '✅ ผ่านครบทุกข้อ' } else { '❌ ยังมีข้อค้าง' }) |")
    } else {
        $md.Add("| รอบทดสอบ | เวอร์ชัน | สอบผ่าน | สอบไม่ผ่าน |")
        $md.Add("|---|---|---:|---:|")
        $md.Add("| **ก่อนแก้ไข (Baseline)** | **$appVersion** | **$passedTests / $totalTests** | **$failedTests** |")
    }
    $md.Add("")
    $md.Add("## 2. ตารางผลสอบรายข้อ (ภาษาคน)")
    $md.Add("")
    if ($null -ne $beforeSnapshot) {
        $md.Add("| ข้อ | รหัส Audit | พฤติกรรมและความลื่นไหลที่ทดสอบ | ก่อนแก้ ($($beforeSnapshot.Version)) | หลังแก้ ($appVersion) |")
        $md.Add("|---:|---|---|---|---|")
    } else {
        $md.Add("| ข้อ | รหัส Audit | พฤติกรรมและความลื่นไหลที่ทดสอบ | สถานะก่อนแก้ ($appVersion) |")
        $md.Add("|---:|---|---|---|")
    }

    function Get-AggregatedOutcome($outcomesSource, [string]$testPattern) {
        $matches = @()
        if ($outcomesSource -is [System.Collections.IDictionary]) {
            foreach ($k in $outcomesSource.Keys) {
                if ($k -like "*$testPattern*") { $matches += [string]$outcomesSource[$k] }
            }
        } elseif ($null -ne $outcomesSource) {
            foreach ($p in $outcomesSource.PSObject.Properties) {
                if ($p.Name -like "*$testPattern*") { $matches += [string]$p.Value }
            }
        }
        if ($matches.Count -eq 0) { return "Unknown" }
        if ($matches -contains "Failed") { return "Failed" }
        if ($matches | Where-Object { $_ -ne "Passed" }) { return "Unknown" }
        return "Passed"
    }

    $i = 1
    foreach ($row in $examRows) {
        $afterOut = Get-AggregatedOutcome $testOutcomes $row.Test
        $afterBadge = Format-Badge $afterOut

        if ($null -ne $beforeSnapshot) {
            $bOut = Get-AggregatedOutcome $beforeSnapshot.Outcomes $row.Test
            $bBadge = Format-Badge $bOut
            $md.Add("| $i | $($row.AuditId) | $($row.Scenario) | $bBadge | **$afterBadge** |")
        } else {
            $md.Add("| $i | $($row.AuditId) | $($row.Scenario) | $afterBadge |")
        }
        $i++
    }
    $md.Add("")
    $md.Add("## 3. วิธีรันซ้ำ")
    $md.Add("")
    $md.Add('```powershell')
    $md.Add('powershell -ExecutionPolicy Bypass -File scripts/run_wave5_report.ps1 -Mode After')
    $md.Add('```')

    $outPathResolved = if ([System.IO.Path]::IsPathRooted($OutReport)) { $OutReport } else { Join-Path $repoRoot $OutReport }
    $utf8Bom = New-Object System.Text.UTF8Encoding($true)
    [System.IO.File]::WriteAllLines($outPathResolved, $md, $utf8Bom)
    Write-Host "Wave 5 report ($passedTests/$totalTests passed) saved to: $outPathResolved" -ForegroundColor Green
} finally {
    if (Test-Path $tempRoot) {
        Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    Pop-Location
}
