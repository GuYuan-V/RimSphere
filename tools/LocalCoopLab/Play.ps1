param(
    [ValidateSet('weak','slow','clean')][string]$Network = 'weak',
    [string]$Game = 'D:\SteamLibrary\steamapps\common\RimWorld',
    [switch]$FullMods
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Profiles.ps1')
$lab = Join-Path $PSScriptRoot 'bin/Release/net10.0/LocalCoopLab.dll'
if (!(Test-Path -LiteralPath $lab)) {
    dotnet build (Join-Path $PSScriptRoot 'LocalCoopLab.csproj') -c Release --nologo
    if ($LASTEXITCODE) { throw '测试工具编译失败。' }
}
if (!(Test-Path "$Game/RimWorld.exe") -or !(Test-Path "$Game/Mods/RimSphere/1.7/Assemblies/RimSphere.dll")) {
    throw '请检查游戏目录和星环共境的安装位置。'
}
if (Get-Process -Name RimWorld -ErrorAction SilentlyContinue) {
    throw '为节省内存，请先正常保存并退出已经打开的游戏，再双开测试。'
}
$listeners = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties()
$ports = @(@($listeners.GetActiveTcpListeners() + $listeners.GetActiveUdpListeners()) | Where-Object { $_.Port -in 35770,35771 })
if ($ports.Count) {
    throw '本机测试端口已占用，请先退出上一轮测试。'
}
$run = Join-Path $env:LOCALAPPDATA ('RimSphere/CoopLab/Play-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
$owner = New-LabProfile $run Owner -FullMods:$FullMods
$friend = New-LabProfile $run Friend -FullMods:$FullMods
if ((Get-FileHash "$owner/Config/ModsConfig.xml").Hash -ne (Get-FileHash "$friend/Config/ModsConfig.xml").Hash) {
    throw '两端加载清单不同，停止启动。'
}
Write-Host "本次测试目录 $run"
Write-Host '房主自动开一张测试地图，左侧窗口内打开星环共境，连接 127.0.0.1:35770 并开放共管。'
Write-Host '队友在主菜单中选择加入他人殖民地，连接 127.0.0.1:35771。房主同意后即可开始。'
Write-Host '无需在游戏里开启服务端。请保持本窗口打开。'
$first = Start-LabGame -Game $Game -Profile $owner -Quick
Start-Sleep -Seconds $(if ($FullMods) { 12 } else { 3 })
if ($first.HasExited) { throw "房主启动失败，请查看 $owner/output.log" }
$second = Start-LabGame -Game $Game -Profile $friend
dotnet $lab serve $Network
if ($LASTEXITCODE) { throw '本机模拟网络已退出。' }
