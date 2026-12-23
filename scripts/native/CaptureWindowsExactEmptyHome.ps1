[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$NativeBuild
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or
    $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:GITHUB_REF -cne 'refs/heads/proof/home-genuine-movement-clean-1223' -or
    $env:GITHUB_EVENT_NAME -cne 'push' -or $env:GITHUB_JOB -cne 'exact-empty-home') {
    throw 'Exact empty Home capture is only for the isolated hosted parity branch.'
}
# Path providers may resolve real Windows known folders despite process env overrides.
# Never use or clear a pre-existing profile, even on a disposable worker.
foreach ($kind in @([Environment+SpecialFolder]::ApplicationData, [Environment+SpecialFolder]::LocalApplicationData)) {
    $known = [Environment]::GetFolderPath($kind)
    $userRoot = [IO.Path]::GetFullPath($env:USERPROFILE).TrimEnd('\') + '\'
    if ([string]::IsNullOrWhiteSpace($known) -or
        -not $known.StartsWith($userRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The runner application data folders are not isolated to the fresh runner profile.'
    }
    foreach ($name in @('Viora', 'Viora.NativePreview', 'Viora.Native.Windows')) {
        if (Test-Path -LiteralPath (Join-Path $known $name)) { throw 'A known-folder app profile is not fresh.' }
    }
}
if (Get-Process -Name 'Viora', 'Viora.Native.Windows' -ErrorAction SilentlyContinue) {
    throw 'Expected no existing Viora process on the isolated desktop.'
}
$out = Join-Path $env:RUNNER_TEMP 'viora-exact-empty-home'
if (Test-Path -LiteralPath $out) { throw 'Evidence directory already exists.' }
[void](New-Item -ItemType Directory -Path $out)
Add-Type -Path @((Join-Path $PSScriptRoot 'WindowsReleaseDesktop.cs'),
    (Join-Path $PSScriptRoot 'WindowsExactEmptyHome.cs')) -ReferencedAssemblies @('System.dll', 'System.Core.dll', 'System.Drawing.dll')
Add-Type -AssemblyName System.Drawing,UIAutomationClient,UIAutomationTypes
$nativeTitle = 'Viora ' + [char]0x00b7 + ' ' + (-join @([char]0x539f, [char]0x751f, [char]0x9884, [char]0x89c8))
$apps = @(
    @{ Name='winui'; Build=$NativeBuild; Exe='Viora.Native.Windows.exe'; Title=$nativeTitle; Commit='a066e2c7eff932a668524974fe0588aeecb94ae2' }
)

$ae = [Windows.Automation.AutomationElement]
$buttonType = [Windows.Automation.ControlType]::Button
function Find-HomeButton($root, [int]$ownerPid, [string]$name) {
    $cond = [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
        [Windows.Automation.PropertyCondition]::new($ae::NameProperty, $name),
        [Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty, $ownerPid),
        [Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty, $buttonType),
        [Windows.Automation.PropertyCondition]::new($ae::IsOffscreenProperty, $false)
    ))
    $matches = @($root.FindAll([Windows.Automation.TreeScope]::Descendants, $cond) |
       Where-Object { -not $_.Current.BoundingRectangle.IsEmpty })
    if ($matches.Count -gt 1) { throw "Ambiguous owned button: $name" }
    if ($matches.Count -eq 1) { return $matches[0] }
}
function Wait-Probe($owner, [string]$step, [scriptblock]$predicate) {
    $limit = [Diagnostics.Stopwatch]::StartNew()
    while ($limit.Elapsed.TotalSeconds -lt 8) {
        if ($owner.HasExited) { throw "Owned app exited: $step" }
        try {
            $value = & $predicate
            if ($null -ne $value -and $value -ne $false) { return $value }
        } catch [Windows.Automation.ElementNotAvailableException] {}
        Start-Sleep -Milliseconds 100
    }
    throw "No comparable UIA peer/focus for: $step"
}
function Owns-Focus($node, [int]$ownerPid) {
    $focused = $ae::FocusedElement
    return ($null -ne $focused -and $focused.Current.ProcessId -eq $ownerPid -and
        $focused.Current.Name -ceq $node.Current.Name -and
        ($focused.GetRuntimeId() -join ',') -ceq ($node.GetRuntimeId() -join ',') -and
        $node.Current.HasKeyboardFocus -and $node.Current.IsEnabled -and -not $node.Current.IsOffscreen)
}
function Wait-For([string]$Step,[int]$Ms,[scriptblock]$Read){
    $watch=[Diagnostics.Stopwatch]::StartNew()
    do{
        if($null -ne $launch.NativeExitCode(0)){throw ('Owned process exited during '+$Step)}
        try{$r=& $Read;if($r){return $r}}catch [Windows.Automation.ElementNotAvailableException]{}
        Start-Sleep -Milliseconds 90
    }while($watch.ElapsedMilliseconds -lt $Ms)
    throw ('Timed out: '+$Step)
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
function Has-ExactFocus([IntPtr]$Window, $Control, [string]$Identity) {
    $focused = [Windows.Automation.AutomationElement]::FocusedElement
    return $null -ne $focused -and ($focused.GetRuntimeId() -join ',') -ceq $Identity -and
        $Control.Current.HasKeyboardFocus -and $Control.Current.IsEnabled -and
        -not $Control.Current.IsOffscreen -and [WindowsReleaseDesktop]::GetForegroundWindow() -eq $Window
}
function Focus-Control([string]$Step, [IntPtr]$Window, $Control, [IntPtr]$DialogOwner = [IntPtr]::Zero) {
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
    catch { throw "Could not focus scoped control: $Step (HRESULT $($_.Exception.GetBaseException().HResult)). No key sent." }
    $null = Wait-For "$Step exact control focus" 3000 {
        Has-ExactFocus $Window $Control $runtimeId
    }
    if (-not (Has-ExactFocus $Window $Control $runtimeId)) { throw "Focus changed before activation: $Step." }
}
function Activate-Button([string]$Step, [IntPtr]$Window, $Control, [IntPtr]$DialogOwner = [IntPtr]::Zero) {
    Write-Host "Release UI: $Step (single focused keyboard activation)"
    Focus-Control $Step $Window $Control $DialogOwner
    # Cross-process Invoke returned E_FAIL on the hosted WinUI runner. Use
    # exactly one ordinary key press after focus; never retry an uncertain press.
    [WindowsReleaseDesktop]::ActivateFocusedButton($Window, $appPid, $DialogOwner)
}
function Is-UiaDescendant($Entry, [string]$RootId) {
    if ($null -eq $Entry -or -not $RootId) { return $false }
    $depth = 0
    $walk = [Windows.Automation.TreeWalker]::RawViewWalker
    for ($node = $walk.GetParent($Entry); $null -ne $node; $node = $walk.GetParent($node)) {
        if (($node.GetRuntimeId() -join ',') -ceq $RootId) { return $true }
        if (++$depth -ge 14) { break }
    }
    return $false
}
function Get-EditableValue($Entry, [string]$PickerId) {
    if (-not (Is-UiaDescendant $Entry $PickerId)) { return }
    $info = $Entry.Current
    if ($info.ControlType -ne [Windows.Automation.ControlType]::Edit -or $info.IsPassword -or
        $info.IsOffscreen -or -not $info.IsEnabled -or
        $info.Name -match '(?i)\b(search|address|location)\b' -or
        $info.AutomationId -match '(?i)(search|address|breadcrumb)') { return }
    $value = $null
    if ($Entry.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern, [ref]$value) -and
        $null -ne $value -and -not $value.Current.IsReadOnly) { return $value }
}
function Get-LabelKind([string]$Name) {
    if (-not $Name) { return 'empty' }
    if ($Name -match '^\s*File\s+&?name\s*:?\s*$') { return 'file-name' }
    if ($Name -match '\b(search|address|location)\b') { return 'navigation' }
    return 'other'
}
function Get-NameEvidence($Entry, [string]$RootId) {
    if (-not (Is-UiaDescendant $Entry $RootId) -or $Entry.Current.ProcessId -ne $appPid) { return 'none' }
    $info = $Entry.Current
    if ((Get-LabelKind $info.Name) -eq 'file-name') { return 'name' }
    $label = $info.LabeledBy
    if ($label -and (Is-UiaDescendant $label $RootId) -and $label.Current.ProcessId -eq $appPid -and
        (Get-LabelKind $label.Current.Name) -eq 'file-name') { return 'label' }
    $walk = [Windows.Automation.TreeWalker]::RawViewWalker
    $node = $Entry
    for ($i = 0; $i -lt 6 -and $null -ne $node; $i++) {
        $node = $walk.GetParent($node)
        if (-not (Is-UiaDescendant $node $RootId) -or $node.Current.ProcessId -ne $appPid) { break }
        if ($node.Current.ControlType -eq [Windows.Automation.ControlType]::ComboBox -and
            (Get-LabelKind $node.Current.Name) -eq 'file-name') { return 'labelled-combo' }
    }
    return 'none'
}
function Get-PickerEdits($Root) {
    $condition = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)
    return ,$Root.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)
}
function Write-PickerDiagnostic([string]$Phase, [IntPtr]$Picker, [IntPtr]$Owner, $Root, [string]$RootId) {
    $native = [WindowsReleaseDesktop]::PickerNativeFingerprint($Picker, $appPid, $Owner)
    Write-Host "Release UI: picker $Phase native $native"
    if (-not [WindowsReleaseDesktop]::PickerTarget($Picker, $appPid, $Owner)) { return }
    $items = Get-PickerEdits $Root
    $focus = [Windows.Automation.AutomationElement]::FocusedElement
    $focusInPicker = (Is-UiaDescendant $focus $RootId) -and $focus.Current.ProcessId -eq $appPid
    $descriptions = @(for ($i = 0; $i -lt [Math]::Min(12, $items.Count); $i++) {
        $el = $items[$i]
        if (-not (Is-UiaDescendant $el $RootId) -or $el.Current.ProcessId -ne $appPid) { continue }
        $info = $el.Current
        # Never log arbitrary names, labels, AutomationId, HWND, or the ValuePattern value.
        $name = Get-LabelKind $info.Name
        $label = if ($info.LabeledBy -and (Is-UiaDescendant $info.LabeledBy $RootId) -and
            $info.LabeledBy.Current.ProcessId -eq $appPid) { Get-LabelKind $info.LabeledBy.Current.Name } else { 'none' }
        $mnemonic = $info.AccessKey -match '^\s*(Alt\s*\+\s*)?N\s*$'
        $writable = $null -ne (Get-EditableValue $el $RootId)
        "name=$name/label=$label/alt-n=$mnemonic/hwnd=$($info.NativeWindowHandle -ne 0)/focused=$($info.HasKeyboardFocus)/writable=$writable"
    })
    Write-Host "Release UI: picker $Phase UIA edit-count=$($items.Count) focus-in-modal=$focusInPicker [$(($descriptions -join ', '))]"
}
function Get-UniqueFileNameEditor($Root, [string]$RootId) {
    $edits = Get-PickerEdits $Root
    if ($edits.Count -gt 64) { throw 'Too many owned picker edits to verify a unique file name identity.' }
    $proof = @{}
    foreach ($edit in $edits) {
        $route = Get-NameEvidence $edit $RootId
        if ($route -eq 'none') { continue }
        $identity = $edit.GetRuntimeId() -join ','
        if (-not $identity) { throw 'Semantically labelled picker edit lacks an accessibility identity.' }
        $proof[$identity] = [pscustomobject]@{ Edit = $edit; Id = $identity; Route = $route }
    }
    if ($proof.Count -gt 1) { throw 'Ambiguous semantic file name identities in the same picker.' }
    if ($proof.Count -eq 1) {
        foreach ($verified in $proof.Values) {
            if (-not (Get-EditableValue $verified.Edit $RootId)) {
                throw 'Semantically identified File name edit is not writable; native fallback is not allowed.'
            }
            return $verified
        }
    }
}
function Get-OwnedFilePicker([IntPtr]$Owner, [IntPtr[]]$Before) {
    if (-not [WindowsReleaseDesktop]::Owns($Owner, $appPid)) { throw 'File picker owner is not the verified native app.' }
    $picker = Wait-For 'owned Windows file picker' 8000 {
        $candidates = @([WindowsReleaseDesktop]::Windows() | Where-Object {
            $_ -notin $Before -and [WindowsReleaseDesktop]::Owns($_, $appPid) -and
            [WindowsReleaseDesktop]::OwnedDialog($_, $Owner) -and
            [WindowsReleaseDesktop]::Title($_) -cin @('Open', 'Open a file', 'Select a file')
        })
        if ($candidates.Count -gt 1) { throw 'Ambiguous owned file picker.' }
        if ($candidates.Count -eq 1) { $candidates[0] }
    }
    $null = Wait-For 'owner-bound picker foreground' 3000 { [WindowsReleaseDesktop]::GetForegroundWindow() -eq $picker }
    if (-not [WindowsReleaseDesktop]::PickerTarget($picker, $appPid, $Owner)) {
        Write-Host "Release UI: picker native $([WindowsReleaseDesktop]::PickerNativeFingerprint($picker, $appPid, $Owner))"
        throw 'Picker cannot be mapped to the expected owner, process and foreground.'
    }
    return $picker
}
function Select-OwnedFile([IntPtr]$Owner, [IntPtr[]]$Before, [string]$Path, [switch]$HomePlaybackFixture) {
    if ($HomePlaybackFixture -and [IO.Path]::GetFileName($Path) -cne 'Viora offline synthetic chapters.mp4') {
        throw 'Home playback requires the exact synthetic movie; no file name written.'
    }
    $picker = Get-OwnedFilePicker $Owner $Before
    Write-Host 'Release UI: owner/PID-bound picker found; resolve independently labelled file name control'
    $pickerUi = [Windows.Automation.AutomationElement]::FromHandle($picker)
    $pickerId = $pickerUi.GetRuntimeId() -join ','
    if (-not $pickerId) { throw 'Missing accessibility identity for the owned picker.' }
    Write-PickerDiagnostic 'initial' $picker $Owner $pickerUi $pickerId
    $verified = Get-UniqueFileNameEditor $pickerUi $pickerId
    if (-not $verified) {
        # A native identity is allowed only when no semantic identity exists.
        # If focused UIA provides conflicting semantic or native evidence, fail closed.
        $focused = [Windows.Automation.AutomationElement]::FocusedElement
        $accessibleEdit = 0
        if ((Is-UiaDescendant $focused $pickerId) -and $focused.Current.ProcessId -eq $appPid -and
            $focused.Current.ControlType -eq [Windows.Automation.ControlType]::Edit) {
            $info = $focused.Current
            $label = $info.LabeledBy
            $pattern = $null
            $reportedReadOnly = $focused.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern, [ref]$pattern) -and
                $null -ne $pattern -and $pattern.Current.IsReadOnly
            if ($info.IsPassword -or -not $info.IsEnabled -or $info.IsOffscreen -or $reportedReadOnly -or
                (Get-LabelKind $info.Name) -eq 'navigation' -or
                ($label -and (Is-UiaDescendant $label $pickerId) -and $label.Current.ProcessId -eq $appPid -and
                    (Get-LabelKind $label.Current.Name) -eq 'navigation')) {
                throw 'Focused accessibility evidence disagrees with the native file name route; no value written.'
            }
            $accessibleEdit = $info.NativeWindowHandle
        }
        Write-Host 'Release UI: no semantic File name label; require exact focused native File name chain and frozen fixture'
        [WindowsReleaseDesktop]::SubmitKnownLegacyPickerFixture($picker, $appPid, $Owner, $accessibleEdit, $Path)
        Write-Host 'Release UI: exact owned native File name Edit readback verified; submitted one Enter'
    } else {
        $editor = $verified.Edit
        $id = $verified.Id
        if (-not (Has-ExactFocus $picker $editor $id)) {
            Focus-Control 'semantically verified File name edit' $picker $editor $Owner
        }
        $value = Get-EditableValue $editor $pickerId
        if (-not $value -or -not (Has-ExactFocus $picker $editor $id) -or
            (Get-NameEvidence $editor $pickerId) -eq 'none' -or -not [WindowsReleaseDesktop]::PickerTarget($picker, $appPid, $Owner)) {
            throw 'The identified writable edit lost semantic identity, scope or focus before any write.'
        }
        $fixtureLock = $null
        try {
            # The native fallback already verifies and locks known fixtures.
            # Do the same on the semantic Home path, only through Enter.
            if ($HomePlaybackFixture) {
                $fixtureLock = [WindowsReleaseDesktop]::LockHomePlaybackFixture($Path)
                $value = Get-EditableValue $editor $pickerId
                if (-not $value -or -not (Has-ExactFocus $picker $editor $id) -or
                    (Get-NameEvidence $editor $pickerId) -eq 'none' -or
                    -not [WindowsReleaseDesktop]::PickerTarget($picker, $appPid, $Owner)) {
                    throw 'The owned Home File name edit changed during fixture verification; no value written.'
                }
            }
            try { $value.SetValue($Path) }
            catch { throw "Could not set the synthetic path in the scoped picker (HRESULT $($_.Exception.GetBaseException().HResult))." }
            if ($value.Current.Value -cne $Path -or -not (Has-ExactFocus $picker $editor $id) -or
                -not [WindowsReleaseDesktop]::PickerTarget($picker, $appPid, $Owner)) {
                throw 'Synthetic value or exact editor focus did not match before submit.'
            }
            Write-Host "Release UI: owned picker labelled writable Edit ($($verified.Route)) readback verified; submit one Enter"
            [WindowsReleaseDesktop]::SubmitPickerFileName($picker, $appPid, $Owner)
        } finally {
            if ($null -ne $fixtureLock) { $fixtureLock.Dispose() }
        }
    }
    $null = Wait-For 'owned picker dismissed after single verified Enter' 8000 {
        $picker -notin [WindowsReleaseDesktop]::Windows()
    }
}
function Get-LocalLibraryRow([string]$FixtureName) {
    $list = Get-Control $shellUi ([Windows.Automation.ControlType]::List) '本地视频'
    if (-not $list) { return }
    $rowType = [Windows.Automation.ControlType]::ListItem
    $row = Get-Control $list $rowType $FixtureName
    if ($row) { return $row }
    # Some WinUI projections name only the TextBlock, not its ListViewItem.
    $label = Get-Control $list ([Windows.Automation.ControlType]::Text) $FixtureName
    if (-not $label) { return }
    $walk = [Windows.Automation.TreeWalker]::RawViewWalker
    $listId = $list.GetRuntimeId() -join ','
    $depth = 0
    for ($item = $walk.GetParent($label); $null -ne $item; $item = $walk.GetParent($item)) {
        if (++$depth -gt 14 -or ($item.GetRuntimeId() -join ',') -ceq $listId) { return }
        if ($item.Current.ControlType -eq $rowType -and (Is-UiaDescendant $item $listId) -and
            $item.Current.IsEnabled -and -not $item.Current.IsOffscreen) { return $item }
    }
}
function Assert-UnwrittenHomeProfile([string[]]$Roots, [string]$Context) {
    foreach ($root in $Roots) {
        if (Test-Path -LiteralPath $root) { throw "Home player created a Viora app-data root $Context." }
    }
}

function Assert-HomePlaybackProfile([string[]]$PlaybackRoots, [string[]]$PreferenceRoots) {
    Assert-UnwrittenHomeProfile $PreferenceRoots 'during selected-file playback'
    $recordCount = 0
    foreach ($root in $PlaybackRoots) {
        try { $entry = Get-Item -LiteralPath $root -Force -ErrorAction Stop }
        catch [System.Management.Automation.ItemNotFoundException] { continue }
        # Only this tree is writable by the expected local playback path; stop
        # at the first unexpected name, capacity, type or reparse point.
        foreach ($leaf in @('Resume', 'v1', 'bookmark')) {
            if (-not $entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Home playback produced an unexpected Viora profile directory.'
            }
            $children = @(Get-ChildItem -LiteralPath $entry.FullName -Force | Select-Object -First 2)
            if ($children.Count -eq 0) { break }
            if ($children.Count -ne 1) { throw 'Home playback produced multiple unexpected Viora profile entries.' }
            $entry = $children[0]
            if ($leaf -ne 'bookmark') {
                if ($entry.Name -cne $leaf) { throw 'Home playback produced an unexpected Viora profile path.' }
                continue
            }
            if (++$recordCount -gt 1 -or $entry.PSIsContainer -or
                ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                $entry.Name -cnotmatch '\A[0-9A-F]{64}\.ms\z' -or $entry.Length -lt 1 -or $entry.Length -gt 16) {
                throw 'Home playback produced an unexpected local bookmark file.'
            }
            $text = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($entry.FullName))
            if ($text -cnotmatch '\A[1-9][0-9]{0,4}\z' -or [int]$text -gt 14000) {
                throw 'Home playback bookmark does not match the bounded fixture timeline.'
            }
        }
    }
    Write-Host 'Release Home UI: Viora app data stayed within the isolated local playback profile'
}

$proof = @()
$phaseErrors=@()
$desktop = [WindowsExactEmptyHome+CaptureDesktop]::new()
try {
    Write-Host "VIORA_CAPTURE_DESKTOP_WORK_AREA: $($desktop.Width)x$($desktop.Height)"
    foreach ($app in $apps) {
        $build = (Resolve-Path -LiteralPath $app.Build).Path
        $exe = Join-Path $build $app.Exe
        if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Expected the pinned built executable.' }
        $profile = Join-Path $env:RUNNER_TEMP "viora-parity-empty-profile-$($app.Name)"
        if (Test-Path -LiteralPath $profile) { throw 'An app profile is not new.' }
        # Starts suspended and enters a kill-on-close job before any app code runs;
        # only an allowlisted process environment, no runner tokens or fixture flags.
        $launch = [WindowsReleaseDesktop+Launch]::new($exe, $build, $profile)
        try {
            $owner = $launch.Process
            $window = [IntPtr]::Zero
            $limit = [Diagnostics.Stopwatch]::StartNew()
            while ($limit.Elapsed.TotalSeconds -lt 30) {
                $owner.Refresh()
                if ($owner.HasExited) { throw "$($app.Name) exited before it displayed its Home window." }
                $matches = @([WindowsReleaseDesktop]::Windows() | Where-Object {
                    [WindowsReleaseDesktop]::Owns($_, $owner.Id) -and
                    [WindowsReleaseDesktop]::Title($_) -ceq $app.Title
                })
                if ($matches.Count -gt 1) { throw 'More than one matching owned window.' }
                if ($matches.Count -eq 1) { $window = $matches[0]; break }
                Start-Sleep -Milliseconds 200
            }
            if ($window -eq [IntPtr]::Zero) { throw "$($app.Name) had no matching owned Home window." }
            [void][WindowsReleaseDesktop]::ShowWindow($window, 9) # SW_RESTORE, never maximize.
            [void][WindowsReleaseDesktop]::SetForegroundWindow($window)
            Start-Sleep -Milliseconds 1200
            foreach ($size in @(@(@{w=1600;h=900}, @{w=960;h=540}) | Where-Object {$_.w -eq [int]$env:VIORA_TEST_WIDTH})) {
                # Bounded corrective iterations if non-client extents change on the first resize.
                $exact = $false
                for ($i = 0; $i -lt 3; $i++) {
                    [WindowsExactEmptyHome]::Resize($window, $owner.Id, $size.w, $size.h)
                    Start-Sleep -Milliseconds 400
                    if ([WindowsExactEmptyHome]::HasClientSize($window, $owner.Id, $size.w, $size.h)) {
                        $exact = $true
                        break
                    }
                }
                if (-not $exact) { throw "$($app.Name) refused the exact $($size.w)x$($size.h) client." }
                Start-Sleep -Milliseconds 900
                $origin=[WindowsExactEmptyHome]::VerifiedOrigin($window,$owner.Id,$size.w,$size.h)
                $root=$ae::FromHandle($window)
                $rail=Wait-Probe $owner 'Home rail' {Find-HomeButton $root $owner.Id '首页'}
                $add=Wait-Probe $owner 'Home Add' {Find-HomeButton $root $owner.Id '添加服务器'}
                $disabled=Wait-Probe $owner 'Home TMDB' {Find-HomeButton $root $owner.Id '设置 TMDB'}
                if($disabled.Current.IsEnabled){throw 'TMDB unexpectedly enabled'}
                function NMove([int]$sx,[int]$sy){
                    [WindowsReleaseDesktop]::HomeProofMove($window,$owner.Id,$sx,$sy)
                    Start-Sleep -Milliseconds 440
                    if(![WindowsReleaseDesktop]::HomeProofCursorEquals($sx,$sy)){throw 'Native cursor position mismatch'}
                }
                function Expect-No-Activation {
                    if($owner.HasExited -or ![WindowsReleaseDesktop]::Owns($window,$owner.Id) -or
                       [WindowsReleaseDesktop]::GetForegroundWindow() -ne $window -or
                        (Find-HomeButton $root $owner.Id '保存草稿') -or !(Find-HomeButton $root $owner.Id '设置 TMDB')){
                        throw 'Hover activated an editor, left Home or changed the foreground window.'
                    }
                }
                function Reset-Role {
                    if(Owns-Focus $rail $owner.Id){[WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x27)}
                    $null=Wait-Probe $owner 'keyboard Add control' {Owns-Focus $add $owner.Id}
                    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25)
                    $null=Wait-Probe $owner 'keyboard rail control' {Owns-Focus $rail $owner.Id}
                    Start-Sleep -Milliseconds 550
                }
                Reset-Role
                $nx=[int]($origin.X+$size.w*.72);$ny=[int]($origin.Y+$size.h*.33)
                NMove $nx $ny
                if(!(Owns-Focus $rail $owner.Id)){throw 'Warm-up unexpectedly changed focus'}
                $db=$disabled.Current.BoundingRectangle
                NMove ([int]($db.Left+$db.Width*.82)) ([int]($db.Top+$db.Height*.52))
                if(!(Owns-Focus $rail $owner.Id)){throw 'Disabled TMDB changed focus'}
                Expect-No-Activation
                NMove $nx $ny
                $b=$add.Current.BoundingRectangle; $xx=[int]($b.Left+$b.Width*.85);$yy=[int]($b.Top+$b.Height*.49)
                [WindowsReleaseDesktop]::DragAcrossOwnedHome($window,$owner.Id,$nx,$ny,$xx,$yy,[Action]{
                    if(Owns-Focus $add $owner.Id){throw 'Dragging across the Add button stole focus'}
                    Expect-No-Activation
                })
                if(!(Owns-Focus $rail $owner.Id)){
                    # Click of a neutral surface may clear focus; ordinary left/right only.
                    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25)
                    $null=Wait-Probe $owner 'rail after neutral drag' {Owns-Focus $rail $owner.Id}
                }
                $b=$add.Current.BoundingRectangle; $xx=[int]($b.Left+$b.Width*.85);$yy=[int]($b.Top+$b.Height*.49)
                NMove $xx $yy
                $expected=if($env:VIORA_TEST_REV -ceq 'candidate'){$add}else{$rail}
                $null=Wait-Probe $owner 'first normal movement role' {Owns-Focus $expected $owner.Id}
                Expect-No-Activation
                NMove ($xx-3) ($yy+1)
                $null=Wait-Probe $owner 'second normal movement role' {Owns-Focus $expected $owner.Id}
                if(Owns-Focus $rail $owner.Id){[WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x27); $null=Wait-Probe $owner 'stock positive keyboard control' {Owns-Focus $add $owner.Id}}
                [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25)
                $null=Wait-Probe $owner 'stationary went to rail' {Owns-Focus $rail $owner.Id}
                Start-Sleep -Milliseconds 700
                $same=[WindowsReleaseDesktop]::HomeProofCursorEquals(($xx-3),($yy+1));$onRail=Owns-Focus $rail $owner.Id
                Write-Host "STATIONARY_PIXEL sameCursor=$same rail=$onRail actual=$($ae::FocusedElement.Current.Name)"
                if(!$same -or !$onRail){throw 'Unchanged pointer/rail gate failed'}
                # A real new move just inside the button must work again after a LEFT with no pointer movement.
                NMove ($xx-2) $yy
                $null=Wait-Probe $owner 'new movement after keyboard role' {Owns-Focus $expected $owner.Id}
                Expect-No-Activation
                if(Owns-Focus $add $owner.Id){[WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25)}
                $null=Wait-Probe $owner 'rail before original player' {Owns-Focus $rail $owner.Id}
                # Seed via the previously verified, ordinary Library flow. No secrets, network
                # or pre-existing files; the synthetic file hash, owner/path/filename are all pinned.
                $appPid=$owner.Id; $shell=$window; $shellUi=$root; $button=$buttonType
                $fixtureDir=Join-Path $env:RUNNER_TEMP ('viora-release-ui-'+[Guid]::NewGuid().ToString('N'))
                if(Test-Path -LiteralPath $fixtureDir){throw 'Fixture scratch already exists'}
                [void](New-Item -ItemType Directory -Path $fixtureDir)
                $sampleName='Viora offline synthetic chapters.mp4'; $sample=Join-Path $fixtureDir $sampleName
                $asset=Join-Path $env:GITHUB_WORKSPACE 'winui-reference/native/fixtures/windows-release-ui.mp4.b64'
                if((Get-Item -LiteralPath $asset).Length -gt 24576){throw 'Wrong fixture'}
                $clip=[Convert]::FromBase64String([IO.File]::ReadAllText($asset))
                $sha=[Security.Cryptography.SHA256]::Create()
                try{$hash=[BitConverter]::ToString($sha.ComputeHash($clip)).Replace('-','')}finally{$sha.Dispose()}
                if($clip.Length -ne 16029 -or $hash -cne 'BCEE013714D5084FC8BCF41A654E66E982D1C25259C563D651D8C7E8CE1C6C87'){throw 'Fixture hash mismatch'}
                [IO.File]::WriteAllBytes($sample,$clip)
                $libNav=Wait-For 'existing Library navigation' 5000 {Get-Control $root $button '资源库'}
                Activate-Button 'Library navigation' $window $libNav
                $import=Wait-For 'Library add local video' 5000 {Get-Control $root $button '添加本地视频'}
                $beforePrep=[WindowsReleaseDesktop]::Windows()
                Activate-Button 'owned Library import preparation only' $window $import
                Select-OwnedFile $window $beforePrep $sample -HomePlaybackFixture
                $row=Wait-For 'the exact imported local clip row' 6000 {Get-LocalLibraryRow $sampleName}
                if($row.Current.ProcessId -ne $owner.Id){throw 'Unowned imported row'}
                Write-Host 'PREPARED_LIBRARY synthetic fixture hash and exact imported row verified; file selection ends here'
                $rail=Wait-For 'real Home navigation after Library import' 5000 {Get-Control $root $button '首页'}
                Activate-Button 'Home with this session-only imported clip' $window $rail
                $add=Wait-For 'Home Add after import' 5000 {Get-Control $root $button '添加服务器'}
                Focus-Control 'verified Home Add' $window $add
                [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x28)
                $openLocal=Wait-For 'Home local button focused, never invoked' 3000 { $o=Get-Control $root $button '打开视频'; if($o -and (Owns-Focus $o $owner.Id)){$o}}
                [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x28)
                $card=Wait-For 'only available Home shelf card focused without activation' 5000 {
                    $f=$ae::FocusedElement
                    if($f.Current.ProcessId -eq $owner.Id -and $f.Current.ControlType -eq $button -and $f.Current.Name -ceq $sampleName -and $f.Current.HasKeyboardFocus -and !$f.Current.IsOffscreen){$f}
                }
                $beforePlay=[WindowsReleaseDesktop]::Windows()
                [WindowsReleaseDesktop]::ActivateFocusedButton($window,$owner.Id,[IntPtr]::Zero)
                $player=Wait-For 'actual distinct local player from ordinary Home shelf card' 8000 {Get-ExactWindow 'Viora · 本地播放预览'}
                if($player -eq $window -or $player -in $beforePlay){throw 'Not the new player'}
                $null=Wait-For 'real player foreground after activating exact file card' 5000 {[WindowsReleaseDesktop]::GetForegroundWindow() -eq $player}
                $null=Wait-For 'decoded owned synthetic frame in player' 8500 {
                    [WindowsReleaseDesktop]::Color($player,$owner.Id,'B') -or [WindowsReleaseDesktop]::Color($player,$owner.Id,'G')
                }
                [WindowsReleaseDesktop]::Key($player,$owner.Id,0x4b)
                $pop=@([WindowsReleaseDesktop]::Windows()|Where-Object {[WindowsReleaseDesktop]::Owns($_,$owner.Id) -and [WindowsReleaseDesktop]::OwnedDialog($_,$player)})
                if($pop.Count){throw 'Unexpected dialog during direct owned Home file playback'}
                Write-Host ('REAL_PLAYER opened from ordinary Home shelf, actual owned first decoded frame, no picker, foreground='+$player)
                [void][WindowsReleaseDesktop]::SetForegroundWindow($window)
                $null=Wait-For 'original Home active for controlled reset of scroll and role' 4000 {[WindowsReleaseDesktop]::GetForegroundWindow() -eq $window}
                # Re-enter Home via the usual rail. This resets the scrolled shelf to the actual hero,
                # not an offscreen Add automation peer, before putting the SAME player back in front.
                $libNav=Wait-For 'Library tab before Home hero reset' 5000 {Get-Control $root $button '资源库'}
                Activate-Button 'Library briefly while real player remains open' $window $libNav
                $null=Wait-For 'Library loaded' 5000 {Get-Control $root $button '添加本地视频'}
                $rail=Wait-For 'visible Home rail' 5000 {Get-Control $root $button '首页'}
                Activate-Button 'fresh Home hero' $window $rail
                $add=Wait-For 'visible fresh Home Add' 5000 {Get-Control $root $button '添加服务器'}
                $null=Wait-For 'visible fresh TMDB proves true Home' 3000 {Find-HomeButton $root $owner.Id '设置 TMDB'}
                Focus-Control 'fresh Home Add prep' $window $add
                Reset-Role
                if(!(Owns-Focus $rail $owner.Id)){throw 'Home rail focus not established before background test'}
                [void][WindowsReleaseDesktop]::SetForegroundWindow($player)
                $null=Wait-For 'independently confirmed foreground play window, no picker' 4000 {
                    [WindowsReleaseDesktop]::GetForegroundWindow() -eq $player -and [WindowsReleaseDesktop]::Owns($player,$owner.Id)
                }
                [WindowsExactEmptyHome]::PutOwnedPlayerAside($player,$owner.Id); Start-Sleep -Milliseconds 400
                $pf=$ae::FocusedElement
                if($null -eq $pf -or $pf.Current.ProcessId -ne $owner.Id){throw 'No owned player keyboard focus'}
                $pfid=$pf.GetRuntimeId() -join ','
                $bb=$add.Current.BoundingRectangle;$ax=[int]($bb.Left+$bb.Width*.82);$ay=[int]($bb.Top+$bb.Height*.46)
                [WindowsReleaseDesktop]::HoverBehindOwnedPlayer($window,$player,$owner.Id,$ax,$ay)
                Start-Sleep -Milliseconds 290
                [WindowsReleaseDesktop]::HoverBehindOwnedPlayer($window,$player,$owner.Id,($ax-2),($ay+2))
                Start-Sleep -Milliseconds 480
                $af=$ae::FocusedElement
                if(![WindowsReleaseDesktop]::HomeProofCursorEquals(($ax-2),($ay+2)) -or [WindowsReleaseDesktop]::GetForegroundWindow() -ne $player -or $af.Current.ProcessId -ne $owner.Id -or ($af.GetRuntimeId() -join ',') -cne $pfid){throw 'Background Home changed active player or its actual focus'}
                if(![WindowsReleaseDesktop]::SetForegroundWindow($window)){throw 'No ordinary reactivation for retained-focus check'}
                $null=Wait-Probe $owner 'no recalled Add on background hover' {[WindowsReleaseDesktop]::GetForegroundWindow() -eq $window -and (Owns-Focus $rail $owner.Id)}
                Write-Host 'BACKGROUND_PLAYER verified own HWND, exposed same-process Home point, same player runtime ID, recalled Home rail'
                if(![WindowsReleaseDesktop]::Close($player,$owner.Id)){throw 'Cannot close owned player'}
                $null=Wait-Probe $owner 'player closed before next Home step' {$player -notin [WindowsReleaseDesktop]::Windows() -and [WindowsReleaseDesktop]::GetForegroundWindow() -eq $window}
                if(!(Owns-Focus $rail $owner.Id) -and !(Owns-Focus $add $owner.Id)){
                    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25)
                    $null=Wait-Probe $owner 'home rail after closing independent player' {Owns-Focus $rail $owner.Id}
                }
                $bb=$add.Current.BoundingRectangle; $xx=[int]($bb.Left+$bb.Width*.85);$yy=[int]($bb.Top+$bb.Height*.49)
                NMove ($xx-2) $yy
                [WindowsReleaseDesktop]::ClickLibraryRow($window,$owner.Id,($xx-2),$yy)
                $cancel=Wait-Probe $owner 'ordinary click opened draft' {Find-HomeButton $root $owner.Id '取消'}
                $save=Wait-Probe $owner 'draft save visible, never invoked' {Find-HomeButton $root $owner.Id '保存草稿'}
                $dialogFocus=$ae::FocusedElement
                $id=$dialogFocus.GetRuntimeId() -join ','
                NMove ($xx-6) ($yy-1)
                $after=$ae::FocusedElement
                if($after.Current.ProcessId -ne $owner.Id -or ($after.GetRuntimeId() -join ',') -cne $id -or !(Find-HomeButton $root $owner.Id '取消')){throw 'Pointer stole modal focus'}
                $cancel.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
                $null=Wait-Probe $owner 'cancel finished and restored real Library origin' {
                    $originControl=Find-HomeButton $root $owner.Id '添加服务器'
                    $null -ne $originControl -and (Owns-Focus $originControl $owner.Id) -and !(Find-HomeButton $root $owner.Id '保存草稿')
                }
                Write-Host ("CLEAN_GENUINE_MOVEMENT {0} {1}: disabled-inert; drag-inert; real-twice={2}; stationary=rail; second-entry={2}; hover-no-activation; ordinary-click=draft; modal-focus-stable; cancel-no-save" -f $env:VIORA_TEST_REV,$size.w,$(if($env:VIORA_TEST_REV -ceq 'candidate'){'Add'}else{'Rail'}))

            }
            [void][WindowsReleaseDesktop]::Close($window, $owner.Id)
            $code=$launch.NativeExitCode(6000); Write-Host ("NATIVE_CLOSE_EXIT="+$code)
            if($null -eq $code -or $code -ne 0){throw "Original owned process did not exit normally ($code)"}
            $dirs=@((Join-Path $profile 'Local'),(Join-Path $profile 'Roaming'),[Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData),[Environment]::GetFolderPath([Environment+SpecialFolder]::ApplicationData))
            $playback=@($dirs|ForEach-Object {Join-Path $_ 'Viora.Native.Windows'});$pref=@($dirs|ForEach-Object {Join-Path $_ 'Viora.NativePreview'})
            Assert-HomePlaybackProfile $playback $pref
        } catch {
            $fg=[WindowsReleaseDesktop]::GetForegroundWindow(); if([WindowsReleaseDesktop]::Owns($fg,$owner.Id)){Write-Host ('OWNED_FOREGROUND_DIAGNOSTIC '+$fg+' title='+[WindowsReleaseDesktop]::Title($fg))}else{Write-Host 'Foreground not owned'}
            $phaseErrors+=($app.Name + ': ' + $_.Exception.Message)
            Write-Warning ($phaseErrors[-1])
        } finally { $launch.Dispose() }
    }
    if ($phaseErrors.Count -ne 0) { throw ($phaseErrors -join '; ') }
    if ($env:VIORA_TEST_WIDTH -notin @('960','1600')) {throw 'Unexpected size'}
    Write-Host 'VIORA_CLEAN_PROBE_PASSED ordinary release, owned windows, no-save and normal close.'
} finally { $desktop.Dispose() }
