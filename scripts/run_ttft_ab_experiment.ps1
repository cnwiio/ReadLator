param(
    [string]$BaseUrl = "http://127.0.0.1:1234/v1",
    [string]$Model = "google/gemma-4-e4b",
    [string]$OutFile = "ttft-ab-experiment.md"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot

Add-Type -AssemblyName System.Net.Http
$handler = New-Object System.Net.Http.HttpClientHandler
$http = New-Object System.Net.Http.HttpClient($handler)
$http.Timeout = [TimeSpan]::FromSeconds(120)

function New-FullSystemPrompt([string]$sourceLang, [string]$targetLang) {
    return @"
คุณคือนักแปลนิยายมืออาชีพ แปลจาก $sourceLang เป็น $targetLang

หลักการแปลนิยายคุณภาพสูง:
1. แปลให้ครบถ้วนทุกประโยค ไม่ตัดทอน ไม่สรุป และไม่แต่งเนื้อหาเพิ่มเอง
2. รักษาโครงสร้างย่อหน้าและบทสนทนาให้ตรงกับต้นฉบับ
3. ภาษาไทยต้องลื่นไหลเป็นธรรมชาติแบบวรรณกรรม ไม่แปลตรงตัวทื่อๆ (Anti-Translationese):
   - หลีกเลี่ยง Passive Voice แข็งๆ เช่น 'ถูกทำให้...' หรือ 'ได้รับการ...' ให้ปรับเป็นประโยคที่คนไทยพูดจริง
   - ละประธานที่ซ้ำซ้อนในย่อหน้าเดียวกัน (ไม่จำเป็นต้องใส่ 'เขา' ทุกประโยคเหมือนภาษาอังกฤษ)
   - ปรับสำนวนบทสนทนาให้มีชีวิตชีวาตามบุคลิกและอารมณ์ของตัวละคร
4. รักษามุมมองการเล่า (Point of View - POV) ให้เคร่งครัดและต่อเนื่องตลอดทั้งเรื่อง:
   - หากเนื้อเรื่องเล่าแบบบุรุษที่ 1 (ตัวเอกเล่าเหตุการณ์ผ่านสายตา/ความคิดตัวเอง เช่น I walked...) ให้ใช้สรรพนามและน้ำเสียงของตัวเอกเสมอ ห้ามหลุดไปเล่าแบบบุคคลที่สาม
   - หากเล่าแบบบุรุษที่ 3 (ผู้บรรยายบุคคลภายนอก เช่น He/She walked...) ให้คุมระยะห่างและสรรพนามให้ถูกต้อง
5. ใช้คำศัพท์ตาม glossary อย่างเคร่งครัด
6. ตอบเฉพาะคำแปลเท่านั้น ห้ามใส่คำเกริ่น สรุป หรือคำอธิบายใดๆ ทั้งสิ้น
คำแนะนำสไตล์และโทนเรื่อง: น้ำเสียงเป็นกันเอง ใช้ ฉัน/เธอ กับตัวเอก
"@
}

function New-CompactSystemPrompt([string]$sourceLang, [string]$targetLang) {
    return @"
นักแปลนิยายมืออาชีพ ($sourceLang -> $targetLang):
- แปลครบทุกประโยค คงย่อหน้า บทสนทนา และมุมมองตัวละคร (POV) ตามต้นฉบับ
- ใช้ภาษาไทยสละสลวยแบบนิยาย ไม่แปลตรงตัวทื่อๆ เลี่ยง Passive Voice และละประธานซ้ำ
- ยึดคำศัพท์ Glossary อย่างเคร่งครัด ตอบเฉพาะคำแปลเท่านั้น ห้ามมีคำเกริ่นหรือหมายเหตุ
โทนเรื่อง: น้ำเสียงเป็นกันเอง ใช้ ฉัน/เธอ กับตัวเอก
"@
}

function Format-MdCell([string]$text) {
    if ([string]::IsNullOrWhiteSpace($text)) { return "*(ไม่มีผลลัพธ์)*" }
    return $text.Replace("`r`n", "`n").Replace("`r", "`n").Trim().Replace("|", "\|").Replace("`n`n", "<br><br>").Replace("`n", "<br>")
}

function Invoke-StreamExperiment(
    [string]$url,
    [string]$targetModel,
    [string]$sysPrompt,
    [string]$userPrompt,
    [string]$reasoningEffort
) {
    $payloadObj = @{
        model       = $targetModel
        messages    = @(
            @{ role = "system"; content = $sysPrompt },
            @{ role = "user"; content = $userPrompt }
        )
        temperature = 0.3
        seed        = 42
        stream      = $true
    }
    if (-not [string]::IsNullOrWhiteSpace($reasoningEffort)) {
        $payloadObj["reasoning_effort"] = $reasoningEffort
    }

    $json = $payloadObj | ConvertTo-Json -Depth 6 -Compress
    $req = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Post, "$($url.TrimEnd('/'))/chat/completions")
    $req.Content = New-Object System.Net.Http.StringContent($json, [System.Text.Encoding]::UTF8, "application/json")

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $resp = $http.SendAsync($req, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
    if (-not $resp.IsSuccessStatusCode) {
        $err = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $sw.Stop()
        return [PSCustomObject]@{
            Ok             = $false
            Error          = "HTTP $([int]$resp.StatusCode): $err"
            FirstSseMs     = 0.0
            TtftMs         = 0.0
            TotalMs        = [Math]::Round($sw.Elapsed.TotalMilliseconds, 1)
            ReasonChunks   = 0
            ContentChunks  = 0
            CharsPerSec    = 0.0
            TranslatedText = ""
        }
    }

    $firstSseMs = $null
    $ttftMs = $null
    $reasonChunks = 0
    $contentChunks = 0
    $contentSb = New-Object System.Text.StringBuilder

    $stream = $resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
    $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8)
    try {
        while ($null -ne ($line = $reader.ReadLine())) {
            if (-not $line.StartsWith("data:", [StringComparison]::OrdinalIgnoreCase)) { continue }
            $dataStr = $line.Substring(5).Trim()
            if ($dataStr -eq "[DONE]") { break }
            if ($null -eq $firstSseMs) {
                $firstSseMs = [Math]::Round($sw.Elapsed.TotalMilliseconds, 1)
            }

            try {
                $chunkObj = $dataStr | ConvertFrom-Json
            } catch {
                continue
            }

            if ($null -eq $chunkObj.choices -or $chunkObj.choices.Count -eq 0) { continue }
            $delta = $chunkObj.choices[0].delta
            if ($null -eq $delta) { continue }

            $rProp = $delta.PSObject.Properties["reasoning_content"]
            if ($null -eq $rProp) { $rProp = $delta.PSObject.Properties["reasoning"] }
            if ($null -ne $rProp -and -not [string]::IsNullOrEmpty([string]$rProp.Value)) {
                $reasonChunks++
            }

            $cProp = $delta.PSObject.Properties["content"]
            if ($null -ne $cProp -and -not [string]::IsNullOrEmpty([string]$cProp.Value)) {
                if ($null -eq $ttftMs) {
                    $ttftMs = [Math]::Round($sw.Elapsed.TotalMilliseconds, 1)
                }
                $contentChunks++
                $null = $contentSb.Append([string]$cProp.Value)
            }
        }
        while ($null -ne $reader.ReadLine()) {}
    } finally {
        $reader.Dispose()
        $resp.Dispose()
        $sw.Stop()
    }

    $totalMs = [Math]::Max(1.0, [Math]::Round($sw.Elapsed.TotalMilliseconds, 1))
    $translated = $contentSb.ToString().Trim()
    if ($null -eq $ttftMs) { $ttftMs = $totalMs }
    if ($null -eq $firstSseMs) { $firstSseMs = $totalMs }

    return [PSCustomObject]@{
        Ok             = $true
        Error          = ""
        FirstSseMs     = $firstSseMs
        TtftMs         = $ttftMs
        TotalMs        = $totalMs
        ReasonChunks   = $reasonChunks
        ContentChunks  = $contentChunks
        CharsPerSec    = [Math]::Round($translated.Length / ($totalMs / 1000.0), 1)
        TranslatedText = $translated
    }
}

$cnSampleRaw = @'
夜色沉沉，林凡独自站在青云峰顶，望着远方翻涌的云海。他握紧手中的长剑，低声说道：“无论前路多么凶险，我绝不会退缩。”

一阵寒风吹过，山脚下突然亮起数道赤红的灵光。他眼神一凛，身形如电般掠向黑暗深处。
'@
$cnSampleText = $cnSampleRaw.Trim()

$samples = @(
    @{
        Index      = 1
        Title      = "สไตล์ที่ 1: นิยายอังกฤษแฟนตาซี + บทสนทนา + Glossary"
        SourceLang = "English"
        TargetLang = "Thai"
        Original   = "Mr. Vance stepped onto the marble balcony overlooking Valoria as twilight bled across the sky. ""Are you certain Dr. Lin decrypted the ancient seal?"" he asked, resting a gloved hand on the railing.`n`n""Completely certain,"" Aria replied softly. ""She warned us that once the Crimson Gate opens, no ordinary blade will stop what comes through."""
        UserPrompt = @"
### คำศัพท์เฉพาะที่ต้องใช้ตามนี้ (Glossary - ห้ามแปลผิดเพี้ยน):
- Vance => แวนซ์
- Valoria => วาโลเรีย

### มุมมองการเล่าเรื่อง:
มุมมองการเล่าของส่วนนี้: บุรุษที่ 3 (ผู้บรรยายเล่าเหตุการณ์บุคคลที่สาม คุมสรรพนามและชื่อตัวละครให้สม่ำเสมอ)

### ข้อความที่ต้องแปล:
Mr. Vance stepped onto the marble balcony overlooking Valoria as twilight bled across the sky. "Are you certain Dr. Lin decrypted the ancient seal?" he asked, resting a gloved hand on the railing.

"Completely certain," Aria replied softly. "She warned us that once the Crimson Gate opens, no ordinary blade will stop what comes through."
"@
    },
    @{
        Index      = 2
        Title      = "สไตล์ที่ 2: นิยายขึ้นบรรทัดใหม่แบบ \n เดี่ยว"
        SourceLang = "English"
        TargetLang = "Thai"
        Original   = "Rain hammered against the wooden shutters of the old inn.`n""Keep your voice down,"" Kael whispered from the shadows.`nFootsteps echoed up the narrow staircase, slow and deliberate.`nHe drew his short sword, waiting for the door latch to click."
        UserPrompt = @"
### ข้อความที่ต้องแปล:
Rain hammered against the wooden shutters of the old inn.
"Keep your voice down," Kael whispered from the shadows.
Footsteps echoed up the narrow staircase, slow and deliberate.
He drew his short sword, waiting for the door latch to click.
"@
    },
    @{
        Index      = 3
        Title      = "สไตล์ที่ 3: นิยายภาษาจีน (CJK -> ไทย)"
        SourceLang = "Chinese"
        TargetLang = "Thai"
        Original   = $cnSampleText
        UserPrompt = "### ข้อความที่ต้องแปล:`n$cnSampleText"
    }
)

$variants = @(
    @{ Key = "A"; Name = "A: ปัจจุบัน (Prompt เต็ม + เปิด Thinking)"; PromptMode = "Full"; Effort = "" },
    @{ Key = "B"; Name = "B: Prompt เต็ม + ปิด Thinking (reasoning_effort=none)"; PromptMode = "Full"; Effort = "none" },
    @{ Key = "C"; Name = "C: Prompt กระชับ + ปิด Thinking (reasoning_effort=none)"; PromptMode = "Compact"; Effort = "none" }
)

# Warm up connection & model KV cache once before timed measurements
Write-Host "Warming connection to $BaseUrl ($Model)..." -ForegroundColor DarkGray
$null = $http.GetAsync("$($BaseUrl.TrimEnd('/'))/models").GetAwaiter().GetResult()

$results = New-Object System.Collections.Generic.List[object]
foreach ($s in $samples) {
    foreach ($v in $variants) {
        $sys = if ($v.PromptMode -eq "Full") {
            New-FullSystemPrompt $s.SourceLang $s.TargetLang
        } else {
            New-CompactSystemPrompt $s.SourceLang $s.TargetLang
        }
        Write-Host ("Running Sample {0} [{1}]..." -f $s.Index, $v.Key) -ForegroundColor Cyan
        $res = Invoke-StreamExperiment $BaseUrl $Model $sys $s.UserPrompt $v.Effort
        Write-Host ("  -> FirstSSE={0}ms | TTFT={1}ms | Total={2}ms | Reason={3} | Content={4}" -f $res.FirstSseMs, $res.TtftMs, $res.TotalMs, $res.ReasonChunks, $res.ContentChunks)
        $results.Add([PSCustomObject]@{
            SampleIndex = $s.Index
            VariantKey  = $v.Key
            VariantName = $v.Name
            Result      = $res
        })
    }
}

$http.Dispose()

$md = New-Object System.Collections.Generic.List[string]
$nowStr = Get-Date -Format "yyyy-MM-dd HH:mm:ss"

$md.Add("# รายงานผลการทดลอง A/B ลดเวลาเริ่มแปล (TTFT) & เทียบสำนวนคำแปล")
$md.Add("")
$md.Add("> ทดสอบจริงกับ **LM Studio** (``$Model`` | ``Temperature = 0.3`` | ``Seed = 42``) เมื่อ **$nowStr**")
$md.Add("")
$md.Add("## 1. สรุปความเร็วเฉลี่ยเทียบกัน 3 รูปแบบ (จากตัวอย่างทั้ง 3 สไตล์)")
$md.Add("")
$md.Add("| รูปแบบที่ทดสอบ | สัญญาณแรกจาก AI (`FirstSSE`) | คำแปลแรกขึ้นจอ (`TTFT`) | เวลาแปลจบตอนเฉลี่ย | ความเร็วตัวอักษร | โทเค็นคิดซ่อนเฉลี่ย (`Reason`) |")
$md.Add("|---|---|---|---|---|---|")

$avgTtftA = ($results | Where-Object { $_.VariantKey -eq "A" } | ForEach-Object { $_.Result.TtftMs } | Measure-Object -Average).Average

foreach ($v in $variants) {
    $vRows = $results | Where-Object { $_.VariantKey -eq $v.Key }
    $avgSse = [Math]::Round(($vRows | ForEach-Object { $_.Result.FirstSseMs } | Measure-Object -Average).Average, 1)
    $avgTtft = [Math]::Round(($vRows | ForEach-Object { $_.Result.TtftMs } | Measure-Object -Average).Average, 1)
    $avgTot = [Math]::Round(($vRows | ForEach-Object { $_.Result.TotalMs } | Measure-Object -Average).Average, 1)
    $avgCps = [Math]::Round(($vRows | ForEach-Object { $_.Result.CharsPerSec } | Measure-Object -Average).Average, 1)
    $avgRea = [Math]::Round(($vRows | ForEach-Object { $_.Result.ReasonChunks } | Measure-Object -Average).Average, 0)

    $ttftSec = [Math]::Round($avgTtft / 1000.0, 2)
    $totSec = [Math]::Round($avgTot / 1000.0, 2)
    $speedupNote = ""
    if ($v.Key -ne "A" -and $avgTtft -gt 0) {
        $mult = [Math]::Round($avgTtftA / $avgTtft, 1)
        $speedupNote = " **(เร็วขึ้น ${mult}x)**"
    }

    $md.Add("| **$($v.Name)** | $avgSse ms | **$avgTtft ms ($ttftSec วิ)**$speedupNote | $avgTot ms ($totSec วิ) | $avgCps ตัว/วิ | $avgRea ชิ้น |")
}

$md.Add("")
$md.Add("## 2. เปรียบเทียบคำแปลจริงแบบ Side-by-Side (ตัดสินคุณภาพสำนวน)")
$md.Add("")

foreach ($s in $samples) {
    $rA = ($results | Where-Object { $_.SampleIndex -eq $s.Index -and $_.VariantKey -eq "A" }).Result
    $rB = ($results | Where-Object { $_.SampleIndex -eq $s.Index -and $_.VariantKey -eq "B" }).Result
    $rC = ($results | Where-Object { $_.SampleIndex -eq $s.Index -and $_.VariantKey -eq "C" }).Result

    $md.Add("### $($s.Title)")
    $md.Add("")
    $md.Add("- **A (ปัจจุบัน + Thinking เปิด):** TTFT ``$([Math]::Round($rA.TtftMs/1000, 2)) วิ`` · จบตอน ``$([Math]::Round($rA.TotalMs/1000, 2)) วิ`` (คิดซ่อน ``$($rA.ReasonChunks)`` ชิ้น)")
    $md.Add("- **B (Prompt เต็ม + ปิด Thinking):** TTFT ``$([Math]::Round($rB.TtftMs/1000, 2)) วิ`` · จบตอน ``$([Math]::Round($rB.TotalMs/1000, 2)) วิ``")
    $md.Add("- **C (Prompt กระชับ + ปิด Thinking):** TTFT ``$([Math]::Round($rC.TtftMs/1000, 2)) วิ`` · จบตอน ``$([Math]::Round($rC.TotalMs/1000, 2)) วิ``")
    $md.Add("")
    $md.Add("| ต้นฉบับ | A: ปัจจุบัน (Thinking เปิด) | B: Prompt เต็ม + ปิด Thinking | C: Prompt กระชับ + ปิด Thinking |")
    $md.Add("|---|---|---|---|")
    $md.Add("| $(Format-MdCell $s.Original) | $(Format-MdCell $rA.TranslatedText) | $(Format-MdCell $rB.TranslatedText) | $(Format-MdCell $rC.TranslatedText) |")
    $md.Add("")
}

$md.Add("## 3. แผนการปรับปรุง TTFT สำหรับ v7.18 (รอคุณเลือกและยืนยัน)")
$md.Add("")
$md.Add("1. **เพิ่มตัวเลือก ระดับการคิดของ AI (Reasoning Effort) ใน Settings:** ตั้งเริ่มต้นเป็น ``ปิดการคิดซ่อน (เร็วที่สุด / none)`` พร้อมเลือก ``Auto (ตามโมเดล)`` / ``Low`` / ``Medium`` ได้, ส่ง ``think: false`` ให้ Ollama และมีระบบถอดพารามิเตอร์อัตโนมัติถ้าเจอ HTTP 400 กับ API/Proxy ที่ไม่รองรับ")
$md.Add("2. **แสดงสถานะ ``AI กำลังคิดวิเคราะห์...`` ระหว่างรอ (กรณีเปิด Auto/Low):** อัปเดตแถบสถานะทันทีที่รับ ``reasoning_content`` (ภายใน ~0.3 วิ) ให้ผู้ใช้รู้ว่า AI ทำงานอยู่ ไม่ได้ค้าง")
$md.Add("3. **โหลดข้อมูล DB แบบขนาน + อุ่นการเชื่อมต่อ/โมเดลล่วงหน้า (Pre-warm KV Cache & Connection):** โหลดคำแปลตอนก่อนหน้า + Glossary + Chunks พร้อมกันด้วย ``Task.WhenAll`` และส่ง keep-alive / อุ่นเครื่องตั้งแต่เปิดแอปหรือสลับเรื่อง")
$md.Add("4. **เลือกใช้ Prompt เต็ม (แบบ B) หรือ Prompt กระชับ (แบบ C):** ขึ้นอยู่กับผลเปรียบเทียบในตารางด้านบนที่คุณชอบมากกว่าครับ")

$outPathResolved = Join-Path $repoRoot $OutFile
$utf8Bom = New-Object System.Text.UTF8Encoding($true)
[System.IO.File]::WriteAllLines($outPathResolved, $md, $utf8Bom)
Write-Host "Saved A/B experiment report to: $outPathResolved" -ForegroundColor Green
