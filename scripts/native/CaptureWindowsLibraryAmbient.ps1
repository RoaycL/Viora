[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$oldSha='bff4dbf6e10d79bee4f220e919477af76dce3feb'
$beforeSha='d5cecae8d0f81067f70c5e3ee867fb8725f57fae'
$nativeSha='a99274f91b4bb237673fc5c668793c72074108ef'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
   $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
   $env:GITHUB_REF -cne 'refs/heads/parity/library-ambient-on-home-fix-proof-62' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
   $env:GITHUB_JOB -cne 'windows-library-proof' -or $env:VIORA_LIBRARY_PROOF_LANE -cne 'geometry' -or
   $PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
   [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0) {
   throw 'Proof is bound to its owned disposable hosted Windows desktop.'
}
$base=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$nativeCheckout=(Resolve-Path -LiteralPath (Join-Path $base 'winui-candidate')).Path
if((git -C $nativeCheckout rev-parse HEAD).Trim() -cne $nativeSha -or @(git -C $nativeCheckout diff --name-only).Count -ne 0) {
   throw 'Expected the unmodified exact candidate renderer.'
}
foreach($kind in @([Environment+SpecialFolder]::ApplicationData,[Environment+SpecialFolder]::LocalApplicationData)){
    $known=[Environment]::GetFolderPath($kind)
    $ownerRoot=[IO.Path]::GetFullPath($env:USERPROFILE).TrimEnd('\')+'\'
    if(-not $known.StartsWith($ownerRoot,[StringComparison]::OrdinalIgnoreCase)) { throw 'Runner known folder is not isolated.' }
    foreach($folder in @('Viora','Viora.NativePreview','Viora.Native.Windows')){
        if(Test-Path -LiteralPath (Join-Path $known $folder)) { throw 'A pre-existing runner Viora profile was found.' }
    }
}
if(Get-Process -Name 'Viora','Viora.Native.Windows' -ErrorAction SilentlyContinue){throw 'Expected no other Viora process.'}
$archive=(Resolve-Path -LiteralPath (Join-Path $env:RUNNER_TEMP 'viora-archived-empty-library')).Path
$archiveManifest=Join-Path $archive 'empty-library.json'
if((Get-Item -LiteralPath $archiveManifest).Length -gt 32768){throw 'Unexpected evidence manifest size.'}
$parsed=ConvertFrom-Json ([IO.File]::ReadAllText($archiveManifest))
$reference=@($parsed)
if($reference.Count -eq 1 -and $reference[0] -is [Array]) { $reference=$reference[0] }
if($reference.Count -ne 4){throw "Expected four archived evidence records, received $($reference.Count). Raw type $($parsed.GetType().Name)."}
foreach($m in $reference) {
    if($m.dpi -ne 96 -or ($m.width -notin @(1600,960)) -or
       ($m.width -eq 1600 -and $m.height -ne 900) -or ($m.width -eq 960 -and $m.height -ne 540) -or
       ($m.app -ceq 'flutter' -and $m.sha -cne $oldSha) -or ($m.app -ceq 'winui' -and $m.sha -cne $beforeSha) -or
       $m.app -cnotin @('flutter','winui') -or $m.png -cne ('{0}-library-{1}x{2}.png' -f $m.app,$m.width,$m.height) -or
       $m.sha256 -cnotmatch '^[0-9a-f]{64}$'){throw 'Wrong archived screenshot identity.'}
    $image=Join-Path $archive $m.png
    if((Get-Item -LiteralPath $image).Length -gt 8388608 -or
       (Get-FileHash -Algorithm SHA256 -LiteralPath $image).Hash.ToLowerInvariant() -cne $m.sha256){
        throw 'Wrong archived PNG hash.'
    }
}
$priorRenderer=(Resolve-Path -LiteralPath (Join-Path $env:RUNNER_TEMP 'viora-archived-4cb-library')).Path
$pairs=@(ConvertFrom-Json ([IO.File]::ReadAllText((Join-Path $priorRenderer 'library-header-plus.json'))))
if($pairs.Count -eq 1 -and $pairs[0] -is [Array]) { $pairs=$pairs[0] }
if($pairs.Count -ne 2){throw 'Expected two exact 4cb layout records.'}
foreach($frame in $pairs){
    if($frame.sha -cne '4cb20c8639308f6b0d4d50fdfb3d9535c2bad171' -or $frame.dpi -ne 96 -or
       $frame.candidate.configured_drafts -ne 0 -or $frame.candidate.local_files -ne 0 -or
       $frame.candidate_png -cne ('winui-library-plus-{0}x{1}.png' -f $frame.width,$frame.height)){throw 'Wrong selected 4cb reference state.'}
    $path=Join-Path $priorRenderer $frame.candidate_png
    if((Get-Item -LiteralPath $path).Length -gt 8388608 -or
       (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() -cne $frame.candidate_sha256){
        throw 'The exact initial WinUI palette frame hash changed.'
    }
}
$control=Join-Path $env:RUNNER_TEMP 'viora-library-ambient-render-control'
$out=Join-Path $env:RUNNER_TEMP 'viora-library-ambient-render'
foreach($folder in @($control,$out)){
    if(Test-Path -LiteralPath $folder){throw 'Proof root must be new.'}
    [void](New-Item -ItemType Directory -Path $folder)
}
$nativeBuild=Join-Path $env:RUNNER_TEMP 'viora-native'
Add-Type -AssemblyName System.Drawing,UIAutomationClient,UIAutomationTypes
$tools=(Resolve-Path -LiteralPath (Join-Path $base 'library-tools')).Path
if((git -C $tools rev-parse HEAD).Trim() -cne '89a1c444da4b35748e3f425773a04c6bb934c3f2'){throw 'Wrong inherited exact desktop helpers.'}
Add-Type -Path @((Join-Path $tools 'scripts\native\WindowsLibraryProofDesktop.cs'),(Join-Path $tools 'scripts\native\WindowsExactPlayerHeader.cs')) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
function Wait-Proof([Diagnostics.Process]$Owner,[string]$Label,[int]$Seconds,[scriptblock]$Read){
    $limit=[Diagnostics.Stopwatch]::StartNew()
    while($limit.Elapsed.TotalSeconds -lt $Seconds){
        $Owner.Refresh()
        if($Owner.HasExited){throw "Owned process exited before $Label."}
        $v=& $Read
        if($v){return $v}
        Start-Sleep -Milliseconds 100
    }
    throw "Timed out: $Label."
}
function Find-Window([Diagnostics.Process]$Owner,[string]$Title){
    Wait-Proof $Owner 'exact foregroundable Viora HWND' 20 {
        $items=@([WindowsReleaseDesktop]::Windows() | Where-Object {
            [WindowsReleaseDesktop]::Owns($_,$Owner.Id) -and [WindowsReleaseDesktop]::Title($_) -ceq $Title
        })
        if($items.Count -gt 1){throw 'Ambiguous owned HWND.'}
        if($items.Count -eq 1){return $items[0]}
    }
}
function Native-Peer($Root,$ControlType,[string]$Name,[int]$OwnerPid,[double]$MinimumX=0,[double]$MinimumHeight=0){
    $when=[Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$ControlType),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$Name),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$OwnerPid),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsOffscreenProperty,$false)
    ))
    $matches=@($Root.FindAll([Windows.Automation.TreeScope]::Descendants,$when) | Where-Object {
        $_.Current.BoundingRectangle.Left -ge $MinimumX -and $_.Current.BoundingRectangle.Height -ge $MinimumHeight
    })
    if($matches.Count -gt 1){throw "Ambiguous exact native evidence peer $Name."}
    if($matches.Count -eq 1){return $matches[0]}
}
function Bounds($Element,[Drawing.Rectangle]$Client){
    $r=$Element.Current.BoundingRectangle
    if($r.IsEmpty -or $r.Left -lt $Client.Left -or $r.Top -lt $Client.Top -or $r.Right -gt $Client.Right -or
       $r.Bottom -gt $Client.Bottom){throw 'Native peer outside the exact client.'}
    return [ordered]@{left=$r.Left-$Client.Left;top=$r.Top-$Client.Top;width=$r.Width;height=$r.Height}
}
function Set-ExactViewport([IntPtr]$Window,[int]$OwnerPid,[int]$Width,[int]$Height){
    for($i=0;$i -lt 3;$i++){
        [WindowsExactPlayerHeader]::Resize($Window,$OwnerPid,$Width,$Height)
        Start-Sleep -Milliseconds 350
        if([WindowsExactPlayerHeader]::HasClientSize($Window,$OwnerPid,$Width,$Height)){return}
    }
    throw 'Exact 96-DPI client size was not accepted.'
}
function Save-Exact([IntPtr]$Window,[int]$OwnerPid,[int]$Width,[int]$Height,[string]$Name){
    $path=Join-Path $out $Name
    $bitmap=[WindowsExactPlayerHeader]::Capture($Window,$OwnerPid,$Width,$Height)
    try{$bitmap.Save($path,[Drawing.Imaging.ImageFormat]::Png)}finally{$bitmap.Dispose()}
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant()
}


function Wait-ExactFocus($Peer,[string]$Step){
    $identity=$Peer.GetRuntimeId()-join ','
    $null=Wait-Proof $owner $Step 4 {
        $focus=[Windows.Automation.AutomationElement]::FocusedElement
        ($null -ne $focus -and ($focus.GetRuntimeId()-join ',') -ceq $identity -and
            $focus.Current.IsEnabled -and -not $focus.Current.IsOffscreen -and
            [WindowsReleaseDesktop]::OwnsLibraryKeyboard($win,$owner.Id))
    }
}
function Check-Bounds($actual,$oldBox,$beforeBox,$localBefore){
    $add=$actual.add_server
    $right=$add.left+$add.width
    $baselineRight=$beforeBox.left+$beforeBox.width
    $oldRight=$oldBox.left+$oldBox.width
    $dx=$add.left-$oldBox.left
    if([Math]::Abs($dx) -gt 3.5 -or [Math]::Abs($add.width-$oldBox.width) -gt 3.5 -or
       [Math]::Abs($right-$oldRight) -gt 2.5 -or [Math]::Abs($right-$baselineRight) -gt 1 -or
       [Math]::Abs($add.height-$beforeBox.height) -gt 1){
        throw "CTA did not align while preserving its right edge and height: dx=$dx width=$($add.width-$oldBox.width) R=$($right-$oldRight) Rb=$($right-$baselineRight) Hb=$($add.height-$beforeBox.height)"
    }
    foreach($axis in @('left','top','width','height')){
        if([Math]::Abs($actual.local_picker[$axis]-$localBefore.$axis) -gt 1){
            throw "The independent local picker bounds moved on $axis."
        }
    }
    return [ordered]@{left=$dx;width=$add.width-$oldBox.width;right=$right-$oldRight;
        right_vs_winui_before=$right-$baselineRight;height_vs_winui_before=$add.height-$beforeBox.height}
}

$sizes=@(@{w=1600;h=900},@{w=960;h=540})
$results=@()
function Mean-Rgb([Drawing.Bitmap]$Image,[double]$Fx,[double]$Fy){
    $x=[int][Math]::Floor($Image.Width * $Fx)
    $y=[int][Math]::Floor($Image.Height * $Fy)
    $r=$g=$b=0
    for($dy=-3;$dy -le 3;$dy++){for($dx=-3;$dx -le 3;$dx++){
        $c=$Image.GetPixel($x+$dx,$y+$dy);$r+=$c.R;$g+=$c.G;$b+=$c.B
    }}
    return @([Math]::Round($r/49,1),[Math]::Round($g/49,1),[Math]::Round($b/49,1))
}
$points=@(
    @{name='blue_top';x=.72;y=.06},@{name='blue_mid';x=.78;y=.21},@{name='blue_tail';x=.88;y=.40},
    @{name='warm_mid';x=.20;y=.78},@{name='warm_near';x=.22;y=.91},
    @{name='neutral_right';x=.72;y=.86},@{name='outside_card';x=.62;y=.53}
)
function Palette-AtViewport([IntPtr]$Window,[int]$OwnerPid,[int]$Width,[int]$Height){
    $image=[WindowsExactPlayerHeader]::Capture($Window,$OwnerPid,$Width,$Height)
    try {
        $palette=[ordered]@{}
        foreach($point in $points){ $palette[$point.name]=@(Mean-Rgb $image $point.x $point.y) }
        return $palette
    } finally { $image.Dispose() }
}
function Require-Floor([string]$Why,$Palette){
    foreach($key in @('blue_top','warm_near')){
        $rgb=@($Palette[$key]);$floor=@(7,8,11)
        for($i=0;$i -lt 3;$i++){
            if([Math]::Abs($rgb[$i]-$floor[$i]) -gt 1) {throw "$Why incorrectly showed Library ambience at ${key}: $rgb."}
        }
    }
}
function Check-CurrentGeometry($Current,$Prior){
    foreach($name in @('title','add_server','empty_heading','local_picker')){
        foreach($p in @('left','top','width','height')){
            if([Math]::Abs($Current.$name.$p-$Prior.$name.$p) -gt .25) {throw "Visual-only ambience moved $name ${p}."}
        }
    }
    if($Current.add_focused -ne $Prior.add_focused -or $Current.automation_name -cne $Prior.automation_name -or
       $Current.automation_id -cne $Prior.automation_id){throw 'Existing Add Server automation/focus identity changed.'}
}
function Check-Palette([string]$OldPath,[string]$BasePath,[string]$NewPath,[string]$Size){
    $old=[Drawing.Bitmap]::new($OldPath);$base=[Drawing.Bitmap]::new($BasePath);$new=[Drawing.Bitmap]::new($NewPath)
    $seen=[ordered]@{};$max=0.0
    try {
        foreach($point in $points){
            $left=@(Mean-Rgb $old $point.x $point.y);$before=@(Mean-Rgb $base $point.x $point.y);$after=@(Mean-Rgb $new $point.x $point.y)
            if(($before -join ',') -cne '7,8,11'){throw "The original 4cb background sample $($point.name) was not empty."}
            for($i=0;$i -lt 3;$i++){$max=[Math]::Max($max,[Math]::Abs($left[$i]-$after[$i]))}
            $seen[$point.name]=[ordered]@{old=$left;before=$before;after=$after}
        }
        if($max -gt 4 -or $seen.blue_mid.after[2] -lt 64 -or $seen.warm_near.after[0] -lt 41){
            throw "Measured colors did not approach the legacy backdrop for ${Size}: $(ConvertTo-Json -InputObject $seen -Depth 4 -Compress)"
        }
        Write-Host "VIORA_LIBRARY_AMBIENT_COLOR: $Size 96 DPI maxRGBdiff=$max $(ConvertTo-Json -InputObject $seen -Depth 4 -Compress)"
        return $seen
    } finally { $new.Dispose();$base.Dispose();$old.Dispose() }
}
function Wait-For([string]$Step,[int]$Ms,[scriptblock]$Read){
    $sw=[Diagnostics.Stopwatch]::StartNew()
    while($sw.ElapsedMilliseconds -lt $Ms){$script:activeProofProcess.Refresh();if($script:activeProofProcess.HasExited){throw "Owned shell exited: $Step"}
        try {$val=&$Read;if($val){return $val}}catch [System.Windows.Automation.ElementNotAvailableException]{}
        Start-Sleep -Milliseconds 80
    }
    throw "Timed out: $Step"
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
# Same wall content, not same rows: sample a fixed clear strip above the controls,
# the right gutter outside the Library viewport, and the warm floor below the rows.
$clearPoints=@(
    @{n='blue_top';x=.72;y=.06},@{n='blue_rim';x=.978;y=.19},@{n='blue_tail';x=.978;y=.34},
    @{n='side_mid';x=.978;y=.57},@{n='side_low';x=.978;y=.76},@{n='warm_near';x=.22;y=.96},@{n='warm_low';x=.39;y=.96}
)
function Confirm-Wall([string]$Phase,$Size){
    $refFrame=@($reference | Where-Object { $_.app -ceq 'flutter' -and $_.width -eq $Size.w -and $_.height -eq $Size.h })
    if($refFrame.Count -ne 1){throw 'No exact legacy frame.'}
    $image=[WindowsExactPlayerHeader]::Capture($win,$owner.Id,$Size.w,$Size.h)
    $legacy=[Drawing.Bitmap]::new((Join-Path $archive $refFrame[0].png))
    try {
        $all=[ordered]@{};[double]$max=0.0
        foreach($p in $clearPoints) {
            $a=@(Mean-Rgb $image $p.x $p.y);$b=@(Mean-Rgb $legacy $p.x $p.y)
            $all[$p.n]=[ordered]@{actual=$a;old=$b}
            for($i=0;$i -lt 3;$i++){$max=[Math]::Max($max,[Math]::Abs($a[$i]-$b[$i]))}
        }
        Write-Host "VIORA_POPULATED_AMBIENT: $Phase $($Size.w)x$($Size.h) maxAbsRGB=$max $(ConvertTo-Json $all -Compress -Depth 4)"
        if($max -gt 1 -or $all.blue_top.old[2] -lt 64 -or $all.warm_near.old[0] -lt 40){throw "Visible Library backdrop mismatch: $Phase"}
    }finally{$image.Dispose();$legacy.Dispose()}
}

$desktop=[WindowsExactPlayerHeader+CaptureDesktop]::new()
try {
    $native=[WindowsReleaseDesktop+Launch]::new((Join-Path $nativeBuild 'Viora.Native.Windows.exe'),$nativeBuild,(Join-Path $control 'winui-profile'))
    try {
        $owner=$native.Process
        $script:activeProofProcess=$native.Process
        $win=Find-Window $owner 'Viora · 原生预览'
        [void][WindowsReleaseDesktop]::ShowWindow($win,9)
        [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
        $uia=[Windows.Automation.AutomationElement]::FromHandle($win)
        $button=[Windows.Automation.ControlType]::Button
        $text=[Windows.Automation.ControlType]::Text
        $nav=Wait-Proof $owner 'actual WinUI Library navigation' 7 { Native-Peer $uia $button '资源库' $owner.Id }
        $nav.SetFocus()
        Wait-ExactFocus $nav 'exact Library nav keyboard focus'
        [WindowsReleaseDesktop]::ActivateFocusedButton($win,$owner.Id,[IntPtr]::Zero)
        $null=Wait-Proof $owner 'actual zero drafts and truthful status' 8 {
            Native-Peer $uia $text '仅保存服务器类型与显示名称，不连接服务器。' $owner.Id
        }
        foreach($size in $sizes){
            $sizeLabel='{0}x{1}' -f $size.w,$size.h
            Set-ExactViewport $win $owner.Id $size.w $size.h
            $client=[WindowsExactPlayerHeader]::ClientOnScreen($win,$owner.Id,$size.w,$size.h)
            $uia=[Windows.Automation.AutomationElement]::FromHandle($win)
            $title=Native-Peer $uia $text '资源库' $owner.Id ($client.Left+90) 24
            $empty=Native-Peer $uia $text '还没有媒体服务器' $owner.Id
            $add=Native-Peer $uia $button '添加服务器' $owner.Id
            $local=Native-Peer $uia $button '添加本地视频' $owner.Id
            $hint=Native-Peer $uia $text '本次预览会话有效。不会更改稳定版资源库；服务器资源库尚未接入。' $owner.Id
            if($null -eq $title -or $null -eq $empty -or $null -eq $add -or $null -eq $local -or $null -eq $hint -or
               -not $add.Current.IsEnabled -or -not $local.Current.IsEnabled){throw 'Native zero-state truth or buttons missing.'}
            $old=@($reference | Where-Object { $_.app -ceq 'flutter' -and $_.width -eq $size.w })
            $before=@($reference | Where-Object { $_.app -ceq 'winui' -and $_.width -eq $size.w })
            if($old.Count -ne 1 -or $before.Count -ne 1 -or
               $old[0].metrics.local_picker_present -or -not $before[0].metrics.local_picker_present){
                throw 'Unexpected matched-pair identity or control state.'
            }
            if($old[0].metrics.add_focused) {
                $add.SetFocus()
                Wait-ExactFocus $add 'matched reference Add Server focus'
            } elseif ($add.Current.HasKeyboardFocus) {
                $nav.SetFocus()
                Wait-ExactFocus $nav 'reference Add Server is not focused'
            }
            $metrics=[ordered]@{title=(Bounds $title $client);add_server=(Bounds $add $client);empty_heading=(Bounds $empty $client);
                local_picker=(Bounds $local $client);add_focused=$add.Current.HasKeyboardFocus;automation_name=$add.Current.Name;
                automation_id=$add.Current.AutomationId;configured_drafts=0;local_files=0}
            Write-Host ('VIORA_LIBRARY_CTA_RAW: {0} legacy {1}; prior {2}; new {3}; picker {4}' -f
                $sizeLabel,(ConvertTo-Json $old[0].metrics.add_server -Compress),(ConvertTo-Json $before[0].metrics.add_server -Compress),
                (ConvertTo-Json $metrics.add_server -Compress),(ConvertTo-Json $metrics.local_picker -Compress))
            $deltas=Check-Bounds $metrics $old[0].metrics.add_server $before[0].metrics.add_server $before[0].metrics.local_picker
            $reference4cb=@($pairs | Where-Object {$_.width -eq $size.w -and $_.height -eq $size.h})
            if($reference4cb.Count -ne 1){throw 'Missing exact 4cb geometry partner.'}
            $p4cb=$reference4cb[0]
            Check-CurrentGeometry $metrics $p4cb.candidate
            $leaf='winui-library-ambient-'+$sizeLabel+'.png'
            $digest=Save-Exact $win $owner.Id $size.w $size.h $leaf
            $palette=Check-Palette (Join-Path $archive $old[0].png) (Join-Path $priorRenderer $p4cb.candidate_png) (Join-Path $out $leaf) $sizeLabel
            Copy-Item -LiteralPath (Join-Path $archive $old[0].png) -Destination $out
            Copy-Item -LiteralPath (Join-Path $priorRenderer $p4cb.candidate_png) -Destination $out
            $blank=$client
            $px=$blank.Left+[int]($size.w*.78);$py=$blank.Top+[int]($size.h*.21)
            [WindowsReleaseDesktop]::PointAtLibraryRow($win,$owner.Id,$px,$py)
            [WindowsReleaseDesktop]::ClickLibraryRow($win,$owner.Id,$px,$py)
            Start-Sleep -Milliseconds 120
            if($null -ne (Native-Peer $uia $button '保存草稿' $owner.Id) -or
               $add.Current.IsOffscreen -or $local.Current.IsOffscreen){throw 'Blank ambience redirected a pointer action.'}

            $add.SetFocus()
            Wait-ExactFocus $add 'exact Add Server before Enter'
            [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
            $null=Wait-Proof $owner 'truthful local draft only' 6 {
                Native-Peer $uia $text '这是服务器草稿。请勿填写地址、账号、密码或令牌。' $owner.Id
            }
            if($null -eq (Native-Peer $uia $button '保存草稿' $owner.Id)) { throw 'Enter did not open the real draft dialog.' }
            $cancel=Native-Peer $uia $button '取消' $owner.Id
            if($null -eq $cancel){throw 'Draft dialog cancel missing.'}
            $cancel.SetFocus()
            Wait-ExactFocus $cancel 'exact draft Cancel focus'
            [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
            $null=Wait-Proof $owner 'draft dialog dismissed without saving' 6 {
                $null -eq (Native-Peer $uia $button '保存草稿' $owner.Id)
            }
            Wait-ExactFocus $add 'draft cancel returned to untouched Add Server button'
            [WindowsReleaseDesktop]::ExactProofTabAfterServerButton($win,$owner.Id)
            Wait-ExactFocus $local 'single normal Tab from Add Server to existing Add Local Video'
            $priorWindows=@([WindowsReleaseDesktop]::Windows())
            [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
            $picker=Wait-Proof $owner 'actual owned File Open Picker from Enter' 7 {
                $hits=@([WindowsReleaseDesktop]::Windows() | Where-Object {
                    $_ -notin $priorWindows -and [WindowsReleaseDesktop]::PickerTarget($_,$owner.Id,$win) -and
                    [WindowsReleaseDesktop]::Title($_) -cin @('Open','Open a file','Select a file')
                })
                if($hits.Count -gt 1) { throw 'Ambiguous owned Library picker.' }
                if($hits.Count -eq 1) { $hits[0] }
            }
            [WindowsReleaseDesktop]::CancelExactProofLibraryPicker($picker,$owner.Id,$win)
            $null=Wait-Proof $owner 'picker dismissed without opening any file' 6 {
                ($picker -notin [WindowsReleaseDesktop]::Windows()) -and [WindowsReleaseDesktop]::OwnsLibraryKeyboard($win,$owner.Id)
            }
            $restored=Wait-Proof $owner 'normal Library picker focus restored' 6 {
                $focused=[Windows.Automation.AutomationElement]::FocusedElement
                if($null -ne $focused -and $focused.Current.ProcessId -eq $owner.Id -and
                   $focused.Current.Name -ceq '添加本地视频' -and $focused.Current.ControlType -eq $button){$focused}
            }
            Wait-ExactFocus $restored 'exact restored focus'
            $results+=[ordered]@{sha=$nativeSha;dpi=96;width=$size.w;height=$size.h;candidate_png=$leaf;candidate_sha256=$digest;
                old=$old[0];prior_winui=$before[0];native4cb=$p4cb;candidate=$metrics;candidate_minus_legacy=$deltas;palette=$palette;
                normal_keyboard='Enter opens draft; Cancel without save restores Add Server; single Tab reaches Add Local Video; Enter opens owned picker; Escape restores picker focus without opening a file.'}
            Write-Host ('VIORA_LIBRARY_CTA: {0} same matched state, legacy left={1} width={2} right={3}; prior left={4} width={5} right={6}; candidate left={7} width={8} right={9}; heightDelta={10}; Tab and both Enter routes passed' -f
                $sizeLabel,$old[0].metrics.add_server.left,$old[0].metrics.add_server.width,($old[0].metrics.add_server.left+$old[0].metrics.add_server.width),
                $before[0].metrics.add_server.left,$before[0].metrics.add_server.width,($before[0].metrics.add_server.left+$before[0].metrics.add_server.width),
                $metrics.add_server.left,$metrics.add_server.width,($metrics.add_server.left+$metrics.add_server.width),$deltas.height_vs_winui_before)
        }
        # Real draft flow on the isolated runner: never touch any actual user's config.
        $fixture='Viora owned empty-Library visual fixture'
        $uia=[Windows.Automation.AutomationElement]::FromHandle($win)
        $add=Native-Peer $uia $button '添加服务器' $owner.Id
        $editType=[Windows.Automation.ControlType]::Edit
        $add.SetFocus();Wait-ExactFocus $add 'actual Add Server before isolated draft save'
        [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
        $inputEdit=Wait-Proof $owner 'owned draft display-name edit' 8 {
            Native-Peer $uia $editType '显示名称' $owner.Id
        }
        $value=$null
        if(-not $inputEdit.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern,[ref]$value)){throw 'Owned display-name edit has no value pattern.'}
        ([Windows.Automation.ValuePattern]$value).SetValue($fixture)
        if(([Windows.Automation.ValuePattern]$value).Current.Value -cne $fixture){throw 'Draft synthetic display name readback mismatch.'}
        $save=Native-Peer $uia $button '保存草稿' $owner.Id
        $save.SetFocus();Wait-ExactFocus $save 'exact owned draft Save'
        [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
        $runnerDraftName='编辑服务器草稿：'+$fixture+'  ·  Emby  ·  未连接'
        $draft=Wait-Proof $owner 'one genuine saved offline synthetic draft' 8 {
            Native-Peer $uia $button $runnerDraftName $owner.Id
        }
        foreach($s in @(@{w=960;h=540}, @{w=1600;h=900})){
            Set-ExactViewport $win $owner.Id $s.w $s.h
            if($null -ne (Native-Peer $uia $text '还没有媒体服务器' $owner.Id)){throw 'The zero-server card survived a real synthetic draft.'}
            $current=Native-Peer $uia $button $runnerDraftName $owner.Id
            if($null -eq $current -or -not $current.Current.IsEnabled){throw 'Need an actionable disconnected draft.'}
            Confirm-Wall 'saved draft' $s
        }
        $draft.SetFocus();Wait-ExactFocus $draft 'exact isolated draft before deletion'
        [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
        $remove=Wait-Proof $owner 'owned synthetic draft remove button' 8 { Native-Peer $uia $button '删除草稿…' $owner.Id }
        $remove.SetFocus();Wait-ExactFocus $remove 'exact owned Delete draft'
        [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
        $confirm=Wait-Proof $owner 'owned synthetic-only deletion confirmation' 8 { Native-Peer $uia $button '删除' $owner.Id }
        $confirm.SetFocus();Wait-ExactFocus $confirm 'exact owned deletion confirm'
        [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
        $null=Wait-Proof $owner 'actual empty state restored after isolated draft deletion' 8 {
            Native-Peer $uia $text '还没有媒体服务器' $owner.Id
        }
        $restoredPalette=Palette-AtViewport $win $owner.Id 1600 900
        if($restoredPalette.blue_mid[2] -lt 64 -or $restoredPalette.warm_near[0] -lt 41){throw 'The actual empty Library did not restore ambient after removing its fixture.'}
        # Genuine owned picker; this test never connects to a media server.
        $sampleDir=Join-Path $env:RUNNER_TEMP ("viora-release-ui-"+[Guid]::NewGuid().ToString('N'))
        $null=New-Item -ItemType Directory -Path $sampleDir
        $sample=Join-Path $sampleDir 'Viora offline synthetic chapters.mp4'
        $asset=Join-Path $nativeCheckout 'native\fixtures\windows-release-ui.mp4.b64'
        if((Get-Item -LiteralPath $asset).Length -gt 24576){throw 'Oversize encoded local fixture.'}
        $clip=[Convert]::FromBase64String([IO.File]::ReadAllText($asset))
        $sha=[Security.Cryptography.SHA256]::Create()
        try{$digest=[BitConverter]::ToString($sha.ComputeHash($clip)).Replace('-','')}finally{$sha.Dispose()}
        if($clip.Length -ne 16029 -or $digest -cne 'BCEE013714D5084FC8BCF41A654E66E982D1C25259C563D651D8C7E8CE1C6C87'){throw 'Unexpected local fixture.'}
        [IO.File]::WriteAllBytes($sample,$clip)
        $appPid=$owner.Id;$shellUi=$uia
        $local=Native-Peer $uia $button '添加本地视频' $appPid
        $prior=@([WindowsReleaseDesktop]::Windows())
        $local.SetFocus();Wait-ExactFocus $local 'exact local picker before selecting our clip'
        [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$appPid)
        Select-OwnedFile $win $prior $sample -HomePlaybackFixture
        $null=Wait-For 'genuine owned synthetic video row' 6000 {Get-LocalLibraryRow ([IO.Path]::GetFileName($sample))}
        foreach($s in $sizes){
            Set-ExactViewport $win $appPid $s.w $s.h
            if($null -eq (Native-Peer $uia $text '还没有媒体服务器' $appPid)){throw 'A local file must not count as a server.'}
            if($null -eq (Get-LocalLibraryRow ([IO.Path]::GetFileName($sample)))){throw 'Expected functioning visible ordinary local video row.'}
            Confirm-Wall 'local-only' $s
        }
        Set-ExactViewport $win $appPid 1600 900
        $settingsNav=Native-Peer $uia $button '设置' $owner.Id
        $settingsNav.SetFocus();Wait-ExactFocus $settingsNav 'exact Settings rail item'
        [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
        $null=Wait-Proof $owner 'actual Settings after leaving a painted Library' 8 { Native-Peer $uia $button '播放' $owner.Id }
        Require-Floor 'Settings after Empty Library' (Palette-AtViewport $win $owner.Id 1600 900)
        # Only touch data this job created in the verified initially-pristine profile.
        $roots=@((Join-Path $control 'winui-profile\Local'),([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)))
        $paths=@($roots|ForEach-Object {Join-Path $_ 'Viora.Native.Windows\ServerDrafts\drafts-v1.bin'}|Where-Object {Test-Path -LiteralPath $_ -PathType Leaf}|Sort-Object -Unique)
        if($paths.Count -ne 1){throw 'Require one known synthetic draft storage path.'}
        $f=Get-Item -LiteralPath $paths[0]
        for($dir=$f.Directory;$null -ne $dir;$dir=$dir.Parent){if(($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){throw 'Refuse alternate fixture paths.'}}
        if(($f.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){throw 'Refuse linked synthetic store.'}
        $stream=[IO.File]::Open($paths[0],[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
        try{$buf=New-Object byte[] 5
            if($stream.Length -ne 5 -or $stream.Read($buf,0,5) -ne 5 -or [BitConverter]::ToString($buf) -cne '56-50-44-31-00'){throw 'Not the freshly emptied owned VPD1 fixture.'}
            $stream.Position=0;$stream.WriteByte(0);$stream.Flush()
        }finally{$stream.Dispose()}
        $nav=Native-Peer $uia $button '资源库' $owner.Id
        $nav.SetFocus();Wait-ExactFocus $nav 'ordinary Library reentry for corrupt fixture'
        [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
        $null=Wait-Proof $owner 'owned invalid draft read fails closed' 8 {Native-Peer $uia $text '无法读取服务器草稿，未修改原文件。请检查应用数据目录后重新进入资源库。' $owner.Id}
        foreach($s in $sizes){
            Set-ExactViewport $win $owner.Id $s.w $s.h
            $add=Native-Peer $uia $button '添加服务器' $owner.Id
            if($null -eq $add -or $add.Current.IsEnabled -or $null -ne (Native-Peer $uia $text '还没有媒体服务器' $owner.Id)){throw 'Unavailable count was shown as an empty success.'}
            Require-Floor 'failed draft read with a local file' (Palette-AtViewport $win $owner.Id $s.w $s.h)
        }
        if([BitConverter]::ToString([IO.File]::ReadAllBytes($paths[0])) -cne '00-50-44-31-00'){throw 'Failed read changed the corrupt fixture.'}
        Write-Host 'viora_populated_library_ambient_lifecycle=passed'
        if(-not [WindowsReleaseDesktop]::Close($win,$owner.Id) -or -not $owner.WaitForExit(6000)){
            throw 'Owned WinUI shell did not close normally.'
        }
    } finally {$native.Dispose()}
    if($results.Count -ne 2 -or @($results.candidate_sha256 | Sort-Object -Unique).Count -ne 2){
        throw 'Expected both exact candidate images.'
    }
    ConvertTo-Json -InputObject $results -Depth 10 | Set-Content -LiteralPath (Join-Path $out 'library-ambient.json') -Encoding UTF8
} finally {$desktop.Dispose()}
Write-Output 'viora_exact_library_ambient=passed'
