param(
    [ValidateSet('weak','slow','clean')][string]$Network = 'weak',
    [string]$Game = 'D:\SteamLibrary\steamapps\common\RimWorld',
    [switch]$Gap,
    [switch]$CheckSession,
    [switch]$CheckOrders,
    [switch]$CheckFullOps,
    [switch]$CheckForecast,
    [switch]$CheckLetters,
    [switch]$CheckCargo,
    [switch]$Single,
    [switch]$FullMods,
    [switch]$Render,
    [switch]$BothWindows
)
$ErrorActionPreference = 'Stop'
if ($Single -and ($CheckSession -or $CheckOrders -or $CheckFullOps -or $CheckForecast -or $CheckLetters -or $CheckCargo -or
    $BothWindows -or $Gap -or $PSBoundParameters.ContainsKey('Network'))) {
    throw '单实例检查不能与双开或网络测试参数合用。'
}
if ($CheckCargo) {
    if ($CheckSession -or $CheckOrders -or $CheckForecast -or $CheckLetters) { throw '打包物与遗体检查需单独运行。' }
    $BothWindows = $true
}
if ($CheckFullOps) {
    if ($CheckSession -or $CheckOrders -or $CheckForecast -or $CheckLetters -or $CheckCargo) { throw '全操作检查需单独运行。' }
    $BothWindows = $true
}
if ($CheckOrders -and $CheckSession) { throw '指令检查与退出检查使用不同的测试地图，请分开运行。' }
if ($CheckLetters) {
    if ($CheckSession -or $CheckOrders -or $CheckForecast) { throw '个人信件检查需单独运行。' }
    $BothWindows = $true
}
if ($CheckForecast) {
    if ($CheckOrders -or $CheckSession -or !$FullMods) { throw '袭击预报检查需要单独指定 -FullMods -CheckForecast。' }
    $BothWindows = $true
}
# The real colonist bar needs a non-zero viewport to lay out its portraits.
if ($BothWindows -or $CheckSession -or $CheckOrders) { $Render = $true }
if ($FullMods -and !$Single) { $BothWindows = $true; $Render = $true }
. (Join-Path $PSScriptRoot 'Profiles.ps1')
$Game = (Resolve-Path -LiteralPath $Game).Path
$driver = (Resolve-Path (Join-Path $PSScriptRoot '../RealCoopProbe')).Path
if (Get-Process -Name RimWorld -ErrorAction SilentlyContinue) { throw '请等当前游戏正常退出再测。' }
$lab = Join-Path $PSScriptRoot 'bin/Release/net10.0/LocalCoopLab.dll'
dotnet build (Join-Path $PSScriptRoot 'LocalCoopLab.csproj') -c Release --nologo -v:q
if ($LASTEXITCODE) { throw '测试服编译失败。' }
dotnet build (Join-Path $driver 'RealCoopProbe.csproj') -c Release --nologo -v:q "-p:RimWorldDir=$Game"
if ($LASTEXITCODE) { throw '双端测试模组编译失败。' }

# This additional mod is only enabled by the disposable test profiles.
# Refuse to replace unrelated content in a similarly named mod folder.
$id = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
$run = Join-Path $env:LOCALAPPDATA "RimSphere/CoopLab/Probe-$id"
$target = Join-Path $Game 'Mods/RimSphereLocalProbe'
if (Test-Path -LiteralPath $target) {
    foreach ($folder in @($target,"$target/About","$target/Assemblies")) {
        if ((Get-Item -LiteralPath $folder).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '测试模组目录指向别处。' }
    }
    if (([xml](Get-Content "$target/About/About.xml" -Raw -Encoding UTF8)).ModMetaData.packageId -ne 'rimsphere.localprobe') {
        throw '同名目录不属于本机测试工具。'
    }
}
foreach ($name in @('About/About.xml','Assemblies/RimSphere.LocalProbe.dll')) {
    $dest = Join-Path $target $name
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest)) | Out-Null
    if ((Test-Path -LiteralPath $dest) -and (Get-Item -LiteralPath $dest).LinkType) { throw '测试模组文件已有其他链接。' }
    Copy-Item -LiteralPath (Join-Path $driver $name) -Destination $dest
}
$owner = New-LabProfile $run Owner -AutoProbe -FullMods:$FullMods
if ($Single) {
    $list = Join-Path $owner 'Config/ModsConfig.xml'
    $config = [xml][IO.File]::ReadAllText($list)
    if (!$FullMods) {
        $entry = $config.SelectSingleNode('/ModsConfigData/activeMods/li[text()="rimsphere.multiplayer"]')
        foreach ($expansion in $config.ModsConfigData.knownExpansions.li) {
            $node = $config.CreateElement('li')
            $node.InnerText = $expansion
            [void]$entry.ParentNode.InsertBefore($node, $entry)
        }
        $config.Save($list)
    }
    if ($config.ModsConfigData.activeMods.li -notcontains 'ludeon.rimworld.odyssey') {
        throw '穿梭机检查需要启用奥德赛。'
    }
    [IO.File]::WriteAllText("$run/check-single.flag", '1')
    $probe = Start-LabGame -Game $Game -Profile $owner -Quick -AutoProbe -Render -Hidden
    $null = $probe.Handle
    Write-Host "单实例检查日志 $owner/localprobe.log"
    if (!$probe.WaitForExit(450000)) {
        [IO.File]::WriteAllText("$run/stop.flag", 'stop')
        [void]$probe.WaitForExit(30000)
        throw "检查超时，请查看进程 $($probe.Id) 和日志。"
    }
    $log = Get-Content -LiteralPath "$owner/localprobe.log"
    $log | Select-String 'SINGLE_TOTAL|SINGLE FAIL|SINGLE SKIP|TRAVEL_|LAB_'
    if (($null -ne $probe.ExitCode -and $probe.ExitCode -ne 0) -or !($log -match 'SINGLE_TOTAL pass=[1-9][0-9]* fail=0$') -or
        !($log -match 'LAB_PASS') -or ($log -match 'SINGLE FAIL|LAB_FAIL')) { throw "单实例检查失败 (ExitCode=$($probe.ExitCode))。" }
    return
}
$friend = New-LabProfile $run Friend -AutoProbe -FullMods:$FullMods
if ($CheckSession) { [IO.File]::WriteAllText((Join-Path $run 'check-session.flag'),'1') }
if ($CheckOrders) { [IO.File]::WriteAllText((Join-Path $run 'check-orders.flag'),'1') }
if ($CheckFullOps) { [IO.File]::WriteAllText((Join-Path $run 'check-fullops.flag'),'1') }
if ($CheckForecast) { [IO.File]::WriteAllText((Join-Path $run 'check-forecast.flag'),'1') }
if ($CheckLetters) { [IO.File]::WriteAllText((Join-Path $run 'check-letters.flag'),'1') }
if ($CheckCargo) { [IO.File]::WriteAllText((Join-Path $run 'check-cargo.flag'),'1') }
Write-Host "测试记录 $run"
Write-Host "本机测试助手 $target"
$service = Start-Process -FilePath 'dotnet' -ArgumentList @("`"$lab`"",'serve',$Network,"`"$run`"") -PassThru -WindowStyle Hidden -RedirectStandardOutput "$run/server.log" -RedirectStandardError "$run/server-errors.log"
try {
    for ($i=0;$i -lt 80;$i++) {
        Start-Sleep -Milliseconds 100
        if ($service.HasExited) { throw '服务端启动失败，请检查测试端口是否空闲。' }
        if (Select-String -LiteralPath "$run/server.log" -Pattern '35771' -Quiet) { break }
    }
    if ($i -eq 80) { throw '未能确认测试服务端已就绪。' }
    $one = Start-LabGame -Game $Game -Profile $owner -Quick -AutoProbe -Render:$BothWindows
    $null = $one.Handle
    Start-Sleep -Seconds 3
    if ($one.HasExited) { throw '房主启动失败。' }
    $two = Start-LabGame -Game $Game -Profile $friend -AutoProbe -Render:$Render
    $null = $two.Handle
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $interrupted = $false
    while (!$one.HasExited -or !$two.HasExited) {
        Start-Sleep -Milliseconds 500
        if (($two.HasExited -and !(Test-Path "$friend/finished.flag")) -or ($one.HasExited -and !$two.HasExited)) {
            [IO.File]::WriteAllText("$run/stop.flag",'stop')
        }
        if ($Gap -and !$interrupted -and (Test-Path -LiteralPath "$friend/localprobe.log") -and
            (Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'LAB_READY' -Quiet)) {
            Start-Sleep -Seconds 8
            [IO.File]::WriteAllText("$run/pause.flag",'1750')
            $interrupted = $true
        }
        if ($clock.Elapsed.TotalSeconds -ge $(if ($FullMods) { 420 } else { 240 }) -or $service.HasExited) {
            [IO.File]::WriteAllText("$run/stop.flag",'stop')
            throw '测试超时或服务端已退出，请检查当前测试记录。'
        }
    }
    foreach ($folder in $owner,$friend) {
        if (Test-Path "$folder/localprobe.log") { Get-Content "$folder/localprobe.log" -Tail 6 }
    }
    if (($null -ne $one.ExitCode -and $one.ExitCode -ne 0) -or ($null -ne $two.ExitCode -and $two.ExitCode -ne 0)) { throw "游戏进程异常退出。房主 $($one.ExitCode)，队友 $($two.ExitCode)" }
    if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'LAB_PASS' -Quiet)) { throw '双端检查失败，详见两份 localprobe.log。' }
    if ($CheckSession -and !(Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'MENU_DISCONNECTED' -Quiet)) { throw '返回主菜单后连接未清理。' }
    if ($CheckForecast -and !(Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'FORECAST_CLEARED' -Quiet)) { throw '预报检查未完成。' }
    if ($Render -and !(Select-String -LiteralPath "$owner/localprobe.log" -Pattern 'coverage=True' -Quiet)) { throw '房主没有收到有效的镜头范围。' }
    if ($Gap -and (!$interrupted -or !(Select-String -LiteralPath "$run/server.log" -Pattern 'PAUSE 1750' -Quiet))) {
        throw '未执行网络中断。'
    }
    if ($CheckCargo) {
        foreach ($mark in 'CARGO_PACKED','CARGO_BODY','CARGO_PERSISTED','CARGO_FORBID_ROUNDTRIP') {
            if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern $mark -Quiet)) { throw "缺少物品验证记录 $mark" }
        }
        if (!(Select-String -LiteralPath "$owner/localprobe.log" -Pattern 'CARGO_GUEST_CHANGED_HOST' -Quiet)) { throw '房主物品状态未变。' }
        Write-Host '已验证打包物、遗体原生选择、缺失部位、腐坏变化与允许禁止双向同步。'
    } elseif ($CheckLetters) {
        foreach ($mark in 'LETTERS_HOST_CLOSED_FIRST','LETTERS_GUEST_CLOSED_FIRST','SAME_FRAME_DELIVERED','LETTERS_SAME_LABEL_NEW_ID','LOCAL_PRESERVED') {
            if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern $mark -Quiet)) { throw "缺少信件验证记录 $mark" }
        }
        if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'DIRECT_INSERT_DELIVERED' -Quiet)) { throw '未验证模组直接插入的信件。' }
        Write-Host '独立关闭、快速关闭、同名新信、模组直接插信与本机信件保留均已核对。'
    } elseif ($CheckForecast) {
        if ((Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'FORECAST_MATCH').Count -ne 2) { throw '缺少两次预报及温度比对。' }
        if (!(Select-String -LiteralPath "$owner/localprobe.log" -Pattern 'FORECAST_HOST_ONLY_CLOSED' -Quiet) -or
            !(Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'FORECAST_GUEST_ONLY_CLOSED' -Quiet)) { throw '未验证预报分别关闭。' }
        Write-Host '实机复测通过，袭击倒计时、悬停说明、底色、分别关闭、清除和室外温度均已核对。'
    } elseif ($CheckFullOps) {
        foreach ($mark in 'OPS_REPLICA_CLEAN_MAP','OPS_ENV_INITIAL','OPS_ENV_LIVE_GAS_DELTA','OPS_PAWN_AND_ENEMY_HEALTH','OPS_COMBAT_ORDERS','OPS_BLUEPRINT_ROUNDTRIP','OPS_DESIGNATIONS','OPS_ZONES','OPS_BILLS','OPS_RESEARCH','OPS_BED','OPS_FACILITY','OPS_WORK_TIMETABLE','OPS_PAWN_LOCK','OPS_CHAT_SELECTION','OPS_GIZMOS') {
            if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern $mark -Quiet)) { throw "缺少全操作验证记录 $mark" }
        }
        Write-Host '双端 14 项全操作验证通过！'
    } elseif ($CheckOrders) {
        foreach ($mark in 'ITEM_INITIAL','WILD_PLANTS','ITEM_BIDIRECTIONAL','MELEE_PROJECTED','GROUP_MOVING','UNDRAFT_CLEARED') {
            if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern $mark -Quiet)) { throw "缺少验证记录 $mark" }
        }
        Write-Host '实机复测通过，物品允许与禁止、红叉状态、野草和树木生长、多人移动与解除征召均已核对。'
    } else {
        if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'camera phase=3' -Quiet)) { throw '镜头没有切回。' }
        Write-Host '实机复测通过，队友入图后小人移动，镜头已切远再返回。'
    }
} finally {
    if (($one -and !$one.HasExited) -or ($two -and !$two.HasExited)) {
        [IO.File]::WriteAllText("$run/stop.flag",'stop')
    }
    [IO.File]::WriteAllText("$run/server.stop",'stop')
    [void]$service.WaitForExit(5000)
}
