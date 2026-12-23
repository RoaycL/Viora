param(
    [Parameter(Mandatory)][ValidateSet(960,1600)][int]$Width,
    [Parameter(Mandatory)][ValidateSet(540,900)][int]$Height,
    [Parameter(Mandatory)][ValidateSet('baseline','candidate')][string]$Expected,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{64}\z')][string]$StageHash
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    -not [Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0 -or
    (Get-Process Viora.Native.Windows -ErrorAction SilentlyContinue)) { throw 'Requires an empty hosted Windows desktop.' }
$stage = Join-Path $env:RUNNER_TEMP 'viora-native'
$report = & dotnet run --no-restore --file (Join-Path $PSScriptRoot 'VerifyWindowsStage.cs') -- $stage '1.0.0.0'
if ($LASTEXITCODE -ne 0) { throw 'Independent inventory failed.' }
$identity = ($report -join [Environment]::NewLine) | ConvertFrom-Json
if ($identity.tree_sha256 -cne $StageHash -or $identity.architecture -cne 'win-x64' -or
    $identity.configuration -cne 'Release' -or $identity.entry_point -cne 'Viora.Native.Windows.exe') {
    throw 'Not the verified ordinary Release entry point.'
}
Add-Type -AssemblyName System.Drawing,UIAutomationClient,UIAutomationTypes
Add-Type -Path @((Join-Path $PSScriptRoot 'WindowsReleaseDesktop.cs'), (Join-Path $PSScriptRoot 'SettingsCategoryProbe.cs'), (Join-Path $PSScriptRoot 'WindowsExactPlayerHeader.cs')) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
if (-not [WindowsReleaseDesktop]::InputDesktopReady()) { throw 'Interactive desktop unavailable.' }
$profile = Join-Path $env:RUNNER_TEMP ('viora-settings-focus-' + [Guid]::NewGuid().ToString('N'))
$known = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'Viora.NativePreview'
$isolated = Join-Path $profile 'Local\Viora.NativePreview'
if ((Test-Path -LiteralPath $known) -or (Test-Path -LiteralPath $isolated)) { throw 'Expected fresh owned preference roots.' }
$button = [Windows.Automation.ControlType]::Button
$text = [Windows.Automation.ControlType]::Text
function Wait-Probe([string]$Label, [int]$Ms, [scriptblock]$Read) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.ElapsedMilliseconds -lt $Ms) {
        $v = & $Read
        if ($v) { return $v }
        if ($null -ne $job.NativeExitCode(0)) { throw "Owned app exited before $Label." }
        Start-Sleep -Milliseconds 65
    }
    $focused = [Windows.Automation.AutomationElement]::FocusedElement
    $focusedName = if ($null -ne $focused -and $focused.Current.ProcessId -eq $appPid) { $focused.Current.Name } else { '<outside>' }
    throw "Timeout waiting for $Label; owned-focus=$focusedName."
}
function Get-OwnedControl($type, [string]$name) {
    $match = [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]] @(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, $type),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name)))
    $elements = $ui.FindAll([Windows.Automation.TreeScope]::Descendants, $match)
    if ($elements.Count -gt 1) { throw "Ambiguous Settings target: $name." }
    if ($elements.Count -eq 1 -and $elements[0].Current.ProcessId -eq $appPid) { return $elements[0] }
}
function Has-SettingsFocus($control) {
    if ($null -eq $control -or -not $control.Current.IsEnabled -or -not $control.Current.HasKeyboardFocus -or
        $control.Current.IsOffscreen -or [WindowsReleaseDesktop]::GetForegroundWindow() -ne $shell) { return $false }
    $focused = [Windows.Automation.AutomationElement]::FocusedElement
    return $null -ne $focused -and ($focused.GetRuntimeId() -join ',') -ceq ($control.GetRuntimeId() -join ',')
}
function Press-SettingsKey([string]$key) { [WindowsReleaseDesktop]::OwnedSettingsKey($shell, $appPid, $key) }
function Assert-Selection([string]$where, [string]$category) {
    $null = Wait-Probe "$where current classification and actual panel" 3500 {
        $playing = Get-OwnedControl $button '跟随片源'
        $appearance = Get-OwnedControl $button '默认'
        $names = @{ '播放' = '当前分类'; '界面与窗口' = '' }
        if ($category -ceq '界面与窗口') { $names['播放'] = ''; $names['界面与窗口'] = '当前分类' }
        $playStatus = [string]$play.Current.ItemStatus
        $lookStatus = [string]$look.Current.ItemStatus
        $panelMatches = if ($category -ceq '播放') { $null -ne $playing -and $null -eq $appearance } else { $null -eq $playing -and $null -ne $appearance }
        $panelMatches -and $playStatus -ceq $names['播放'] -and $lookStatus -ceq $names['界面与窗口']
    }
    Write-Host ("VIORA_SETTINGS_CATEGORY: {0}x{1} @96dpi {2} active={3}" -f $Width,$Height,$where,$category)
}
$job = $null
$desktop = [WindowsExactPlayerHeader+CaptureDesktop]::new()
try {
    $job = [WindowsReleaseDesktop+Launch]::new((Join-Path $stage 'Viora.Native.Windows.exe'), $stage, $profile)
    $appPid = $job.Process.Id
    $shell = Wait-Probe 'ordinary native shell' 25000 {
        $matches = @([WindowsReleaseDesktop]::Windows() | Where-Object {
            [WindowsReleaseDesktop]::Owns($_, $appPid) -and [WindowsReleaseDesktop]::Title($_) -ceq 'Viora · 原生预览'
        })
        if ($matches.Count -gt 1) { throw 'Ambiguous owned shell.' }
        if ($matches.Count -eq 1) { $matches[0] }
    }
    $null = [WindowsReleaseDesktop]::ShowWindow($shell, 9)
    $null = [WindowsReleaseDesktop]::SetForegroundWindow($shell)
    $null = Wait-Probe 'owned foreground shell' 3000 { [WindowsReleaseDesktop]::GetForegroundWindow() -eq $shell }
    for ($i = 0; $i -lt 3; $i++) {
        [WindowsExactPlayerHeader]::Resize($shell, $appPid, $Width, $Height)
        Start-Sleep -Milliseconds 350
        if ([WindowsExactPlayerHeader]::HasClientSize($shell, $appPid, $Width, $Height)) { break }
    }
    $client = [WindowsExactPlayerHeader]::ClientOnScreen($shell, $appPid, $Width, $Height)
    Write-Host ('VIORA_SETTINGS_CLIENT: {0}x{1} at 96 DPI, owned and fully in work area' -f $client.Width,$client.Height)
    $ui = [Windows.Automation.AutomationElement]::FromHandle($shell)
    $settings = Wait-Probe 'enabled Settings navigation' 5000 { Get-OwnedControl $button '设置' }
    $settings.SetFocus()
    $null = Wait-Probe 'exact Settings navigation focus' 3000 { Has-SettingsFocus $settings }
    [WindowsReleaseDesktop]::ActivateFocusedButton($shell, $appPid, [IntPtr]::Zero)
    $play = Wait-Probe 'enabled Playback category' 5000 { Get-OwnedControl $button '播放' }
    $look = Wait-Probe 'enabled Appearance category' 5000 { Get-OwnedControl $button '界面与窗口' }
    $disabled = Wait-Probe 'disabled category discoverable' 3000 { Get-OwnedControl $button '片头片尾' }
    if (-not $play.Current.IsEnabled -or -not $look.Current.IsEnabled -or $disabled.Current.IsEnabled) {
        throw 'Unexpected category enablement.'
    }
    Assert-Selection 'opening Settings' '播放'
    $editor=Wait-Probe 'search editor' 3500 {Get-OwnedControl ([Windows.Automation.ControlType]::Edit) '搜索设置'}
    $value=$editor.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    # SetValue supplies committed text only, not Pinyin/TSF composition.
    $editor.SetFocus()
    $null=Wait-Probe 'owned editor before navigating' 3500 {Has-SettingsFocus $editor}
    $value.SetValue('navigation')
    $navHit=Wait-Probe 'Appearance search result' 3500 {Get-OwnedControl $button '左侧导航栏，界面与窗口'}
    $navHit.SetFocus()
    $null=Wait-Probe 'Appearance result focused' 3500 {Has-SettingsFocus $navHit}
    Press-SettingsKey 'Enter'
    $null=Wait-Probe 'empty focused editor' 3500 {(Has-SettingsFocus $editor) -and $value.Current.Value -ceq ''}
    Assert-Selection 'starting from Appearance' '界面与窗口'
    foreach ($q in @('字幕 繁体','内封','内封 字幕','内嵌','内封 秒','内嵌 导航','字幕 内封')) {
        # Empty first and observe the old results disappear. Otherwise consecutive queries could pass on stale UIA.
        $value.SetValue('')
        $null=Wait-Probe 'category rail restored before next query' 3500 {
            (Has-SettingsFocus $editor) -and $value.Current.Value -ceq '' -and -not $look.Current.IsOffscreen -and
                -not (Get-OwnedControl $button '默认字幕，播放')
        }
        $match=($q -ceq '字幕 繁体') -or (($Expected -ceq 'candidate') -and $q -cin @('内封','内封 字幕','内嵌','字幕 内封'))
        $value.SetValue($q)
        $null=Wait-Probe 'committed query shows exact positive or negative state' 3500 {
            if ($value.Current.Value -cne $q -or -not (Has-SettingsFocus $editor)) {return $false}
            $hit=Get-OwnedControl $button '默认字幕，播放'
            $none=Get-OwnedControl $text '没有找到已接入的设置'
            if ((Get-OwnedControl $button '快进 / 快退步长，播放') -or (Get-OwnedControl $button '左侧导航栏，界面与窗口')) {return $false}
            if ($match) {return $null -ne $hit -and $hit.Current.IsEnabled -and -not $hit.Current.IsOffscreen -and $null -eq $none}
            return $null -eq $hit -and $null -ne $none -and -not $none.Current.IsOffscreen
        }
        if (-not (Get-OwnedControl $button '默认') -or (Get-OwnedControl $button '跟随片源')) {throw 'Query alone changed the right pane.'}
        Write-Host ("VIORA_EMBEDDED_RESULT: {0} {1}x{2} query={3} subtitleHit={4} pane=Appearance" -f $Expected,$Width,$Height,$q,$match)
    }
    if ($Expected -ceq 'candidate') {
        # At this point the last query is '字幕 内封'; ordinary Tab/Enter must activate the actual result.
        $hit=Get-OwnedControl $button '默认字幕，播放'
        Press-SettingsKey 'Tab'
        $null=Wait-Probe 'actual subtitle result reached by Tab' 3500 {Has-SettingsFocus $hit}
        Press-SettingsKey 'Enter'
        $null=Wait-Probe 'editor restored after activating result' 3500 {(Has-SettingsFocus $editor) -and $value.Current.Value -ceq ''}
        Assert-Selection 'embedded result opens actual Playback settings' '播放'
    }
    if ((Test-Path -LiteralPath $known) -or (Test-Path -LiteralPath $isolated)) { throw 'Navigation touched the preference roots.' }
    if (-not [WindowsReleaseDesktop]::Close($shell, $appPid) -or $job.NativeExitCode(6000) -ne 0) {
        throw 'Exact owned ordinary Release did not close normally.'
    }
    if ((Test-Path -LiteralPath $known) -or (Test-Path -LiteralPath $isolated)) { throw 'Normal exit wrote a preference root.' }
    Write-Host ("VIORA_SETTINGS_PROFILE: {0}x{1} both fresh preference roots absent before and after normal close" -f $Width,$Height)
    Write-Host ("VIORA_SETTINGS_CATEGORY_RESULT: {0}x{1} {2} embedded subtitle positive/negative queries verified" -f $Width,$Height,$Expected)
} finally {
    try { if ($null -ne $job) { $job.Dispose() } }
    finally { $desktop.Dispose() }
}
