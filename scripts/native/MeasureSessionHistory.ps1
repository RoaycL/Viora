[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$StableBuild,
    [Parameter(Mandatory)][string]$NativeBuild,
    [Parameter(Mandatory)][string]$CandidateBuild
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or
    $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:GITHUB_REF -cne 'refs/heads/proof/session-history-empty-1677769' -or
    $env:GITHUB_EVENT_NAME -cne 'push' -or $env:GITHUB_JOB -cne 'history-empty') {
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
$out = Join-Path $env:RUNNER_TEMP 'history-empty-evidence'
if (Test-Path -LiteralPath $out) { throw 'Evidence directory already exists.' }
[void](New-Item -ItemType Directory -Path $out)
Add-Type -Path @((Join-Path "$PWD/proof-tools/scripts/native" 'WindowsReleaseDesktop.cs'),
    (Join-Path "$PWD/proof-tools/scripts/native" 'WindowsExactEmptyHome.cs'), (Join-Path $PSScriptRoot 'HistoryFrame.cs')) -ReferencedAssemblies @('System.dll', 'System.Core.dll', 'System.Drawing.dll')
Add-Type -AssemblyName System.Drawing,UIAutomationClient,UIAutomationTypes
$nativeTitle = 'Viora ' + [char]0x00b7 + ' ' + (-join @([char]0x539f, [char]0x751f, [char]0x9884, [char]0x89c8))
$apps = @(
    @{Name='flutter'; Build=$StableBuild; Exe='Viora.exe'; Title='Viora'},
    @{Name='stock'; Build=$NativeBuild; Exe='Viora.Native.Windows.exe'; Title=$nativeTitle},
    @{Name='candidate'; Build=$CandidateBuild; Exe='Viora.Native.Windows.exe'; Title=$nativeTitle}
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
$script:oldSerial=0
function Get-OldState($profile,$owner,$size) {
    if ($owner.HasExited) {throw 'Flutter exited before responding.'}
    $script:oldSerial++
    $tmp=Join-Path $profile 'Temp'
    $req=Join-Path $tmp 'hover-request.txt'
    [IO.File]::WriteAllText($req,[string]$script:oldSerial,[Text.Encoding]::ASCII)
    $file=Join-Path $tmp ("hover-response-{0}.json" -f $script:oldSerial)
    $sw=[Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $file -PathType Leaf) -and $sw.ElapsedMilliseconds -lt 4000) {Start-Sleep -Milliseconds 45}
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) {throw "No owned Flutter observer response (nonce $script:oldSerial)."}
    $v=Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($v.serial -ne $script:oldSerial -or $v.pid -ne $owner.Id) {throw 'Stale/wrong-owner Flutter response'}
    if (!$v.ready) {throw ("Flutter role observation unavailable: " + $v.reason)}
    if ($v.width -ne $size.w -or $v.height -ne $size.h) {throw ("Flutter view/Win32 client differ: " + $v.width + 'x' + $v.height)}
    return $v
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
function Get-LocalLibraryRow([string]$FixtureName,[string]$ListName='本地视频') {
    $list = Get-Control $shellUi ([Windows.Automation.ControlType]::List) $ListName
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


function RelativeRect($node,$origin){$r=$node.Current.BoundingRectangle;return ,@(($r.Left-$origin.X),($r.Top-$origin.Y),$r.Width,$r.Height)}
function MoveAt($window,$owner,[int]$x,[int]$y){
    if(![WindowsReleaseDesktop]::HomeProofCursorEquals($x,$y)){[WindowsReleaseDesktop]::HomeProofMove($window,$owner.Id,$x,$y)}
    Start-Sleep -Milliseconds 350
    if(![WindowsReleaseDesktop]::HomeProofCursorEquals($x,$y) -or ![WindowsReleaseDesktop]::OwnsLibraryPoint($window,$owner.Id,$x,$y)){throw 'Pointer did not land in the owned client'}
}
function HistoryClick($window,$owner,$origin,$r){
    $x=[int]($origin.X+$r[0]+[Math]::Min($r[2],$r[3])*.5);$y=[int]($origin.Y+$r[1]+$r[3]*.5)
    MoveAt $window $owner $x $y
    [WindowsReleaseDesktop]::ClickLibraryRow($window,$owner.Id,$x,$y)
}
$metrics=@{}; $phaseErrors=@()
$desktop=[WindowsExactEmptyHome+CaptureDesktop]::new()
try {
    foreach ($app in $apps) {
        $build = (Resolve-Path -LiteralPath $app.Build).Path
        $exe = Join-Path $build $app.Exe
        if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Expected the pinned built executable.' }
        $profile = Join-Path $out "viora-parity-empty-profile-$($app.Name)"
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
                $root=$ae::FromHandle($window);$appPid=$owner.Id;$shell=$window;$shellUi=$root;$button=$buttonType
                if($app.Name -ceq 'flutter') {
                    $v=Get-OldState $profile $owner $size
                    if($v.active -cne 'home'){throw 'Legacy did not start on real Home'}
                    HistoryClick $window $owner $origin $v.nav
                    Start-Sleep -Milliseconds 800
                    MoveAt $window $owner ([int]($origin.X+$size.w*.82)) ([int]($origin.Y+$size.h*.70))
                    $v=Wait-For 'settled original History (empty, not loading)' 9000 {
                        $m=Get-OldState $profile $owner $size
                        if($m.active -ceq 'history' -and $m.PSObject.Properties['empty'] -and $m.empty){$m}
                    }
                    if($v.oldTitle -cne '还没有观看记录' -or $v.oldExplanation -cne '看过的电影和剧集会出现在这里，下次从上次停下的地方接着看'){throw 'Unexpected legacy empty state'}
                    $m=@{disc=$v.disc;heading=$v.heading;explanation=$v.explanation;count=$v.count;focus=$v.railFocus}
                }else {
                    $nav=Wait-For 'enabled History nav' 6000 {Find-HomeButton $root $owner.Id '观看记录'}
                    HistoryClick $window $owner $origin (RelativeRect $nav $origin)
                    Start-Sleep -Milliseconds 800
                    MoveAt $window $owner ([int]($origin.X+$size.w*.82)) ([int]($origin.Y+$size.h*.70))
                    if($app.Name -ceq 'stock'){
                        $note=Wait-For 'actual original native one-line empty note' 5000 {Get-Control $root ([Windows.Automation.ControlType]::Text) '本次会话还没有本地观看记录。'}
                        if(Get-Control $root ([Windows.Automation.ControlType]::Text) '还没有观看记录'){throw 'Native baseline unexpectedly already has centered title'}
                        $m=@{note=(RelativeRect $note $origin);focus=(Owns-Focus $nav $owner.Id)}
                    }else{
                        $head=Wait-For 'candidate actual accessible local zero header' 5000 {
                            $prop=[Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty,'SessionHistoryEmptyHeading')
                            $el=$root.FindFirst([Windows.Automation.TreeScope]::Descendants,$prop);
                            if($el -and $el.Current.ProcessId -eq $owner.Id -and !$el.Current.IsOffscreen -and $el.Current.Name -ceq '观看记录，本次会话 0 条'){$el}
                        }
                        $title=Wait-For 'real retained Chinese empty heading' 5000 {Get-Control $root ([Windows.Automation.ControlType]::Text) '还没有观看记录'}
                        $exp=Wait-For 'truthful local-session explanation' 5000 {Get-Control $root ([Windows.Automation.ControlType]::Text) '本次会话播放过的本地视频会出现在这里。'}
                        $m=@{heading=(RelativeRect $title $origin);explanation=(RelativeRect $exp $origin);count=(RelativeRect $head $origin);focus=(Owns-Focus $nav $owner.Id)}
                    }
                }
                $file=Join-Path $out ($app.Name+'.png')
                $im=[HistoryFrame]::Capture($window,$owner.Id,$size.w,$size.h)
                try{$im.Save($file,[Drawing.Imaging.ImageFormat]::Png)}finally{$im.Dispose()}
                $m.file=$file
                $metrics[$app.Name]=$m
                Write-Host ("HISTORY_FRAME "+$app.Name+' '+($m|ConvertTo-Json -Compress))
                if($app.Name -ceq 'candidate'){
                    # Reuse the verified, owner-bound ordinary Library import of only the pinned synthetic bookmark fixture.
                $fixtureDir=Join-Path $env:RUNNER_TEMP ('viora-release-ui-'+[Guid]::NewGuid().ToString('N'))
                if(Test-Path -LiteralPath $fixtureDir){throw 'Fixture scratch already exists'}
                [void](New-Item -ItemType Directory -Path $fixtureDir)
                $sampleName='Viora offline synthetic chapters.mp4'; $sample=Join-Path $fixtureDir $sampleName
                $asset=Join-Path $env:GITHUB_WORKSPACE 'native/fixtures/windows-release-ui.mp4.b64'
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
                    $sliderType=[Windows.Automation.ControlType]::Slider
                    $playerUi=$ae::FromHandle($player)
                    $null=Wait-For 'natural green decoded chapter before pause' 6500 {[WindowsReleaseDesktop]::Color($player,$owner.Id,'G')}
                    [WindowsReleaseDesktop]::Key($player,$owner.Id,0x4b)
                    [WindowsReleaseDesktop]::Key($player,$owner.Id,0x38)
                    $null=Wait-For 'first player actual red decoded chapter after 80 percent seek' 5000 {[WindowsReleaseDesktop]::Color($player,$owner.Id,'R')}
                    $still=[Diagnostics.Stopwatch]::StartNew()
                    while($still.ElapsedMilliseconds -lt 2250){
                        if(![WindowsReleaseDesktop]::Color($player,$owner.Id,'R')){throw 'Owned red chapter was not stationary after pause and seek'}
                        Start-Sleep -Milliseconds 65
                    }
                    $slider=Wait-For 'first player real active local timeline' 5000 {Get-Control $playerUi $sliderType '播放进度' 'VioraLocalTimeline'}
                    $range=$slider.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
                    $stored=[double]$range.Current.Value;$whole=[double]$range.Current.Maximum
                    Write-Host "HISTORY_BOOKMARK: decoded red stationary=$($still.ElapsedMilliseconds) ms; savedMs=$stored durationMs=$whole"
                    if($whole -lt 13500 -or $whole -gt 14500 -or [Math]::Abs($stored - (0.8 * $whole)) -gt 450){throw 'Wrong bookmark in actual first player range'}
                    if(![WindowsReleaseDesktop]::Close($player,$owner.Id)){throw 'Could not close first player'}
                    $null=Wait-For 'first player removed' 6000 {$player -notin [WindowsReleaseDesktop]::Windows()}
                    $nav=Wait-For 'return to ordinary History after playback' 5000 {Get-Control $root $button '观看记录'}
                    Activate-Button 'History after owned local playback' $window $nav
                    $normal=Wait-For 'unchanged populated local note' 5000 {Get-Control $root ([Windows.Automation.ControlType]::Text) '仅显示本次会话播放过的本地视频，选择后可重新打开。'}
                    if(Get-Control $root ([Windows.Automation.ControlType]::Text) '还没有观看记录'){throw 'Stale empty state after actual playback'}
                    $row=Wait-For 'same real video in history' 6000 {Get-LocalLibraryRow $sampleName '本次会话的本地观看记录'}
                    $rowId=$row.GetRuntimeId() -join ','
                    $list=Get-Control $root ([Windows.Automation.ControlType]::List) '本次会话的本地观看记录'
                    $listId=$list.GetRuntimeId() -join ','
                    if(!$rowId -or !$listId -or !(Is-UiaDescendant $row $listId)){throw 'History item identity unknown'}
                    $rb=$row.Current.BoundingRectangle
                    $sx=[int]($rb.Left+$rb.Width*.6);$sy=[int]($rb.Top+$rb.Height*.5)
                    MoveAt $window $owner $sx $sy
                    [WindowsReleaseDesktop]::ClickLibraryRow($window,$owner.Id,$sx,$sy)
                    $again=Wait-For 'existing History row opens its ordinary player' 8000 {Get-ExactWindow 'Viora · 本地播放预览'}
                    if($again -eq $window -or ![WindowsReleaseDesktop]::Owns($again,$appPid)){throw 'Not a distinct owned replay HWND'}
                    $null=Wait-For 'verified foreground replay HWND' 4000 {[WindowsReleaseDesktop]::GetForegroundWindow() -eq $again}
                    $againUi=$ae::FromHandle($again)
                    $continue=Wait-For 'owned saved-position dialog with both Continue / Start Over' 4000 {
                        if(![WindowsReleaseDesktop]::OwnsLibraryKeyboard($again,$appPid)){return}
                        $resume=Get-Control $againUi $button '继续播放'
                        $restart=Get-Control $againUi $button '从头播放'
                        if($resume -and $restart -and $resume.Current.ProcessId -eq $appPid -and $restart.Current.ProcessId -eq $appPid){$resume}
                    }
                    Focus-Control 'History replay: Continue saved playback' $again $continue
                    $age=[Diagnostics.Stopwatch]::StartNew()
                    [WindowsReleaseDesktop]::ActivateFocusedButton($again,$appPid,[IntPtr]::Zero)
                    $firstRed=-1;$seen=$false;$position=-1.0
                    while($age.ElapsedMilliseconds -lt 4000){
                        if(![WindowsReleaseDesktop]::Owns($again,$appPid) -or [WindowsReleaseDesktop]::GetForegroundWindow() -ne $again){throw 'Replay lost its owned foreground HWND'}
                        if($firstRed -lt 0 -and ([WindowsReleaseDesktop]::Color($again,$appPid,'B') -or [WindowsReleaseDesktop]::Color($again,$appPid,'G'))){throw 'Wrong first replay chapter'}
                        if([WindowsReleaseDesktop]::Color($again,$appPid,'R')){
                            if($firstRed -lt 0){$firstRed=$age.ElapsedMilliseconds}
                            $sp=Get-Control $againUi $sliderType '播放进度' 'VioraLocalTimeline'
                            if($sp -and $sp.Current.ProcessId -eq $appPid){
                                $rg=$sp.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
                                $position=[double]$rg.Current.Value
                                if([Math]::Abs([double]$rg.Current.Maximum - $whole) -le 100 -and $position -ge ($stored-450) -and $position -le ($stored+$age.ElapsedMilliseconds+500) -and $position -le $whole -and $age.ElapsedMilliseconds -lt 4000){$seen=$true;break}
                            }
                        }
                        Start-Sleep -Milliseconds 25
                    }
                    Write-Host "HISTORY_TRUE_CONTINUE: unique-owned-HWND=$again savedMs=$stored firstRedMs=$firstRed measuredMs=$($age.ElapsedMilliseconds) actualMs=$position durationMs=$whole"
                    if(!$seen -or $firstRed -lt 0 -or $firstRed -ge 4000){throw 'Did not observe both the first red decoded chapter and the matching nonzero position'}
                    if(![WindowsReleaseDesktop]::Close($again,$owner.Id)){throw 'Could not close reopened player'}
                    $null=Wait-For 'replayed player gone' 6000 {$again -notin [WindowsReleaseDesktop]::Windows()}
                    $null=Wait-For 'unchanged History list, same row and original focus after second player closes' 6000 {
                        if([WindowsReleaseDesktop]::GetForegroundWindow() -ne $window -or ![WindowsReleaseDesktop]::OwnsLibraryKeyboard($window,$appPid)){return}
                        $l=Get-Control $root ([Windows.Automation.ControlType]::List) '本次会话的本地观看记录'
                        $r=Get-LocalLibraryRow $sampleName '本次会话的本地观看记录'
                        if($l -and $r -and ($l.GetRuntimeId() -join ',') -ceq $listId -and ($r.GetRuntimeId() -join ',') -ceq $rowId -and (Owns-Focus $r $appPid)){$true}
                    }
                    Write-Host 'HISTORY_NONEMPTY_PASS ordinary Library import -> real decoded local playback -> actual session history row -> replay -> close'
                }
            }
            [void][WindowsReleaseDesktop]::Close($window,$owner.Id)
            if($app.Name -cne 'flutter'){
                $code=$launch.NativeExitCode(6000);Write-Host ('HISTORY_CLOSE '+$app.Name+' '+$code)
                if($null -eq $code -or $code -ne 0){throw 'Owned native process did not close normally'}
            }
            if($app.Name -ceq 'candidate'){
                $dirs=@((Join-Path $profile 'Local'),(Join-Path $profile 'Roaming'),[Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData),[Environment]::GetFolderPath([Environment+SpecialFolder]::ApplicationData))
                Assert-HomePlaybackProfile @($dirs|ForEach-Object {Join-Path $_ 'Viora.Native.Windows'}) @($dirs|ForEach-Object {Join-Path $_ 'Viora.NativePreview'})
            }
        } catch {$phaseErrors+=($app.Name+': '+$_.Exception.Message);Write-Warning $phaseErrors[-1]}finally{$launch.Dispose()}
    }
    if(@('flutter','stock','candidate')|Where-Object {!$metrics.ContainsKey($_)}){throw ('Missing real History state: '+($phaseErrors -join '; '))}
    $o=$metrics.flutter;$s=$metrics.stock;$n=$metrics.candidate;
    $old=@([HistoryFrame]::Circle($o.file,[double[]]$o.disc).Split(',')|ForEach-Object{[int]$_})
    $stock=@([HistoryFrame]::Circle($s.file,[double[]]$o.disc).Split(',')|ForEach-Object{[int]$_})
    $new=@([HistoryFrame]::Circle($n.file,[double[]]$o.disc).Split(',')|ForEach-Object{[int]$_})
    $t1=@([HistoryFrame]::TextInk($o.file,[double[]]$o.heading).Split(',')|ForEach-Object{[int]$_});$t2=@([HistoryFrame]::TextInk($n.file,[double[]]$n.heading).Split(',')|ForEach-Object{[int]$_})
    Write-Host ("HISTORY_GEOMETRY old/curr/new [count,l,t,w,h,fill,glyph]: "+($old -join ',')+' / '+($stock -join ',')+' / '+($new -join ',')+'; same heading ink [n,l,t,r,b] '+($t1 -join ',')+' / '+($t2 -join ','))
    $note=@([HistoryFrame]::TextInk($s.file,[double[]]$s.note).Split(',')|ForEach-Object{[int]$_})
    Write-Host ("HISTORY_STOCK_NOTE_FRONT [count,l,t,r,b] "+($note -join ',')+"; rail-focus old/stock/candidate="+$o.focus+"/"+$s.focus+"/"+$n.focus)
    if($note[0] -lt 45 -or $note[3]-$note[1] -lt 35 -or $note[4]-$note[2] -lt 5){throw 'Stock note lacks actual visible localized text ink'}
    if(!$o.focus -or !$s.focus -or !$n.focus){throw 'Actual History rail focus did not remain for all three empty pages'}
    if($old[0] -ne 1 -or $new[0] -ne 1 -or $stock[0] -ne 0 -or $old[6] -lt 25 -or $new[6] -lt 25){throw 'Expected unique old/new circular history icon and none in current native screenshot'}
    if([Math]::Abs($old[1]-$new[1]) -gt 2 -or [Math]::Abs($old[2]-$new[2]) -gt 6 -or [Math]::Abs($old[3]-$new[3]) -gt 2 -or [Math]::Abs($old[4]-$new[4]) -gt 2){throw 'Rendered circle placement/diameter does not match'}
    if($t1[0] -lt 80 -or $t2[0] -lt 80 -or [Math]::Abs(($t1[1]+$t1[3]) - ($t2[1]+$t2[3])) -gt 6 -or [Math]::Abs($t1[2]-$t2[2]) -gt 8){throw 'Centered visible title does not match'}
    if($n.focus -ne $s.focus){throw 'Empty History navigation focus changed'}
    if($phaseErrors.Count){throw ($phaseErrors -join '; ')}
    Write-Host 'HISTORY_EMPTY_VERIFIED: genuine History route, visible zero-data chrome and focus; existing local history tested separately'
}finally{$desktop.Dispose()}
