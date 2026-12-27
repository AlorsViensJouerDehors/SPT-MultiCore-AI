# SPT-MultiCore-AI Interactive WPR Recorder & Analyzer Launcher
[CmdletBinding()]
param()

$ErrorActionPreference = "Continue"
$repoRoot = Split-Path -Parent $PSScriptRoot
$recordScript = Join-Path $PSScriptRoot "record_wpr.ps1"
$analyzerProj = Join-Path $PSScriptRoot "EtlAnalyzer\EtlAnalyzer.csproj"
$analyzerExe = Join-Path $PSScriptRoot "EtlAnalyzer\bin\Release\net10.0\EtlAnalyzer.exe"
$logsDir = Join-Path $repoRoot "logs"
New-Item -ItemType Directory -Force -Path $logsDir | Out-Null

function Get-PluginVersion {
    $pluginCs = Join-Path $repoRoot "src\SPTMultiCoreAI\Core\Plugin.cs"
    if (Test-Path $pluginCs) {
        $m = Select-String -Path $pluginCs -Pattern 'PluginVersion\s*=\s*"([^"]+)"' | Select-Object -First 1
        if ($m) { return "v" + $m.Matches[0].Groups[1].Value }
    }
    return "v2.6.0"
}

function Select-Map {
    Write-Host ""
    Write-Host "请选择地图（直接回车默认 1 = customs 海关）：" -ForegroundColor Yellow
    Write-Host "  1) customs      (海关)"
    Write-Host "  2) streets      (塔科夫街区)"
    Write-Host "  3) interchange  (立交桥)"
    Write-Host "  4) lighthouse   (灯塔)"
    Write-Host "  5) reserve      (储备站)"
    Write-Host "  6) shoreline    (海岸线)"
    Write-Host "  7) woods        (森林)"
    Write-Host "  8) factory      (工厂)"
    Write-Host "  9) labs         (实验室)"
    Write-Host "  0) 手动输入英文地图名"
    $choice = (Read-Host "输入序号 [1]").Trim()
    switch ($choice) {
        ""  { return "customs" }
        "1" { return "customs" }
        "2" { return "streets" }
        "3" { return "interchange" }
        "4" { return "lighthouse" }
        "5" { return "reserve" }
        "6" { return "shoreline" }
        "7" { return "woods" }
        "8" { return "factory" }
        "9" { return "labs" }
        "0" {
            $custom = (Read-Host "输入英文地图名（仅字母数字下划线）").Trim()
            if ([string]::IsNullOrWhiteSpace($custom)) { return "customs" }
            return ($custom -replace '[^A-Za-z0-9_-]', '_')
        }
        default { return "customs" }
    }
}

function Select-Tag {
    Write-Host ""
    Write-Host "请选择本次测试标签（用于区分文件名，直接回车默认 1 = baseline）：" -ForegroundColor Yellow
    Write-Host "  1) baseline        (当前默认配置)"
    Write-Host "  2) spin0_stl0A     (关闭两层自旋: SpinUs=0 + 原版 0x0A)"
    Write-Host "  3) spin60_stl7F    (默认两层自旋: SpinUs=60 + 补丁 0x7F)"
    Write-Host "  4) core_isolated   (软核隔离 CoreIsolated)"
    Write-Host "  5) combat_heavy    (高烈度交火 / 多可见 AI)"
    Write-Host "  6) optic_scoped    (高倍镜开镜状态)"
    Write-Host "  0) 自定义标签名"
    $choice = (Read-Host "输入序号 [1]").Trim()
    switch ($choice) {
        ""  { return "baseline" }
        "1" { return "baseline" }
        "2" { return "spin0_stl0A" }
        "3" { return "spin60_stl7F" }
        "4" { return "core_isolated" }
        "5" { return "combat_heavy" }
        "6" { return "optic_scoped" }
        "0" {
            $custom = (Read-Host "输入自定义英文标签（例如 spin20_allcores）").Trim()
            if ([string]::IsNullOrWhiteSpace($custom)) { return "custom" }
            return ($custom -replace '[^A-Za-z0-9_-]', '_')
        }
        default { return "baseline" }
    }
}

function Run-Record([string]$profileName) {
    $ver = Get-PluginVersion
    $map = Select-Map
    $tag = Select-Tag

    $durIn = (Read-Host "录制时长秒数（5~20，直接回车默认 15 秒）").Trim()
    $dur = 15
    if ($durIn -match '^\d+$') {
        $dur = [Math]::Clamp([int]$durIn, 5, 20)
    }

    $cdIn = (Read-Host "开录前倒计时秒数（方便切回游戏窗口，直接回车默认 5 秒）").Trim()
    $cd = 5
    if ($cdIn -match '^\d+$') {
        $cd = [Math]::Clamp([int]$cdIn, 0, 30)
    }

    Write-Host ""
    Write-Host "提示：听到 [嘀] 1声表示开始录制，请保持游戏视角不动；听到 [嘀-嘀] 2声表示录制结束！" -ForegroundColor Green
    & $recordScript -Map $map -Version $ver -Tag $tag -DurationSec $dur -CountdownSec $cd -Profile $profileName -Beep
    Write-Host ""
    [void](Read-Host "按回车返回主菜单")
}

function Run-AnalyzeExisting {
    Write-Host ""
    $files = Get-ChildItem -Path $logsDir -Filter "*.etl" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 15
    if (-not $files -or $files.Count -eq 0) {
        Write-Warning "logs 目录下没有找到 .etl 文件。"
        [void](Read-Host "按回车返回主菜单")
        return
    }

    Write-Host "最近录制的 .etl 文件：" -ForegroundColor Yellow
    for ($i = 0; $i -lt $files.Count; $i++) {
        $f = $files[$i]
        $mb = [Math]::Round($f.Length / 1MB, 1)
        Write-Host ("  {0,2}) {1,-48} {2,6:F1} MB   {3:yyyy-MM-dd HH:mm:ss}" -f ($i + 1), $f.Name, $mb, $f.LastWriteTime)
    }
    $sel = (Read-Host "输入序号进行分析（直接回车取消）").Trim()
    if (-not ($sel -match '^\d+$')) { return }
    $idx = [int]$sel - 1
    if ($idx -lt 0 -or $idx -ge $files.Count) { return }

    $target = $files[$idx].FullName
    $report = [System.IO.Path]::ChangeExtension($target, $null) + "_report.md"
    $indexPath = Join-Path $logsDir "wpr_summary_index.md"

    if (-not (Test-Path $analyzerExe)) {
        Write-Host "正在编译 EtlAnalyzer..." -ForegroundColor Cyan
        & dotnet build $analyzerProj -c Release
    }

    & $analyzerExe $target --out $report --index $indexPath --strict-coverage
    Write-Host ""
    Write-Host "AI 友好报告已保存：$report" -ForegroundColor Green
    Write-Host "总览对比表已更新：$indexPath" -ForegroundColor Cyan
    [void](Read-Host "按回车返回主菜单")
}

# Main interactive loop
while ($true) {
    Clear-Host
    $ver = Get-PluginVersion
    Write-Host "================================================================" -ForegroundColor Cyan
    Write-Host "  SPT-MultiCore-AI 通用 WPR 性能抓包与分析工具 ($ver)" -ForegroundColor Cyan
    Write-Host "  目录: $repoRoot"
    Write-Host "================================================================" -ForegroundColor Cyan
    Write-Host ""
    Write-Host "  1) [推荐] 常规录制 15 秒 CPU+线程调度 WPR（开录/结束提示音 + 自动出报告）"
    Write-Host "  2) [深度] 录制 15 秒 CPU+磁盘IO+卡顿唤醒栈 WPR（排查刷怪掉帧/IO卡顿）"
    Write-Host "  3) 重新分析 logs 目录中已有的 .etl 文件"
    Write-Host "  4) 打开 logs 目录（查看 F8 CSV / WPR 文本报告）"
    Write-Host "  5) 清理/取消残留的 WPR 录制会话 (wpr -cancel)"
    Write-Host "  0) 退出"
    Write-Host ""
    $op = (Read-Host "请选择功能 [1]").Trim()
    if ($op -eq "") { $op = "1" }

    switch ($op) {
        "1" { Run-Record "SptCpuProfile" }
        "2" { Run-Record "SptCpuWaitIoProfile" }
        "3" { Run-AnalyzeExisting }
        "4" { Start-Process explorer.exe $logsDir }
        "5" {
            & wpr -cancel
            [void](Read-Host "按回车返回主菜单")
        }
        "0" { return }
        default { }
    }
}
