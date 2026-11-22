param(
    [ValidateSet("Before", "After")]
    [string]$Mode = "Before",
    [string]$OutReport = "wave1-test-report.md"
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

    $beforeSnapshotPath = Join-Path $PSScriptRoot "wave1-before.json"
    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("readlator_wave1_" + [System.Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
    $trxPath = Join-Path $tempRoot "wave1.trx"

    Write-Host "[1/2] Building Release ($appVersion)..." -ForegroundColor Cyan
    dotnet build -c Release --no-restore --verbosity quiet
    if ($LASTEXITCODE -ne 0) { throw "Release build failed." }

    Write-Host "[2/2] Running Wave 1 exam suite ($Mode)..." -ForegroundColor Cyan
    $null = dotnet test -c Release --no-build --blame-hang-timeout 30s --filter "Category=Wave1" --results-directory $tempRoot --logger "trx;LogFileName=wave1.trx" --verbosity minimal
    if (-not (Test-Path $trxPath)) {
        throw "Wave 1 test run did not produce TRX output at $trxPath"
    }

    [xml]$trx = Get-Content -Path $trxPath -Raw -Encoding UTF8
    $nsMgr = New-Object System.Xml.XmlNamespaceManager($trx.NameTable)
    $nsMgr.AddNamespace("t", "http://microsoft.com/schemas/VisualStudio/TeamTest/2010")

    $countersNode = $trx.SelectSingleNode("//t:ResultSummary/t:Counters", $nsMgr)
    $totalTests = [int]$countersNode.total
    $passedTests = [int]$countersNode.passed
    $failedTests = [int]$countersNode.failed

    $testOutcomes = @{}
    $testErrors = @{}
    foreach ($node in $trx.SelectNodes("//t:UnitTestResult", $nsMgr)) {
        $tName = [string]$node.testName
        $outcome = [string]$node.outcome
        $testOutcomes[$tName] = $outcome
        $errMsg = $node.SelectSingleNode("t:Output/t:ErrorInfo/t:Message", $nsMgr)
        if ($null -ne $errMsg) {
            $firstLine = ([string]$errMsg.InnerText).Split([char[]]@("`r", "`n"), [System.StringSplitOptions]::RemoveEmptyEntries) | Select-Object -First 1
            $testErrors[$tName] = $firstLine
        }
    }

    $currentSnapshot = [PSCustomObject]@{
        Version = $appVersion
        TotalTests = $totalTests
        PassedTests = $passedTests
        FailedTests = $failedTests
        Outcomes = $testOutcomes
        Errors = $testErrors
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
        @{ Test = "Wave1_01_TwoPassPolishResume_NoDuplicationAndReusesDrafts"; AuditId = "#1"; Scenario = "หยุดแปลกลางโหมดเกลาคำแล้วมากดแปลต่อ เนื้อหาต้องไม่เบิ้ลซ้ำ และใช้ร่างเดิมต่อได้ทันที" },
        @{ Test = "Wave1_02_ParallelSqliteTransactions_UseBeginImmediateWithoutSqliteBusy"; AuditId = "#3"; Scenario = "เปิดแปลหลายตอนพร้อมกันแล้วฐานข้อมูล SQLite ต้องเข้าคิวไม่ชน Error 'database is locked'" },
        @{ Test = "Wave1_03_RestoreFrom_RejectsMissingOrCorruptBackupWithoutWipingLiveDb"; AuditId = "#4"; Scenario = "เผลอกู้ฐานข้อมูลจากไฟล์ว่าง ไฟล์เสีย หรือไฟล์ที่ไม่มีอยู่ นิยายเดิมในเครื่องต้องไม่หาย" },
        @{ Test = "Wave1_04_MainWindowClosing_GuardsDoubleClickWhileFlushingAndHandlesException"; AuditId = "#9"; Scenario = "กดปุ่มปิดโปรแกรมซ้ำรัวๆ ระหว่างกำลังบันทึกค้าง ต้องรอเซฟจบก่อนและไม่แครชถ้าเกิด Error" },
        @{ Test = "Wave1_05_RapidStorySwitch_HandlesDbErrorSafelyAndPreventsCrossStoryMixing"; AuditId = "#10"; Scenario = "สลับเรื่องไวๆ หรือเจอปัญหาตอนโหลดเรื่อง โปรแกรมต้องไม่เด้งปิดและตอนไม่ปนข้ามเรื่อง" },
        @{ Test = "Wave1_06_AutoSaveAndInFlightSaves_TrackedForCloseAndFlushed"; AuditId = "#11"; Scenario = "สลับตอนหรือเข้าโหมดอ่านแล้วปิดแอปทันที ข้อความที่กำลังบันทึกค้างในฉากหลังต้องถูกเซฟครบ" },
        @{ Test = "Wave1_07_TranslationInTaskRun_DoesNotMutateUiChapterOffCallingThread"; AuditId = "#12"; Scenario = "ระหว่างแปลอยู่เบื้องหลัง ตัวแปลต้องไม่อัปเดตวัตถุหน้าจอข้าม Thread จน UI แครช" },
        @{ Test = "Wave1_08_RefreshActiveGlossary_ThreadSafeVersionedAndUpdatesParagraphBadges"; AuditId = "#13"; Scenario = "โหมดเทียบย่อหน้าเมื่อเปลี่ยนตอน คำศัพท์ Glossary ที่โชว์ต้องตรงตอนใหม่ ไม่ค้างของตอนเก่า" },
        @{ Test = "Wave1_09_CancelBackgroundGlossaryAndStopTranslation_NoObjectDisposedException"; AuditId = "#16"; Scenario = "กดหยุดแปลซ้ำๆ ระหว่างสแกนชื่อเฉพาะเบื้องหลังต้องไม่เกิด ObjectDisposedException" },
        @{ Test = "Wave1_10_ChapterTitleEditedDuringTranslation_PersistedToDatabase"; AuditId = "#49"; Scenario = "แก้ชื่อตอนระหว่างที่ AI กำลังแปลอยู่ พอแปลจบชื่อตอนใหม่ต้องถูกบันทึกลงฐานข้อมูลจริง" },
        @{ Test = "Wave1_11_BatchTranslateOtherChapter_FlushesUnsavedEditsOnSelectedChapter"; AuditId = "#50"; Scenario = "พิมพ์แก้ตอนที่ 1 ค้างไว้แล้วสั่งแปลตอนที่ 2 โปรแกรมต้อง Flush เซฟตอนที่ 1 ก่อนไม่ทำข้อมูลหาย" },
        @{ Test = "Wave1_12_PersistInterruptedChapterStatus_SwallowsDbErrorInsideCatchBlock"; AuditId = "#51"; Scenario = "กดหยุดหรือเกิด Error แล้วฐานข้อมูลบันทึกสถานะคืนไม่สำเร็จ โปรแกรมต้องไม่แครชซ้ำใน Catch" },
        @{ Test = "Wave1_13_UndoDeleteChapter_PreservesBufferAcrossStoriesAndResetsIsSelected"; AuditId = "#54"; Scenario = "สลับไปเรื่องอื่นแล้ว Undo ลบตอนของเรื่องเดิมต้องไม่ถูกล้างทิ้ง และกู้กลับมาต้องไม่ค้างติ๊กเลือก" },
        @{ Test = "Wave1_14_RetranslateParagraphAndScanNewTerms_TrackCloseWorkLockChapterAndMarkSaved"; AuditId = "#55"; Scenario = "แปลซ้ำเฉพาะย่อหน้า / สแกนศัพท์ ต้องนับเป็นงานที่ต้องรอก่อนปิดแอป และไม่ขึ้น 'ยังไม่ได้บันทึก' ปลอม" },
        @{ Test = "Wave1_15_GlobalExceptionHandlers_LogToCrashFileWithoutCrashing"; AuditId = "#71"; Scenario = "มีระบบดักจับ Exception ทั้งโปรแกรมและเขียนลงไฟล์ crash.log อย่างปลอดภัย" }
    )

    $md = New-Object System.Collections.Generic.List[string]
    $nowText = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
    $md.Add("# รายงานผลชุดข้อสอบ Wave 1: กันแครช & ข้อมูลหาย ($appVersion)")
    $md.Add("")
    $md.Add("> ออกแบบให้อ่านง่ายเปรียบเทียบ **ก่อนแก้ vs หลังแก้** (อัปเดตล่าสุด: **$nowText**)")
    $md.Add("")
    $md.Add("## 1. สรุปคะแนนชุดข้อสอบ (15 ข้อ)")
    $md.Add("")
    if ($null -ne $beforeSnapshot) {
        $md.Add("| รอบทดสอบ | เวอร์ชัน | สอบผ่าน | สอบไม่ผ่าน | สถานะ |")
        $md.Add("|---|---|---:|---:|---|")
        $md.Add("| **ก่อนแก้ไข (Baseline)** | $($beforeSnapshot.Version) | $($beforeSnapshot.PassedTests) / $($beforeSnapshot.TotalTests) | $($beforeSnapshot.FailedTests) | เก็บผลจุดพังก่อนแก้ |")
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
        $md.Add("| ข้อ | รหัส Audit | พฤติกรรมที่ทดสอบ | ก่อนแก้ ($($beforeSnapshot.Version)) | หลังแก้ ($appVersion) |")
        $md.Add("|---:|---|---|---|---|")
    } else {
        $md.Add("| ข้อ | รหัส Audit | พฤติกรรมที่ทดสอบ | สถานะก่อนแก้ ($appVersion) |")
        $md.Add("|---:|---|---|---|")
    }

    $i = 1
    foreach ($row in $examRows) {
        $afterKey = $testOutcomes.Keys | Where-Object { $_ -like "*$($row.Test)" } | Select-Object -First 1
        $afterOut = if ($afterKey) { [string]$testOutcomes[$afterKey] } else { "Unknown" }
        $afterBadge = Format-Badge $afterOut

        if ($null -ne $beforeSnapshot) {
            $bProp = $beforeSnapshot.Outcomes.PSObject.Properties | Where-Object { $_.Name -like "*$($row.Test)" } | Select-Object -First 1
            $bOut = if ($bProp) { [string]$bProp.Value } else { "Unknown" }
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
    $md.Add('powershell -ExecutionPolicy Bypass -File scripts/run_wave1_report.ps1 -Mode After')
    $md.Add('```')

    $outPathResolved = if ([System.IO.Path]::IsPathRooted($OutReport)) { $OutReport } else { Join-Path $repoRoot $OutReport }
    $utf8Bom = New-Object System.Text.UTF8Encoding($true)
    [System.IO.File]::WriteAllLines($outPathResolved, $md, $utf8Bom)
    Write-Host "Wave 1 report ($passedTests/$totalTests passed) saved to: $outPathResolved" -ForegroundColor Green
} finally {
    if (Test-Path $tempRoot) {
        Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    Pop-Location
}
