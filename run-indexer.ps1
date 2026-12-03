[CmdletBinding()]
param(
    [string]$EnvFile = (Join-Path $PSScriptRoot ".env"),
    [switch]$Force,
    [switch]$CpuOnly,
    [int]$Jobs = 0,
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$ExtraArgs
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

if (-not (Test-Path $EnvFile)) {
    throw "Файл окружения не найден: $EnvFile"
}

# Чтение .env с поддержкой как дефисных ключей (music-dir, server-url...), так и UPPER_CASE
$cfg = @{}
foreach ($rawLine in [System.IO.File]::ReadAllLines($EnvFile, [System.Text.Encoding]::UTF8)) {
    $line = $rawLine.Trim()
    if (-not $line -or $line.StartsWith("#") -or -not $line.Contains("=")) {
        continue
    }
    $parts = $line -split "=", 2
    $key = $parts[0].Trim().ToLowerInvariant()
    $val = $parts[1].Trim()
    if (($val.StartsWith('"') -and $val.EndsWith('"')) -or ($val.StartsWith("'") -and $val.EndsWith("'"))) {
        $val = $val.Substring(1, $val.Length - 2)
    }
    $cfg[$key] = $val
}

function Get-CfgValue([string[]]$keys) {
    foreach ($k in $keys) {
        $norm = $k.ToLowerInvariant()
        if ($cfg.ContainsKey($norm) -and -not [string]::IsNullOrWhiteSpace($cfg[$norm])) {
            return $cfg[$norm]
        }
    }
    return $null
}

$musicDir     = Get-CfgValue @("music-dir", "music_dir", "exon_music_dir")
$serverUrl    = Get-CfgValue @("server-url", "server_url", "exon_server_url")
$user         = Get-CfgValue @("user", "username", "navidrome_user", "exon_user")
$password     = Get-CfgValue @("password", "navidrome_password", "exon_password")
$adminKey     = Get-CfgValue @("admin-key", "admin_key", "exon_admin_key")
$companionUrl = Get-CfgValue @("companion-url", "companion_url", "exon_companion_url")
$onnxModel    = Get-CfgValue @("onnx-model", "onnx_model", "exon_onnx_model")
$ffmpegBin    = Get-CfgValue @("ffmpeg", "ffmpeg-path", "ffmpeg_path")
$cfgJobs      = Get-CfgValue @("jobs", "exon_jobs")

$missing = @()
if (-not $musicDir)  { $missing += "music-dir" }
if (-not $serverUrl) { $missing += "server-url" }
if (-not $user)      { $missing += "user" }
if (-not $password)  { $missing += "password" }

if ($missing.Count -gt 0) {
    throw "В $EnvFile не заполнены обязательные параметры: $($missing -join ', ')"
}

$ffmpegCheck = if ($ffmpegBin) { $ffmpegBin } else { "ffmpeg" }
if (-not (Get-Command $ffmpegCheck -ErrorAction SilentlyContinue)) {
    throw "Не найден '$ffmpegCheck' в PATH. Установи FFmpeg (например: winget install Gyan.FFmpeg) и перезапусти терминал."
}

$indexerArgs = @(
    "--music-dir",  $musicDir,
    "--server-url", $serverUrl,
    "--user",       $user,
    "--password",   $password
)

if ($adminKey)     { $indexerArgs += @("--admin-key",     $adminKey) }
if ($companionUrl) { $indexerArgs += @("--companion-url", $companionUrl) }
if ($onnxModel)    { $indexerArgs += @("--onnx-model",    $onnxModel) }
if ($ffmpegBin)    { $indexerArgs += @("--ffmpeg",        $ffmpegBin) }

if ($Jobs -gt 0) {
    $indexerArgs += @("--jobs", $Jobs.ToString())
} elseif ($cfgJobs) {
    $indexerArgs += @("--jobs", $cfgJobs)
}

if ($Force)     { $indexerArgs += "--force" }
if ($CpuOnly)   { $indexerArgs += "--cpu-only" }
if ($ExtraArgs) { $indexerArgs += $ExtraArgs }

$projectPath = Join-Path $PSScriptRoot "Exon.Indexer\Exon.Indexer.csproj"
Write-Host ">>> Сборка Exon.Indexer (Release)..." -ForegroundColor Cyan
& dotnet build $projectPath -c Release --nologo -v quiet
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$exePath = Join-Path $PSScriptRoot "Exon.Indexer\bin\Release\net10.0\Exon.Indexer.exe"
Write-Host ">>> Запуск индексации: $musicDir -> $serverUrl" -ForegroundColor Green
& $exePath @indexerArgs
exit $LASTEXITCODE