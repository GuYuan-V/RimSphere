#Requires -Version 7.3
param(
    [Parameter(Mandatory)][string]$Run,
    [string]$PairRun,
    [ValidateSet('exit','timeout')][string]$Stop='exit',
    [int]$ExitCode=0
)
$ErrorActionPreference='Stop'
$Run=(Resolve-Path -LiteralPath $Run).Path
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../obj/compat19'))
if (!$Run.StartsWith($root + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase) -or
    (Split-Path -Leaf $Run) -notlike 'Probe-*-Control' -or (Get-Item -LiteralPath $Run).LinkType) {
    throw '只能核对 obj/compat19 中独立的存读档对照目录。'
}
$owner=Join-Path $Run 'Owner'
$fail=[Collections.Generic.List[string]]::new()
function Get-LoadSignals([string]$Folder) {
    $path=Join-Path $Folder 'output.log'
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) {return $null}
    $text=[IO.File]::ReadAllText($path)
    $marks=[ordered]@{
        Errors='(?m)^\d+:\d+:\d+\s+ERROR '
        Chemical='Need_Chemical\.set_CurLevel'
        DrugGeneration='PawnAddictionHediffsGenerator\.DoIngestionOutcomeDoers'
        AsyncError='ERROR Exception from asynchronous event:'
        NullNeeds='had some null needs after loading'
        LTS='LTS_Implants\.Gene_Active_Patch\.GetPawnHasTailHediff'
        LSKRB='Key: Verb_CompVerbOwner_LSKRB'
        PS='ERROR Could not get load ID[^\r\n]*PS_LastAvatarPawn'
        AntiStealth='label=antiStealth'
        COF='COF_Torture\.Data\.PawnData\.ExposeData'
        RefWarnings='WARN Could not resolve reference to object'
    }
    $result=[ordered]@{}
    foreach ($key in $marks.Keys) { $result[$key]=[regex]::Matches($text,$marks[$key]).Count }
    return $result
}
$signals=Get-LoadSignals $owner
$pairSignals=if ($PairRun) {Get-LoadSignals (Join-Path $PairRun 'Owner')}
if (!$signals) { $fail.Add('缺少游戏输出日志') }
if ($Stop -ne 'exit' -or $ExitCode -ne 0) { $fail.Add("进程未正常退出 $Stop / $ExitCode") }
$loaded=@()
$samples=@()
$workshop=@()
$risks=@()
$drugPath=Join-Path $owner 'workshop-drugs.tsv'
if (Test-Path -LiteralPath $drugPath) {
    $risks=@(Import-Csv -LiteralPath $drugPath -Delimiter "`t" | Where-Object {
        $_.CanBeAddicted -eq 'True' -and $_.Outcomes -in @('MISSING','NULL_ENTRY')
    })
}
if ($signals.AsyncError -gt 0) { $fail.Add('游戏异步事件失败，请先核对 output.log 的首个异常') }
$save=Join-Path $owner 'Saves/Local-Workshop-Control.rws'
try {
    $expected=@(Import-Csv -LiteralPath "$owner/expected.tsv" -Delimiter "`t")
    $loaded=@(Import-Csv -LiteralPath "$owner/loaded.tsv" -Delimiter "`t")
    $keys=@($loaded|ForEach-Object {"$($_.PackageId)=$($_.Folder)"})
    $required=@($expected|ForEach-Object {"$($_.PackageId)=$($_.Folder)"})
    $workshop=@($loaded|Where-Object {$_.Folder -match '^\d+$'})
    if (!$loaded.Count -or ($keys -join '|') -ne ($required -join '|') -or
        $loaded.PackageId -match '^rimsphere\.' -or @($loaded.PackageId -match '^local\.regression\.savereloadcheck[23]?$').Count -ne 1 -or
        $loaded.PackageId -contains 'local.regression.mapcheck' -or
        ($loaded|Measure-Object ItemDefs -Sum).Sum -le 0) { $fail.Add('加载包顺序、实体目录或物品定义不符') }
    if ($PairRun) {
        $ref=@(Import-Csv -LiteralPath "$PairRun/Owner/workshop.tsv" -Delimiter "`t" |
            Where-Object {$_.PackageId -notmatch '^rimsphere\.'}|ForEach-Object {"$($_.PackageId)=$($_.Folder)"})
        if (($ref -join '|') -ne (($keys | Where-Object {$_ -notmatch '^local\.regression\.savereloadcheck[23]?='}) -join '|')) {
            $fail.Add('和指定对照的实载包顺序或目录不一致')
        }
    }
    if ((Get-Content -LiteralPath "$owner/reload.status" -TotalCount 1) -ne 'PASS') { $fail.Add('观察器未报告完成') }
    if (!(Test-Path -LiteralPath $save -PathType Leaf) -or (Get-Item -LiteralPath $save).Length -le 0 -or
        (Get-Item -LiteralPath $save).LinkType -or (Get-Item -LiteralPath "$owner/Saves").LinkType) {
        throw '隔离存档缺失或路径异常'
    }
    # Only read the header. A full end-game world can be hundreds of MB.
    $reader=[Xml.XmlReader]::Create($save)
    try {
        if (!$reader.ReadToFollowing('modIds')) { throw '缺少存档载入清单' }
        $header=[xml]$reader.ReadOuterXml()
        if (($header.modIds.li -join '|') -ne ($loaded.PackageId -join '|')) { $fail.Add('存档内模组清单与实际载入不一致') }
    } finally { $reader.Dispose() }
    $samples=@(Import-Csv -LiteralPath "$owner/snapshots.tsv" -Delimiter "`t")
    if (($samples.Stage -join '|') -ne 'before|reloaded|advanced') {throw '存前、读回和推进后的三个现场样本不齐'}
    foreach ($key in 'MapId','Tile','Width','Height','Colonists','PawnIds') {
        if (@($samples.$key|Sort-Object -Unique).Count -ne 1) { $fail.Add("地图或殖民者不一致 $key") }
    }
    foreach ($row in $samples) {
        $pawnIds=$row.PawnIds -split ','
        if ([int]$row.Colonists -le 0 -or [int]$row.Things -le 0 -or
            $pawnIds.Count -ne [int]$row.Colonists -or @($pawnIds|Sort-Object -Unique).Count -ne $pawnIds.Count) {
            $fail.Add("地图或殖民者计数异常 $($row.Stage)")
        }
        $items=@(Import-Csv -LiteralPath "$owner/$($row.Stage)-items.tsv" -Delimiter "`t")
        foreach ($count in 'Stacks','Units') {
            if ([long]($items | Measure-Object $count -Sum).Sum -ne [long]$row.$count) {
                $fail.Add("明细与物品总数不符 $($row.Stage) $count")
            }
        }
    }
    if ((Get-FileHash -LiteralPath "$owner/before-items.tsv").Hash -ne
        (Get-FileHash -LiteralPath "$owner/reloaded-items.tsv").Hash) { $fail.Add('读档前后物品分类或数量变化') }
    if ([long]$samples[1].Tick -lt [long]$samples[0].Tick -or [long]$samples[2].Tick - [long]$samples[1].Tick -lt 120) {
        $fail.Add('读档时间倒退或推进不足 120 刻')
    }
} catch { $fail.Add($_.Exception.Message) }
$report=[ordered]@{
    Run=$Run; PairRun=$PairRun; Stop=$Stop; ExitCode=$ExitCode
    Status=$(if ($fail.Count) {'FAIL'} elseif ($signals.Errors -gt 0 -or $signals.RefWarnings -gt 0 -or $risks.Count) {'REVIEW'} else {'PASS'})
    SaveReloadPassed=($fail.Count -eq 0); Packs=$loaded.Count; Workshop=$workshop.Count
    Save=$save; Samples=$samples; DrugRisks=$risks; Signals=$signals; PairSignals=$pairSignals; Failures=$fail.ToArray()
}
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath "$Run/reload-control.json" -Encoding utf8NoBOM
[PSCustomObject]$report
if ($fail.Count) { throw "独立存读档校验失败，详见 $Run/reload-control.json" }
