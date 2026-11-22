param(
    [ValidateSet("Before", "After")]
    [string]$Mode = "Before",
    [string]$OutReport = "wave2-test-report.md"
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

    $beforeSnapshotPath = Join-Path $PSScriptRoot "wave2-before.json"
    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("readlator_wave2_" + [System.Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
    $trxPath = Join-Path $tempRoot "wave2.trx"

    Write-Host "[1/2] Building Release ($appVersion)..." -ForegroundColor Cyan
    dotnet build -c Release --no-restore --verbosity quiet
    if ($LASTEXITCODE -ne 0) { throw "Release build failed." }

    Write-Host "[2/2] Running Wave 2 security exam suite ($Mode)..." -ForegroundColor Cyan
    $null = dotnet test -c Release --no-build --blame-hang-timeout 30s --filter "Category=Wave2" --results-directory $tempRoot --logger "trx;LogFileName=wave2.trx" --verbosity minimal
    if (-not (Test-Path $trxPath)) {
        throw "Wave 2 test run did not produce TRX output at $trxPath"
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
        @{ Test = "Wave2_01_IsBlockedUri_BlocksIpv4MappedIpv6TrailingDotUnspecifiedCgnatAndMulticast"; AuditId = "#5a"; Scenario = "บล็อก IP ภายในรูปแบบหลบเลี่ยง ([::ffff:127.0.0.1], localhost., [::], 100.64.0.0/10, Multicast)" },
        @{ Test = "Wave2_02_FetchRawHtml_BlocksHttpRedirectToLocalhostAndPrivateIp"; AuditId = "#5b"; Scenario = "เว็บนอกสั่ง Redirect (302/307) เข้า 127.0.0.1, Metadata หรือ file:// ต้องถูกบล็อกก่อนยิงคำขอ" },
        @{ Test = "Wave2_03_ValidateHostDns_BlocksExternalDomainResolvingToPrivateOrLoopbackIp"; AuditId = "#5c"; Scenario = "โดเมนภายนอกที่ชี้ DNS มาที่ IP ภายในเครื่อง/LAN ต้องถูกตรวจจับและปฏิเสธก่อนเชื่อมต่อ" },
        @{ Test = "Wave2_04_WebView2Sandbox_BlocksPopupsIframesDownloadsPermissionsCrossOriginAndHugeIpc"; AuditId = "#6"; Scenario = "WebView2 บล็อกป๊อปอัป window.open, iframe ภายใน, ดาวน์โหลดไฟล์, สิทธิ์อุปกรณ์, fetch Redirect และ IPC ขนาดยักษ์" },
        @{ Test = "Wave2_05_LocalWifiServer_RequiresSessionTokenSetsCookieAndSecurityHeaders"; AuditId = "#7a"; Scenario = "Wi-Fi Reader ต้องใช้ Session Token (?token= / HttpOnly Cookie) และแนบ Security Header ป้องกันเครื่องในวง LAN" },
        @{ Test = "Wave2_06_LocalWifiServer_EnforcesHeaderLimitsAndTimeoutAgainstDos"; AuditId = "#7b"; Scenario = "Wi-Fi Reader จำกัดขนาด Header, จำกัดจำนวน Connection และตัดไคลเอนต์ที่ยิงค้างเพื่อกันแอปแครช (DoS)" },
        @{ Test = "Wave2_07_ProtectApiKey_DoesNotSilentlyFallbackToPlaintextOnDpapiFailureAndZeroesBuffers"; AuditId = "#40"; Scenario = "หาก Windows DPAPI ล้มเหลวต้องไม่แอบบันทึก API Key เปลือยลงดิสก์ และต้องล้าง Unmanaged Memory ทันที" },
        @{ Test = "Wave2_08_ExtractNextChapterUrl_BlocksCrossDomainHijackingAndNovelDbHandlesSemicolons"; AuditId = "#44 / #90"; Scenario = "ลิงก์ 'ตอนถัดไป' จากเว็บนอกโดเมนห้ามพาดูดหลงเว็บอื่น และพาธไฟล์ DB ที่มี ';' ต้อง Backup/Restore ได้ปกติ" }
    )

    $md = New-Object System.Collections.Generic.List[string]
    $nowText = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
    $md.Add("# รายงานผลชุดข้อสอบ Wave 2: อุดช่องโหว่ความปลอดภัย ($appVersion)")
    $md.Add("")
    $md.Add("> ออกแบบให้อ่านง่ายเปรียบเทียบ **ก่อนแก้ vs หลังแก้** (อัปเดตล่าสุด: **$nowText**)")
    $md.Add("")
    $md.Add("## 1. สรุปคะแนนชุดข้อสอบ (8 ข้อ)")
    $md.Add("")
    if ($null -ne $beforeSnapshot) {
        $md.Add("| รอบทดสอบ | เวอร์ชัน | สอบผ่าน | สอบไม่ผ่าน | สถานะ |")
        $md.Add("|---|---|---:|---:|---|")
        $md.Add("| **ก่อนแก้ไข (Baseline)** | $($beforeSnapshot.Version) | $($beforeSnapshot.PassedTests) / $($beforeSnapshot.TotalTests) | $($beforeSnapshot.FailedTests) | เก็บผลช่องโหว่ก่อนแก้ |")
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
        $md.Add("| ข้อ | รหัส Audit | พฤติกรรมความปลอดภัยที่ทดสอบ | ก่อนแก้ ($($beforeSnapshot.Version)) | หลังแก้ ($appVersion) |")
        $md.Add("|---:|---|---|---|---|")
    } else {
        $md.Add("| ข้อ | รหัส Audit | พฤติกรรมความปลอดภัยที่ทดสอบ | สถานะก่อนแก้ ($appVersion) |")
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
    $md.Add('powershell -ExecutionPolicy Bypass -File scripts/run_wave2_report.ps1 -Mode After')
    $md.Add('```')

    $outPathResolved = if ([System.IO.Path]::IsPathRooted($OutReport)) { $OutReport } else { Join-Path $repoRoot $OutReport }
    $utf8Bom = New-Object System.Text.UTF8Encoding($true)
    [System.IO.File]::WriteAllLines($outPathResolved, $md, $utf8Bom)
    Write-Host "Wave 2 report ($passedTests/$totalTests passed) saved to: $outPathResolved" -ForegroundColor Green
} finally {
    if (Test-Path $tempRoot) {
        Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    Pop-Location
}
