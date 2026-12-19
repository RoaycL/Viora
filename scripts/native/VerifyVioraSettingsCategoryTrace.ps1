param(
    [Parameter(Mandatory)][ValidateSet(960,1600)][int]$Width,
    [Parameter(Mandatory)][ValidateSet(540,900)][int]$Height,
    [Parameter(Mandatory)][ValidateSet('mismatch','parity')][string]$Expected,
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
$shell = [IntPtr]::Zero
$appPid = 0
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
    $play.SetFocus() # Establish only the current source row; no product input mode flag is injected.
    $null = Wait-Probe 'Playback category focused' 3500 { Has-SettingsFocus $play }
    Press-SettingsKey 'Tab'
    $null = Wait-Probe 'actual Tab focused Appearance (no Enter)' 3500 { Has-SettingsFocus $look }
    Start-Sleep -Milliseconds 350
    if ($Expected -ceq 'mismatch') { Assert-Selection 'Tab onto Appearance without activation' '播放' }
    else { Assert-Selection 'Tab onto Appearance without activation' '界面与窗口' }
    Press-SettingsKey 'BackTab'
    $null = Wait-Probe 'actual Shift+Tab focused Playback' 3500 { Has-SettingsFocus $play }
    Assert-Selection 'Shift+Tab back to Playback' '播放'
    if ($Expected -ceq 'parity') {
        for ($fast = 0; $fast -lt 3; $fast++) {
            if (-not (Has-SettingsFocus $play)) { throw 'Expected Playback focus before the contiguous keyboard pair.' }
            [WindowsReleaseDesktop]::OwnedSettingsFastTabRight($shell, $appPid)
            $null = Wait-Probe 'first Right immediately following Tab enters the real Appearance panel' 3500 {
                Has-SettingsFocus (Get-OwnedControl $button '默认')
            }
            Assert-Selection "contiguous real Tab then first Right, round $fast" '界面与窗口'
            $look.SetFocus()
            $null = Wait-Probe 'Appearance category focus before reverse traverse' 3500 { Has-SettingsFocus $look }
            Press-SettingsKey 'BackTab'
            $null = Wait-Probe 'reversed contiguous case returns to Playback category' 3500 { Has-SettingsFocus $play }
            Assert-Selection 'reversed contiguous case selects Playback' '播放'
        }
        # Test external/UIA focus after a real keyboard key to catch a sticky keyboard-mode decision.
        $look.SetFocus()
        $null = Wait-Probe 'external direct UIA focus on Appearance' 3500 { Has-SettingsFocus $look }
        Start-Sleep -Milliseconds 250
        Assert-Selection 'external focus does not select Appearance' '播放'
        $play.SetFocus()
        $null = Wait-Probe 'external direct UIA focus on current Playback' 3500 { Has-SettingsFocus $play }
        Press-SettingsKey 'Tab'
        $null = Wait-Probe 'real second Tab focuses Appearance' 3500 { Has-SettingsFocus $look }
        Assert-Selection 'repeat real Tab selects Appearance' '界面与窗口'
        Press-SettingsKey 'Right'
        $standard = Wait-Probe 'Right enters existing Appearance panel' 3500 {
            $node = Get-OwnedControl $button '默认'
            if (Has-SettingsFocus $node) { $node }
        }
        Assert-Selection 'Right retains Appearance selection' '界面与窗口'
        Press-SettingsKey 'Left'
        $null = Wait-Probe 'existing Left returns to the outer Settings navigation' 3500 { Has-SettingsFocus $settings }
        Assert-Selection 'outer rail focus retains Appearance selection' '界面与窗口'
        Press-SettingsKey 'Right'
        $null = Wait-Probe 'existing outer Settings Right restores panel control' 3500 { Has-SettingsFocus $standard }

        # Real mouse move alone cannot select, while the subsequent real click still does.
        $bounds = $play.Current.BoundingRectangle
        if ($play.Current.IsOffscreen -or $bounds.IsEmpty) { throw 'Expected a visible Playback pointer target.' }
        $x = [int][Math]::Floor($bounds.Left + $bounds.Width / 2)
        $y = [int][Math]::Floor($bounds.Top + $bounds.Height / 2)
        if (-not $client.Contains($x, $y)) { throw 'Expected the exact owned client pointer target.' }
        [WindowsReleaseDesktop]::PointAtLibraryRow($shell, $appPid, $x, $y)
        Start-Sleep -Milliseconds 220
        Assert-Selection 'real pointer hover does not select Playback' '界面与窗口'
        [WindowsReleaseDesktop]::ClickLibraryRow($shell, $appPid, $x, $y)
        Assert-Selection 'real pointer click selects Playback' '播放'

        # Current branch has no bespoke Up/Down handler for category rows. Observe stock arrows
        # without requiring new arrows behavior; if WinUI moves to an enabled row selection follows it.
        $play.SetFocus()
        $null = Wait-Probe 'before native arrow test' 3500 { Has-SettingsFocus $play }
        Press-SettingsKey 'Down'
        Start-Sleep -Milliseconds 300
        if (Has-SettingsFocus $look) { Assert-Selection 'native Down moves to and selects Appearance' '界面与窗口' }
        else { Assert-Selection 'stock Down stays in Playback' '播放' }
        $selectedBeforeUp = if ([string]$look.Current.ItemStatus -ceq '当前分类') { '界面与窗口' } else { '播放' }
        Press-SettingsKey 'Up'
        Start-Sleep -Milliseconds 300
        if (Has-SettingsFocus $look) { Assert-Selection 'native Up targets Appearance' '界面与窗口' }
        elseif (Has-SettingsFocus $play) { Assert-Selection 'native Up targets Playback' '播放' }
        else { Assert-Selection 'native Up outside category rows does not select' $selectedBeforeUp }

        # Reactivate Playback explicitly before testing independent subtitle help and section search.
        $play.SetFocus()
        $null = Wait-Probe 'Playback category for existing controls check' 3500 { Has-SettingsFocus $play }
        if ([string]$play.Current.ItemStatus -cne '当前分类') { Press-SettingsKey 'Enter' }
        Assert-Selection 'Playback for help and search check' '播放'
        $info = Wait-Probe 'subtitle InfoTip control' 3500 { Get-OwnedControl $button '默认字幕说明' }
        $info.SetFocus()
        $null = Wait-Probe 'InfoTip button exact focus' 3500 { Has-SettingsFocus $info }
        Press-SettingsKey 'Enter'
        $helpLabel = [string]$info.Current.HelpText
        if (-not $helpLabel.StartsWith('从下次打开本地视频起生效。')) { throw 'Subtitle InfoTip accessibility description is wrong.' }
        $null = Wait-Probe 'explicit owned InfoTip text' 3500 { Get-OwnedControl $text $helpLabel }
        Press-SettingsKey 'Escape'
        $null = Wait-Probe 'InfoTip closes on Escape without leaving Settings' 3500 {
            -not (Get-OwnedControl $text $helpLabel) -and (Get-OwnedControl $button '播放')
        }
        Assert-Selection 'subtitle InfoTip dismissal leaves Playback selected' '播放'
        $editor = Wait-Probe 'real Settings search editor' 3500 { Get-OwnedControl ([Windows.Automation.ControlType]::Edit) '搜索设置' }
        $editor.SetFocus()
        $null = Wait-Probe 'exact native search editor focus' 3500 { Has-SettingsFocus $editor }
        $value = $editor.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
        $value.SetValue('navigation')
        $result = Wait-Probe 'real Settings navigation-search result' 3500 { Get-OwnedControl $button '左侧导航栏，界面与窗口' }
        $result.SetFocus()
        $null = Wait-Probe 'exact search result focus' 3500 { Has-SettingsFocus $result }
        Press-SettingsKey 'Enter'
        $null = Wait-Probe 'search routes and puts focus back in an inert empty editor' 3500 {
            (Has-SettingsFocus $editor) -and $value.Current.Value -ceq ''
        }
        Assert-Selection 'search result still routes to Appearance' '界面与窗口'
        if ($disabled.Current.IsEnabled -or $disabled.Current.HasKeyboardFocus) {
            throw 'The unimplemented category was enabled or received focus.'
        }
    }
    if ((Test-Path -LiteralPath $known) -or (Test-Path -LiteralPath $isolated)) { throw 'Navigation touched the preference roots.' }
    if (-not [WindowsReleaseDesktop]::Close($shell, $appPid) -or $job.NativeExitCode(6000) -ne 0) {
        throw 'Exact owned ordinary Release did not close normally.'
    }
    Write-Host ("VIORA_SETTINGS_CATEGORY_RESULT: {0}x{1} {2} exact client/hold/Tab/ShiftTab verified" -f $Width,$Height,$Expected)
} finally {
    try {
        if ($null -ne $job) {
            try {
                if ($null -eq $job.NativeExitCode(0) -and $shell -ne [IntPtr]::Zero -and
                    [WindowsReleaseDesktop]::Owns($shell,$appPid)) {
                    $null = [WindowsReleaseDesktop]::Close($shell,$appPid)
                    $null = $job.NativeExitCode(6000)
                }
                $trace = Join-Path $profile 'Temp\viora-settings-focus-trace.tsv'
                if ((Test-Path -LiteralPath $trace) -and (Get-Item -LiteralPath $trace).Length -le 65536) {
                    Write-Host 'CATEGORY_PROBE_SCHEMA: sequence|timestamp|phase|owner|index|revision|a|b|flags|detail|receiptOrigin'
                    foreach ($line in [IO.File]::ReadAllLines($trace)) {
                        if ($line -cnotmatch '\ACATEGORY_PROBE\|[0-9]+\|[0-9]+\|[A-Za-z]+\|(-?[0-9]+\|){6}-?[0-9]+\z') {
                            throw 'Non-probe data in the expected trace.'
                        }
                        Write-Host $line
                    }
                } else { Write-Warning 'Category diagnostic trace did not close cleanly.' }
            } finally { $job.Dispose() }
        }
    } finally { $desktop.Dispose() }
}
