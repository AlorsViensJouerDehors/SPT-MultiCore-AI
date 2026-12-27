<#
.SYNOPSIS
    SPT-MultiCore-AI V2.6 Standard WPR Recorder (V26-T2).
.DESCRIPTION
    Records a clean <=20s FileMode ETW CPU trace using tools/eft_cpu.wprp (no .NET Rundown tail,
    128MB System Collector buffer, SampledProfile stacks), saves with timestamp+map+version+tag
    so traces never overwrite each other, and immediately runs EtlAnalyzer to verify >=90% stack coverage.
.EXAMPLE
    .\tools\record_wpr.ps1 -Map customs -Version v2.6.0 -Tag spin0_allcores -DurationSec 15
.EXAMPLE
    .\tools\record_wpr.ps1 -Map customs -Version v2.6.0 -Tag combat_optic -DurationSec 15 -CountdownSec 5 -Profile SptCpuWaitIoProfile
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[A-Za-z0-9_-]+$')]
    [string]$Map,

    [string]$Version = "v2.6.0",

    [ValidatePattern('^[A-Za-z0-9_-]+$')]
    [string]$Tag = "default",

    [ValidateRange(5, 20)]
    [int]$DurationSec = 15,

    [ValidateRange(0, 30)]
    [int]$CountdownSec = 3,

    [ValidateSet("SptCpuProfile", "SptCpuWaitIoProfile")]
    [string]$Profile = "SptCpuProfile",

    [switch]$SkipAnalyze,
    [switch]$NoIl2Cpp,
    [switch]$Beep
)

$ErrorActionPreference = "Stop"

# Verify elevation (WPR requires Administrator privileges)
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "WPR recording requires an elevated (Administrator) PowerShell terminal."
    exit 1
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$wprpPath = Join-Path $PSScriptRoot "eft_cpu.wprp"
$logsDir = Join-Path $repoRoot "logs"
$analyzerProj = Join-Path $PSScriptRoot "EtlAnalyzer\EtlAnalyzer.csproj"
$analyzerExe = Join-Path $PSScriptRoot "EtlAnalyzer\bin\Release\net10.0\EtlAnalyzer.exe"

if (-not (Test-Path $wprpPath)) {
    Write-Error "Missing WPR profile: $wprpPath"
    exit 1
}

New-Item -ItemType Directory -Force -Path $logsDir | Out-Null

$cleanVer = ($Version -replace '[^A-Za-z0-9._-]', '_')
$stamp = Get-Date -Format "yyyyMMdd_HHmmss"
$baseName = "wpr_${stamp}_${Map}_${cleanVer}_${Tag}"
$etlPath = Join-Path $logsDir "${baseName}.etl"
$reportPath = Join-Path $logsDir "${baseName}_report.md"
$indexPath = Join-Path $logsDir "wpr_summary_index.md"
$tempDir = Join-Path $logsDir "wpr_tmp"
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

# Ensure no stale WPR session is running
$statusOut = (& wpr -status 2>&1) | Out-String
if ($statusOut -notmatch "not recording") {
    Write-Warning "An active WPR session was detected. Cancelling stale session first..."
    & wpr -cancel | Out-Null
}

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host " SPT-MultiCore-AI WPR Recorder (V26-T2)" -ForegroundColor Cyan
Write-Host " Profile  : $Profile (FileMode, 128MB buffer, no .NET Rundown)"
Write-Host " Output   : $etlPath"
Write-Host " Duration : ${DurationSec}s (Countdown: ${CountdownSec}s)"
Write-Host "============================================================" -ForegroundColor Cyan

if ($CountdownSec -gt 0) {
    for ($i = $CountdownSec; $i -ge 1; $i--) {
        Write-Host "Starting in $i... (switch to EFT window now)" -ForegroundColor Yellow
        Start-Sleep -Seconds 1
    }
}

$started = $false
try {
    Write-Host "[WPR] Starting recording..." -ForegroundColor Green
    & wpr -start "${wprpPath}!${Profile}" -filemode -recordtempto $tempDir
    if ($LASTEXITCODE -ne 0) {
        throw "wpr -start failed with exit code $LASTEXITCODE"
    }
    $started = $true
    if ($Beep) { try { [Console]::Beep(880, 180) } catch {} }

    for ($elapsed = 1; $elapsed -le $DurationSec; $elapsed++) {
        Start-Sleep -Seconds 1
        Write-Progress -Activity "Recording WPR Trace ($Map / $Tag)" -Status "$elapsed / $DurationSec s" -PercentComplete ([int](100 * $elapsed / $DurationSec))
    }
    Write-Progress -Activity "Recording WPR Trace" -Completed

    Write-Host "[WPR] Stopping and saving (-skipPdbGen) -> $etlPath" -ForegroundColor Green
    $desc = "SPT-MultiCore-AI $Map $cleanVer $Tag ($Profile ${DurationSec}s)"
    & wpr -stop $etlPath $desc -skipPdbGen
    if ($LASTEXITCODE -ne 0) {
        throw "wpr -stop failed with exit code $LASTEXITCODE"
    }
    $started = $false
    if ($Beep) { try { [Console]::Beep(1175, 160); Start-Sleep -Milliseconds 80; [Console]::Beep(1175, 220) } catch {} }
}
finally {
    if ($started) {
        Write-Warning "Recording interrupted; cancelling WPR session..."
        & wpr -cancel | Out-Null
    }
}

$sizeMb = [Math]::Round((Get-Item $etlPath).Length / 1MB, 1)
Write-Host "[WPR] Saved $etlPath (${sizeMb} MB)" -ForegroundColor Green

if ($SkipAnalyze) {
    exit 0
}

if (-not (Test-Path $analyzerExe)) {
    Write-Host "[EtlAnalyzer] Building Release binary..." -ForegroundColor Cyan
    & dotnet build $analyzerProj -c Release
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Failed to build EtlAnalyzer."
        exit 2
    }
}

Write-Host "[EtlAnalyzer] Running coverage check & generating AI-ready Markdown report..." -ForegroundColor Cyan
$analyzeArgs = @($etlPath, "--out", $reportPath, "--index", $indexPath, "--strict-coverage")
if ($NoIl2Cpp) { $analyzeArgs += "--no-il2cpp" }

& $analyzerExe @analyzeArgs
$rc = $LASTEXITCODE

# Clean temporary WPR scratch folder if empty
if (Test-Path $tempDir) {
    Remove-Item -Path $tempDir -Recurse -Force -ErrorAction SilentlyContinue
}

if ($rc -eq 10) {
    Write-Warning "CALL-STACK COVERAGE < 90%! Per V2.6 policy, DO NOT draw hotspot conclusions from this trace."
    Write-Host "[Report] Still saved for inspection: $reportPath" -ForegroundColor Yellow
    exit 10
} elseif ($rc -ne 0) {
    Write-Error "EtlAnalyzer exited with code $rc."
    exit $rc
}

Write-Host "============================================================" -ForegroundColor Green
Write-Host "[DONE] AI-ready report verified (>=90% stack coverage):" -ForegroundColor Green
Write-Host "  Report : $reportPath" -ForegroundColor Cyan
Write-Host "  Index  : $indexPath" -ForegroundColor Cyan
Write-Host "  (直接把这个 _report.md 路径发给 AI 即可，无需再解析 .etl)" -ForegroundColor Green
Write-Host "============================================================" -ForegroundColor Green
