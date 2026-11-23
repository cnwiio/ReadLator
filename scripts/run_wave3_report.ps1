param(
    [ValidateSet("Before", "After")]
    [string]$Mode = "Before",
    [string]$OutReport = "wave3-test-report.md"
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

    $beforeSnapshotPath = Join-Path $PSScriptRoot "wave3-before.json"
    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("readlator_wave3_" + [System.Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
    $trxPath = Join-Path $tempRoot "wave3.trx"

    Write-Host "[1/2] Building Release ($appVersion)..." -ForegroundColor Cyan
    dotnet build -c Release --no-restore --verbosity quiet
    if ($LASTEXITCODE -ne 0) { throw "Release build failed." }

    Write-Host "[2/2] Running Wave 3 scalability exam suite ($Mode)..." -ForegroundColor Cyan
    $null = dotnet test -c Release --no-build --blame-hang-timeout 30s --filter "Category=Wave3" --results-directory $tempRoot --logger "trx;LogFileName=wave3.trx" --verbosity minimal
    if (-not (Test-Path $trxPath)) {
        throw "Wave 3 test run did not produce TRX output at $trxPath"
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
        @{ Test = "Wave3_01_Fts5ExternalContent_EliminatesDuplicateStorageAndFullTableScanOnDelete"; AuditId = "#2"; Scenario = "FTS5 ใช้ External Content (content='Chapters') ไม่เก็บข้อความซ้ำ 2 เท่าและลบตาม rowid O(log N)" },
        @{ Test = "Wave3_02_Initialize_WrapsDdlInTransactionAndRepairsFtsDrift"; AuditId = "#103"; Scenario = "Initialize ห่อ DDL/Trigger ใน Transaction และซ่อม FTS Drift อัตโนมัติแม้ตาราง FTS ไม่ว่าง" },
        @{ Test = "Wave3_03_CreateConnection_EnforcesSynchronousNormalPerConnection"; AuditId = "#38"; Scenario = "ตั้งค่า PRAGMA synchronous = NORMAL ให้ทุก SQLite Connection เพื่อลด fsync หนัก" },
        @{ Test = "Wave3_04_SearchFtsAsync_FixesEmptyQuotesWildcardsCaseSnippetAndSkipsLikeForLatin"; AuditId = "#37"; Scenario = "SearchFtsAsync กันคำค้นว่างจาก quote, escape %/_, Snippet แบบ case-insensitive และข้าม LIKE สำหรับอังกฤษ" },
        @{ Test = "Wave3_05_LazyChapterLoading_LoadsMetadataOnlyAndHydratesOnDemandWithoutDataLoss"; AuditId = "#36"; Scenario = "โหลดรายการตอนเฉพาะ Metadata เข้า RAM (ประหยัดแรม 500–2,000 ตอน) และโหลดเนื้อหาจริงเมื่อคลิกเปิดตอน" },
        @{ Test = "Wave3_06_RefreshFilteredChapters_BatchesEventsDebouncesSearchAndPreservesSelection"; AuditId = "#47"; Scenario = "กรองตอนด้วย Batch Reset ไม่ล้าง Caret/Selection และ Debounce การพิมพ์ค้นหา 150ms" },
        @{ Test = "Wave3_07_LoadInitialDataAsync_CatchesDbErrorsAndBatchesCollectionNotifications"; AuditId = "#110"; Scenario = "LoadInitialDataAsync จับ Error ตอนเปิด DB ไม่ให้แอปแครช และ Batch เติมรายการตอนในครั้งเดียว" },
        @{ Test = "Wave3_08_ImportWebChapter_UsesMaxOrdinalQuerySingleSyncAndIncrementalFilter"; AuditId = "#61"; Scenario = "นำเข้าเว็บใช้ Query MAX(Ordinal) สำหรับเรื่องอื่น, ไม่ทริกเกอร์ Save ซ้ำ และเพิ่มใน Filter แบบไม่ต้อง Reset" },
        @{ Test = "Wave3_09_BackupReleasesFileLockAndRepositoryRunsOffCallingThread"; AuditId = "#89 / #91"; Scenario = "Backup ปลด Lock ไฟล์ทันที (Pooling=false) และงาน SQLite วิ่งพ้น UI/Calling Thread ไม่ค้างเมื่อ DB Lock" },
        @{ Test = "Wave3_10_SyncParagraphTargetsExactChunkAndSaveChunksReplaceAreLinear"; AuditId = "#93 / #94"; Scenario = 'แก้ย่อหน้าซ้ำลงถูก Chunk ตามตำแหน่ง, SaveChunks เป็น O(M) และ Replace รองรับ `$1` กับ Ordinal' }
    )

    $md = New-Object System.Collections.Generic.List[string]
    $nowText = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
    $md.Add("# รายงานผลชุดข้อสอบ Wave 3: ความเร็ว SQLite & นิยาย 500–2,000 ตอน ($appVersion)")
    $md.Add("")
    $md.Add("> ออกแบบให้อ่านง่ายเปรียบเทียบ **ก่อนแก้ vs หลังแก้** (อัปเดตล่าสุด: **$nowText**)")
    $md.Add("")
    $md.Add("## 1. สรุปคะแนนชุดข้อสอบ (10 ข้อ)")
    $md.Add("")
    if ($null -ne $beforeSnapshot) {
        $md.Add("| รอบทดสอบ | เวอร์ชัน | สอบผ่าน | สอบไม่ผ่าน | สถานะ |")
        $md.Add("|---|---|---:|---:|---|")
        $md.Add("| **ก่อนแก้ไข (Baseline)** | $($beforeSnapshot.Version) | $($beforeSnapshot.PassedTests) / $($beforeSnapshot.TotalTests) | $($beforeSnapshot.FailedTests) | เก็บผลคอขวดก่อนแก้ |")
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
        $md.Add("| ข้อ | รหัส Audit | ประสิทธิภาพและความถูกต้องที่ทดสอบ | ก่อนแก้ ($($beforeSnapshot.Version)) | หลังแก้ ($appVersion) |")
        $md.Add("|---:|---|---|---|---|")
    } else {
        $md.Add("| ข้อ | รหัส Audit | ประสิทธิภาพและความถูกต้องที่ทดสอบ | สถานะก่อนแก้ ($appVersion) |")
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
    $md.Add('powershell -ExecutionPolicy Bypass -File scripts/run_wave3_report.ps1 -Mode After')
    $md.Add('```')

    $outPathResolved = if ([System.IO.Path]::IsPathRooted($OutReport)) { $OutReport } else { Join-Path $repoRoot $OutReport }
    $utf8Bom = New-Object System.Text.UTF8Encoding($true)
    [System.IO.File]::WriteAllLines($outPathResolved, $md, $utf8Bom)
    Write-Host "Wave 3 report ($passedTests/$totalTests passed) saved to: $outPathResolved" -ForegroundColor Green
} finally {
    if (Test-Path $tempRoot) {
        Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    Pop-Location
}
