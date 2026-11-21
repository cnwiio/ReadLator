param(
    [string]$OutFile = ""
)

$ErrorActionPreference = "Continue"
$settingsPath = Join-Path $env:APPDATA "NovelTranslator\settings.json"
$lines = New-Object System.Collections.Generic.List[string]

$lines.Add("### Live AI Backend Benchmark")
$lines.Add("- Timestamp: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')")

if (-not (Test-Path $settingsPath)) {
    $lines.Add("- Status: `SKIPPED` (ไม่พบไฟล์ settings.json)")
    $output = $lines -join "`r`n"
    Write-Output $output
    if ($OutFile) { Set-Content -Path $OutFile -Value $output -Encoding UTF8 }
    exit 0
}

$settings = Get-Content $settingsPath -Raw | ConvertFrom-Json
$rawBase = [string]$settings.BaseUrl
$baseTrim = $rawBase.Trim().TrimEnd('/')
$redactedBase = $baseTrim
[Uri]$parsedUri = $null
if ([Uri]::TryCreate($baseTrim, [UriKind]::Absolute, [ref]$parsedUri)) {
    $redactedBase = "$($parsedUri.Scheme)://$($parsedUri.Authority)$($parsedUri.AbsolutePath)".TrimEnd('/')
}

$model = ([string]$settings.ModelName).Trim()
$backend = [string]$settings.Backend
$hasKey = -not [string]::IsNullOrWhiteSpace([string]$settings.ApiKey)

$lines.Add('- Backend: `' + $backend + '`')
$lines.Add('- Endpoint Base (redacted): `' + $redactedBase + '`')
$lines.Add('- Model: `' + $(if ($model) { $model } else { '(empty)' }) + '`')
$lines.Add('- ApiKey Configured: `' + $hasKey + '` (value redacted)')
$lines.Add('- MaxChunkWords: `' + $settings.MaxChunkWords + '` | MaxParallelChapters: `' + $settings.MaxParallelChapters + '` | Polish: `' + $settings.EnablePolishMode + '` | AutoGlossary: `' + $settings.EnableAutoGlossaryScan + '`')

if ([string]::IsNullOrWhiteSpace($baseTrim)) {
    $lines.Add('- Result: `SKIPPED` (BaseUrl ว่าง)')
    $output = $lines -join "`r`n"
    Write-Output $output
    if ($OutFile) { Set-Content -Path $OutFile -Value $output -Encoding UTF8 }
    exit 0
}

function Resolve-Endpoint([string]$root, [string]$suffix) {
    $r = $root.Trim().TrimEnd('/')
    if ($r -match '/chat/completions$') {
        $r = $r.Substring(0, $r.Length - '/chat/completions'.Length)
    }
    if ($r -match '(?i)/(v\d+(beta\d*)?|openai)(/openai|/v\d+)?$') {
        return "$r$suffix"
    }
    return "$r/v1$suffix"
}

$modelsUrl = Resolve-Endpoint $baseTrim "/models"
$chatUrl = Resolve-Endpoint $baseTrim "/chat/completions"

Add-Type -AssemblyName System.Net.Http
$handler = New-Object System.Net.Http.HttpClientHandler
$http = New-Object System.Net.Http.HttpClient($handler)
$http.Timeout = [TimeSpan]::FromSeconds(30)

$apiKey = [string]$settings.ApiKey
if (-not [string]::IsNullOrWhiteSpace($apiKey)) {
    $cleanKey = ($apiKey -replace '^(?i)Bearer\s+', '').Trim()
    $http.DefaultRequestHeaders.Authorization = New-Object System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", $cleanKey)
}

function Invoke-TimedGet([string]$url) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        $resp = $http.GetAsync($url).GetAwaiter().GetResult()
        $null = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $sw.Stop()
        return [PSCustomObject]@{ Ok = $resp.IsSuccessStatusCode; Status = [int]$resp.StatusCode; Ms = [math]::Round($sw.Elapsed.TotalMilliseconds, 1); Err = "" }
    } catch {
        $sw.Stop()
        return [PSCustomObject]@{ Ok = $false; Status = 0; Ms = [math]::Round($sw.Elapsed.TotalMilliseconds, 1); Err = $_.Exception.GetBaseException().Message }
    }
}

function Invoke-ChatProbe([string]$url, [string]$targetModel, [string]$text) {
    $payloadObj = @{
        model = $targetModel
        messages = @(
            @{ role = "system"; content = "Translate English to Thai. Output only the translation." },
            @{ role = "user"; content = $text }
        )
        stream = $true
        max_tokens = 64
    }
    $json = $payloadObj | ConvertTo-Json -Depth 4 -Compress
    $req = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Post, $url)
    $req.Content = New-Object System.Net.Http.StringContent($json, [System.Text.Encoding]::UTF8, "application/json")
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $ttftMs = $null
    try {
        $resp = $http.SendAsync($req, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
        $status = [int]$resp.StatusCode
        if (-not $resp.IsSuccessStatusCode) {
            $errBody = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            $sw.Stop()
            return [PSCustomObject]@{ Ok = $false; Status = $status; TtftMs = 0; TotalMs = [math]::Round($sw.Elapsed.TotalMilliseconds, 1); Err = $errBody.Substring(0, [Math]::Min(160, $errBody.Length)) }
        }
        $stream = $resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
        $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8)
        while ($null -ne ($line = $reader.ReadLine())) {
            if ($null -eq $ttftMs -and $line.StartsWith("data:", [StringComparison]::OrdinalIgnoreCase)) {
                $ttftMs = [math]::Round($sw.Elapsed.TotalMilliseconds, 1)
            }
            if ($line -match '^\s*data:\s*\[DONE\]') { break }
        }
        while ($null -ne $reader.ReadLine()) {}
        $reader.Dispose()
        $resp.Dispose()
        $sw.Stop()
        return [PSCustomObject]@{ Ok = $true; Status = $status; TtftMs = $(if ($null -ne $ttftMs) { $ttftMs } else { [math]::Round($sw.Elapsed.TotalMilliseconds, 1) }); TotalMs = [math]::Round($sw.Elapsed.TotalMilliseconds, 1); Err = "" }
    } catch {
        $sw.Stop()
        return [PSCustomObject]@{ Ok = $false; Status = 0; TtftMs = 0; TotalMs = [math]::Round($sw.Elapsed.TotalMilliseconds, 1); Err = $_.Exception.GetBaseException().Message }
    }
}

$m1 = Invoke-TimedGet $modelsUrl
$m2 = Invoke-TimedGet $modelsUrl
$m1Err = if ($m1.Err) { " ($($m1.Err))" } else { "" }
$m2Err = if ($m2.Err) { " ($($m2.Err))" } else { "" }
$lines.Add('- `GET /models` #1 (cold): status=' + $m1.Status + ', time=' + $m1.Ms + ' ms' + $m1Err)
$lines.Add('- `GET /models` #2 (warm keep-alive): status=' + $m2.Status + ', time=' + $m2.Ms + ' ms' + $m2Err)

if (-not [string]::IsNullOrWhiteSpace($model) -and ($m1.Ok -or $m2.Ok)) {
    $c1 = Invoke-ChatProbe $chatUrl $model "Hello world."
    $c2 = Invoke-ChatProbe $chatUrl $model "Good night."
    $c1Err = if ($c1.Err) { " ($($c1.Err))" } else { "" }
    $c2Err = if ($c2.Err) { " ($($c2.Err))" } else { "" }
    $lines.Add('- Chat Probe #1 (`"Hello world."`): status=' + $c1.Status + ', TTFT=' + $c1.TtftMs + ' ms, total=' + $c1.TotalMs + ' ms' + $c1Err)
    $lines.Add('- Chat Probe #2 (`"Good night."`): status=' + $c2.Status + ', TTFT=' + $c2.TtftMs + ' ms, total=' + $c2.TotalMs + ' ms' + $c2Err)
} else {
    $lines.Add('- Chat Probes: `SKIPPED` (ปลายทางออฟไลน์หรือไม่สามารถดึง /models ได้)')
}

$http.Dispose()
$output = $lines -join "`r`n"
Write-Output $output
if ($OutFile) { Set-Content -Path $OutFile -Value $output -Encoding UTF8 }
