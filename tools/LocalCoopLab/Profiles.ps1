function Get-LabAudioPreferences {
    $prefs = Join-Path $env:USERPROFILE 'AppData/LocalLow/Ludeon Studios/RimWorld by Ludeon Studios/Config/Prefs.xml'
    if (!(Test-Path -LiteralPath $prefs -PathType Leaf)) { return '' }
    try {
        $doc = [xml][IO.File]::ReadAllText($prefs)
        $culture = [Globalization.CultureInfo]::InvariantCulture
        $audio = foreach ($name in 'volumeMaster','volumeGame','volumeAmbient','volumeMusic','volumeUI') {
            $node = $doc.SelectSingleNode("/PrefsData/$name")
            [float]$value = 0
            if ($node -and [float]::TryParse($node.InnerText, [Globalization.NumberStyles]::Float, $culture, [ref]$value) -and
                $value -ge 0 -and $value -le 1) {
                "<$name>$($value.ToString($culture))</$name>"
            }
        }
        return ($audio -join [Environment]::NewLine)
    } catch { return '' }
}

function New-LabProfile {
    param([string]$Run, [ValidateSet('Owner','Friend')][string]$Role, [switch]$AutoProbe, [switch]$FullMods, [string]$WorkshopList)
    $folder = Join-Path $Run $Role
    $config = Join-Path $folder 'Config'
    if ((Test-Path -LiteralPath $folder) -or $folder.Contains('=')) { throw 'Test directory must be new, without an equals sign.' }
    [IO.Directory]::CreateDirectory($config) | Out-Null
    $owner = $Role -eq 'Owner'
    $port = if ($owner) { 35770 } else { 35771 }
    $left = if ($owner) { 8 } else { 1160 }
    $utf8 = [Text.UTF8Encoding]::new($false)
    $mods = @'
<?xml version="1.0" encoding="utf-8"?>
<ModsConfigData>
  <version>1.7.5041 rev1065</version>
  <activeMods>
    <li>brrainz.harmony</li>
    <li>ludeon.rimworld</li>
    <li>rimsphere.multiplayer</li>
  </activeMods>
  <knownExpansions>
    <li>ludeon.rimworld.royalty</li>
    <li>ludeon.rimworld.ideology</li>
    <li>ludeon.rimworld.biotech</li>
    <li>ludeon.rimworld.anomaly</li>
    <li>ludeon.rimworld.odyssey</li>
  </knownExpansions>
</ModsConfigData>
'@
    if ($WorkshopList) {
        if (!$AutoProbe -or (Split-Path -Leaf $Run) -notlike 'Probe-*') { throw '工坊批次仅用于隔离测试。' }
        $ids = @(Get-Content -LiteralPath $WorkshopList | ForEach-Object { $_.Trim().ToLowerInvariant() } | Where-Object { $_ })
        if ($ids -contains 'woolstrand.realruins' -and $ids -contains 'garethp.modlistconfigurator' -and
            $ids -contains 'ferny.modconfigs') {
            throw '自动预设会覆盖 Real Ruins 离线配置，请把预设放入独立批次。'
        }
        if ($ids -notcontains 'ludeon.rimworld' -or $ids -notcontains 'brrainz.harmony' -or
            $ids -contains 'rimsphere.localprobe' -or $ids -contains 'rimsphere.multiplayer' -or
            @($ids | Sort-Object -Unique).Count -ne $ids.Count) { throw '检查组内前置、重号或重复测试工具。' }
        $doc = [xml]$mods
        $active = $doc.SelectSingleNode('/ModsConfigData/activeMods')
        $active.RemoveAll()
        $examples = @('rimsphere.example.buildingsetting','rimsphere.example.quicksync')
        $ordered = @($ids | Where-Object { $_ -notin $examples }) + @('rimsphere.multiplayer')
        $ordered += @($ids | Where-Object { $_ -in $examples })
        # Match the playable load order from WorkshopLab/export_config.py.
        if ($ids -contains 'ferny.loadthemlast') {
            foreach ($last in 'sk.noambient','vr.missilegirl') {
                if ($ids -contains $last) {
                    $ordered = @($ordered | Where-Object { $_ -ne $last }) + @($last)
                }
            }
        }
        foreach ($ident in ($ordered + @('rimsphere.localprobe'))) {
            $child = $doc.CreateElement('li')
            $child.InnerText = $ident
            [void]$active.AppendChild($child)
        }
        # Respect the locally installed load-last rules before the first boot.
        if ($ids -contains 'ferny.loadthemlast') {
            foreach ($last in 'sk.noambient','vr.missilegirl') {
                $node = $active.SelectSingleNode("li[text()='$last']")
                if ($node) { [void]$active.AppendChild($node) }
            }
        }
        $doc.Save((Join-Path $config 'ModsConfig.xml'))
        if ($ids -contains 'woolstrand.realruins') {
            $offline = '<SettingsBlock><ModSettings Class="RealRuins.RealRuins_ModSettings"><offlineMode>true</offlineMode><allowUploads>false</allowUploads><allowDownloads>false</allowDownloads></ModSettings></SettingsBlock>'
            [IO.File]::WriteAllText((Join-Path $config 'Mod_1552146295_RealRuins_Mod.xml'), $offline, $utf8)
        }
        Write-Host "$Role 工坊批次 $WorkshopList 含本体及 DLC 共 $($ids.Count) 项，另加载联机与探针。"
    } elseif ($FullMods) {
        if ($AutoProbe -and (Split-Path -Leaf $Run) -notlike 'Probe-*') { throw '自动操作助手只能加载到隔离测试目录。' }
        $source = Join-Path $env:USERPROFILE 'AppData/LocalLow/Ludeon Studios/RimWorld by Ludeon Studios/Config'
        $list = Join-Path $source 'ModsConfig.xml'
        $ids = @(([xml](Get-Content -LiteralPath $list -Raw)).ModsConfigData.activeMods.li)
        if ($ids -notcontains 'rimsphere.multiplayer' -or $ids -notcontains 'brrainz.harmony') {
            throw '日常配置缺少星环共境或 Harmony。未启用精简配置。'
        }
        if ($AutoProbe) {
            $profileMods = [xml][IO.File]::ReadAllText($list)
            if ($ids -notcontains 'rimsphere.localprobe') {
                $entry = $profileMods.CreateElement('li')
                $entry.InnerText = 'rimsphere.localprobe'
                [void]$profileMods.ModsConfigData.activeMods.AppendChild($entry)
            }
            $profileMods.Save((Join-Path $config 'ModsConfig.xml'))
        } else {
            Copy-Item -LiteralPath $list -Destination $config
        }
        # Preserve installed mod preferences, never the original multiplayer
        # account, game saves, save manager paths or general window settings.
        foreach ($file in Get-ChildItem -LiteralPath $source -Filter 'Mod_*.xml' -File) {
            if ($file.Name -notmatch '^Mod_(\d+)_' -or $file.Name -match 'RimSaves|RimSphere') { continue }
            if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
            if ([IO.File]::ReadAllText($file.FullName) -match 'password|passwd|credential|token|secret|api[_-]?key|account|steam[_-]?id|player[_-]?id|authorization|cookie') { continue }
            Copy-Item -LiteralPath $file.FullName -Destination $config
        }
        $hud = Join-Path $source 'RimHUD'
        if (Test-Path -LiteralPath $hud -PathType Container) {
            [IO.Directory]::CreateDirectory((Join-Path $config 'RimHUD')) | Out-Null
            Get-ChildItem -LiteralPath $hud -Filter '*.xml' -File | Copy-Item -Destination (Join-Path $config 'RimHUD')
        }
        Write-Host "$Role 已按正式配置启用 $($ids.Count) 项（含本体及 DLC）。"
    } else {
        if ($AutoProbe) { $mods = $mods.Replace('</activeMods>','  <li>rimsphere.localprobe</li></activeMods>') }
        [IO.File]::WriteAllText((Join-Path $config 'ModsConfig.xml'), $mods, $utf8)
    }
    $audio = if ($AutoProbe) { '<volumeMaster>0</volumeMaster>' } else { Get-LabAudioPreferences }
    $preferences = @"
<?xml version="1.0" encoding="utf-8"?>
<PrefsData>
  <fullscreen>False</fullscreen>
  <screenWidth>1152</screenWidth><screenHeight>768</screenHeight>
  <windowPositionX>$left</windowPositionX><windowPositionY>45</windowPositionY>
  <scaleRelativeToSystem>False</scaleRelativeToSystem><uiScale>1</uiScale>
  <runInBackground>True</runInBackground>
  $audio
  <langFolderName>ChineseSimplified (简体中文)</langFolderName>
</PrefsData>
"@
    [IO.File]::WriteAllText((Join-Path $config 'Prefs.xml'), $preferences, $utf8)
    $settings = @"
<?xml version="1.0" encoding="utf-8"?>
<SettingsBlock>
  <ModSettings Class="RimSphere.Client.RimSphereSettings">
    <playerName>$Role</playerName><lastServerAddress>127.0.0.1:$port</lastServerAddress>
    <autoReconnectOnLoad>False</autoReconnectOnLoad><allowCoopJoinDefault>True</allowCoopJoinDefault>
  </ModSettings>
</SettingsBlock>
"@
    [IO.File]::WriteAllText((Join-Path $config 'Mod_RimSphere_RimSphereMod.xml'), $settings, $utf8)
    return $folder
}

function Start-LabGame {
    param([string]$Game, [string]$Profile, [switch]$Quick, [switch]$BootProbe, [switch]$AutoProbe, [switch]$Render, [switch]$Hidden)
    $options = @(('"-savedatafolder=' + $Profile + '"'), '-NoFileLog', '-NoCrashDialog')
    if ($BootProbe) {
        if (!$Render) { $options += '-Headless' }
        $options += '-QuitAfterBoot'
    }
    if ($AutoProbe) {
        if (!$Render) { $options += '-Headless' }
        $options += ('-CoopLab' + (Split-Path $Profile -Leaf))
    }
    if ($Quick) { $options += '-quicktest' }
    $launch = @{
        FilePath = Join-Path $Game 'RimWorld.exe'
        WorkingDirectory = $Game
        ArgumentList = $options
        RedirectStandardOutput = Join-Path $Profile 'output.log'
        RedirectStandardError = Join-Path $Profile 'errors.log'
        PassThru = $true
    }
    if ($Hidden -or $BootProbe -or ($AutoProbe -and !$Render)) { $launch.WindowStyle = 'Hidden' }
    Start-Process @launch
}
