param(
    [ValidateSet("Before", "After")]
    [string]$Mode = "Before",
    [string]$OutReport = "wave4-test-report.md"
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

    $beforeSnapshotPath = Join-Path $PSScriptRoot "wave4-before.json"
    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("readlator_wave4_" + [System.Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
    $trxPath = Join-Path $tempRoot "wave4.trx"

    Write-Host "[1/2] Building Release ($appVersion)..." -ForegroundColor Cyan
    dotnet build -c Release --no-restore --verbosity quiet
    if ($LASTEXITCODE -ne 0) { throw "Release build failed." }

    Write-Host "[2/2] Running Wave 4 UI & leak exam suite ($Mode)..." -ForegroundColor Cyan
    $null = dotnet test -c Release --no-build --blame-hang-timeout 30s --filter "Category=Wave4" --results-directory $tempRoot --logger "trx;LogFileName=wave4.trx" --verbosity minimal
    if (-not (Test-Path $trxPath)) {
        throw "Wave 4 test run did not produce TRX output at $trxPath"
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
        @{ Test = "Wave4_01_ParagraphMode_UsesVirtualizingListBoxAndMinimalParentBindings"; AuditId = "#14"; Scenario = "โหมดเทียบย่อหน้าใช้ ListBox แบบ Virtualize (ไม่ใช้ ScrollViewer ครอบ ItemsControl) และสืบทอดฟอนต์" },
        @{ Test = "Wave4_02_SearchReplace_PreviewRunsOffThreadWithCapBatchAndSingleTransactionReplace"; AuditId = "#15 / #57"; Scenario = "ค้นหา/แทนที่สแกนนอก UI Thread, จำกัด Preview <= 500, Batch Update และบันทึกใน 1 Transaction" },
        @{ Test = "Wave4_03_OpenSearchReplace_GuardsIsTranslatingSkipsReloadOnCancelAndRefreshesFilter"; AuditId = "#56"; Scenario = "กันเปิด Search/Replace ระหว่างแปล, กด Esc ไม่โหลดซ้ำ และรีเฟรช Filter ทันทีหลังแทนที่" },
        @{ Test = "Wave4_04_WordCountsAndStreaming_DebouncesCountersCachesDoneCountAndThrottlesUi"; AuditId = "#48 / #111"; Scenario = "Debounce นับคำ/ย่อหน้า, แคชจำนวนตอนที่เสร็จ/เลือก/ตำแหน่งอ่าน และ Throttle การสตรีม UI" },
        @{ Test = "Wave4_05_SettingsSaveDebounceAndReloadCompleteness_PreventsUiDiskSpamAndCopiesAllFields"; AuditId = "#52 / #53"; Scenario = "Debounce การเขียน settings.json และ ReloadSettings คัดลอกค่า Reasoning/KeepAlive + แจ้ง MMB ครบ" },
        @{ Test = "Wave4_06_EditorParagraphCombine_PreservesSymmetricEmptySlotsAndAllowsIntentionalClear"; AuditId = "#60"; Scenario = "โหมดย่อหน้าคงตำแหน่งช่องว่างสมมาตรสองฝั่ง, ยอมรับการลบจนว่าง, และอัปเดตเฉพาะฝั่งที่แก้" },
        @{ Test = "Wave4_07_SettingsViewModel_CancelsStaleBackendRefreshUsesFactoryClampsAndBlocksBadApiKey"; AuditId = "#58 / #112"; Scenario = "ยกเลิกดึงโมเดลค้างเมื่อสลับ Backend, Clamp ค่า AI และบล็อกการบันทึกเมื่อ API Key เสีย" },
        @{ Test = "Wave4_08_SettingsWindow_LazyTabTemplatesNumericControlsAndShortcutModifierGuard"; AuditId = "#73 / #119"; Scenario = "สร้าง Visual Tree หน้า Settings เฉพาะแท็บที่เปิด, ใช้ NumericUpDown และกันปุ่มลัดปุ่มเดี่ยว" },
        @{ Test = "Wave4_09_Glossary_BatchesCollectionSingleTxCsvNullSafeAndWindowCleanup"; AuditId = "#59 / #113 / #121"; Scenario = "Glossary Filter แบบ Batch, Upsert CSV 1 Transaction, กันค่า NULL/Enum พัง และถอด Handler เมื่อปิด" },
        @{ Test = "Wave4_10_WebView2_SafeCopyUnlockEventUnsubscribeTempCleanupAndAsyncHtmlParse"; AuditId = "#62 / #63 / #64 / #72"; Scenario = "เอา mousedown/mouseup ออกจากสคริปต์, ถอด Event WebView2, ล้างโฟลเดอร์ชั่วคราว และ Parse HTML ใน Task.Run" },
        @{ Test = "Wave4_11_MainWindow_ScrollSyncSmartAutoScrollTunnelOnlyAndResourceDispose"; AuditId = "#65 / #66 / #67 / #68"; Scenario = "แคช ScrollViewer, Auto-scroll เฉพาะใกล้ขอบล่าง, Pointer Tunnel เดียว และ Dispose Cursor/Timer เมื่อปิด" },
        @{ Test = "Wave4_12_DragDropMmbAndGlossaryPopup_CaptureEdgeScrollCursorRestoreAndFastPath"; AuditId = "#74 / #115 / #116 / #117"; Scenario = "Capture เมาส์ตอนลาก, Edge Auto-Scroll, คืน Cursor เดิม, Glossary Fast-Path และ TextBox Rename แบบ On-Demand" },
        @{ Test = "Wave4_13_StartupFontsAndLifecycle_SingleFontScanNoInterFontAndSafeSplash"; AuditId = "#69 / #70 / #114 / #120"; Scenario = "เปิด Splash ทันที + สแกนฟอนต์รอบเดียว + ตัด Inter Font + ป้องกัน Splash Race และ Dedup ฟอนต์" },
        @{ Test = "Wave4_14_ChapterOpsAndParallelBatch_GuardsBatchDbUndoCleanupAndNullReset"; AuditId = "#104 / #105 / #106 / #107 / #108"; Scenario = "ParallelBatch กัน ID ซ้ำ, ล้าง Editor เมื่อ Deselect, Guard ระหว่างแปล และ Batch DB ลบ/นำเข้า" },
        @{ Test = "Wave4_15_ExportRestoreSafetyAndStoragePickers_TryCatchSanitizeDisposeAndCloseCancel"; AuditId = "#109 / #122"; Scenario = "ทำความสะอาดชื่อไฟล์ส่งออก + จัดการ Error, ยกเลิกงานเว็บเมื่อปิด และใช้ TryGetLocalPath + Dispose Handle" },
        @{ Test = "Wave4_16_LayoutDialogsAndFirstRun_UnifiedHeaderFontBindingLeftClickDragAndUrlValidation"; AuditId = "#118 / #123 / #124"; Scenario = "รวม Grid หัวตาราง/ตัวแก้, ผูกฟอนต์ตรง, เช็กคลิกซ้ายก่อนลาก Dialog และตรวจ URL หน้า FirstRun" }
    )

    $md = New-Object System.Collections.Generic.List[string]
    $nowText = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
    $md.Add("# รายงานผลชุดข้อสอบ Wave 4: ความลื่นไหล UI, Virtualization, Streaming & Leaks ($appVersion)")
    $md.Add("")
    $md.Add("> ออกแบบให้อ่านง่ายเปรียบเทียบ **ก่อนแก้ vs หลังแก้** (อัปเดตล่าสุด: **$nowText**)")
    $md.Add("")
    $md.Add("## 1. สรุปคะแนนชุดข้อสอบ (16 ข้อ)")
    $md.Add("")
    if ($null -ne $beforeSnapshot) {
        $md.Add("| รอบทดสอบ | เวอร์ชัน | สอบผ่าน | สอบไม่ผ่าน | สถานะ |")
        $md.Add("|---|---|---:|---:|---|")
        $md.Add("| **ก่อนแก้ไข (Baseline)** | $($beforeSnapshot.Version) | $($beforeSnapshot.PassedTests) / $($beforeSnapshot.TotalTests) | $($beforeSnapshot.FailedTests) | เก็บผลคอขวด UI & Leaks ก่อนแก้ |")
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
    $md.Add('powershell -ExecutionPolicy Bypass -File scripts/run_wave4_report.ps1 -Mode After')
    $md.Add('```')

    $outPathResolved = if ([System.IO.Path]::IsPathRooted($OutReport)) { $OutReport } else { Join-Path $repoRoot $OutReport }
    $utf8Bom = New-Object System.Text.UTF8Encoding($true)
    [System.IO.File]::WriteAllLines($outPathResolved, $md, $utf8Bom)
    Write-Host "Wave 4 report ($passedTests/$totalTests passed) saved to: $outPathResolved" -ForegroundColor Green
} finally {
    if (Test-Path $tempRoot) {
        Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    Pop-Location
}
