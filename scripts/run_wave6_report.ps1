param(
    [ValidateSet("Before", "After")]
    [string]$Mode = "Before",
    [string]$OutReport = "wave6-test-report.md"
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

    $beforeSnapshotPath = Join-Path $PSScriptRoot "wave6-before.json"
    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("readlator_wave6_" + [System.Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
    $trxPath = Join-Path $tempRoot "wave6.trx"

    Write-Host "[1/2] Building Release ($appVersion)..." -ForegroundColor Cyan
    dotnet build -c Release --no-restore --verbosity quiet
    if ($LASTEXITCODE -ne 0) { throw "Release build failed." }

    Write-Host "[2/2] Running Wave 6 exam suite ($Mode)..." -ForegroundColor Cyan
    $null = dotnet test -c Release --no-build --blame-hang-timeout 30s --filter "Category=Wave6" --results-directory $tempRoot --logger "trx;LogFileName=wave6.trx" --verbosity minimal
    if (-not (Test-Path $trxPath)) {
        throw "Wave 6 test run did not produce TRX output at $trxPath"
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
        @{ Test = "Wave6_01_MobileHtml_SafeLocalStorage_FragmentOptions_SingleNewlineSplit_AndSafeOfflineDefaults"; AuditId = "#8 / #39 / #95 / #102 / #133"; Scenario = "หุ้ม localStorage ด้วย try/catch, สร้าง Option ด้วย DocumentFragment, แยกบรรทัดเดี่ยว (\n), กัน Font XSS/ไม่พึ่ง Google Fonts ออฟไลน์" },
        @{ Test = "Wave6_02_MobileEpub_SanitizesXmlControlChars_MapsTargetLang_HandlesEmptyChapters_AndAtomicWrite"; AuditId = "#41 / #133"; Scenario = "ล้างอักขระควบคุมต้องห้ามใน XML ของ EPUB, แปลง dc:language ตามภาษาเป้าหมาย, รองรับเรื่อง 0 ตอน และเขียนผ่านไฟล์ชั่วคราวแบบ Atomic" },
        @{ Test = "Wave6_03_LocalWifiServer_LazyChapterApi_GzipCompression_SafeStopCts_AndVirtualAdapterFilter"; AuditId = "#39 / #46 / #130 / #134"; Scenario = "โหลดตอน Wi-Fi แบบ Lazy ผ่าน /api/chapter/{id} + บีบอัด gzip, จัดการ HEAD/405/404, ป้องกัน CTS Use-after-Dispose และกรองการ์ดแลนเสมือน" },
        @{ Test = "Wave6_04_CustomFontService_CachesDirectoryScan_ValidatesEncodingId_HandlesCollisionsAndLockedDelete"; AuditId = "#45 / #101"; Scenario = "แคชผลสแกนฟอนต์ต่อโฟลเดอร์, ตรวจ encodingId ตาราง name, แยกชื่อไฟล์อัตโนมัติเมื่อชื่อซ้ำต่างตระกูล และไม่ทิ้งไฟล์ .tmp" },
        @{ Test = "Wave6_05_WebImport_CharsetSniffingMetaAndThai874_AndSinglePassDomExtraction"; AuditId = "#42 / #43 / #100 / #132"; Scenario = "อ่านเว็บไทย Windows-874/TIS-620 และ UTF-16 BOM จาก meta/BOM โดยตรง พร้อมแปลง DOM รอบเดียว + Compiled Regex" },
        @{ Test = "Wave6_06_WebImport_ReverseRangeCount_RedirectVisitedLoopGuard_AndNoDoubleWrappedHttpError"; AuditId = "#98 / #99"; Scenario = "คำนวณจำนวนตอนช่วงย้อนกลับถูก (เช่น 10->5 = 6), กันลูป Redirect ย้อนตอนเดิม และไม่ห่อ Error HTTP ซ้ำซ้อน" },
        @{ Test = "Wave6_07_AppSettings_AtomicFlushSave_CorruptBackup_NullShortkeysAndBoundsClamping"; AuditId = "#92"; Scenario = "บันทึกตั้งค่าแบบ Atomic Flush, สำรองไฟล์พังเป็น .corrupt.bak, กัน Shortkeys null และจำกัดขอบเขตค่าตัวเลข" },
        @{ Test = "Wave6_08_SmartChapterNaming_First5LinesScan_RegexTimeoutsAndNoDynamicRegexCacheChurn"; AuditId = "#96"; Scenario = "สแกนหัวตอนเฉพาะ 5 บรรทัดแรกโดยไม่แตกสตริงทั้งตอน, ใส่ Timeout ให้ Regex และตัดชื่อเรื่องด้วย StartsWith/EndsWith" },
        @{ Test = "Wave6_09_TextExportImport_StreamingAtomicExport_SizeCapAndThaiAnsi874ImportFallback"; AuditId = "#97 / #133"; Scenario = "ส่งออก .txt แบบสตรีมปลอดภัยแม้ฟิลด์เป็น null, นำเข้าไฟล์ .txt ไทย ANSI (Windows-874) อัตโนมัติ และจำกัดขนาด 20 MB" },
        @{ Test = "Wave6_10_NovelDatabase_GlossaryUniqueIndexDeduplicatesAndEnforcesCaseInsensitiveUniqueness"; AuditId = "#131"; Scenario = "ล้างคำซ้ำใน Glossary ระหว่างอัปเกรดฐานข้อมูล พร้อมสร้าง Unique Index แบบไม่สนตัวพิมพ์เล็ก-ใหญ่" },
        @{ Test = "Wave6_11_MainViewModel_FakeProgressReuseAndCloseStop_AutoGlossaryStoryGuard_WifiThreadSafeSnapshot_AndParagraphRetranslateCanExecute"; AuditId = "#46 / #135 / #136 / #137"; Scenario = "รีใช้ Timer แถบคืบหน้า + หยุดตอนปิด, กัน Toast สกัดศัพท์ข้ามเรื่อง, Snapshot ค่า Wi-Fi ข้ามเธรด และล็อกปุ่มแปลซ้ำเฉพาะย่อหน้า" },
        @{ Test = "Wave6_12_AppPolish_ScrollBarVisible_SkipLightThemeRedundantApply_SplashUiThreadGuard_DebugLogAndCleanXaml"; AuditId = "#138 / #139 / #140"; Scenario = "คืนการมองเห็นแถบเลื่อน (ScrollBar), ข้ามการโหลดธีมสว่างซ้ำตอนเปิดแอป, ป้องกันเธรด Splash, ย้าย Log เข้า DEBUG และเตือน URL ต้องห้าม" }
    )

    $md = New-Object System.Collections.Generic.List[string]
    $nowText = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
    $md.Add("# รายงานผลชุดข้อสอบ Wave 6: ส่งออกมือถือ/ฟอนต์/เว็บ & เก็บงานละเอียด ($appVersion)")
    $md.Add("")
    $md.Add("> ออกแบบให้อ่านง่ายเปรียบเทียบ **ก่อนแก้ vs หลังแก้** (อัปเดตล่าสุด: **$nowText**)")
    $md.Add("")
    $md.Add("## 1. สรุปคะแนนชุดข้อสอบ (12 ข้อ)")
    $md.Add("")
    if ($null -ne $beforeSnapshot) {
        $md.Add("| รอบทดสอบ | เวอร์ชัน | สอบผ่าน | สอบไม่ผ่าน | สถานะ |")
        $md.Add("|---|---|---:|---:|---|")
        $md.Add("| **ก่อนแก้ไข (Baseline)** | $($beforeSnapshot.Version) | $($beforeSnapshot.PassedTests) / $($beforeSnapshot.TotalTests) | $($beforeSnapshot.FailedTests) | เก็บผลก่อนแก้ครบทุกจุด Wave 6 |")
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
        $md.Add("| ข้อ | รหัส Audit | พฤติกรรมที่ตรวจสอบ | ก่อนแก้ ($($beforeSnapshot.Version)) | หลังแก้ ($appVersion) |")
        $md.Add("|---:|---|---|---|---|")
    } else {
        $md.Add("| ข้อ | รหัส Audit | พฤติกรรมที่ตรวจสอบ | สถานะก่อนแก้ ($appVersion) |")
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
    $md.Add('powershell -ExecutionPolicy Bypass -File scripts/run_wave6_report.ps1 -Mode After')
    $md.Add('```')

    $outPathResolved = if ([System.IO.Path]::IsPathRooted($OutReport)) { $OutReport } else { Join-Path $repoRoot $OutReport }
    $utf8Bom = New-Object System.Text.UTF8Encoding($true)
    [System.IO.File]::WriteAllLines($outPathResolved, $md, $utf8Bom)
    Write-Host "Wave 6 report ($passedTests/$totalTests passed) saved to: $outPathResolved" -ForegroundColor Green
} finally {
    if (Test-Path $tempRoot) {
        Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    Pop-Location
}
