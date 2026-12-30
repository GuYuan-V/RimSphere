<#
.SYNOPSIS
Compare one or more real -CheckBattle runs. Reads logs only.
.EXAMPLE
./Compare-Battle.ps1 -Runs Probe-1,Probe-2 | Format-Table Run,Result,SameFixture,RttMaxMs,GapMaxMs,SilentMaxMs,UdpHz,PauseMs
.EXAMPLE
./Compare-Battle.ps1 -Runs Probe-1,Probe-2 -ByPhase -Json
.DESCRIPTION
The first run is the reference. Result is the probe verdict only. Consult the
launcher and both output.log files for additional runtime errors. Summary metrics
cover active stages 1,2,3,5. Use -ByPhase to include pause and recovery.
RTT P95 uses the displayed RTT sampled each second, not individual echoes.
FPS is time weighted from the integer rate in each window. Max gaps and
silence are different: arrival timestamps vs delivery to the render thread.
The probe records window percentiles only, so no averaged P95s are reported.
SameFixture checks declared network, both configured mod orders, seed/tile,
entry points and wave settings/counts. This cannot establish identical AI
decisions. OwnerKiBps covers encoded delta packets before any relay thinning.
RowsWirePct is the percentage of these bytes in packets containing status rows,
including all data sharing those packets. NonRowsKiBps counts remaining packets.
NonRowsCustomKiBps is the raw event data within those remaining packets before
compression. NonRowsSoundKiBps and NonRowsEffectKiBps split out raw sound and
pawn animation events when events.csv is present. VisualsHz counts visual events
across all packets. Excludes UDP previews. PausedDifferences sums the last
membership, allegiance, downed, HP and position differences (not unique people).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true, Position=0)][string[]]$Runs,
    [switch]$ByPhase,
    [switch]$Json
)
$ErrorActionPreference = 'Stop'

function Read-BattleLog([string]$Path) {
    $stage = -1
    foreach ($line in [IO.File]::ReadLines($Path)) {
        if ($line -match ' BATTLE_STAGE (\d+) ') { $stage = [int]$Matches[1] }
        if ($line -notmatch ' (BATTLE_[A-Z_]+|state=Playing|LAB_PASS|LAB_FAIL)(?: |$)') { continue }
        $record = [ordered]@{ Kind = $Matches[1]; stage = $stage; Text = $line
            Stamp = [long]([regex]::Match($line,'\+(\d+) ').Groups[1].Value) }
        foreach ($match in [regex]::Matches($line, ' (\w+)=(-?\d+)(?= |$)')) {
            $record[$match.Groups[1].Value] = [long]$match.Groups[2].Value
        }
        [pscustomobject]$record
    }
}

function Measure-BattleWindow($Windows, [string]$Key, [switch]$Sum) {
    if (!$Windows) { return $null }
    $stats = $Windows | Measure-Object -Property $Key -Maximum -Sum
    if ($Sum) { return $stats.Sum }
    return $stats.Maximum
}

function Get-BattleFps($Windows) {
    $duration = Measure-BattleWindow $Windows ms -Sum
    if ($duration) {
        $frames = ($Windows | ForEach-Object { $_.ms * $_.fps } | Measure-Object -Sum).Sum
        [math]::Round($frames / $duration, 1)
    }
}

function Read-BattleTraffic([string]$Path, $HostLog) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { return }
    $eventPath = Join-Path (Split-Path -Parent $Path) 'events.csv'
    $sounds = @{}
    $effects = @{}
    if (Test-Path -LiteralPath $eventPath -PathType Leaf) {
        foreach ($eventRow in Import-Csv -LiteralPath $eventPath) {
            if ($eventRow.kind -eq 'SoundCue') { $sounds[$eventRow.seq] += [long]$eventRow.bytes }
            if ($eventRow.kind -eq 'PawnEffect') { $effects[$eventRow.seq] += [long]$eventRow.bytes }
        }
    }
    $changes = @($HostLog | Where-Object Kind -eq BATTLE_STAGE)
    $last = ($HostLog | Where-Object Kind -eq BATTLE_WINDOW | Select-Object -Last 1).Stamp
    $stage = -1
    $index = 0
    foreach ($packet in Import-Csv -LiteralPath $Path) {
        if ([long]$packet.ms -gt $last) { continue }
        while ($index -lt $changes.Count -and $changes[$index].Stamp -le [long]$packet.ms) {
            $stage = $changes[$index].stage
            $index++
        }
        [pscustomobject]@{ stage=$stage; wire=[long]$packet.wire; rows=[int]$packet.rows
            points=[int]$packet.points; visuals=[int]$packet.visuals; customBytes=[long]$packet.customBytes
            soundBytes=[long]$sounds[$packet.seq]; effectBytes=[long]$effects[$packet.seq] }
    }
}

$phaseNames = @('Setup','Raid','Aid','Combat','Paused','Resumed','Recovery')
$baseline = $null
$results = foreach ($requested in $Runs) {
    $path = $requested
    if (!(Test-Path -LiteralPath $path -PathType Container)) {
        $path = Join-Path "$env:LOCALAPPDATA/RimSphere/CoopLab" $requested
    }
    $root = (Get-Item -LiteralPath $path).FullName
    $network = 'unknown'
    if ((Get-Content -LiteralPath "$root/server.log" -TotalCount 1) -match '^\[(\w+)\]') {
        $network = $Matches[1]
    }
    $hostLog = @(Read-BattleLog "$root/Owner/localprobe.log")
    $guestLog = @(Read-BattleLog "$root/Friend/localprobe.log")
    $traffic = @(Read-BattleTraffic "$root/Owner/traffic.csv" $hostLog)
    $hasEvents = Test-Path -LiteralPath "$root/Owner/events.csv" -PathType Leaf
    $settings = @($hostLog | Where-Object { $_.Kind -in 'BATTLE_WORLD','BATTLE_WAVE' } |
        ForEach-Object { $_.Text -replace '^.*? BATTLE_', '' })
    $mods = foreach ($role in 'Owner','Friend') {
        $config = [xml][IO.File]::ReadAllText("$root/$role/Config/ModsConfig.xml")
        @($config.ModsConfigData.activeMods.li) -join ','
    }
    $identity = @($network) + $mods + $settings
    $fixture = $identity -join '|'
    if ($null -eq $baseline) { $baseline = $fixture }
    $same = $network -ne 'unknown' -and 'BATTLE_WORLD' -in $hostLog.Kind -and
        'BATTLE_ALLIES' -in $hostLog.Kind -and $baseline -ceq $fixture
    $result = 'INCOMPLETE'
    if ('LAB_FAIL' -in $guestLog.Kind) { $result = 'FAIL' }
    elseif ('LAB_PASS' -in $guestLog.Kind -and 'BATTLE_COMPLETE' -in $hostLog.Kind -and
        'BATTLE_CONVERGED' -in $guestLog.Kind) { $result = 'PASS' }
    $pause = $guestLog | Where-Object Kind -eq BATTLE_PAUSED | Select-Object -Last 1
    $freeze = $hostLog | Where-Object Kind -eq BATTLE_FREEZE | Select-Object -Last 1
    $comparison = $guestLog | Where-Object Kind -eq BATTLE_COMPARE | Select-Object -Last 1
    $final = $guestLog | Where-Object Kind -eq BATTLE_RESULT | Select-Object -Last 1
    $raid = $hostLog | Where-Object Kind -eq BATTLE_RAID | Select-Object -Last 1
    $allies = $hostLog | Where-Object Kind -eq BATTLE_ALLIES | Select-Object -Last 1
    $number = if ($ByPhase) { 0..6 } else { -1 }
    foreach ($n in $number) {
        $stages = if ($n -lt 0) { 1,2,3,5 } else { $n }
        $label = if ($n -lt 0) { 'Active' } else { $phaseNames[$n] }
        $owner = @($hostLog | Where-Object { $_.Kind -eq 'BATTLE_WINDOW' -and $_.stage -in $stages })
        $guest = @($guestLog | Where-Object { $_.Kind -eq 'BATTLE_WINDOW' -and $_.stage -in $stages })
        if ($ByPhase -and !$owner -and !$guest) { continue }
        $rtt = @($guestLog | Where-Object { $_.Kind -eq 'state=Playing' -and $_.stage -in $stages } |
            ForEach-Object { $_.pingMs } | Sort-Object)
        $ms = Measure-BattleWindow $guest ms -Sum
        $udp = Measure-BattleWindow $guest udp -Sum
        $samples = Measure-BattleWindow $guest samples -Sum
        $packets = @($traffic | Where-Object { $_.stage -in $stages })
        $ownerMs = Measure-BattleWindow $owner ms -Sum
        $wire = Measure-BattleWindow $packets wire -Sum
        $withRows = @($packets | Where-Object rows -gt 0)
        $withoutRows = @($packets | Where-Object rows -eq 0)
        [pscustomobject][ordered]@{
            Run = Split-Path $root -Leaf
            Network = $network
            SameFixture = $same
            Result = $result
            Phase = $label
            Raid = if ($raid) { $raid.count }
            Allies = if ($allies) { $allies.count }
            GuestRaidPeak = Measure-BattleWindow $guest enemies
            GuestAllyPeak = Measure-BattleWindow $guest allies
            GuestMs = $ms
            RttP95Ms = if ($rtt.Count) { $rtt[[math]::Ceiling($rtt.Count * 0.95) - 1] }
            RttMaxMs = Measure-BattleWindow $guest rttMaxMs
            UdpCount = $udp
            UdpHz = if ($ms) { [math]::Round(1000 * $udp / $ms, 2) }
            MoveHz = if ($ms) { [math]::Round(1000 * $samples / $ms, 2) }
            GapMaxMs = if ($samples) { Measure-BattleWindow $guest gapMaxMs }
            Gaps500 = Measure-BattleWindow $guest gaps500 -Sum
            SilentMaxMs = Measure-BattleWindow $guest silentMaxMs
            HostGapMaxMs = if ($samples) { Measure-BattleWindow $guest hostMaxMs }
            Skipped = Measure-BattleWindow $guest skipped -Sum
            OwnerFps = Get-BattleFps $owner
            GuestFps = Get-BattleFps $guest
            OwnerMaxFrameMs = Measure-BattleWindow $owner frameMaxMs
            GuestMaxFrameMs = Measure-BattleWindow $guest frameMaxMs
            OwnerKiBps = if ($ownerMs -and $packets) { [math]::Round(1000 * $wire / (1024 * $ownerMs), 2) }
            MaxPacketBytes = Measure-BattleWindow $packets wire
            RowsWirePct = if ($wire) { [math]::Round(100 * (Measure-BattleWindow $withRows wire -Sum) / $wire, 1) }
            NonRowsKiBps = if ($ownerMs -and $packets) { [math]::Round(1000 * (Measure-BattleWindow $withoutRows wire -Sum) / (1024 * $ownerMs), 2) }
            NonRowsCustomKiBps = if ($ownerMs -and $packets) { [math]::Round(1000 * (Measure-BattleWindow $withoutRows customBytes -Sum) / (1024 * $ownerMs), 2) }
            NonRowsSoundKiBps = if ($hasEvents -and $ownerMs -and $packets) { [math]::Round(1000 * (Measure-BattleWindow $withoutRows soundBytes -Sum) / (1024 * $ownerMs), 2) }
            NonRowsEffectKiBps = if ($hasEvents -and $ownerMs -and $packets) { [math]::Round(1000 * (Measure-BattleWindow $withoutRows effectBytes -Sum) / (1024 * $ownerMs), 2) }
            NonRowsPointsHz = if ($ownerMs -and $packets) { [math]::Round(1000 * (Measure-BattleWindow $withoutRows points -Sum) / $ownerMs, 2) }
            VisualsHz = if ($ownerMs -and $packets) { [math]::Round(1000 * (Measure-BattleWindow $packets visuals -Sum) / $ownerMs, 2) }
            FreezeHits = $freeze.hits
            FreezeLive = $freeze.live
            PausedCount = if ($pause) { $pause.count }
            PausedDifferences = if ($comparison) {
                $comparison.missing + $comparison.extra + $comparison.side + $comparison.down + $comparison.hp + $comparison.pos
            }
            PauseMs = $pause.ms
            Residual = $final.residual
            HomeSteps = $final.homeSteps
        }
    }
}
if ($Json) { ConvertTo-Json -InputObject @($results) -Depth 3 } else { $results }
