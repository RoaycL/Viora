[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{64}\z')][string]$ExpectedStageTree,
    [ValidateSet('LocalFile', 'SeekImport')][string]$Scenario = 'LocalFile'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop' -or $PSVersionTable.PSVersion.Major -ne 5 -or
    $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    -not [Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0 -or
    -not [Globalization.CultureInfo]::CurrentUICulture.Name.StartsWith('en-') -or
    $env:RUNNER_TEMP -notmatch '^[A-Za-z]:\\') {
    throw 'Release UI verification requires the disposable English interactive Windows GitHub-hosted runner.'
}
if (Get-Process -Name 'Viora.Native.Windows' -ErrorAction SilentlyContinue) { throw 'Expected no other native Viora process.' }

$stage = Join-Path $env:RUNNER_TEMP 'viora-native'
# The caller has already run this inventory and verified the Release stage.
$verify = Join-Path $PSScriptRoot 'VerifyWindowsStage.cs'
$report = & dotnet run --no-restore --file $verify -- $stage '1.0.0.0'
if ($LASTEXITCODE -ne 0) { throw 'Independent Windows stage preflight failed.' }
$stageInfo = ($report -join [Environment]::NewLine) | ConvertFrom-Json
if ($stageInfo.configuration -cne 'Release' -or $stageInfo.architecture -cne 'win-x64' -or
    $stageInfo.entry_point -cne 'Viora.Native.Windows.exe' -or $stageInfo.tree_sha256 -cne $ExpectedStageTree) {
    throw 'The expected Release x64 stage and exact tree SHA-256 did not match.'
}

$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
if ($Scenario -eq 'LocalFile') {
    $asset = Join-Path $repo 'native\fixtures\windows-release-ui.mp4.b64'
    if ((Get-Item -LiteralPath $asset).Length -gt 24576) { throw 'Unexpected synthetic fixture length.' }
    $clip = [Convert]::FromBase64String([IO.File]::ReadAllText($asset))
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $hash = [BitConverter]::ToString($sha.ComputeHash($clip)).Replace('-', '') }
    finally { $sha.Dispose() }
    if ($clip.Length -ne 16029 -or $hash -cne 'BCEE013714D5084FC8BCF41A654E66E982D1C25259C563D651D8C7E8CE1C6C87') {
        throw 'Synthetic fixture SHA-256 did not match.'
    }
}
$known = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
$profile = [IO.Path]::GetFullPath($env:USERPROFILE).TrimEnd('\')
if (-not $known.StartsWith("$profile\", [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Expected the disposable runner LocalAppData profile.'
}
# Known folders can ignore environment overrides. Each scenario requires its
# own unused root; SeekImport checks Viora.NativePreview below and does not
# inspect or reset playback's separate Viora.Native.Windows directory.
if ($Scenario -eq 'LocalFile' -and (Test-Path -LiteralPath (Join-Path $known 'Viora.Native.Windows'))) {
    throw 'The runner Viora playback profile is not fresh.'
}

Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
Add-Type -Path (Join-Path $PSScriptRoot 'WindowsReleaseDesktop.cs')
if (-not [WindowsReleaseDesktop]::InputDesktopReady()) { throw 'Input desktop is locked or not interactive.' }

function Wait-For([string]$Step, [int]$Ms, [scriptblock]$Read) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($job.Process.HasExited) { throw "App exited during $Step." }
        try {
            $result = & $Read
            if ($result) { return $result }
        } catch [System.Windows.Automation.ElementNotAvailableException] {
            # A closed picker/player may invalidate one sample.
        }
        Start-Sleep -Milliseconds 80
    } while ($watch.ElapsedMilliseconds -lt $Ms)
    throw "Timed out: $Step."
}
function Get-ExactWindow([string]$Title) {
    $match = @([WindowsReleaseDesktop]::Windows() | Where-Object {
        [WindowsReleaseDesktop]::Owns($_, $appPid) -and [WindowsReleaseDesktop]::Title($_) -ceq $Title
    })
    if ($match.Count -gt 1) { throw 'Ambiguous app window.' }
    if ($match.Count -eq 1) { return $match[0] }
}
function Get-Control($Root, $Type, [string]$Name = '', [string]$AutomationId = '') {
    $props = @(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, $Type)
    )
    if ($Name) {
        $props += [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Name)
    }
    if ($AutomationId) {
        $props += [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
    }
    $condition = $props[0]
    if ($props.Count -gt 1) { $condition = [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]$props) }
    $items = $Root.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)
    if ($items.Count -gt 1) { throw 'Ambiguous automation target.' }
    if ($items.Count -eq 1 -and $items[0].Current.IsEnabled -and -not $items[0].Current.IsOffscreen) { return $items[0] }
}
function Has-ExactButtonFocus([IntPtr]$Window, $Control, [string]$Identity) {
    $focused = [Windows.Automation.AutomationElement]::FocusedElement
    return $null -ne $focused -and ($focused.GetRuntimeId() -join ',') -ceq $Identity -and
        $Control.Current.HasKeyboardFocus -and $Control.Current.IsEnabled -and
        -not $Control.Current.IsOffscreen -and [WindowsReleaseDesktop]::GetForegroundWindow() -eq $Window
}
function Activate-Button([string]$Step, [IntPtr]$Window, $Control, [IntPtr]$DialogOwner = [IntPtr]::Zero) {
    Write-Host "Release UI: $Step (single focused keyboard activation)"
    if (-not [WindowsReleaseDesktop]::InputTarget($Window, $appPid, $DialogOwner)) {
        throw "Unexpected target ownership: $Step."
    }
    $null = [WindowsReleaseDesktop]::SetForegroundWindow($Window)
    $null = Wait-For "$Step foreground" 3000 {
        [WindowsReleaseDesktop]::GetForegroundWindow() -eq $Window
    }
    $runtimeId = $Control.GetRuntimeId() -join ','
    if (-not $runtimeId) { throw "Missing accessibility identity: $Step." }
    try { $Control.SetFocus() }
    catch { throw "Could not focus scoped button: $Step (HRESULT $($_.Exception.GetBaseException().HResult)). No key sent." }
    $null = Wait-For "$Step exact button focus" 3000 {
        Has-ExactButtonFocus $Window $Control $runtimeId
    }
    if (-not (Has-ExactButtonFocus $Window $Control $runtimeId)) { throw "Focus changed before activation: $Step." }
    # Cross-process Invoke returned E_FAIL on the hosted WinUI runner. Use
    # exactly one ordinary key press after focus; never retry an uncertain press.
    [WindowsReleaseDesktop]::ActivateFocusedButton($Window, $appPid, $DialogOwner)
}
function Select-OwnedFile([IntPtr]$Owner, [IntPtr[]]$Before, [string]$Path) {
    if (-not [WindowsReleaseDesktop]::Owns($Owner, $appPid)) { throw 'File picker owner is not the verified native app.' }
    $button = [Windows.Automation.ControlType]::Button
    $picker = Wait-For 'owned Windows file picker' 8000 {
        $candidates = @([WindowsReleaseDesktop]::Windows() | Where-Object {
            $_ -notin $Before -and [WindowsReleaseDesktop]::OwnedDialog($_, $Owner) -and
            [WindowsReleaseDesktop]::Title($_) -cin @('Open', 'Open a file', 'Select a file')
        })
        if ($candidates.Count -gt 1) { throw 'Ambiguous owned file picker.' }
        if ($candidates.Count -eq 1) { $candidates[0] }
    }
    Write-Host 'Release UI: owner-bound picker found; resolve exact file controls'
    $pickerUi = [Windows.Automation.AutomationElement]::FromHandle($picker)
    $name = Wait-For 'owned File name editor' 5000 {
        $edit = [Windows.Automation.ControlType]::Edit
        foreach ($id in @('1148', '1152', '1001')) {
            $named = Get-Control $pickerUi $edit 'File name:' $id
            if ($named) { return $named }
        }
        # Standard file dialogs can put the editable field inside the named
        # File name combo; admit only its unique edit, not a search/path editor.
        $combo = Get-Control $pickerUi ([Windows.Automation.ControlType]::ComboBox) 'File name:' '1148'
        if ($combo) { Get-Control $combo $edit }
    }
    $choose = Wait-For 'owned Open button' 5000 {
        if ($openFile = Get-Control $pickerUi $button 'Open' '1') { return $openFile }
        Get-Control $pickerUi ([Windows.Automation.ControlType]::SplitButton) 'Open' '1'
    }
    $value = $name.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    try { $value.SetValue($Path) }
    catch { throw "Could not set the synthetic path in the scoped picker (HRESULT $($_.Exception.GetBaseException().HResult))." }
    if ($value.Current.Value -cne $Path -or -not [WindowsReleaseDesktop]::OwnedDialog($picker, $Owner)) {
        throw 'Synthetic path was not confirmed in the owned picker.'
    }
    Activate-Button 'accept synthetic path in owned picker' $picker $choose $Owner
    $null = Wait-For 'file picker dismissed' 8000 { $picker -notin [WindowsReleaseDesktop]::Windows() }
}
function Wait-Color([char]$Color, [int]$Time) {
    $null = Wait-For "decoded visible $Color chapter" $Time { [WindowsReleaseDesktop]::Color($player, $appPid, $Color) }
}
function Assert-Stationary([char]$Color, [int]$Ms) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($watch.ElapsedMilliseconds -lt $Ms) {
        if (-not [WindowsReleaseDesktop]::Color($player, $appPid, $Color)) {
            throw "Paused $Color chapter changed or lost foreground."
        }
        Start-Sleep -Milliseconds 90
    }
}

function Open-SeekSettings {
    $settings = Wait-For 'native Settings tab' 5000 { Get-Control $shellUi $button '设置' }
    Activate-Button 'native Settings tab' $shell $settings
    $null = Wait-For 'seek import button on Settings' 5000 { Get-Control $shellUi $button '导入快进 / 快退步长' }
}
function Wait-SelectedStep([int]$Seconds) {
    $null = Wait-For "native Settings shows the selected $Seconds-second step" 5000 {
        $choice = Get-Control $shellUi $button "$Seconds 秒"
        if ($choice) { $choice.Current.ItemStatus -ceq '已选择' }
    }
}
function Open-SeekImportPreview([string]$Plan) {
    $initial = [WindowsReleaseDesktop]::Windows()
    $import = Wait-For 'seek import button ready' 5000 { Get-Control $shellUi $button '导入快进 / 快退步长' }
    Activate-Button 'open native seek import picker' $shell $import
    Select-OwnedFile $shell $initial $Plan
    $null = Wait-For 'visible old and new seek values in the native review dialog' 5000 {
        $condition = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text)
        $texts = $shellUi.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)
        $matching = @($texts | Where-Object {
            -not $_.Current.IsOffscreen -and $_.Current.Name -cmatch '\A当前 10 秒 → 导入 15 秒(?:\s|\z)'
        })
        $matching.Count -eq 1 -and ($null -ne (Get-Control $shellUi $button '导入'))
    }
}
function Assert-NoSeekWrite([string[]]$Roots) {
    foreach ($root in $Roots) {
        foreach ($key in @('seek-step-v1', 'subtitle-v1')) {
            if (Test-Path -LiteralPath (Join-Path $root $key)) { throw 'Preview or default Cancel wrote a setting.' }
        }
    }
}
function Assert-SavedSeek([string[]]$Roots) {
    $found = @()
    foreach ($root in $Roots) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        $directory = Get-Item -LiteralPath $root
        if (-not $directory.PSIsContainer -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected native test profile directory.'
        }
        if (Test-Path -LiteralPath (Join-Path $root 'subtitle-v1')) { throw 'Seek import wrote a subtitle setting.' }
        $seek = Join-Path $root 'seek-step-v1'
        if (Test-Path -LiteralPath $seek) { $found += Get-Item -LiteralPath $seek }
    }
    if ($found.Count -ne 1 -or $found[0].PSIsContainer -or
        ($found[0].Attributes -band [IO.FileAttributes]::ReparsePoint) -or $found[0].Length -ne 3 -or
        [BitConverter]::ToString([IO.File]::ReadAllBytes($found[0].FullName)) -cne '31-35-0A') {
        throw 'The fresh native profile did not contain exactly the expected 15-second setting.'
    }
}

$scratch = Join-Path $env:RUNNER_TEMP ("viora-release-ui-" + [Guid]::NewGuid().ToString('N'))
$null = New-Item -Path $scratch -ItemType Directory
$sample = Join-Path $scratch 'Viora offline synthetic chapters.mp4'
$job = $null
try {
    if ($Scenario -eq 'SeekImport') {
        try {
            # The process environment is isolated by Launch. Windows known folders
            # can ignore that override; require both possible roots to be unused.
            $roots = @((Join-Path $scratch 'Local\Viora.NativePreview'), (Join-Path $known 'Viora.NativePreview'))
            foreach ($root in $roots) {
                if (Test-Path -LiteralPath $root) { throw 'The disposable runner seek profile is not fresh.' }
            }
            $plan = Join-Path $scratch 'Synthetic seek step 15.json'
            [IO.File]::WriteAllText($plan, '{"dryRun":true,"windows":{"seek-step-v1":15,"subtitle-v1":2},"android-tv":{"native_seek_step_v1":15,"native_subtitle_v1":2,"native_buffer_mib_v1":256},"skipped":{"otherConfigFields":0,"otherPlaybackFields":0}}')
            $exe = Join-Path $stage 'Viora.Native.Windows.exe'
            $job = [WindowsReleaseDesktop+Launch]::new($exe, $stage, $scratch)
            $appPid = $job.Process.Id
            $shell = Wait-For 'ordinary native SeekImport shell' 20000 { Get-ExactWindow 'Viora · 原生预览' }
            $null = [WindowsReleaseDesktop]::ShowWindow($shell, 3)
            $null = [WindowsReleaseDesktop]::SetForegroundWindow($shell)
            $shellUi = [Windows.Automation.AutomationElement]::FromHandle($shell)
            $button = [Windows.Automation.ControlType]::Button

            Open-SeekSettings
            Wait-SelectedStep 10
            Open-SeekImportPreview $plan
            Assert-NoSeekWrite $roots
            Write-Host 'Release UI: verify untouched default Cancel then press Enter'
            $cancel = Wait-For 'Cancel owns default dialog focus without test intervention' 3000 {
                $candidate = Get-Control $shellUi $button '取消'
                if ($candidate -and (Has-ExactButtonFocus $shell $candidate ($candidate.GetRuntimeId() -join ','))) {
                    $candidate
                }
            }
            $cancelId = $cancel.GetRuntimeId() -join ','
            if (-not $cancelId -or -not (Has-ExactButtonFocus $shell $cancel $cancelId)) {
                throw 'Default Cancel focus changed before Enter.'
            }
            [WindowsReleaseDesktop]::SeekImportEnter($shell, $appPid)
            $null = Wait-For 'default Enter cancels seek import' 5000 {
                Get-Control $shellUi ([Windows.Automation.ControlType]::Text) '已取消，未修改设置。'
            }
            Assert-NoSeekWrite $roots
            Wait-SelectedStep 10

            Open-SeekImportPreview $plan
            Assert-NoSeekWrite $roots
            $confirm = Wait-For 'explicit seek import confirmation' 5000 { Get-Control $shellUi $button '导入' }
            Activate-Button 'explicit seek import confirmation' $shell $confirm
            $null = Wait-For 'native seek saved-and-reread confirmation' 5000 {
                Get-Control $shellUi ([Windows.Automation.ControlType]::Text) '已导入 15 秒，下次打开视频时生效。'
            }
            Wait-SelectedStep 15
            Assert-SavedSeek $roots
            if (-not [WindowsReleaseDesktop]::Close($shell, $appPid) -or -not $job.Process.WaitForExit(6000) -or
                $job.Process.ExitCode -ne 0) { throw 'First SeekImport shell did not exit normally.' }
            $job.Dispose()
            $job = $null

            $job = [WindowsReleaseDesktop+Launch]::new($exe, $stage, $scratch)
            $appPid = $job.Process.Id
            $shell = Wait-For 'new native SeekImport process after exit' 20000 { Get-ExactWindow 'Viora · 原生预览' }
            $null = [WindowsReleaseDesktop]::ShowWindow($shell, 3)
            $shellUi = [Windows.Automation.AutomationElement]::FromHandle($shell)
            Open-SeekSettings
            Wait-SelectedStep 15
            Assert-SavedSeek $roots
            if (-not [WindowsReleaseDesktop]::Close($shell, $appPid) -or -not $job.Process.WaitForExit(6000) -or
                $job.Process.ExitCode -ne 0) { throw 'Reopened SeekImport shell did not exit normally.' }
        } catch {
            throw "SeekImport UI: $($_.Exception.Message)"
        }
    } else {
        [IO.File]::WriteAllBytes($sample, $clip)
        $job = [WindowsReleaseDesktop+Launch]::new((Join-Path $stage 'Viora.Native.Windows.exe'), $stage, $scratch)
        $appPid = $job.Process.Id
        $shell = Wait-For 'ordinary Release shell' 20000 { Get-ExactWindow 'Viora · 原生预览' }
        $shellUi = [Windows.Automation.AutomationElement]::FromHandle($shell)
        $button = [Windows.Automation.ControlType]::Button
        $open = Wait-For 'Home Open Video button' 5000 { Get-Control $shellUi $button '打开视频' }
        $initial = [WindowsReleaseDesktop]::Windows()
        Activate-Button 'Home Open Video' $shell $open
        Write-Host 'Release UI: wait for player and owner-bound system picker'
        $player = Wait-For 'native player window' 10000 { Get-ExactWindow 'Viora · 本地播放预览' }
        if ($player -eq $shell) { throw 'Expected the separate native player.' }
        Select-OwnedFile $player $initial $sample
        $null = [WindowsReleaseDesktop]::ShowWindow($player, 3)
        $null = [WindowsReleaseDesktop]::SetForegroundWindow($player)
        Write-Host 'Release UI: verify visible playback chapters'
        Wait-Color 'B' 8000
        Wait-Color 'G' 4000
        Write-Host 'Release UI: verify a stationary chapter after pause'
        [WindowsReleaseDesktop]::Key($player, $appPid, 0x4b) # K: actual Release pause.
        Assert-Stationary 'G' 3450 # Green is only 3 seconds at natural playback.
        Write-Host 'Release UI: seek at 80 percent and verify a new stationary chapter'
        [WindowsReleaseDesktop]::Key($player, $appPid, 0x38) # 8: seek to 80% (11.2s).
        Wait-Color 'R' 5000
        Assert-Stationary 'R' 2250 # Red is only 2 seconds, seek must remain paused.
        $playerUi = [Windows.Automation.AutomationElement]::FromHandle($player)
        $close = Wait-For 'Close Video control enabled' 3000 { Get-Control $playerUi $button '关闭视频' }
        Activate-Button 'Close Video' $player $close
        $null = Wait-For 'player returned to file prompt' 5000 {
            Get-Control $playerUi ([Windows.Automation.ControlType]::Text) '已关闭。按 Ctrl + O 重新选择视频。'
        }
        Write-Host 'Release UI: close owned player and return to Home'
        if (-not [WindowsReleaseDesktop]::Close($player, $appPid)) { throw 'Could not close owned player.' }
        $null = Wait-For 'return to same Home window' 5000 {
            $player -notin [WindowsReleaseDesktop]::Windows() -and
            [WindowsReleaseDesktop]::GetForegroundWindow() -eq $shell -and
            ($null -ne (Get-Control $shellUi $button '打开视频'))
        }
        if (-not [WindowsReleaseDesktop]::Close($shell, $appPid) -or -not $job.Process.WaitForExit(6000) -or $job.Process.ExitCode -ne 0) {
            throw 'The Release app did not exit normally.'
        }
    }
} finally {
    # CI must also give the step a hard timeout: UIA polling cannot interrupt an
    # in-flight COM call. The OS job then kills only the owned process tree.
    if ($null -ne $job) { $job.Dispose() }
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
if ($Scenario -eq 'SeekImport') { Write-Output 'viora_winui_release_seek_import=passed' }
else { Write-Output 'viora_winui_release_local_file=passed' }
