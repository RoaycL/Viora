[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{64}\z')][string]$ExpectedStageTree,
    [ValidateSet('LocalFile', 'SeekImport', 'HomeButton', 'HomeShortcut', 'HomeShelves')][string]$Scenario = 'LocalFile',
    [switch]$PlayHomeFixture,
    [switch]$VerifyLocalOverlay,
    [switch]$TraceOwnedLibraryStowed,
    [switch]$TraceOwnedLibraryStages,
    [switch]$TestPreviewFallback,
    [switch]$CaptureSyntheticSettings,
    [switch]$VerifyCompactRail,
    [switch]$CaptureSyntheticHome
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

$homeScenario = $Scenario -in @('HomeButton', 'HomeShortcut')
if ($VerifyLocalOverlay -and ($Scenario -ne 'LocalFile' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_REF -cne 'refs/heads/native/windows-stable-shell-ui' -or
    $env:GITHUB_JOB -cne 'winui-shell-parity')) {
    throw 'Overlay interaction verification is scoped to isolated hosted Windows playback.'
}
$homeShelves = $Scenario -ceq 'HomeShelves'
if ($homeShelves -and ($PlayHomeFixture -or $TraceOwnedLibraryStages -or $TraceOwnedLibraryStowed -or $TestPreviewFallback -or
    $env:GITHUB_JOB -cne 'windows-stable-home-shelves' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_REF -cne 'refs/heads/native/windows-stable-shell-ui')) {
    throw 'The Home shelf proof is only for the isolated same-repository hosted Windows stable-shell branch job.'
}
if ($PlayHomeFixture -and -not $homeScenario) { throw 'Synthetic Home playback requires an explicit Home scenario.' }
if ($CaptureSyntheticHome -and ($Scenario -ne 'HomeButton' -or -not $PlayHomeFixture -or
    $env:GITHUB_EVENT_NAME -cne 'push' -or $env:GITHUB_REF -cne 'refs/heads/native/windows-stable-shell-ui')) {
    throw 'Visual capture requires the exact hosted synthetic Home workflow.'
}
if ($VerifyCompactRail -and ($Scenario -ne 'SeekImport' -or -not $CaptureSyntheticSettings -or $TestPreviewFallback -or
    $env:GITHUB_EVENT_NAME -cne 'push' -or $env:GITHUB_REF -cne 'refs/heads/native/windows-stable-shell-ui' -or
    $env:GITHUB_JOB -cne 'winui-shell-parity')) {
    throw 'Compact rail verification is scoped to the owned Windows Settings job.'
}
if ($CaptureSyntheticSettings -and ($Scenario -ne 'SeekImport' -or $TestPreviewFallback -or
    $env:GITHUB_EVENT_NAME -cne 'push' -or $env:GITHUB_REF -cne 'refs/heads/native/windows-stable-shell-ui' -or
    $env:GITHUB_JOB -cne 'winui-shell-parity')) {
    throw 'Settings capture requires the exact hosted synthetic SeekImport workflow.'
}
if ($TestPreviewFallback -and ($Scenario -ne 'SeekImport' -or $TraceOwnedLibraryStages -or $TraceOwnedLibraryStowed -or
    $env:GITHUB_JOB -cne 'windows-preview-fallback' -or $env:GITHUB_EVENT_NAME -cne 'pull_request' -or
    $env:GITHUB_HEAD_REF -cne 'native/windows-android-tv')) {
    throw 'Preview fallback is only for the independent same-repository hosted Settings scenario.'
}

if ($TraceOwnedLibraryStages -and ($Scenario -ne 'LocalFile' -or $TraceOwnedLibraryStowed -or
    $env:GITHUB_JOB -cne 'windows-library-stages' -or $env:GITHUB_EVENT_NAME -cne 'pull_request' -or
    $env:GITHUB_HEAD_REF -cne 'native/windows-android-tv')) {
    throw 'Stage observation is only for the isolated same-repo draft Library diagnostic job.'
}

$stageName = if ($TraceOwnedLibraryStages) { 'viora-native-diagnostic' } else { 'viora-native' }
$stage = Join-Path $env:RUNNER_TEMP $stageName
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
if ($Scenario -eq 'LocalFile' -or $PlayHomeFixture -or $homeShelves) {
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
$desktopSource = Join-Path $PSScriptRoot 'WindowsReleaseDesktop.cs'
if ($TraceOwnedLibraryStowed) {
    if ($Scenario -ne 'LocalFile') { throw 'Stowed observation is only for the synthetic hosted Library run.' }
    Add-Type -Path @($desktopSource, (Join-Path $PSScriptRoot 'WindowsReleaseStowed.cs'))
} else {
    Add-Type -Path $desktopSource
}
if (-not [WindowsReleaseDesktop]::InputDesktopReady()) { throw 'Input desktop is locked or not interactive.' }

function Select-LibraryCrashEvidence([string]$EventXml, [int]$ExpectedPid, [string]$ExpectedExe,
                                      [DateTime]$FromUtc, [DateTime]$UntilUtc) {
    if ($ExpectedPid -le 0 -or -not $EventXml -or $EventXml.Length -gt 24576 -or $EventXml -match '<!DOCTYPE') { return }
    [xml]$record = $EventXml
    $ns = [Xml.XmlNamespaceManager]::new($record.NameTable)
    $ns.AddNamespace('w', 'http://schemas.microsoft.com/win/2004/08/events/event')
    $system = $record.SelectSingleNode('/w:Event/w:System', $ns)
    if ($null -eq $system) { return }
    $time = $system.SelectSingleNode('w:TimeCreated/@SystemTime', $ns)
    $provider = $system.SelectSingleNode('w:Provider/@Name', $ns)
    $id = $system.SelectSingleNode('w:EventID', $ns)
    $when = [DateTimeOffset]::MinValue
    if ($null -eq $time -or $null -eq $provider -or $null -eq $id -or
        -not [DateTimeOffset]::TryParse($time.Value, [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$when) -or
        $when.UtcDateTime -lt $FromUtc -or $when.UtcDateTime -gt $UntilUtc) { return }
    $data = $record.SelectNodes('/w:Event/w:EventData/w:Data', $ns)
    if ($provider.Value -ceq 'Application Error' -and $id.InnerText -ceq '1000') {
        $fields = @{}
        foreach ($node in $data) {
            $key = $node.GetAttribute('Name')
            if (-not $key) { continue }
            if ($fields.ContainsKey($key)) { return }
            $fields[$key] = $node.InnerText
        }
        $exactPid = @("$ExpectedPid", ('0x{0:x}' -f $ExpectedPid), ('0x{0:x8}' -f $ExpectedPid))
        if ($fields['ProcessId'] -notin $exactPid -or $fields['AppName'] -ine 'Viora.Native.Windows.exe' -or
            $fields['AppPath'] -ine $ExpectedExe -or $fields['ExceptionCode'] -notmatch '\A(?:0x)?[0-9a-f]{8}\z') { return }
        $module = 'other'
        if ($fields['ModuleName'] -in @('kernelbase.dll','ntdll.dll','combase.dll','microsoft.ui.xaml.dll',
                                        'microsoft.windowsappruntime.dll','coreclr.dll','mfplat.dll')) {
            $module = $fields['ModuleName'].ToLowerInvariant()
        }
        $code = ($fields['ExceptionCode'] -replace '^0x','').ToUpperInvariant()
        return "class=application-error code=0x$code module=$module"
    }
    if ($provider.Value -ceq '.NET Runtime' -and $id.InnerText -ceq '1026') {
        # Legacy runtime records without a nonzero source PID cannot be attributed.
        $execution = $system.SelectSingleNode('w:Execution/@ProcessID', $ns)
        if ($null -eq $execution -or $execution.Value -cne "$ExpectedPid" -or $data.Count -ne 1) { return }
        $body = $data[0].InnerText
        if ($body -cnotmatch '(?m)^Application: Viora\.Native\.Windows\.exe\r?$') { return }
        $exception = 'other'
        if ($body -cmatch '(?m)^Exception Info: (System\.(?:InvalidOperationException|ArgumentNullException|ArgumentException|NullReferenceException|AccessViolationException|ObjectDisposedException|IO\.FileNotFoundException|Runtime\.InteropServices\.COMException))(?=[\s:]|$)') {
            $exception = $Matches[1]
        }
        $source = 'not-observed'
        if ($body -cmatch '(?m)^\s*at (Viora\.WinUI\.(?:PlayerWindow\.(?:ChooseFileAsync|ChooseStart|Start|\.ctor)|ShellWindow\.(?:OpenPlayer|CreatePlayerWindow|ShowLocalLibrary)))\(') {
            $source = $Matches[1]
        }
        return "class=managed-error exception=$exception source=$source"
    }
}

function Write-LibraryCrashEvidence([int]$ExpectedPid, [string]$ExpectedExe, [DateTime]$FromUtc) {
    if ($ExpectedPid -le 0) { return }
    # Optional and local. Give the provider one bounded chance to publish the event.
    Start-Sleep -Milliseconds 350
    $until = [DateTime]::UtcNow
    if (($until - $FromUtc).TotalSeconds -gt 121) { return }
    $time = "TimeCreated[@SystemTime >= '$($FromUtc.ToString('o'))' and @SystemTime <= '$($until.ToString('o'))']"
    $hex = '0x{0:x}' -f $ExpectedPid
    $paddedHex = '0x{0:x8}' -f $ExpectedPid
    $source = "Data[@Name='ProcessId']='$ExpectedPid' or Data[@Name='ProcessId']='$hex' or Data[@Name='ProcessId']='$paddedHex'"
    $filters = @(
        "*[System[Provider[@Name='Application Error'] and EventID=1000 and $time]] and *[EventData[Data[@Name='AppName']='Viora.Native.Windows.exe' and ($source)]]",
        "*[System[Provider[@Name='.NET Runtime'] and EventID=1026 and Execution[@ProcessID=$ExpectedPid] and $time]]"
    )
    $found = $false
    foreach ($filter in $filters) {
        try {
            $records = @(Get-WinEvent -LogName 'Application' -FilterXPath $filter -MaxEvents 4 -ErrorAction Stop)
            foreach ($eventRecord in $records) {
                $summary = Select-LibraryCrashEvidence ($eventRecord.ToXml()) $ExpectedPid $ExpectedExe $FromUtc $until
                if ($summary) { Write-Host "Release UI: exact Library process record $summary"; $found = $true }
            }
        } catch {
            # No match, no access, or malformed record. Do not print raw event/exception data.
        }
    }
    if (-not $found) { Write-Host 'Release UI: no attributable Library process error record observed.' }
}

function Wait-For([string]$Step, [int]$Ms, [scriptblock]$Read) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($Scenario -eq 'LocalFile') {
            $exitCode = $job.NativeExitCode(0)
            if ($null -ne $exitCode) {
                $status = Format-NativeShellExit $exitCode
                if ($exitCode -ne 0) { Write-LibraryCrashEvidence $appPid $libraryExe $libraryLaunchUtc }
                throw "App exited during $Step with native status $status (launch age $($launchAge.ElapsedMilliseconds) ms)."
            }
        } elseif ($homeScenario -or $homeShelves) {
            $exitCode = $job.NativeExitCode(0)
            if ($null -ne $exitCode) { throw "Home app exited during $Step with native status $(Format-NativeShellExit $exitCode)." }
        } elseif ($job.Process.HasExited) { throw "App exited during $Step." }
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
function Save-SyntheticNativeFrame([IntPtr]$Window, [int]$ExpectedPid, [ValidateSet("Home", "Settings")][string]$Page) {
    $first = [WindowsReleaseDesktop]::OwnedClientCaptureBounds($Window, $ExpectedPid)
    if ($first.Count -ne 4) { throw 'Expected the fully visible owned app client for the visual capture.' }
    Add-Type -AssemblyName System.Drawing
    $image = [Drawing.Bitmap]::new($first[2], $first[3], [Drawing.Imaging.PixelFormat]::Format32bppRgb)
    try {
        $graphics = [Drawing.Graphics]::FromImage($image)
        try {
            $graphics.CopyFromScreen($first[0], $first[1], 0, 0,
                [Drawing.Size]::new($first[2], $first[3]), [Drawing.CopyPixelOperation]::SourceCopy)
        } finally { $graphics.Dispose() }
        $after = [WindowsReleaseDesktop]::OwnedClientCaptureBounds($Window, $ExpectedPid)
        if (($first -join ',') -cne ($after -join ',')) { throw 'App client changed while sampling its visual frame.' }
        $directory = Join-Path $env:RUNNER_TEMP 'viora-native-ui-evidence'
        if (Test-Path -LiteralPath $directory) { throw 'Expected a fresh visual evidence directory.' }
        $null = New-Item -Path $directory -ItemType Directory
        $image.Save((Join-Path $directory "windows-native-$($Page.ToLowerInvariant()).png"), [Drawing.Imaging.ImageFormat]::Png)
        Write-Output "VIORA_NATIVE_$($Page.ToUpperInvariant())_IMAGE: $($first[2])x$($first[3]) owned client, synthetic session"
    } finally { $image.Dispose() }
}

function Get-PhysicalBounds($Element) {
    $r = $Element.Current.BoundingRectangle
    return ,([double[]]@($r.Left, $r.Top, $r.Right, $r.Bottom))
}
function Is-ExactLibraryRow($Row, [string]$RowId, $List, [string]$ListId) {
    if (-not $Row -or -not $RowId -or -not $List -or -not $ListId) { return $false }
    $rowInfo = $Row.Current
    $listInfo = $List.Current
    return $rowInfo.ProcessId -eq $appPid -and $listInfo.ProcessId -eq $appPid -and
        $listInfo.ControlType -eq [Windows.Automation.ControlType]::List -and
        $rowInfo.ControlType -eq [Windows.Automation.ControlType]::ListItem -and
        $listInfo.IsEnabled -and -not $listInfo.IsOffscreen -and
        $rowInfo.IsEnabled -and $rowInfo.IsKeyboardFocusable -and -not $rowInfo.IsOffscreen -and
        ($List.GetRuntimeId() -join ',') -ceq $ListId -and
        ($Row.GetRuntimeId() -join ',') -ceq $RowId -and (Is-UiaDescendant $Row $ListId)
}
function Test-ExactLibraryKeyTarget([string]$File, [string]$RowId, [string]$ListId) {
    if (-not [WindowsReleaseDesktop]::OwnsLibraryKeyboard($shell, $appPid)) { return $false }
    $current = Get-LocalLibraryRow $File
    $list = Get-Control $shellUi ([Windows.Automation.ControlType]::List) '本地视频'
    if (-not (Is-ExactLibraryRow $current $RowId $list $ListId) -or -not $current.Current.HasKeyboardFocus) { return $false }
    $focused = [Windows.Automation.AutomationElement]::FocusedElement
    # Enter's original XAML source must be the ListViewItem, not its TextBlock
    # or an adjacent button. Require exact runtime ID from Microsoft's UIA focus readback.
    return $null -ne $focused -and $focused.Current.ProcessId -eq $appPid -and
        $focused.Current.ControlType -eq [Windows.Automation.ControlType]::ListItem -and
        $focused.Current.IsEnabled -and -not $focused.Current.IsOffscreen -and $focused.Current.HasKeyboardFocus -and
        ($focused.GetRuntimeId() -join ',') -ceq $RowId -and (Is-UiaDescendant $focused $ListId)
}
function Write-LibraryFocusDiagnostic([string]$Phase, $Row, $List) {
    if (-not [WindowsReleaseDesktop]::Owns($shell, $appPid) -or [WindowsReleaseDesktop]::GetForegroundWindow() -ne $shell) {
        Write-Host "Release UI: Library $Phase foreground-owner=false"
        return
    }
    $native = [WindowsReleaseDesktop]::OwnsLibraryKeyboard($shell, $appPid)
    try {
        if ($null -eq $Row -or $null -eq $List -or $Row.Current.ProcessId -ne $appPid -or $List.Current.ProcessId -ne $appPid) {
            Write-Host "Release UI: Library $Phase native-focus=$native owned-row=false"
            return
        }
        $kind = 'not-owned'
        $focus = [Windows.Automation.AutomationElement]::FocusedElement
        if ($null -ne $focus -and $focus.Current.ProcessId -eq $appPid -and
            (Is-UiaDescendant $focus ($shellUi.GetRuntimeId() -join ','))) {
            switch ($focus.Current.ControlType) {
                ([Windows.Automation.ControlType]::ListItem) { $kind = 'list-item'; break }
                ([Windows.Automation.ControlType]::List) { $kind = 'list'; break }
                ([Windows.Automation.ControlType]::Button) { $kind = 'button'; break }
                ([Windows.Automation.ControlType]::Text) { $kind = 'text'; break }
                default { $kind = 'other' }
            }
        }
        $clip = [WindowsReleaseDesktop]::LibraryRowCandidates((Get-PhysicalBounds $Row), (Get-PhysicalBounds $List), (Get-PhysicalBounds $shellUi))
        $rowInfo = $Row.Current
        # Report booleans and fixed type categories only, never labels, IDs or coordinates.
        Write-Host ("Release UI: Library $Phase native-focus=$native row-focusable=$($rowInfo.IsKeyboardFocusable)" +
            " row-enabled=$($rowInfo.IsEnabled) row-offscreen=$($rowInfo.IsOffscreen) row-has-focus=$($rowInfo.HasKeyboardFocus)" +
            " clip-has-pixels=$($clip.Length -gt 0) uia-focus-kind=$kind")
    } catch {
        Write-Host "Release UI: Library $Phase native-focus=$native UIA observation unavailable"
    }
}
function Write-OwnedWindowDiagnostic {
    $kinds = @([WindowsReleaseDesktop]::Windows() | Where-Object {
        [WindowsReleaseDesktop]::Owns($_, $appPid)
    } | Select-Object -First 8 | ForEach-Object {
        switch -CaseSensitive ([WindowsReleaseDesktop]::Title($_)) {
            'Viora · 原生预览' { 'shell'; break }
            'Viora · 本地播放预览' { 'local-player'; break }
            '' { 'untitled'; break }
            default { 'other'; break }
        }
    })
    Write-Host "Release UI: owned visible windows [$(($kinds -join ', '))]"
}
function Wait-Color([char]$Color, [int]$Time) {
    $null = Wait-For "decoded visible $Color chapter" $Time { [WindowsReleaseDesktop]::Color($player, $appPid, $Color) }
}
function Wait-LibraryFirstBlue {
    $probe = $null
    try { $probe = [WindowsReleaseDesktop+ColorFailureProbe]::new() } catch {}
    try {
        $null = Wait-For 'decoded visible B chapter' 8000 {
            [WindowsReleaseDesktop]::Color($player, $appPid, 'B', $probe)
        }
    } catch {
        if ($_.Exception.Message -ceq 'Timed out: decoded visible B chapter.') {
            try {
                $bins = if ($null -eq $probe) { 'unavailable' } else { $probe.Summary() }
                Write-Host "Release UI: Library first-blue probe $bins"
            } catch {}
        }
        throw # Preserve the original failure and never re-read the screen.
    }
}
function Wait-HomeFixtureFrames([IntPtr]$Window, [int]$ExpectedPid) {
    # The first blue chapter is only 2s. If the runner misses it or the
    # following green, accept another known forward pair, never a timer alone.
    # Classify the existing captures separately: Blue is read first and
    # Green runs only when Blue did not match. Neither probe reads pixels.
    $blueProbe = $null
    $greenProbe = $null
    try {
        $blueProbe = [WindowsReleaseDesktop+ColorFailureProbe]::new()
        $greenProbe = [WindowsReleaseDesktop+ColorFailureProbe]::new()
    } catch {}
    try {
        $first = Wait-For 'first owned Home fixture chapter' 10000 {
            if ([WindowsReleaseDesktop]::Color($Window, $ExpectedPid, 'B', $blueProbe)) { 'blue' }
            elseif ([WindowsReleaseDesktop]::Color($Window, $ExpectedPid, 'G', $greenProbe)) { 'green' }
        }
    } catch {
        if ($_.Exception.Message -ceq 'Timed out: first owned Home fixture chapter.') {
            try {
                $blueBins = if ($null -eq $blueProbe) { 'unavailable' } else { $blueProbe.Summary() }
                $greenBins = if ($null -eq $greenProbe) { 'unavailable' } else { $greenProbe.Summary() }
                Write-Host "Release UI: Home first-chapter probe B-attempts=[$blueBins] G-attempts=[$greenBins]"
            } catch {}
            $summary = 'status=Unavailable close=Unavailable'
            try {
                # Deliberately lazy: only the already-failed synthetic run inspects its owned footer.
                $automationReferences = @(
                    [Windows.Automation.AutomationElement].Assembly.Location,
                    [Windows.Automation.ControlType].Assembly.Location
                ) | Select-Object -Unique
                Add-Type -Path (Join-Path $PSScriptRoot 'WindowsHomeFailureState.cs') -ReferencedAssemblies $automationReferences -WarningAction SilentlyContinue
                $summary = [WindowsHomeFailureState]::Snapshot($Window, $ExpectedPid)
            } catch {}
            try { Write-Host "Release UI: Home first-chapter playback state $summary" } catch {}
        }
        throw # Preserve the original failure and do not sample again.
    }
    $second = Wait-For 'distinct next owned Home fixture chapter' 10000 {
        if ($first -eq 'blue') {
            if ([WindowsReleaseDesktop]::Color($Window, $ExpectedPid, 'G')) { 'green' }
            elseif ([WindowsReleaseDesktop]::Color($Window, $ExpectedPid, 'R')) { 'red' }
        } elseif ([WindowsReleaseDesktop]::Color($Window, $ExpectedPid, 'B')) { 'blue' }
    }
    return "$first then $second"
}
function Save-LocalOverlayEvidence([IntPtr]$Window, [int]$ExpectedPid) {
    $first = [WindowsReleaseDesktop]::OwnedClientCaptureBounds($Window, $ExpectedPid)
    if ($first.Count -ne 4) { throw 'Expected the fully visible owned player client.' }
    Add-Type -AssemblyName System.Drawing
    $image = [Drawing.Bitmap]::new($first[2], $first[3], [Drawing.Imaging.PixelFormat]::Format32bppRgb)
    try {
        $graphics = [Drawing.Graphics]::FromImage($image)
        try {
            $graphics.CopyFromScreen($first[0], $first[1], 0, 0,
                [Drawing.Size]::new($first[2], $first[3]), [Drawing.CopyPixelOperation]::SourceCopy)
        } finally { $graphics.Dispose() }
        $after = [WindowsReleaseDesktop]::OwnedClientCaptureBounds($Window, $ExpectedPid)
        if (($first -join ',') -cne ($after -join ',')) { throw 'Player changed during visual capture.' }
        $dir = Join-Path $env:RUNNER_TEMP 'viora-player-ui-evidence'
        $null = New-Item -ItemType Directory -Path $dir
        $image.Save((Join-Path $dir 'windows-native-player.png'), [Drawing.Imaging.ImageFormat]::Png)
        Write-Host "VIORA_NATIVE_PLAYER_IMAGE: $($first[2])x$($first[3]) owned synthetic player"
    } finally { $image.Dispose() }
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
function Open-AppearanceSettings {
    $category = Wait-For 'enabled native Appearance and Window category' 5000 {
        Get-Control $shellUi $button '界面与窗口'
    }
    Activate-Button 'open native Appearance and Window' $shell $category
    $null = Wait-For 'real compact and default navigation choices' 5000 {
        (Get-Control $shellUi $button '居中') -and (Get-Control $shellUi $button '默认')
    }
}
function Read-RailSettingsPosition {
    $node = Get-Control $shellUi $button '设置'
    if ($node -and $node.Current.ProcessId -eq $appPid) {
        $rect = $node.Current.BoundingRectangle
        if (-not $rect.IsEmpty) { return [int]$rect.Top }
    }
}
function Assert-CompactPreference([string[]]$Roots) {
    $files = @($Roots | ForEach-Object { Join-Path $_ 'compact-navigation-v1' } |
        Select-Object -Unique | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
    if ($files.Count -ne 1 -or [BitConverter]::ToString([IO.File]::ReadAllBytes($files[0])) -cne '31-0A') {
        throw 'Expected one exact native compact preference in the disposable profile.'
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

function Format-NativeShellExit($ExitCode) {
    if ($ExitCode -isnot [int] -or $ExitCode -eq 259) { throw 'Missing or invalid native shell exit status.' }
    $hex = '0x{0:X8}' -f $ExitCode
    $kind = switch -CaseSensitive ($hex) {
        '0x00000000' { 'zero'; break }
        '0xC0000005' { 'access-violation'; break }
        '0xC000013A' { 'control-c-exit'; break }
        '0xC000027B' { 'stowed-exception'; break }
        '0xC0000409' { 'fail-fast'; break }
        '0xE0434352' { 'clr-exception'; break }
        default { 'other-nonzero' }
    }
    return "$ExitCode ($hex, $kind)"
}

function Close-NativeShell([ValidateSet('First SeekImport shell','Reopened SeekImport shell','Library shell','Home shell')][string]$Label, [Diagnostics.Stopwatch]$LaunchAge) {
    $owned = [WindowsReleaseDesktop]::Owns($shell, $appPid)
    $foreground = [WindowsReleaseDesktop]::GetForegroundWindow() -eq $shell
    $state = "owned=$owned; foreground=$foreground"
    $code = $job.NativeExitCode(0)
    if ($null -ne $code) {
        throw "$label exited before WM_CLOSE: $(Format-NativeShellExit $code); $state."
    }
    if (-not $owned) { throw "$label HWND is no longer process-owned; $state. No close sent." }
    # Keep the observed exit strictly before Launch's 120s kill-on-close watchdog.
    if ($LaunchAge.ElapsedMilliseconds -ge 114000) { throw "$label has no safe close budget before its watchdog." }
    $closeProbeCaptured = $false
    try { $job.CaptureCloseGuiThread($shell); $closeProbeCaptured = $true }
    catch { } # Evidence only; a probe error cannot change the existing exit gate.
    $closeAge = [Diagnostics.Stopwatch]::StartNew()
    if (-not [WindowsReleaseDesktop]::Close($shell, $appPid)) {
        $afterOwned = [WindowsReleaseDesktop]::Owns($shell, $appPid)
        $code = $job.NativeExitCode(0)
        $exit = if ($null -ne $code) { Format-NativeShellExit $code } else { 'still running' }
        throw "$label WM_CLOSE was not posted; $state; ownedAfter=$afterOwned; process=$exit."
    }
    $code = $job.NativeExitCode(6000)
    if ($null -eq $code) {
        $afterOwned = [WindowsReleaseDesktop]::Owns($shell, $appPid)
        $guiThread = 'unavailable:thread-capture-error'
        if ($closeProbeCaptured) {
            try { $guiThread = $job.ObserveCloseGuiThread() }
            catch { $guiThread = 'unavailable:thread-observation-error' }
        }
        $windowEvidence = ''
        if ($TestPreviewFallback -and $label -ceq 'First SeekImport shell') {
            $guiWindows = 'unavailable:thread-not-running'
            if ($guiThread -ceq 'still-running') {
                try { $guiWindows = $job.ObserveCloseGuiWindows() }
                catch { $guiWindows = 'unavailable:window-observation-error' }
            }
            $windowEvidence = "; closeGuiWindows=$guiWindows"
        }
        throw "$label accepted WM_CLOSE but did not exit within 6000 ms; $state; ownedAfter=$afterOwned; closeGuiThread=$guiThread$windowEvidence."
    }
    $exit = Format-NativeShellExit $code
    if ($code -ne 0) {
        throw "$label exited after WM_CLOSE with $exit in $($closeAge.ElapsedMilliseconds) ms; $state."
    }
    if ($LaunchAge.ElapsedMilliseconds -ge 120000) { throw "$label exit cannot be distinguished from watchdog cleanup." }
    Write-Host "Release UI: $label exited normally with native status $exit after WM_CLOSE in $($closeAge.ElapsedMilliseconds) ms."
}


# Home shelf controls have identical leaf filenames in two real rows after
# playback. Match their existing accessibility purpose as well as the name,
# and never accept another process or an ambiguous element.
function Get-OwnedHomeShelfElement($Type, [string]$Name, [string]$Help = '') {
    if (-not [WindowsReleaseDesktop]::Owns($shell, $appPid)) { return }
    $properties = @(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, $Type),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Name)
    )
    if ($Help) {
        $properties += [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::HelpTextProperty, $Help)
    }
    $condition = [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]$properties)
    $items = $shellUi.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)
    if ($items.Count -gt 1) { throw 'Ambiguous owned synthetic Home shelf node.' }
    if ($items.Count -eq 1) {
        $node = $items[0]
        if ($node.Current.ProcessId -ne $appPid -or $node.Current.Name -cne $Name -or
            ($Help -and $node.Current.HelpText -cne $Help)) {
            throw 'The synthetic Home shelf node was not exactly process-owned.'
        }
        return $node
    }
}
function Get-OwnedHomeShelfCard([ValidateSet('Added','Recent')][string]$Row, [string]$Name) {
    $help = if ($Row -ceq 'Added') { '打开本次加入的本地视频' } else { '重新打开本次会话的视频' }
    Get-OwnedHomeShelfElement ([Windows.Automation.ControlType]::Button) $Name $help
}
function Test-OwnedHomeShelfFocus($Control, [string]$Id) {
    if (-not $Control -or -not $Id -or ($Control.GetRuntimeId() -join ',') -cne $Id -or
        $Control.Current.ProcessId -ne $appPid -or -not $Control.Current.IsKeyboardFocusable -or
        -not [WindowsReleaseDesktop]::OwnsLibraryKeyboard($shell, $appPid) -or
        -not (Has-ExactFocus $shell $Control $Id)) { return $false }
    $focus = [Windows.Automation.AutomationElement]::FocusedElement
    return $null -ne $focus -and $focus.Current.ProcessId -eq $appPid -and
        $focus.Current.ControlType -eq [Windows.Automation.ControlType]::Button -and
        $focus.Current.HasKeyboardFocus -and ($focus.GetRuntimeId() -join ',') -ceq $Id
}

function Has-EmptyHomePlayer($Root, [int]$ExpectedPid) {
    $button = [Windows.Automation.ControlType]::Button
    $text = [Windows.Automation.ControlType]::Text
    if (-not (Get-Control $Root $button '打开视频') -or
        -not (Get-Control $Root $text '按 Ctrl + O 选择本地视频') -or
        -not (Get-Control $Root $text '选择文件后将使用 Windows 系统解码器播放。')) { return $false }
    $condition = [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, $button),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, '关闭视频')
    ))
    $close = $Root.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)
    return $close.Count -eq 1 -and $close[0].Current.ProcessId -eq $ExpectedPid -and
        -not $close[0].Current.IsEnabled -and -not $close[0].Current.IsOffscreen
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

# Only the known disposable child trace is eligible, and only complete fixed tokens leave this reader.
function Read-OwnedLibraryStages([string]$ScratchRoot, [int]$ExpectedPid) {
    if ($ExpectedPid -le 0 -or [IO.Path]::GetFileName($ScratchRoot) -cnotmatch '\Aviora-release-ui-[0-9a-f]{32}\z') {
        throw 'Unexpected local-player trace identity.'
    }
    $reparse = [IO.FileAttributes]::ReparsePoint
    $dir = Join-Path $ScratchRoot 'Temp'
    $path = Join-Path $dir "viora-ci-local-player-stages-$ExpectedPid.log"
    foreach ($parent in @($ScratchRoot, $dir)) {
        $entry = Get-Item -LiteralPath $parent -Force
        if (-not $entry.PSIsContainer -or ($entry.Attributes -band $reparse)) {
            throw 'Unexpected local-player trace parent.'
        }
    }
    $file = Get-Item -LiteralPath $path -Force
    if ($file.PSIsContainer -or ($file.Attributes -band $reparse)) { throw 'Unexpected local-player trace file.' }
    $stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
    try {
        $length = $stream.Length
        if ($length -le 0 -or $length -gt 1024) { throw 'Unexpected local-player trace size.' }
        $bytes = [byte[]]::new([int]$length)
        $read = 0
        while ($read -lt $bytes.Length) {
            $part = $stream.Read($bytes, $read, $bytes.Length - $read)
            if ($part -le 0) { throw 'Incomplete local-player trace.' }
            $read += $part
        }
    } finally {
        $stream.Dispose()
    }
    $payload = [Text.Encoding]::ASCII.GetString($bytes)
    if (-not $payload.EndsWith("`n", [StringComparison]::Ordinal)) { throw 'Incomplete local-player stage token.' }
    $rows = $payload.Substring(0, $payload.Length - 1).Split([char]10)
    $known = @('ShellReady', 'LibraryItemClickEnter', 'WindowCreateEnter', 'XamlInitializeEnter',
        'XamlInitializeReturn', 'FirstSurfaceLayoutEnter', 'FirstSurfaceLayoutReturn', 'WindowCreateReturn',
        'ActivateEnter', 'ActivateReturn', 'DispatchAccepted', 'DispatchRejected', 'LibraryItemClickReturn',
        'DispatchEnter', 'ChooseFileEnter', 'StorageFileEnter', 'StorageFileReturn', 'StartLocalMediaEnter',
        'StartLocalMediaReturn', 'ChooseFileFailure')
    if ($rows.Length -gt 32 -or $rows[0] -cne 'ShellReady' -or
        @($rows | Where-Object { $_ -ceq 'ShellReady' }).Count -ne 1) {
        throw 'Malformed local-player stage trace.'
    }
    foreach ($row in $rows) {
        if ($known -cnotcontains $row) { throw 'Unknown local-player stage token.' }
    }
    $rows
}

function Invoke-PreviewFallbackEvidence([ValidateSet('prepare', 'reject', 'verify')][string]$Phase) {
    $roaming = [Environment]::GetFolderPath([Environment+SpecialFolder]::ApplicationData)
    $helper = Join-Path $PSScriptRoot 'verify_windows_preview_fallback.py'
    $result = @(& python -B $helper $Phase $stage $scratch $known $roaming $ExpectedStageTree)
    if ($LASTEXITCODE -ne 0 -or $result.Count -ne 1 -or $result[0] -cne "viora_preview_fallback_stage=$Phase") {
        throw "The owned preview fallback $Phase check did not produce exactly one verified result."
    }
}

$scratch = Join-Path $env:RUNNER_TEMP ("viora-release-ui-" + [Guid]::NewGuid().ToString('N'))
$null = New-Item -Path $scratch -ItemType Directory
$sample = Join-Path $scratch 'Viora offline synthetic chapters.mp4'
$job = $null
$tracePid = 0
$traceRecorded = $false
try {
    if ($Scenario -eq 'SeekImport') {
        try {
            # The process environment is isolated by Launch. Windows known folders
            # can ignore that override; require both possible roots to be unused.
            $roots = @((Join-Path $scratch 'Local\Viora.NativePreview'), (Join-Path $known 'Viora.NativePreview'))
            foreach ($root in $roots) {
                if (Test-Path -LiteralPath $root) { throw 'The disposable runner seek profile is not fresh.' }
            }
            if ($TestPreviewFallback) {
                if (Get-Process -Name 'Viora' -ErrorAction SilentlyContinue) {
                    throw 'Expected no running stable process in the dedicated fallback profile.'
                }
                Invoke-PreviewFallbackEvidence 'prepare'
            }
            $plan = Join-Path $scratch 'Synthetic seek step 15.json'
            [IO.File]::WriteAllText($plan, '{"dryRun":true,"windows":{"seek-step-v1":15,"subtitle-v1":2},"android-tv":{"native_seek_step_v1":15,"native_subtitle_v1":2,"native_buffer_mib_v1":256},"skipped":{"otherConfigFields":0,"otherPlaybackFields":0}}')
            $exe = Join-Path $stage 'Viora.Native.Windows.exe'
            $launchAge = [Diagnostics.Stopwatch]::StartNew()
            $job = [WindowsReleaseDesktop+Launch]::new($exe, $stage, $scratch)
            $appPid = $job.Process.Id
            $shell = Wait-For 'ordinary native SeekImport shell' 20000 { Get-ExactWindow 'Viora · 原生预览' }
            $null = [WindowsReleaseDesktop]::ShowWindow($shell, 3)
            $null = [WindowsReleaseDesktop]::SetForegroundWindow($shell)
            $shellUi = [Windows.Automation.AutomationElement]::FromHandle($shell)
            $button = [Windows.Automation.ControlType]::Button

            Open-SeekSettings
            if ($CaptureSyntheticSettings) {
                $null = Wait-For 'Settings naturally sends focus into its playback choices' 3500 {
                    $initialChoice = Get-Control $shellUi $button '跟随片源'
                    if ($initialChoice) { Has-ExactFocus $shell $initialChoice ($initialChoice.GetRuntimeId() -join ',') }
                }
                $settingsPanel = Get-Control $shellUi $button '导入快进 / 快退步长'
                $bounds = $settingsPanel.Current.BoundingRectangle
                [WindowsReleaseDesktop]::PointAtLibraryRow($shell, $appPid,
                    [int]($bounds.Right + 30), [int]($bounds.Top + $bounds.Height / 2))
                Save-SyntheticNativeFrame $shell $appPid Settings
            }
            Wait-SelectedStep 10
            Open-SeekImportPreview $plan
            Assert-NoSeekWrite $roots
            Write-Host 'Release UI: verify untouched default Cancel then press Enter'
            $cancel = Wait-For 'Cancel owns default dialog focus without test intervention' 3000 {
                $candidate = Get-Control $shellUi $button '取消'
                if ($candidate -and (Has-ExactFocus $shell $candidate ($candidate.GetRuntimeId() -join ','))) {
                    $candidate
                }
            }
            $cancelId = $cancel.GetRuntimeId() -join ','
            if (-not $cancelId -or -not (Has-ExactFocus $shell $cancel $cancelId)) {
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
            if ($VerifyCompactRail) {
                $script:defaultRailTop = Wait-For 'default lower Settings rail anchor' 5000 { Read-RailSettingsPosition }
                Open-AppearanceSettings
                $defaultRail = Get-Control $shellUi $button '默认'
                if ($defaultRail.Current.ItemStatus -cne '已选择') { throw 'Expected the default rail layout in a fresh profile.' }
                Activate-Button 'select the real centered navigation layout' $shell (Get-Control $shellUi $button '居中')
                $null = Wait-For 'centered navigation physically moves the Settings anchor upwards' 5000 {
                    $item = Get-Control $shellUi $button '居中'
                    $top = Read-RailSettingsPosition
                    $item -and $item.Current.ItemStatus -ceq '已选择' -and $top -gt 0 -and ($defaultRailTop - $top) -ge 85
                }
                Assert-CompactPreference $roots
            }
            Close-NativeShell 'First SeekImport shell' $launchAge
            $job.Dispose()
            $job = $null

            if ($TestPreviewFallback) {
                if (Get-Process -Name 'Viora.Native.Windows' -ErrorAction SilentlyContinue) {
                    throw 'The accepted preview has not exited before rejecting the bad stage.'
                }
                Invoke-PreviewFallbackEvidence 'reject'
                if (Get-Process -Name 'Viora.Native.Windows' -ErrorAction SilentlyContinue) {
                    throw 'Expected no preview process from the rejected stage.'
                }
            }

            $launchAge = [Diagnostics.Stopwatch]::StartNew()
            $job = [WindowsReleaseDesktop+Launch]::new($exe, $stage, $scratch)
            $appPid = $job.Process.Id
            $shell = Wait-For 'new native SeekImport process after exit' 20000 { Get-ExactWindow 'Viora · 原生预览' }
            $null = [WindowsReleaseDesktop]::ShowWindow($shell, 3)
            $shellUi = [Windows.Automation.AutomationElement]::FromHandle($shell)
            Open-SeekSettings
            Wait-SelectedStep 15
            Assert-SavedSeek $roots
            if ($VerifyCompactRail) {
                Open-AppearanceSettings
                $null = Wait-For 'centered layout persisted after normal reopen' 5000 {
                    $item = Get-Control $shellUi $button '居中'
                    $top = Read-RailSettingsPosition
                    $item -and $item.Current.ItemStatus -ceq '已选择' -and $top -gt 0 -and ($defaultRailTop - $top) -ge 85
                }
                Assert-CompactPreference $roots
                Write-Host 'VIORA_WINUI_COMPACT_RAIL: physical layout changed and persisted on reopen'
            }
            Close-NativeShell 'Reopened SeekImport shell' $launchAge
            if ($TestPreviewFallback) { Invoke-PreviewFallbackEvidence 'verify' }
        } catch {
            throw "SeekImport UI: $($_.Exception.Message)"
        }
    } elseif ($homeScenario) {
        # App code can consult Windows known folders rather than LOCALAPPDATA.
        # Inspect only the exact Viora roots on the isolated hosted runner.
        $homeRoots = @(
            (Join-Path $scratch 'Local\Viora.Native.Windows'), (Join-Path $scratch 'Local\Viora.NativePreview'),
            (Join-Path $known 'Viora.Native.Windows'), (Join-Path $known 'Viora.NativePreview')
        )
        Assert-UnwrittenHomeProfile $homeRoots 'before the test'
        if ($PlayHomeFixture) { [IO.File]::WriteAllBytes($sample, $clip) }
        $exe = Join-Path $stage 'Viora.Native.Windows.exe'
        $launchAge = [Diagnostics.Stopwatch]::StartNew()
        $job = [WindowsReleaseDesktop+Launch]::new($exe, $stage, $scratch)
        $appPid = $job.Process.Id
        $shell = Wait-For 'ordinary Release Home shell' 20000 { Get-ExactWindow 'Viora · 原生预览' }
        $shellUi = [Windows.Automation.AutomationElement]::FromHandle($shell)
        $button = [Windows.Automation.ControlType]::Button
        $open = Wait-For 'localized Home Open Video button' 5000 { Get-Control $shellUi $button '打开视频' }
        if ($CaptureSyntheticHome) {
            $null = [WindowsReleaseDesktop]::ShowWindow($shell, 3)
            $null = [WindowsReleaseDesktop]::SetForegroundWindow($shell)
            $null = Wait-For 'maximized owned native Home ready for same-state capture' 4000 {
                $rect = [WindowsReleaseDesktop]::OwnedClientCaptureBounds($shell, $appPid)
                $rect.Count -eq 4 -and $null -ne (Get-Control $shellUi $button '打开视频')
            }
            Save-SyntheticNativeFrame $shell $appPid Home
        }
        if ($open.Current.ProcessId -ne $appPid -or (Get-ExactWindow 'Viora · 本地播放预览')) {
            throw 'Expected the owned Home button and no existing local player before input.'
        }
        $initial = [WindowsReleaseDesktop]::Windows()
        if ($Scenario -eq 'HomeButton') {
            Focus-Control 'localized Home Open Video' $shell $open
            if (-not [WindowsReleaseDesktop]::OwnsLibraryKeyboard($shell, $appPid)) {
                throw 'The Home shell lost native keyboard focus; no Space sent.'
            }
            Write-Host 'Release Home UI: one Space on the exact focused Open Video button'
            [WindowsReleaseDesktop]::ActivateFocusedButton($shell, $appPid, [IntPtr]::Zero)
        } else {
            $homeNav = Wait-For 'localized Home navigation button' 3000 { Get-Control $shellUi $button '首页' }
            if ($homeNav.Current.ProcessId -ne $appPid) { throw 'Home navigation is not process-owned.' }
            Focus-Control 'Home navigation before shortcut' $shell $homeNav
            Write-Host 'Release Home UI: one Ctrl+O from the exact owned Home shell'
            [WindowsReleaseDesktop]::OpenHomeShortcut($shell, $appPid)
        }
        try {
            $player = Wait-For 'separate native player window opened from Home' 10000 { Get-ExactWindow 'Viora · 本地播放预览' }
        } catch { Write-OwnedWindowDiagnostic; throw }
        if ($player -eq $shell -or $player -in $initial) { throw 'Expected a newly opened native Home player window.' }

        if ($PlayHomeFixture) {
            Select-OwnedFile $player $initial $sample -HomePlaybackFixture
            $null = [WindowsReleaseDesktop]::ShowWindow($player, 3)
            $null = [WindowsReleaseDesktop]::SetForegroundWindow($player)
            $chapters = Wait-HomeFixtureFrames $player $appPid
            # The player chrome hides after five seconds, just like stable. Reveal
            # it the way a user does, only after the color gate has passed.
            [WindowsReleaseDesktop]::NudgeOverOwnedPlayer($player, $appPid)
            $playerUi = [Windows.Automation.AutomationElement]::FromHandle($player)
            try {
                $closeVideo = Wait-For 'enabled native Close Video after the decoded chapter transition' 3000 {
                    Get-Control $playerUi $button '关闭视频'
                }
            } catch {
                try {
                    if ([WindowsReleaseDesktop]::Owns($player, $appPid) -and
                         [WindowsReleaseDesktop]::GetForegroundWindow() -eq $player) {
                        $closeId = [Windows.Automation.PropertyCondition]::new(
                            [Windows.Automation.AutomationElement]::AutomationIdProperty, 'VioraCloseVideo')
                        $sameProcess = [Windows.Automation.PropertyCondition]::new(
                            [Windows.Automation.AutomationElement]::ProcessIdProperty, $appPid)
                        $closeNode = $playerUi.FindFirst([Windows.Automation.TreeScope]::Descendants,
                            [Windows.Automation.AndCondition]::new($closeId, $sameProcess))
                        if ($closeNode) {
                            $props = $closeNode.Current
                            $usable = -not $props.BoundingRectangle.IsEmpty
                            Write-Host "Release UI: player chrome probe id=true enabled=$($props.IsEnabled) offscreen=$($props.IsOffscreen) bounds=$usable nameMatch=$($props.Name -ceq '关闭视频')"
                        } else {
                            Write-Host 'Release UI: player chrome probe id=false'
                        }
                    }
                } catch {}
                throw
            }
            if ($closeVideo.Current.ProcessId -ne $appPid) { throw 'Active Home playback is not process-owned.' }
            Write-Host "Release Home UI: decoded visible synthetic $chapters chapters in the owned player"
        } else {
            $picker = Get-OwnedFilePicker $player $initial
            Write-Host 'Release Home UI: exact player-owned system picker; one Escape and no file selection'
            [WindowsReleaseDesktop]::CancelHomePicker($picker, $appPid, $player)
            $null = Wait-For 'owner-bound Home picker dismissed without selection' 8000 {
                $picker -notin [WindowsReleaseDesktop]::Windows() -and
                [WindowsReleaseDesktop]::GetForegroundWindow() -eq $player
            }
            $playerUi = [Windows.Automation.AutomationElement]::FromHandle($player)
            $null = Wait-For 'Home player unchanged empty prompt after Cancel' 4000 {
                Has-EmptyHomePlayer $playerUi $appPid
            }
            Assert-UnwrittenHomeProfile $homeRoots 'after Cancel'
        }
        if ([WindowsReleaseDesktop]::GetForegroundWindow() -ne $player -or
            -not [WindowsReleaseDesktop]::Close($player, $appPid)) {
            throw 'Could not close the exact owned foreground Home player.'
        }
        $null = Wait-For 'same original Home shell and Open Video button' 6000 {
            $player -notin [WindowsReleaseDesktop]::Windows() -and
            [WindowsReleaseDesktop]::GetForegroundWindow() -eq $shell -and
            [WindowsReleaseDesktop]::Owns($shell, $appPid) -and
            ($null -ne (Get-Control $shellUi $button '打开视频'))
        }
        Close-NativeShell 'Home shell' $launchAge
        if ($PlayHomeFixture) {
            Assert-HomePlaybackProfile @($homeRoots[0], $homeRoots[2]) @($homeRoots[1], $homeRoots[3])
        } else { Assert-UnwrittenHomeProfile $homeRoots 'after normal Home exit' }
    } elseif ($homeShelves) {
        $roots = @(
            (Join-Path $scratch 'Local\Viora.Native.Windows'), (Join-Path $scratch 'Local\Viora.NativePreview'),
            (Join-Path $known 'Viora.Native.Windows'), (Join-Path $known 'Viora.NativePreview')
        )
        Assert-UnwrittenHomeProfile $roots 'before the Home shelf proof'
        [IO.File]::WriteAllBytes($sample, $clip)
        $sampleName = [IO.Path]::GetFileName($sample)
        $exe = Join-Path $stage 'Viora.Native.Windows.exe'
        $launchAge = [Diagnostics.Stopwatch]::StartNew()
        $job = [WindowsReleaseDesktop+Launch]::new($exe, $stage, $scratch)
        $appPid = $job.Process.Id
        $shell = Wait-For 'ordinary Release Home shelf shell' 20000 { Get-ExactWindow 'Viora · 原生预览' }
        $null = [WindowsReleaseDesktop]::ShowWindow($shell, 3)
        $shellUi = [Windows.Automation.AutomationElement]::FromHandle($shell)
        $button = [Windows.Automation.ControlType]::Button
        $text = [Windows.Automation.ControlType]::Text
        $library = Wait-For 'native Library before synthetic Home shelf addition' 5000 { Get-Control $shellUi $button '资源库' }
        if ((Get-Control $shellUi $text '本次添加 · 本地') -or (Get-Control $shellUi $text '最近播放 · 本地') -or
            (Get-OwnedHomeShelfCard Added $sampleName) -or (Get-OwnedHomeShelfCard Recent $sampleName)) {
            throw 'A fresh native Home unexpectedly exposes synthetic shelf content.'
        }
        Activate-Button 'native Library for the Home shelf fixture' $shell $library
        $add = Wait-For 'native Add Local Video for the Home shelf' 5000 { Get-Control $shellUi $button '添加本地视频' }
        $initial = [WindowsReleaseDesktop]::Windows()
        Activate-Button 'native Library Add Local Video for the Home shelf' $shell $add
        Select-OwnedFile $shell $initial $sample -HomePlaybackFixture
        $null = Wait-For 'exact synthetic fixture added in native Library' 6000 { Get-LocalLibraryRow $sampleName }

        $homeShelfTab = Wait-For 'native Home navigation after explicit fixture addition' 5000 { Get-Control $shellUi $button '首页' }
        Activate-Button 'native Home after explicit Library addition' $shell $homeShelfTab
        $open = Wait-For 'visible Home Open Video before Down' 5000 { Get-Control $shellUi $button '打开视频' }
        $added = Wait-For 'first native Home Added row and exact fixture card' 5000 {
            if (Get-Control $shellUi $text '本次添加 · 本地') { Get-OwnedHomeShelfCard Added $sampleName }
        }
        if ((Get-Control $shellUi $text '最近播放 · 本地') -or (Get-OwnedHomeShelfCard Recent $sampleName) -or
            (Get-ExactWindow 'Viora · 本地播放预览')) {
            throw 'Adding a video must not start playback or publish a Recent card.'
        }
        Assert-UnwrittenHomeProfile $roots 'after only adding the synthetic video'
        $addedId = $added.GetRuntimeId() -join ','
        $openId = $open.GetRuntimeId() -join ','
        if (-not $addedId -or -not $openId -or $addedId -ceq $openId) { throw 'The two owned Home buttons lack distinct identities.' }
        Focus-Control 'owned Home Open Video starting the shelf Down route' $shell $open
        if (-not (Test-OwnedHomeShelfFocus $open $openId)) { throw 'Home Open Video lost exact native focus; no Down sent.' }
        Write-Host 'Release Home shelves: one real Down from the owned Open Video button'
        [WindowsReleaseDesktop]::PressHomeShelfKey($shell, $appPid, $false)
        $null = Wait-For 'the same exact Added card takes focus after Down' 4000 {
            Test-OwnedHomeShelfFocus (Get-OwnedHomeShelfCard Added $sampleName) $addedId
        }
        $initial = [WindowsReleaseDesktop]::Windows()
        if (Get-ExactWindow 'Viora · 本地播放预览') { throw 'Down alone unexpectedly opened a player.' }
        $fixtureLock = [WindowsReleaseDesktop]::LockHomePlaybackFixture($sample)
        try {
            if (-not (Test-OwnedHomeShelfFocus (Get-OwnedHomeShelfCard Added $sampleName) $addedId)) {
                throw 'The exact synthetic Added card lost focus; no Enter sent.'
            }
            Write-Host 'Release Home shelves: one real Enter on the exact owned Added card'
            [WindowsReleaseDesktop]::PressHomeShelfKey($shell, $appPid, $true)
        } finally { $fixtureLock.Dispose() }
        try { $player = Wait-For 'separate native player opened from the focused Home card' 10000 { Get-ExactWindow 'Viora · 本地播放预览' } }
        catch { Write-OwnedWindowDiagnostic; throw }
        if ($player -eq $shell -or $player -in $initial) { throw 'The Home card did not open a new owned player.' }
        $null = [WindowsReleaseDesktop]::ShowWindow($player, 3)
        $null = [WindowsReleaseDesktop]::SetForegroundWindow($player)
        $chapters = Wait-HomeFixtureFrames $player $appPid
        Write-Host "Release Home shelves: decoded visible synthetic $chapters chapters in the owned native player"

        if ([WindowsReleaseDesktop]::GetForegroundWindow() -ne $player -or
            -not [WindowsReleaseDesktop]::Close($player, $appPid)) { throw 'Could not close the owned foreground shelf player.' }
        try {
            $null = Wait-For 'natural return to the original Added card, with a different Recent card' 6000 {
                if ($player -in [WindowsReleaseDesktop]::Windows() -or
                    -not (Test-OwnedHomeShelfFocus (Get-OwnedHomeShelfCard Added $sampleName) $addedId)) { return $false }
                # Returning to Added can scroll Recent above the viewport. Verify
                # its separately mounted exact identity without forcing focus or scroll.
                $recentTitle = Get-OwnedHomeShelfElement $text '最近播放 · 本地'
                $recentCard = Get-OwnedHomeShelfCard Recent $sampleName
                if (-not $recentTitle -or -not $recentCard) { return $false }
                $recentId = $recentCard.GetRuntimeId() -join ','
                $recentId -and $recentId -cne $addedId -and $recentCard.Current.IsEnabled -and
                    -not $recentCard.Current.HasKeyboardFocus
            }
        } catch {
            try {
                $originalClosed = $player -notin [WindowsReleaseDesktop]::Windows()
                $shellFront = [WindowsReleaseDesktop]::GetForegroundWindow() -eq $shell
                $ownedFocus = [WindowsReleaseDesktop]::OwnsLibraryKeyboard($shell, $appPid)
                $addedNow = Get-OwnedHomeShelfCard Added $sampleName
                $recentNow = Get-OwnedHomeShelfCard Recent $sampleName
                $recentCaption = Get-OwnedHomeShelfElement $text '最近播放 · 本地'
                $sameId = $false
                $addedHasFocus = $false
                $addedVisible = $false
                $recentHasFocus = $false
                $recentVisible = $false
                $recentCanFocus = $false
                if ($addedNow) {
                    $sameId = ($addedNow.GetRuntimeId() -join ',') -ceq $addedId
                    $addedHasFocus = $addedNow.Current.HasKeyboardFocus
                    $addedVisible = -not $addedNow.Current.IsOffscreen
                }
                if ($recentNow) {
                    $recentHasFocus = $recentNow.Current.HasKeyboardFocus
                    $recentVisible = -not $recentNow.Current.IsOffscreen
                    $recentCanFocus = $recentNow.Current.IsEnabled
                }
                $focusedKind = 'none'
                $focusedNode = [Windows.Automation.AutomationElement]::FocusedElement
                if ($focusedNode -and $focusedNode.Current.ProcessId -eq $appPid) {
                    $focusedKind = switch -CaseSensitive ($focusedNode.Current.Name) {
                        '打开视频' { 'open-video' }
                        '首页' { 'home-navigation' }
                        $sampleName { 'synthetic-card' }
                        default { 'other-owned' }
                    }
                }
                Write-Host ("Release Home shelf return: closed=$originalClosed foreground=$shellFront native-focus=$ownedFocus" +
                    " added-exists=$([bool]$addedNow) added-same-id=$sameId added-focus=$addedHasFocus added-visible=$addedVisible" +
                    " recent-caption=$([bool]$recentCaption) recent-exists=$([bool]$recentNow) recent-focus=$recentHasFocus" +
                    " recent-visible=$recentVisible recent-enabled=$recentCanFocus own-target=$focusedKind")
            } catch {
                Write-Host 'Release Home shelf return: bounded diagnostic unavailable.'
            }
            throw
        }
        Write-Host 'Release Home shelves: new Recent identity observed; original exact Added focus restored without intervention'
        Close-NativeShell 'Home shell' $launchAge
        Assert-HomePlaybackProfile @($roots[0], $roots[2]) @($roots[1], $roots[3])
    } else {
        [IO.File]::WriteAllBytes($sample, $clip)
        $libraryExe = Join-Path $stage 'Viora.Native.Windows.exe'
        $libraryLaunchUtc = [DateTime]::UtcNow
        $launchAge = [Diagnostics.Stopwatch]::StartNew()
        if ($TraceOwnedLibraryStages) {
            $job = [WindowsReleaseDesktop+Launch]::new($libraryExe, $stage, $scratch, $true)
            $tracePid = $job.Process.Id
        } else {
            $job = [WindowsReleaseDesktop+Launch]::new($libraryExe, $stage, $scratch)
        }
        $appPid = $job.Process.Id
        $shellLabel = if ($TraceOwnedLibraryStages) { 'diagnostic Release configuration shell' } else { 'ordinary Release shell' }
        $shell = Wait-For $shellLabel 20000 { Get-ExactWindow 'Viora · 原生预览' }
        if ($TraceOwnedLibraryStages) {
            $startupStages = @()
            try { $startupStages = @(Read-OwnedLibraryStages $scratch $tracePid) } catch {}
            if ($startupStages.Count -ne 1 -or $startupStages[0] -cne 'ShellReady') {
                throw 'Expected the exact owned local-player ShellReady trace; no Library input sent.'
            }
            Write-Host 'Release UI: isolated diagnostic child stage channel verified'
        }
        $shellUi = [Windows.Automation.AutomationElement]::FromHandle($shell)
        $button = [Windows.Automation.ControlType]::Button
        Write-Host 'Release UI: Library offline playback; Home Open Video/Ctrl+O is outside this gate'
        $library = Wait-For 'native Library tab' 5000 { Get-Control $shellUi $button '资源库' }
        Activate-Button 'native Library tab' $shell $library
        $add = Wait-For 'native Library Add Local Video' 5000 { Get-Control $shellUi $button '添加本地视频' }
        $initial = [WindowsReleaseDesktop]::Windows()
        Activate-Button 'native Library Add Local Video' $shell $add
        Select-OwnedFile $shell $initial $sample
        $sampleName = [IO.Path]::GetFileName($sample)
        $row = Wait-For 'exact synthetic video row in Library' 6000 { Get-LocalLibraryRow $sampleName }
        $list = Wait-For 'visible native local video list' 3000 { Get-Control $shellUi ([Windows.Automation.ControlType]::List) '本地视频' }
        $rowId = $row.GetRuntimeId() -join ','
        $listId = $list.GetRuntimeId() -join ','
        Write-LibraryFocusDiagnostic 'before focus' $row $list
        if ([WindowsReleaseDesktop]::GetForegroundWindow() -ne $shell -or
            -not (Is-ExactLibraryRow $row $rowId $list $listId)) {
            throw 'The exact synthetic ListItem cannot be focused in the owned Library; no Enter sent.'
        }
        # WinUI routes Enter from a focused ListViewItem to ItemClick when
        # IsItemClickEnabled=true. Use only this normal keyboard route, not pointer fallback.
        try {
            Focus-Control 'exact synthetic Library ListItem' $shell $row
            $null = Wait-For 'same exact focused Library ListItem and native shell focus' 3000 {
                Test-ExactLibraryKeyTarget $sampleName $rowId $listId
            }
            if (-not (Test-ExactLibraryKeyTarget $sampleName $rowId $listId)) {
                throw 'Exact Library ListItem or native keyboard focus changed before Enter.'
            }
        } catch {
            Write-LibraryFocusDiagnostic 'focus rejected' $row $list
            throw
        }
        $observer = $null
        try {
            if ($TraceOwnedLibraryStowed) {
                $observer = $job.ObserveLibraryStowed()
                if (-not $observer.WaitUntilArmed()) {
                    throw "Owned Library stowed observer unavailable ($($observer.Status)); no Enter sent."
                }
                if (-not (Test-ExactLibraryKeyTarget $sampleName $rowId $listId)) {
                    throw 'Exact Library ListItem or native keyboard focus changed while arming; no Enter sent.'
                }
            }
            Write-Host 'Release UI: exact synthetic Library ListItem and native keyboard focus verified; one Enter'
            [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($shell, $appPid)
            try { $player = Wait-For 'native player window from Library' 10000 { Get-ExactWindow 'Viora · 本地播放预览' } }
            catch { Write-OwnedWindowDiagnostic; throw }
        } finally {
            if ($null -ne $observer) {
                $observer.Dispose()
                Write-Host "Release UI: private stowed observation phase=library-enter-to-player status=$($observer.Status) hresult=$($observer.Evidence)"
            }
        }
        if ($player -eq $shell) { throw 'Expected the separate native player from Library.' }
        $null = [WindowsReleaseDesktop]::ShowWindow($player, 3)
        $null = [WindowsReleaseDesktop]::SetForegroundWindow($player)
        Write-Host 'Release UI: verify visible playback chapters'
        Wait-LibraryFirstBlue
        Wait-Color 'G' 4000
        Write-Host 'Release UI: verify a stationary chapter after pause'
        $playerUi = [Windows.Automation.AutomationElement]::FromHandle($player)
        if ($VerifyLocalOverlay) {
            [WindowsReleaseDesktop]::NudgeOverOwnedPlayer($player, $appPid)
            $pause = Wait-For 'enabled native overlay Pause button' 1700 {
                Get-Control $playerUi $button '暂停' 'VioraLocalPlay'
            }
            Activate-Button 'pause using the custom playback bar' $player $pause
        } else { [WindowsReleaseDesktop]::Key($player, $appPid, 0x4b) } # K: actual Release pause.
        Assert-Stationary 'G' 3450 # Green is only 3 seconds at natural playback.
        Write-Host 'Release UI: seek at 80 percent and verify a new stationary chapter'
        if ($VerifyLocalOverlay) {
            $track = Wait-For 'enabled custom playback slider' 3000 {
                Get-Control $playerUi ([Windows.Automation.ControlType]::Slider) '播放进度' 'VioraLocalTimeline'
            }
            if ($track.Current.ProcessId -ne $appPid -or [WindowsReleaseDesktop]::GetForegroundWindow() -ne $player) {
                throw 'The native slider is not in the owned foreground player.'
            }
            $range = [Windows.Automation.RangeValuePattern]$track.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
            if ($range.Current.IsReadOnly -or $range.Current.Maximum -lt 13500 -or $range.Current.Maximum -gt 14500) {
                throw 'Expected a writable overlay slider spanning the actual fixture duration.'
            }
            $range.SetValue([Math]::Round($range.Current.Maximum * 0.8))
        } else { [WindowsReleaseDesktop]::Key($player, $appPid, 0x38) } # 8: seek to 80% (11.2s).
        Wait-Color 'R' 5000
        Assert-Stationary 'R' 2250 # Red is only 2 seconds, seek must remain paused.
        if ($VerifyLocalOverlay) {
            # WinUI's rendered thumb is a template part and this provider does not
            # expose it as a standalone UIA element. The exact owned Slider exposes
            # the real selected fraction and bounds; translate those for the single
            # bounded mouse drag. The unchanged color/stationary gate proves effect.
            $bar = $track.Current.BoundingRectangle
            $observed = $range.Current
            $fraction = ($observed.Value - $observed.Minimum) / ($observed.Maximum - $observed.Minimum)
            if ($bar.IsEmpty -or $bar.Width -lt 100 -or $bar.Height -lt 12 -or
                $fraction -lt 0.76 -or $fraction -gt 0.84 -or $track.Current.ProcessId -ne $appPid) {
                throw 'The owned timeline did not expose the expected paused 80-percent location.'
            }
            $travel = $bar.Width - 16
            $x = [int]($bar.Left + 8 + $travel * $fraction)
            $y = [int]($bar.Top + $bar.Height / 2)
            $target = [int]($bar.Left + 8 + $travel * 0.31)
            [WindowsReleaseDesktop]::DragOwnedTimeline($player, $appPid, $x, $target, $y)
            try { Wait-Color 'G' 5000 }
            catch {
                try {
                    $afterDrag = $range.Current
                    Write-Host ("Release UI: owned slider ratio after drag={0:0.000}; elapsed fixture feedback unavailable" -f
                        (($afterDrag.Value - $afterDrag.Minimum) / ($afterDrag.Maximum - $afterDrag.Minimum)))
                } catch {}
                throw
            }
            Assert-Stationary 'G' 3450
            Write-Host 'VIORA_LOCAL_OVERLAY: actual pause, slider seek, and mouse drag verified'
            Save-LocalOverlayEvidence $player $appPid
            $windowedBounds = [WindowsReleaseDesktop]::OwnedClientCaptureBounds($player, $appPid)
            if ($windowedBounds.Count -ne 4) { throw 'Expected the verified maximized player before fullscreen.' }
            $enterFull = Wait-For 'native fullscreen button' 3000 {
                Get-Control $playerUi $button '全屏' 'VioraLocalFullscreen'
            }
            Activate-Button 'enter fullscreen without replacing the player' $player $enterFull
            $null = Wait-For 'same owned fullscreen player expands and keeps its native playback bar' 5000 {
                $expanded = [WindowsReleaseDesktop]::OwnedClientCaptureBounds($player, $appPid)
                $expanded.Count -eq 4 -and $expanded[2] -ge ($windowedBounds[2] - 2) -and
                    $expanded[3] -ge ($windowedBounds[3] + 12) -and
                    ($null -ne (Get-Control $playerUi $button '退出全屏' 'VioraLocalFullscreen')) -and
                    ($null -ne (Get-Control $playerUi ([Windows.Automation.ControlType]::Slider) '播放进度' 'VioraLocalTimeline'))
            }
            Wait-Color 'G' 3000
            [WindowsReleaseDesktop]::LeaveLocalPlayerFullscreen($player, $appPid)
            $null = Wait-For 'one Escape restores the same player and original window size' 5000 {
                $restored = [WindowsReleaseDesktop]::OwnedClientCaptureBounds($player, $appPid)
                $restored.Count -eq 4 -and [Math]::Abs($restored[2] - $windowedBounds[2]) -le 2 -and
                    [Math]::Abs($restored[3] - $windowedBounds[3]) -le 2 -and
                    ($null -ne (Get-Control $playerUi $button '全屏' 'VioraLocalFullscreen'))
            }
            Wait-Color 'G' 3000
            Write-Host 'VIORA_LOCAL_FULLSCREEN: owned player expanded, kept its overlay, and restored on Escape'
        }
        $close = Wait-For 'Close Video control enabled' 3000 { Get-Control $playerUi $button '关闭视频' }
        Activate-Button 'Close Video' $player $close
        $null = Wait-For 'player returned to file prompt' 5000 {
            Get-Control $playerUi ([Windows.Automation.ControlType]::Text) '已关闭。按 Ctrl + O 重新选择视频。'
        }
        Write-Host 'Release UI: close owned player and return to the same Library row'
        if (-not [WindowsReleaseDesktop]::Close($player, $appPid)) { throw 'Could not close owned player.' }
        $null = Wait-For 'return to same Library window and synthetic row' 5000 {
            $player -notin [WindowsReleaseDesktop]::Windows() -and
            [WindowsReleaseDesktop]::GetForegroundWindow() -eq $shell -and
            ($null -ne (Get-LocalLibraryRow $sampleName))
        }
        Close-NativeShell 'Library shell' $launchAge
    }
} finally {
    # CI must also give the step a hard timeout: UIA polling cannot interrupt an
    # in-flight COM call. The OS job then kills only the owned process tree.
    if ($null -ne $job) { $job.Dispose() }
    if ($TraceOwnedLibraryStages -and $tracePid -gt 0) {
        try {
            $stages = @(Read-OwnedLibraryStages $scratch $tracePid)
            $traceRecorded = $stages -ccontains 'LibraryItemClickEnter'
            Write-Host "Release UI: owned local-player stage trace count=$($stages.Count) [$($stages -join ',')]"
        } catch {
            # Never replace the original crash/error with a path or malformed trace.
            Write-Host 'Release UI: owned local-player stage trace unavailable or rejected'
        }
    }
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
if ($Scenario -eq 'SeekImport') {
    if ($TestPreviewFallback) { Write-Output 'viora_winui_preview_last_good_fallback=passed' }
    Write-Output 'viora_winui_release_seek_import=passed'
}
elseif ($homeScenario) {
    $entry = if ($Scenario -eq 'HomeButton') { 'button' } else { 'shortcut' }
    $result = if ($PlayHomeFixture) { 'playback' } else { 'cancel' }
    Write-Output "viora_winui_release_home_${entry}_${result}=passed"
}
elseif ($homeShelves) { Write-Output 'viora_winui_release_home_shelves=passed' }
elseif ($TraceOwnedLibraryStages) {
    if (-not $traceRecorded) { throw 'Expected the exact owned Library entry marker after the diagnostic run.' }
    Write-Output 'viora_winui_library_stage_diagnostic=completed'
}
else { Write-Output 'viora_winui_release_library_offline=passed' }
