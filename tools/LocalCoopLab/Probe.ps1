param(
    [ValidateSet('weak','slow','clean')][string]$Network = 'weak',
    [string]$Game = 'D:\SteamLibrary\steamapps\common\RimWorld',
    [switch]$Gap,
    [switch]$CheckSession,
    [switch]$CheckBattle,
    [string]$WorkshopList,
    [switch]$CheckWorkshopContent,
    [string]$DailyList,
    [switch]$CheckOrders,
    [switch]$CheckFullOps,
    [switch]$CheckUiParity,
    [switch]$CheckIndependent,
    [switch]$CheckModMismatch,
    [switch]$CheckAmmoMismatch,
    [switch]$CheckAlerts,
    [switch]$CheckCaravan,
    [switch]$CheckExchange,
    [switch]$CheckPods,
    [switch]$CheckLiveCaravan,
    [switch]$CheckForecast,
    [switch]$CheckLetters,
    [switch]$CheckCargo,
    [switch]$Single,
    [switch]$Hidden,
    [switch]$Expansions,
    [switch]$FullMods,
    [switch]$Render,
    [switch]$BothWindows
)
$ErrorActionPreference = 'Stop'
if ($DailyList) {
    if (!$FullMods -or $WorkshopList -or $CheckBattle) { throw '日常子集只用于 -FullMods 回归，不与工坊批次或压测混用。' }
    $DailyList = (Resolve-Path -LiteralPath $DailyList).Path
}
if ($CheckAmmoMismatch) {
    if ($CheckModMismatch) { throw '弹药和打包容器差异要分别运行。' }
    $CheckModMismatch = $true
    # Progression: Ammunition patches Royalty axes and both Empire traders.
    # Load the DLC on both sides, leaving ammunition as the only difference.
    $Expansions = $true
}
if ($WorkshopList) {
    $WorkshopList = (Resolve-Path -LiteralPath $WorkshopList).Path
    $FullMods = $true
}
if ($CheckWorkshopContent -and !$WorkshopList) { throw '实体回环仅对指定工坊清单执行。' }
if ($CheckBattle) {
    if ($Single -or $Gap -or ($PSBoundParameters.Keys | Where-Object { $_ -like 'Check*' -and $_ -ne 'CheckBattle' -and $PSBoundParameters[$_] })) {
        throw '战斗压测需独立运行。'
    }
    $BothWindows = $Render = $true
}
if ($CheckLiveCaravan) { $CheckCaravan = $true }
if ($CheckExchange -or $CheckPods) {
    if ($Single -or $CheckSession -or $CheckOrders -or $CheckFullOps -or $CheckIndependent -or $CheckCaravan -or
        $CheckModMismatch -or $CheckLetters -or $CheckForecast -or $CheckCargo -or $CheckAlerts -or ($CheckExchange -and $CheckPods)) {
        throw '独立家园交易与投送测试请单独运行。'
    }
    $BothWindows = $true
    if ($CheckExchange) { $Expansions = $true }
}
if ($CheckCaravan) {
    if ($Single -or $CheckSession -or $CheckOrders -or $CheckFullOps -or $CheckIndependent -or
        $CheckModMismatch -or $CheckLetters -or $CheckForecast -or $CheckCargo -or $CheckAlerts) {
        throw '独立家园商队检查需单独使用 -CheckCaravan。'
    }
    $BothWindows = $true
    $Render = $true
}
if ($CheckAlerts) {
    if (!$FullMods -or $Single -or $CheckSession -or $CheckOrders -or $CheckFullOps -or $CheckIndependent -or
        $CheckModMismatch -or $CheckLetters -or $CheckForecast -or $CheckCargo -or $Gap) {
        throw '实际警报需单独使用 -CheckAlerts -FullMods。'
    }
    $BothWindows = $true
}
if ($CheckModMismatch) {
    if ($CheckSession -or $CheckOrders -or $CheckFullOps -or $CheckIndependent -or $CheckForecast -or
        $CheckCargo -or $CheckLetters -or $FullMods -or $Single -or $Gap) {
        throw '模组不一致需使用单独的精简双端环境。'
    }
    $BothWindows = $true
}
if ($CheckIndependent) {
    $CheckFullOps = $true
    $Expansions = $true
}
if ($Single -and ($CheckSession -or $CheckOrders -or $CheckFullOps -or $CheckForecast -or $CheckLetters -or $CheckCargo -or
    $BothWindows -or $Gap -or $PSBoundParameters.ContainsKey('Network'))) {
    throw '单实例检查不能与双开或网络测试参数合用。'
}
if ($CheckCargo) {
    if ($CheckSession -or $CheckOrders -or $CheckForecast -or $CheckLetters) { throw '打包物与遗体检查需单独运行。' }
    $BothWindows = $true
}
if ($CheckFullOps -or $CheckUiParity) {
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
foreach ($process in Get-Process -Name RimWorld -ErrorAction SilentlyContinue) {
    if (!$process.Path -or [IO.Path]::GetDirectoryName($process.Path) -eq $Game -or
        (Get-Item -LiteralPath "$Game/Mods").LinkType -or (Get-Item -LiteralPath $Game).LinkType) {
        throw '该游戏目录正在使用，须指定独立运行目录或在游戏正常退出后再测。'
    }
}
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
$profileList = if ($DailyList) { $DailyList } else { $WorkshopList }
$owner = New-LabProfile $run Owner -AutoProbe -FullMods:$FullMods -WorkshopList $profileList
if ($profileList) { Copy-Item -LiteralPath $profileList -Destination "$run/workshop.txt" }
if ($CheckWorkshopContent) { [IO.File]::WriteAllText("$run/request-content.flag","1") }
function Assert-LabRuntime([string]$profileDir) {
    if ($CheckWorkshopContent) {
        $role = Split-Path $profileDir -Leaf
        $records = Join-Path $profileDir 'localprobe.log'
        if ($role -eq 'Owner') {
            if (!(Select-String -LiteralPath $records -Pattern 'WORKSHOP_CONTENT packs=\d+ exercised=\d+ roundtrips=\d+ errors=0 ms=\d+' -Quiet) -or
                !(Test-Path -LiteralPath "$profileDir/workshop-content.tsv")) {
                throw "未完成工坊实体检查或回环存在异常。$profileDir"
            }
            if (Select-String -LiteralPath "$profileDir/workshop-content-diagnostics.tsv" -Pattern '^.+\t.+\t' -CaseSensitive |
                Select-Object -Skip 1 -First 1) {
                throw "工坊实体检查报告引擎错误。$profileDir/workshop-content-diagnostics.tsv"
            }
        }
        if ($CheckOrders -and (!(Test-Path -LiteralPath "$profileDir/workshop-ground.tsv") -or
            !(Select-String -LiteralPath $records -Pattern 'WORKSHOP_GROUND_(HOST|GUEST) .* errors=0' -Quiet))) {
            throw "未完成双端工坊物品比对。$profileDir"
        }
    }
    # Scribe may swallow an exception and still return a pawn. The probe's
    # assertions alone cannot catch this when the affected pawn was unselected.
    $logFile = Join-Path $profileDir 'output.log'
    # Broken third-party tick patches can emit thousands of identical stacks.
    # Consume one context at a time and stop at the first project error.
    Select-String -LiteralPath $logFile -Pattern ' ERROR ' -CaseSensitive -Context 0,64 | ForEach-Object {
        $entry = $_
        # These exact stacks also occur when both RimSphere and the probe are
        # absent. Treat any other error, including a new mod conflict, as a failure.
        # Starting pawn generation can hide the replica entry frame 18+ calls
        # down. Stop at the next record and skip Harmony's patch inventory.
        $trace = $(foreach ($line in $entry.Context.PostContext) {
            if ($line -cmatch '^(?:\d\d:\d\d:\d\d\s+)?(?:ERROR|WARN|INFO|DEBUG)\s') { break }
            if ($line -notmatch '^\s*(?:\d\d:\d\d:\d\d\s+)?-\s*(?:PREFIX|POSTFIX|TRANSPILER|FINALIZER)\b') { $line }
        }) -join [Environment]::NewLine
        if ($entry.Line.Contains('Tried loading mod with the same packageId multiple times: Aoba.DeadManSwitch.Core. Ignoring the duplicates.')) {
            Write-Warning "工坊两个 DeadManSwitch.Core 使用同一包名，未启用联机也会报告。$logFile"
        } elseif ($WorkshopList -and ($entry.Line + $trace) -notmatch 'RimSphere[. ]') {
            Add-Content -LiteralPath "$run/review.txt" -Value "$profileDir $($entry.LineNumber)"
        } elseif ($FullMods -and $entry.Line.Contains('Error in static constructor of RigorMortis.HarmonyInit:') -and
            $trace.Contains('MentalStateHandler::TryStartMentalState') -and $trace.Contains('Unrelated classes')) {
            Write-Warning "存在已独立复现的 RigorMortis 精神状态补丁错误。$logFile"
        } elseif ($FullMods -and $trace.Contains('GodHandMod.FlavorErrorDisplayer.ShowFlavorError()')) {
            Write-Warning "存在已独立复现的神之手启动提示。$logFile"
        } else { throw "发现运行时错误。$logFile 第 $($entry.LineNumber) 行" }
    }
}
function Enable-LabExpansions([string]$profileDir) {
    $list = Join-Path $profileDir 'Config/ModsConfig.xml'
    $config = [xml][IO.File]::ReadAllText($list)
    if (!$FullMods -and !$WorkshopList) {
        $entry = $config.SelectSingleNode('/ModsConfigData/activeMods/li[text()="rimsphere.multiplayer"]')
        if ($CheckAmmoMismatch -and $config.ModsConfigData.activeMods.li -contains 'ferny.progressionammunition') {
            $entry = $config.SelectSingleNode('/ModsConfigData/activeMods/li[text()="ferny.progressionammunition"]')
        }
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
}
if ($Single) {
    Enable-LabExpansions $owner
    [IO.File]::WriteAllText("$run/check-single.flag", '1')
    $probe = Start-LabGame -Game $Game -Profile $owner -Quick -AutoProbe -Render -Hidden:$Hidden
    $null = $probe.Handle
    Write-Host "单实例检查日志 $owner/localprobe.log"
    $limit = if ($WorkshopList) { 1800 } else { 450 }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $stopReason = ''
    while (!$probe.WaitForExit(5000)) {
        if ($timer.Elapsed.TotalSeconds -ge $limit) { $stopReason = '检查超时'; break }
        if (!$WorkshopList) { continue }
        $logPath = Join-Path $owner 'output.log'
        if ((Test-Path $logPath) -and (Select-String -LiteralPath $logPath -Quiet -Pattern 'ERROR Critical error in root Start\(\)|Resetting mods config and trying again|ERROR Exception from asynchronous event:|ERROR Error in GenStep: System.MissingMethodException')) {
            $stopReason = '工坊整组启动或建图失败'
            break
        }
        # A very large pack can exhaust the Windows commit limit before the
        # runtime can report a failure. Stop only this isolated test instance.
        $probe.Refresh()
        if ($IsWindows -and $probe.PrivateMemorySize64 -gt 8GB -and
            ((Get-CimInstance Win32_OperatingSystem).FreeVirtualMemory * 1KB) -lt 2GB) {
            $stopReason = '系统可提交内存余量不足 2 GiB'
            break
        }
    }
    if ($stopReason) {
        [IO.File]::WriteAllText("$run/stop.flag", 'stop')
        if (!$probe.WaitForExit(15000) -and $WorkshopList -and !$probe.HasExited -and
            $probe.Path -eq [IO.Path]::GetFullPath((Join-Path $Game 'RimWorld.exe'))) {
            $probe.Kill()
            [void]$probe.WaitForExit(10000)
        }
        throw "$stopReason，请查看 $run 日志。"
    }
    Assert-LabRuntime $owner
    if ($DailyList -or $WorkshopList) {
        $loaded = @(Import-Csv -LiteralPath "$owner/workshop.tsv" -Delimiter "`t")
        $requested = @(([xml][IO.File]::ReadAllText("$owner/Config/ModsConfig.xml")).ModsConfigData.activeMods.li)
        if (Compare-Object -ReferenceObject $requested -DifferenceObject $loaded.PackageId) { throw '单实例日常子集未完整加载。' }
    }
    $log = Get-Content -LiteralPath "$owner/localprobe.log"
    $log | Select-String 'SINGLE_TOTAL|SINGLE FAIL|SINGLE SKIP|TRAVEL_|LAB_'
    if (($null -ne $probe.ExitCode -and $probe.ExitCode -ne 0) -or !($log -match 'SINGLE_TOTAL pass=[1-9][0-9]* fail=0$') -or
        !($log -match 'LAB_PASS') -or ($log -match 'SINGLE FAIL|LAB_FAIL')) { throw "单实例检查失败 (ExitCode=$($probe.ExitCode))。" }
    foreach ($mark in 'BUILD_FRAME_IN_PROGRESS','BUILD_FRAME_STOPPED','BUILD_FRAME_NOT_REBUILT',
        'ADDICTION_MIRROR_NORMAL_STAT','ADDICTION_TRANSFER_NORMAL_STAT','MIRROR_MOD_STATE_COMP_SYNC',
        'PRISONER_SURGERY_CANCEL','PAWN_EDIT_BINDING_RESTORED','MIRROR_RESTORED',
        'MIRROR_BOOK_TextBook_NO_AUTHOR','MIRROR_BOOK_Map_NO_AUTHOR',
        'MIRROR_SILVER_RECONCILE','MIRROR_SILVER_HELD_PROTECTED','MIRROR_TEND_ONE_SIDE','MIRROR_SAME_DEF_SWAP') {
        if (!($log -match "SINGLE PASS $mark$")) { throw "缺少单实例验证记录 $mark" }
    }
    return
}
$friend = New-LabProfile $run Friend -AutoProbe -FullMods:$FullMods -WorkshopList $profileList
if ($CheckModMismatch) {
    # Add the installed gameplay mod only to the disposable guest profile.
    $list = Join-Path $friend 'Config/ModsConfig.xml'
    $config = [xml][IO.File]::ReadAllText($list)
    $entry = $config.SelectSingleNode('/ModsConfigData/activeMods/li[text()="rimsphere.multiplayer"]')
    $extra = $config.CreateElement('li')
    $guestOnly = if ($CheckAmmoMismatch) { 'ferny.progressionammunition' } else {
        # A freshly subscribed library may no longer contain Packable Containers.
        # Keep a second real gameplay definition as a separate, non-ammo control.
        $roots = @("$Game/Mods", (Join-Path (Split-Path (Split-Path $Game)) 'workshop/content/294100'),
            'D:/SteamLibrary/steamapps/workshop/content/294100') | Sort-Object -Unique
        $available = foreach ($root in $roots) {
            if (!(Test-Path -LiteralPath $root)) { continue }
            foreach ($dir in [IO.Directory]::EnumerateDirectories($root)) {
                $about = Join-Path $dir 'About/About.xml'
                if (![IO.File]::Exists($about)) { continue }
                $text = [IO.File]::ReadAllText($about)
                if ($text -notmatch 'andromeda\.packablecontainers|frozensnowfox\.growableambrosia') { continue }
                try { ([string]([xml]$text).ModMetaData.packageId).Trim().ToLowerInvariant() } catch { continue }
            }
        }
        if ($available -contains 'andromeda.packablecontainers') { 'andromeda.packablecontainers' }
        elseif ($available -contains 'frozensnowfox.growableambrosia') { 'frozensnowfox.growableambrosia' }
        else { throw '需要 Packable Containers 或 Growable Ambrosia 进行独立玩法模组差异测试。' }
    }
    Write-Host "访客独有玩法模组 $guestOnly"
    $extra.InnerText = $guestOnly
    [void]$entry.ParentNode.InsertBefore($extra, $entry)
    $config.Save($list)
    [IO.File]::WriteAllText("$run/check-mod-mismatch.flag", '1')
    if ($CheckAmmoMismatch) { [IO.File]::WriteAllText("$run/check-ammo-mismatch.flag", '1') }
    if ($guestOnly -eq 'frozensnowfox.growableambrosia') { [IO.File]::WriteAllText("$run/check-ambrosia-mismatch.flag", '1') }
}
if ($Expansions) {
    Enable-LabExpansions $owner
    Enable-LabExpansions $friend
}
if ($CheckSession) { [IO.File]::WriteAllText((Join-Path $run 'check-session.flag'),'1') }
if ($CheckBattle) { [IO.File]::WriteAllText((Join-Path $run 'check-battle.flag'),'1') }
if ($CheckOrders) { [IO.File]::WriteAllText((Join-Path $run 'check-orders.flag'),'1') }
if ($CheckFullOps) { [IO.File]::WriteAllText((Join-Path $run 'check-fullops.flag'),'1') }
if ($CheckUiParity) { [IO.File]::WriteAllText((Join-Path $run 'check-uiparity.flag'),'1') }
if ($CheckIndependent) { [IO.File]::WriteAllText((Join-Path $run 'check-independent.flag'),'1') }
if ($CheckForecast) { [IO.File]::WriteAllText((Join-Path $run 'check-forecast.flag'),'1') }
if ($CheckLetters) { [IO.File]::WriteAllText((Join-Path $run 'check-letters.flag'),'1') }
if ($CheckAlerts) { [IO.File]::WriteAllText((Join-Path $run 'check-alerts.flag'),'1') }
if ($CheckCaravan) { [IO.File]::WriteAllText((Join-Path $run 'check-caravan.flag'),'1') }
if ($CheckExchange) { [IO.File]::WriteAllText((Join-Path $run 'check-exchange.flag'),'1') }
if ($CheckPods) { [IO.File]::WriteAllText((Join-Path $run 'check-pods.flag'),'1') }
if ($CheckLiveCaravan) { [IO.File]::WriteAllText((Join-Path $run 'live-caravan.flag'),'1') }
if ($CheckCargo) { [IO.File]::WriteAllText((Join-Path $run 'check-cargo.flag'),'1') }
Write-Host "测试记录 $run"
Write-Host "本机测试助手 $target"
$service = Start-Process -FilePath 'dotnet' -ArgumentList @("`"$lab`"",'serve',$Network,"`"$run`"") -PassThru -WindowStyle Hidden -RedirectStandardOutput "$run/server.log" -RedirectStandardError "$run/server-errors.log"
try {
    for ($i=0;$i -lt 80;$i++) {
        Start-Sleep -Milliseconds 100
        if ($service.HasExited) { throw '服务端启动失败，请检查测试端口是否空闲。' }
        if ((Test-Path -LiteralPath "$run/ports.txt") -and (Get-Content -LiteralPath "$run/ports.txt").Count -eq 2) { break }
    }
    if ($i -eq 80) { throw '未能确认测试服务端已就绪。' }
    $one = Start-LabGame -Game $Game -Profile $owner -Quick -AutoProbe -Render:$BothWindows -Hidden:$Hidden
    $null = $one.Handle
    Start-Sleep -Seconds 3
    if ($one.HasExited) { throw '房主启动失败。' }
    $two = Start-LabGame -Game $Game -Profile $friend -Quick:($CheckIndependent -or $CheckCaravan -or $CheckExchange -or $CheckPods) -AutoProbe -Render:$Render -Hidden:$Hidden
    $null = $two.Handle
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $interrupted = $false
    $nextHealthCheck = 10
    $failedBoot = $null
    while (!$one.HasExited -or !$two.HasExited) {
        Start-Sleep -Milliseconds 500
        if ($WorkshopList -and !$failedBoot -and $clock.Elapsed.TotalSeconds -ge $nextHealthCheck) {
            $nextHealthCheck += 10
            foreach ($profile in $owner,$friend) {
                $bootLog = "$profile/output.log"
                if ((Test-Path -LiteralPath $bootLog) -and
                    (Select-String -LiteralPath $bootLog -Pattern 'ERROR Critical error in root Start\(\)|Resetting mods config and trying again|ERROR .*MainThreadUpdate error:|ERROR Exception from asynchronous event:|ERROR Error in GenStep: System.MissingMethodException' -Quiet)) {
                    $failedBoot = $clock.Elapsed.TotalSeconds
                    [IO.File]::WriteAllText("$run/stop.flag",'boot error')
                    Write-Warning "工坊启动或镜像初始化失败，结束本轮并保留日志 $bootLog"
                    break
                }
            }
        }
        if ($failedBoot -and $clock.Elapsed.TotalSeconds -gt $failedBoot + 45) {
            # Resetting to Core unloads the probe that normally observes stop.flag.
            # Only the two disposable processes created above belong to this run.
            foreach ($test in $one,$two) {
                if (!$test.HasExited -and $test.Path -eq (Join-Path $Game 'RimWorld.exe')) {
                    $test.Kill()
                    [void]$test.WaitForExit(10000)
                }
            }
            throw "工坊初始化失败，详见 $run"
        }
        if (($two.HasExited -and !(Test-Path "$friend/finished.flag")) -or ($one.HasExited -and !$two.HasExited)) {
            [IO.File]::WriteAllText("$run/stop.flag",'stop')
        }
        if ($Gap -and !$interrupted -and (Test-Path -LiteralPath "$friend/localprobe.log") -and
            (Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'LAB_READY' -Quiet)) {
            # Short scenarios can finish in less than eight seconds. Interrupt
            # while mail or the refresh snapshot is still in flight.
            Start-Sleep -Seconds $(if ($CheckLetters -or $CheckCaravan -or $CheckExchange -or $CheckPods) { 1 } else { 8 })
            [IO.File]::WriteAllText("$run/pause.flag",'1750')
            $interrupted = $true
        }
        if ($clock.Elapsed.TotalSeconds -ge $(if ($WorkshopList) { 1000 } elseif ($FullMods -or $CheckBattle) { 420 } else { 240 }) -or $service.HasExited) {
            [IO.File]::WriteAllText("$run/stop.flag",'stop')
            throw '测试超时或服务端已退出，请检查当前测试记录。'
        }
    }
    if ($failedBoot) { throw "工坊初始化失败，详见 $run" }
    foreach ($folder in $owner,$friend) {
        if (Test-Path "$folder/localprobe.log") { Get-Content "$folder/localprobe.log" -Tail 6 }
        Assert-LabRuntime $folder
        if ($CheckIndependent -or $CheckExchange -or $CheckPods) {
            $unsafe = Select-String -LiteralPath "$folder/output.log" -CaseSensitive -Pattern 'ERROR (Exception registering|Null key while loading|.*[Pp]ost[Ll]oad|.*[Ss]crib[eE])|Could not resolve reference to object with loadID (Thing|Faction|Gene|Hediff|Ability)_'
            if ($unsafe) { throw "存读档或对象引用异常 $folder $(($unsafe | Select-Object -First 1).Line)" }
        }
    }
    if (($null -ne $one.ExitCode -and $one.ExitCode -ne 0) -or ($null -ne $two.ExitCode -and $two.ExitCode -ne 0)) { throw "游戏进程异常退出。房主 $($one.ExitCode)，队友 $($two.ExitCode)" }
    if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'LAB_PASS' -Quiet)) { throw '双端检查失败，详见两份 localprobe.log。' }
    if ($profileList) {
        $manifest = @(Get-Content -LiteralPath "$owner/workshop.tsv")
        $guestManifest = @(Get-Content -LiteralPath "$friend/workshop.tsv")
        if (($manifest -join "`n") -cne ($guestManifest -join "`n")) { throw '工坊两端实际加载、程序集或定义不同。' }
        $loaded = @($manifest | ConvertFrom-Csv -Delimiter "`t")
        $requested = @(([xml][IO.File]::ReadAllText("$owner/Config/ModsConfig.xml")).ModsConfigData.activeMods.li)
        if (Compare-Object -ReferenceObject $requested -DifferenceObject $loaded.PackageId) { throw '实际加载与测试配置不符。' }
        foreach ($requestedId in Get-Content -LiteralPath $profileList) {
            if ($requestedId -notin $loaded.PackageId) { throw "实际缺少 $requestedId" }
        }
    }
    if ($CheckBattle) {
        foreach ($side in $owner,$friend) {
            $marks = if ($side -eq $owner) { 'RAID','ALLIES','COMBAT' } else { 'JOINED','PAUSED','CONVERGED' }
            foreach ($mark in ($marks + @('WINDOW','COMPLETE'))) {
                if (!(Select-String -LiteralPath "$side/localprobe.log" -SimpleMatch "BATTLE_$mark" -Quiet)) {
                    throw "战斗缺少记录 $side $mark"
                }
            }
        }
        Write-Host '敌袭、友军交战与暂停校准通过。'
        return
    }
    if ($CheckModMismatch) {
        $field = if ($CheckAmmoMismatch) { 'ammo' } elseif ($guestOnly -eq 'andromeda.packablecontainers') { 'containers' } else { 'AMBROSIA_RESEARCH present' }
        if (!(Select-String -LiteralPath "$friend/localprobe.log" -SimpleMatch "MOD_JOIN_DENIED_DIALOG $guestOnly" -Quiet) -or
            !(Select-String -LiteralPath "$owner/localprobe.log" -SimpleMatch "MISMATCH_PACKAGE id=$guestOnly active=False" -Quiet) -or
            !(Select-String -LiteralPath "$friend/localprobe.log" -SimpleMatch "MISMATCH_PACKAGE id=$guestOnly active=True" -Quiet) -or
            !(Select-String -LiteralPath "$owner/localprobe.log" -SimpleMatch "$field=False" -Quiet) -or
            !(Select-String -LiteralPath "$friend/localprobe.log" -SimpleMatch "$field=True" -Quiet) -or
            (Select-String -LiteralPath "$friend/localprobe.log" -SimpleMatch 'LAB_READY' -Quiet)) {
            throw '共管拒绝、房主清单或弹窗证据不足。'
        }
        if ($CheckAmmoMismatch -and (
            !(Select-String -LiteralPath "$owner/localprobe.log" -SimpleMatch 'AMMO_ASSIGN_COLUMN present=False' -Quiet) -or
            !(Select-String -LiteralPath "$friend/localprobe.log" -SimpleMatch 'AMMO_ASSIGN_COLUMN present=True' -Quiet))) {
            throw '未确认弹药在双方方案表中的实际差异。'
        }
        Write-Host "已核对仅客机启用 $guestOnly 时被拒绝，弹窗列出正确的多余模组，未载入地图。"
        return
    }
    if ($CheckSession -and !(Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'MENU_DISCONNECTED' -Quiet)) { throw '返回主菜单后连接未清理。' }
    if ($CheckForecast -and !(Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'FORECAST_CLEARED' -Quiet)) { throw '预报检查未完成。' }
    if ($CheckExchange -or $CheckPods) {
        if ($CheckExchange -and !(Select-String -LiteralPath "$friend/localprobe.log" -SimpleMatch 'EXCHANGE_RELOAD' -Quiet)) { throw '购买后读档未核对' }
        if ($CheckExchange) {
            foreach ($mark in 'EXCHANGE_SELLER_LINKS CANCEL Pending newMissing=0',
                    'EXCHANGE_SELLER_LINKS CANCEL Listed newMissing=0',
                    'EXCHANGE_SELLER_LINKS CANCEL Returned newMissing=0 bondRestored=True',
                    'EXCHANGE_SELLER_LINKS COLONIST Pending newMissing=0',
                    'EXCHANGE_SELLER_LINKS COLONIST Listed newMissing=0',
                    'EXCHANGE_SELLER_LINKS COLONIST Sold newMissing=0',
                    'EXCHANGE_SELLER_RELOAD Bond returned; ExLover linked off-map') {
                if (!(Select-String -LiteralPath "$owner/localprobe.log" -SimpleMatch $mark -Quiet)) {
                    throw "卖家挂单关系或读档未核对 $mark"
                }
            }
        }
        if ($CheckPods -and !(Select-String -LiteralPath "$friend/localprobe.log" -SimpleMatch 'POD_SUPPORT_DONE' -Quiet)) { throw '人员返程尚未验证' }
        if ($CheckPods -and (!(Select-String -LiteralPath "$friend/localprobe.log" -SimpleMatch 'POD_RECONNECTED_COPY_REMOVED' -Quiet) -or
            !(Select-String -LiteralPath "$owner/localprobe.log" -SimpleMatch 'POD_EMERGENCY_RETURN_UID_ONCE' -Quiet) -or
            !(Select-String -LiteralPath "$owner/localprobe.log" -SimpleMatch 'POD_ATTACK_DENIED_RESTORED' -Quiet))) { throw '紧急召回、重连或无效进攻检查未完成' }
        if ($CheckPods -and (!(Select-String -LiteralPath "$friend/localprobe.log" -SimpleMatch 'POD_NO_DUPLICATION' -Quiet) -or
            !(Select-String -LiteralPath "$owner/localprobe.log" -SimpleMatch 'POD_BAD_TILE_REFUNDED' -Quiet))) { throw '附属据点或失效地块退回尚未核对' }
        if ($Gap -and (!$interrupted -or !(Select-String -LiteralPath "$run/server.log" -Pattern 'PAUSE 1750' -Quiet))) { throw '网络暂停未执行' }
        Write-Host '已核对独立家园跨玩家交付及收件。'
        return
    }
    if ($CheckIndependent -or $CheckCaravan) {
        # CanReportViewport only negotiates camera-based updates for PureCoop.
        # The independent client must receive the whole map without sending the
        # camera of its own colony to another player.
        if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'view reporter=False current=True world=False' -Quiet) -or
            !(Select-String -LiteralPath "$owner/localprobe.log" -Pattern 'viewers=1 coverage=False reduced=0' -Quiet) -or
            (Select-String -LiteralPath "$owner/localprobe.log" -Pattern 'coverage=True' -Quiet)) {
            throw '独立家园应使用全图更新，并保持玩家本地镜头私有。'
        }
    } elseif ($Render -and !(Select-String -LiteralPath "$owner/localprobe.log" -Pattern 'coverage=True' -Quiet)) {
        throw '房主没有收到有效的镜头范围。'
    }
    if ($Gap -and (!$interrupted -or !(Select-String -LiteralPath "$run/server.log" -Pattern 'PAUSE 1750' -Quiet))) {
        throw '未执行网络中断。'
    }
    if ($CheckCargo) {
        foreach ($mark in 'CARGO_PACKED','CARGO_BODY','CARGO_PERSISTED','CARGO_FORBID_ROUNDTRIP') {
            if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern $mark -Quiet)) { throw "缺少物品验证记录 $mark" }
        }
        if (!(Select-String -LiteralPath "$owner/localprobe.log" -Pattern 'CARGO_GUEST_CHANGED_HOST' -Quiet)) { throw '房主物品状态未变。' }
        Write-Host '已验证打包物、遗体原生选择、缺失部位、腐坏变化与允许禁止双向同步。'
    } elseif ($CheckCaravan) {
        if ($CheckLiveCaravan -and !(Select-String -LiteralPath "$owner/localprobe.log" -SimpleMatch 'CARAVAN_AFTER_ENTRY' -Quiet)) {
            throw '未在访客入图后触发真实商队。'
        }
        if ($FullMods -or $CheckLiveCaravan) {
            foreach ($mark in 'CARAVAN_BATCH 14','CARAVAN_BUNDLE_OPEN ') {
                if (!(Select-String -LiteralPath "$friend/localprobe.log" -SimpleMatch $mark -Quiet)) {
                    throw "未验证多批通知与折叠信件 $mark"
                }
            }
        }
        foreach ($mark in 'ARRIVAL','MARK_OFF','LIVE','HOME','AWAY','RETURN','MARKET_RETURN','TRADE','JUMP','DISMISS','REENTER') {
            if (!(Select-String -LiteralPath "$friend/localprobe.log" -SimpleMatch "CARAVAN_$mark " -Quiet)) {
                throw "商队验收缺少 $mark"
            }
        }
        Write-Host '已核对独立家园共营商人问号、通知、日期、交易和切换。'
    } elseif ($CheckAlerts) {
        foreach ($mark in 'Alert_NeedColonistBeds','Alert_Deterioration','Alert_MajorOrExtremeBreakRisk') {
            if (!(Select-String -LiteralPath "$friend/localprobe.log" -SimpleMatch "ALERT_JUMP $mark " -Quiet)) {
                throw "未核实警报选中目标 $mark"
            }
        }
        Write-Host '房主真实警报、客机目标选择与老化警报消除通过。'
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
    } elseif ($CheckIndependent) {
        foreach ($mark in 'OPS_PAWN_AND_ENEMY_HEALTH','OPS_LIVE_TEND_AND_WEAPON_SWAP','OPS_PRISONER_ROUNDTRIP',
            'OPS_CAPTIVITY_TO_COLONIST ideology=True','OPS_POLICIES_ROUNDTRIP','OPS_INDEPENDENT_HOME_RETURN',
            'ANIMAL_TAB_MATCH step=0','ANIMAL_TAB_MATCH step=1','ANIMAL_TAB_MATCH step=2','ANIMAL_TAB_MATCH step=3',
            'ANIMAL_POD_MATCH step=0 .* heldRows=1 spawned=False','ANIMAL_POD_MATCH step=1 .* heldRows=0 spawned=True',
            'ANIMAL_RELEASE_BOTH','ANIMAL_TRADE_RECEIVED','ANIMAL_MIRROR_DROPPED','ANIMAL_MIRROR_RECOVERED',
            'ANIMAL_RENAME_SORT','ANIMAL_TRAINING_HIDDEN','ANIMAL_TRAINING_COLUMNS','ANIMAL_ODYSSEY_ROUNDTRIP Dig,Forage',
            'ANIMAL_BIRTHDAY age=1','ANIMAL_BIRTHDAY age=2','ANIMAL_REGISTRY_DROPPED','ANIMAL_REGISTRY_RECOVERED',
            'ANIMAL_ORDERS care=Best slaughter=True release=True','ANIMAL_ORDERS care=HerbalOrWorse slaughter=False release=False',
            'ANIMAL_TRAVEL_MATCH stage=2','ANIMAL_TRAVEL_MATCH stage=3','ANIMAL_TRAVEL_MATCH stage=4',
            'ANIMAL_TRAVEL_MATCH stage=5','ANIMAL_TRAVEL_MATCH stage=6','ANIMAL_TRAVEL_ROUNDTRIP',
            'ANIMAL_TABLE_LIVE repaints=[1-9]','ANIMAL_TAB_ROUNDTRIP','HOME_TICK_ISOLATION home=[1-9].* replica=0',
            'NATIVE_TAB_PAINT tab=World ','NATIVE_TAB_PAINT tab=RimSphere_MainButton ',
            'NATIVE_TAB_END painted=[1-9].* failed=0 ',
            'HOME_CLOCK_PAUSE','HOME_CLOCK_NORMAL','HOME_CLOCK_KEEP','HOME_CLOCK_RETURN','HOME_CLOCK_DANGER','HOME_CLOCK_FIRE',
            'OPS_HOME_LOG_ISOLATION','OPS_MANAGED_CAPTURE','OPS_HOME_SAVE','OPS_TRADE_CLEANUP','OPS_AFTER_EXIT_CLEAN','OPS_HOME_RELOADED') {
            if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern $mark -Quiet)) { throw "缺少跨家园验证记录 $mark" }
        }
        # The independent sweep reopens Animals after the roster trial. Require
        # a second completed repaint, never infer it from a suppressed original.
        if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'NATIVE_TAB_PAINT tab=Animals ' -Quiet)) {
            foreach ($mark in 'THEMED_TAB_PAINT tab=Animals repaints=[1-9][0-9]* method=UIRethemed\.Animals\.AnimalsTab\.Draw ',
                'ANIMAL_THEME_PAINT actual=([1-9][0-9]*) cached=\1 ids=', 'ANIMAL_THEME_HANDLER_ROUNDTRIP') {
                if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern $mark -Quiet)) {
                    throw "缺少动物页实际绘制或双端同步记录 $mark"
                }
            }
        }
        if (!(Select-String -LiteralPath "$owner/localprobe.log" -Pattern 'ANIMAL_TRADE_SETTLED' -Quiet)) {
            throw '房主商队购买动物未核验结算。'
        }
        if ((Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'OPS_MEDICINE_ISOLATED' -Quiet) -and
            (@(Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'OPS_MEDICINE_ISOLATED').Count -ne 2 -or
             !(Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'OPS_MEDICINE_RELOADED stock=7$' -Quiet))) {
            throw '用药设置未完成托管快照、本地存档和读回三项核对。'
        }
        Write-Host '独立玩家进入共管、俘虏、奴隶、方案、切回自己家园通过。'
    } elseif ($CheckFullOps) {
        foreach ($mark in 'OPS_REPLICA_CLEAN_MAP','OPS_ENV_INITIAL','OPS_ENV_LIVE_GAS_DELTA','OPS_PAWN_AND_ENEMY_HEALTH','OPS_COMBAT_ORDERS','OPS_BLUEPRINT_ROUNDTRIP','OPS_DESIGNATIONS','OPS_ZONES','OPS_BILLS','OPS_RESEARCH','OPS_BED','OPS_FACILITY','OPS_WORK_TIMETABLE','OPS_PAWN_LOCK','OPS_CHAT_SELECTION','OPS_GIZMOS') {
            if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern $mark -Quiet)) { throw "缺少全操作验证记录 $mark" }
        }
        foreach ($mark in 'OPS_EXTENSION_ROUNDTRIP','OPS_BLUEPRINT_GUEST_VISIBLE','OPS_ROUNDTRIP_DOOR_ON','OPS_ROUNDTRIP_DOOR_OFF',
            'OPS_TIMETABLE_ROUNDTRIP','OPS_WORK_CARE_ROUNDTRIP',
            'OPS_ROUNDTRIP_HUNT_ON','OPS_ROUNDTRIP_HUNT_OFF','OPS_ROUNDTRIP_TAME_ON','OPS_ROUNDTRIP_TAME_OFF',
            'OPS_WEAPON_AND_APPAREL','OPS_LIVE_TEND_AND_WEAPON_SWAP','OPS_PRISONER_ROUNDTRIP','OPS_CAPTIVITY_TO_COLONIST','OPS_POLICIES_ROUNDTRIP',
            'OPS_TRADE_INVENTORY','OPS_TRADE_SETTLED','OPS_STACK_RECONCILED','OPS_RECONNECTED_SNAPSHOT','OPS_RECONNECTED_COMMAND') {
            if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern $mark -Quiet)) { throw "缺少身份验证记录 $mark" }
        }
        foreach ($side in $owner,$friend) {
            foreach ($device in 'HEATER','COOLER') {
                foreach ($action in 'RAISE','LOWER','RESET','PENDING','CANCEL') {
                    $key = "OPS_ROUNDTRIP_${device}_$action "
                    if (!(Select-String -LiteralPath "$side/localprobe.log" -SimpleMatch $key -Quiet)) {
                        throw "设备两端核对缺少 $side $key"
                    }
                }
            }
        }
        Write-Host '双端共管操作、俘虏医疗及身份切换检查通过。'
    } elseif ($CheckOrders) {
        foreach ($mark in 'ADMIN_MENU_READBACK','ADMIN_MENU_EXTERNAL_REFRESH','ADMIN_MENU_RESTORED') {
            if (!(Select-String -LiteralPath "$owner/localprobe.log" -Pattern $mark -Quiet)) { throw "缺少管理员设置验证记录 $mark" }
        }
        foreach ($mark in 'ADMIN_MENU_GUEST_DENIED','ADMIN_MENU_GUEST_CLOCK normal','ADMIN_MENU_GUEST_CLOCK keep',
            'ADMIN_MENU_GUEST_CLOCK pause','ADMIN_MENU_GUEST_UNCHANGED',
            'ITEM_INITIAL','WILD_PLANTS','ITEM_BIDIRECTIONAL','MELEE_PROJECTED','GROUP_MOVING','UNDRAFT_CLEARED') {
            if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern $mark -Quiet)) { throw "缺少验证记录 $mark" }
        }
        Write-Host '实机复测通过，物品允许与禁止、红叉状态、野草和树木生长、多人移动与解除征召均已核对。'
    } elseif ($CheckUiParity) {
        if (!(Select-String -LiteralPath "$friend/localprobe.log" -Pattern 'UI_PARITY_SUMMARY workOk=True huntAdd=True huntRem=True forbidOk=True mechModeOk=True' -Quiet)) {
            throw '界面与深度系统同步断言未全部通过。'
        }
        Write-Host '界面与深度系统双端同步核对通过。'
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
