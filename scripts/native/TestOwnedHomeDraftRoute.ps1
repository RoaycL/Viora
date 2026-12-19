[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$ExpectedStageTree)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$exact='4df30fa686b70852382ba8b73b1c6ab61e2cd094'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:GITHUB_REF -cne 'refs/heads/native/review-winui-home-draft-route-4df' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_JOB -cne 'draft-route' -or $PSVersionTable.PSEdition -cne 'Desktop' -or
    -not [Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0 -or
    $ExpectedStageTree -cnotmatch '^[0-9a-f]{64}$') { throw 'Exact disposable offline Windows Release runner only.' }
if ((git rev-parse HEAD~4).Trim() -cne $exact -or (git -C helpers rev-parse HEAD).Trim() -cne '89a1c444da4b35748e3f425773a04c6bb934c3f2') {
    throw 'Unexpected Release evidence source or owned desktop helpers.'
}
$stage=(Resolve-Path -LiteralPath (Join-Path $env:RUNNER_TEMP 'viora-native')).Path
$report=dotnet run --file scripts/native/VerifyWindowsStage.cs -- $stage 1.0.0.0
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$identity=($report -join "`n") | ConvertFrom-Json
if ($identity.configuration -cne 'Release' -or $identity.tree_sha256 -cne $ExpectedStageTree -or
    $identity.signature_verification -cne 'not-verified') { throw 'Ordinary native Release stage identity changed.' }
$control=Join-Path $env:RUNNER_TEMP 'viora-home-draft-route'
if(Test-Path -LiteralPath $control) { throw 'Expected untouched proof root.' }
[void](New-Item -ItemType Directory -Path $control)
$profile=Join-Path $control 'ordinary-profile'
$runnerUser=[IO.Path]::GetFullPath($env:USERPROFILE).TrimEnd('\')+'\'
$knownLocal=[Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
foreach($kind in @([Environment+SpecialFolder]::ApplicationData,[Environment+SpecialFolder]::LocalApplicationData)) {
    $known=[Environment]::GetFolderPath($kind)
    if(-not $known.StartsWith($runnerUser,[StringComparison]::OrdinalIgnoreCase)) { throw 'Expected only runner-owned known folders.' }
    foreach($leaf in 'Viora','Viora.NativePreview','Viora.Native.Windows') {
        if(Test-Path -LiteralPath (Join-Path $known $leaf)) { throw 'Runner application profile is not fresh.' }
    }
}
$pathInKnown=Join-Path $knownLocal 'Viora.Native.Windows\ServerDrafts\drafts-v1.bin'
$pathInProcess=Join-Path $profile 'Local\Viora.Native.Windows\ServerDrafts\drafts-v1.bin'
$draftPaths=@($pathInKnown,$pathInProcess) | Sort-Object -Unique
function No-Draft([string]$Label) {
    foreach($path in $draftPaths) {
        if(Test-Path -LiteralPath (Split-Path -Parent $path)) { throw "Server draft storage materialized without deliberate save: $Label" }
    }
}
function Existing-Draft { @($draftPaths | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf }) }
if(Get-Process -Name 'Viora','Viora.Native.Windows' -ErrorAction SilentlyContinue) { throw 'A Viora process already exists on the hosted runner.' }
Add-Type -AssemblyName System.Drawing,UIAutomationClient,UIAutomationTypes
Add-Type -Path @((Resolve-Path 'helpers/scripts/native/WindowsLibraryProofDesktop.cs').Path,
    (Resolve-Path 'helpers/scripts/native/WindowsExactPlayerHeader.cs').Path,
    (Join-Path $PSScriptRoot 'OwnedDraftRouteInputs.cs')) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
$desktop=[WindowsExactPlayerHeader+CaptureDesktop]::new()
$button=[Windows.Automation.ControlType]::Button
$text=[Windows.Automation.ControlType]::Text
$edit=[Windows.Automation.ControlType]::Edit
$combo=[Windows.Automation.ControlType]::ComboBox
$exe=Join-Path $stage 'Viora.Native.Windows.exe'
function Wait-Owned($Owner,[string]$StageName,[int]$Seconds,[scriptblock]$Read) {
    $clock=[Diagnostics.Stopwatch]::StartNew()
    while($clock.Elapsed.TotalSeconds -lt $Seconds) {
        $Owner.Refresh()
        if($Owner.HasExited) { throw "Owned shell exited before $StageName." }
        $value=& $Read
        if($value) { return $value }
        Start-Sleep -Milliseconds 85
    }
    $focus=[Windows.Automation.AutomationElement]::FocusedElement
    $at=if($null -ne $focus -and $focus.Current.ProcessId -eq $Owner.Id){$focus.Current.Name}else{'not owned'}
    throw "Timed out: $StageName (focus=$at)."
}
function Native-Peer($Root,$Kind,[string]$Name,[int]$OwnerPid) {
    $query=[Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$Kind),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$Name),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$OwnerPid),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsOffscreenProperty,$false)
    ))
    $peers=@($Root.FindAll([Windows.Automation.TreeScope]::Descendants,$query))
    if($peers.Count -gt 1) { throw "Ambiguous visible owned peer: $Name" }
    if($peers.Count -eq 1) { return $peers[0] }
}
function Field-Peer($Kind,[string]$Header) {
    $named=Peer $Kind $Header
    if($null -ne $named) { return $named }
    $label=Peer $text $Header
    if($null -eq $label){ return }
    $query=[Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$Kind),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$owner.Id),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsOffscreenProperty,$false)))
    $matches=@($uia.FindAll([Windows.Automation.TreeScope]::Descendants,$query))
    if($matches.Count -gt 1){throw "Ambiguous modal field: $Header."}
    if($matches.Count -eq 1){return $matches[0]}
}
function Focus-Is($Peer) {
    $f=[Windows.Automation.AutomationElement]::FocusedElement
    return ($null -ne $f -and $f.Current.ProcessId -eq $owner.Id -and
        ($f.GetRuntimeId()-join ',') -ceq ($Peer.GetRuntimeId()-join ',') -and
        [WindowsReleaseDesktop]::OwnsLibraryKeyboard($win,$owner.Id))
}
function Wait-Focus($Peer,[string]$Label) { $null=Wait-Owned $owner $Label 5 { Focus-Is $Peer } }
function Real-Click($Peer,[Drawing.Rectangle]$Client) {
    $r=$Peer.Current.BoundingRectangle
    $x=[int][Math]::Floor($r.Left+$r.Width/2)
    $y=[int][Math]::Floor($r.Top+$r.Height/2)
    if ($r.IsEmpty -or -not $Client.Contains($x,$y) -or $Peer.Current.ProcessId -ne $owner.Id -or
        -not $Peer.Current.IsEnabled -or -not [WindowsReleaseDesktop]::OwnsLibraryPoint($win,$owner.Id,$x,$y)) {
        throw 'The UI point is not an enabled, visible exact owned control.'
    }
    [WindowsReleaseDesktop]::PointAtLibraryRow($win,$owner.Id,$x,$y)
    [WindowsReleaseDesktop]::ClickLibraryRow($win,$owner.Id,$x,$y)
}
function Peer($Kind,[string]$Name) { Native-Peer $uia $Kind $Name $owner.Id }
function Own-Window {
    Wait-Owned $owner 'exact native main window' 20 {
        $windows=@([WindowsReleaseDesktop]::Windows() | Where-Object {
            [WindowsReleaseDesktop]::Owns($_,$owner.Id) -and [WindowsReleaseDesktop]::Title($_) -ceq 'Viora · 原生预览'
        })
        if($windows.Count -gt 1) { throw 'Ambiguous native shell.' }
        if($windows.Count -eq 1) { $windows[0] }
    }
}
function Set-Viewport([int]$W,[int]$H) {
    for($i=0;$i -lt 3;$i++) {
        [WindowsExactPlayerHeader]::Resize($win,$owner.Id,$W,$H)
        Start-Sleep -Milliseconds 340
        if([WindowsExactPlayerHeader]::HasClientSize($win,$owner.Id,$W,$H)) {
            return [WindowsExactPlayerHeader]::ClientOnScreen($win,$owner.Id,$W,$H)
        }
    }
    throw 'App did not accept the verified owned 96-DPI client.'
}
function Draft-Modal {
    $null=Wait-Owned $owner 'explicit local-draft warning and save button' 8 {
        $null -ne (Peer $text '这是服务器草稿。请勿填写地址、账号、密码或令牌。') -and
        $null -ne (Peer $button '保存草稿')
    }
    foreach($name in '验证模拟服务','确认使用合成账号登录','连接并登录','保存并重新连接') {
        if ($null -ne (Peer $button $name)) { throw 'An offline draft dialog exposed a server or fixture action.' }
    }
}
function Home-Route([Drawing.Rectangle]$Client,[bool]$Fresh) {
    $null=Wait-Owned $owner 'ordinary Welcome hero' 8 { Peer $text '欢迎使用 Viora' }
    $hero=Wait-Owned $owner 'visible owned Home Add Server' 6 { Peer $button '添加服务器' }
    Real-Click $hero $Client
    $add=Wait-Owned $owner 'ordinary Library Add Server after Home click' 8 {
        $a=Peer $button '添加服务器'
        $local=Peer $button '添加本地视频'
        $status=Peer $text '仅保存服务器类型与显示名称，不连接服务器。'
        if($null -ne $a -and $null -ne $local -and $null -ne $status -and $a.Current.IsEnabled){$a}
    }
    if ($null -ne (Peer $button '保存草稿') -or $null -ne (Peer $button '模拟 HTTPS 片库') -or
        $null -eq (Peer $text '本次预览会话有效。不会更改稳定版资源库；服务器资源库尚未接入。')) {
        throw 'Home did not stop at ordinary Library or unexpectedly enabled fixture UI.'
    }
    Wait-Focus $add 'Home-to-Library transfers exact Add Server focus before an extra action'
    if($Fresh) { No-Draft 'after Home arrives at Library without opening a modal' }
    return $add
}
function Close-Verified($Launch) {
    if(-not [WindowsReleaseDesktop]::Close($win,$owner.Id) -or $Launch.NativeExitCode(6000) -ne 0) {
        throw 'Exact Release process did not close normally with exit code zero.'
    }
}
function Validate-OnlyDraft([string]$Path,[string]$Label) {
    $bytes=[IO.File]::ReadAllBytes($Path)
    $encoding=[Text.UTF8Encoding]::new($false,$true)
    $name=$encoding.GetBytes($Label)
    if($bytes.Length -ne (5+16+1+2+$name.Length) -or [Text.Encoding]::ASCII.GetString($bytes,0,4) -cne 'VPD1' -or
       $bytes[4] -ne 1 -or $bytes[21] -ne 1 -or [BitConverter]::ToUInt16($bytes,22) -ne $name.Length -or
       $encoding.GetString($bytes,24,$name.Length) -cne $Label) { throw 'Profile does not contain exactly one display name and Emby type.' }
    $guid=[Guid]::new([byte[]]($bytes[5..20]))
    if($guid -eq [Guid]::Empty){throw 'Draft identity was not assigned.'}
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}
try {
    No-Draft 'fresh runner before launch'
    $first=[WindowsReleaseDesktop+Launch]::new($exe,$stage,$profile)
    try {
        $owner=$first.Process; $firstPid=$owner.Id; $win=Own-Window
        [void][WindowsReleaseDesktop]::ShowWindow($win,9); [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
        $uia=[Windows.Automation.AutomationElement]::FromHandle($win)
        foreach($size in @(@{w=960;h=540},@{w=1600;h=900})) {
            $client=Set-Viewport $size.w $size.h
            if($size.w -eq 1600) {
                $homeNav=Wait-Owned $owner 'actual Home navigation' 7 { Peer $button '首页' }
                Real-Click $homeNav $client
            }
            $add=Home-Route $client $true
            $local=Peer $button '添加本地视频'
            [WindowsReleaseDesktop]::ExactProofTabAfterServerButton($win,$owner.Id)
            Wait-Focus $local 'real Tab from server draft Add reaches independent local video Add (picker never invoked)'
            [OwnedDraftRouteInputs]::ReverseTab($win,$owner.Id)
            Wait-Focus $add 'real reverse Tab reaches Library Add Server'
            [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
            Draft-Modal
            No-Draft 'open does not materialize draft directory'
            if($size.w -eq 960) { [OwnedDraftRouteInputs]::Escape($win,$owner.Id); $cancelMethod='Escape' }
            else {
                $cancel=Wait-Owned $owner 'exact visible Cancel button' 5 { Peer $button '取消' }
                Real-Click $cancel $client
                $cancelMethod='mouse Cancel'
            }
            $null=Wait-Owned $owner 'dialog dismissed after explicit Cancel' 6 { $null -eq (Peer $button '保存草稿') }
            Wait-Focus $add 'Cancel returns exact Library Add Server focus'
            No-Draft $cancelMethod
            Write-Output ('HOME_DRAFT_ROUTE {0}x{1} first mouse=Library not dialog; actual Tab, reverse Tab, Enter, {2}; focus returns to Library Add; zero files' -f $size.w,$size.h,$cancelMethod)
        }
        $add=Peer $button '添加服务器'
        Wait-Focus $add 'exact Add before deliberate synthetic save'
        [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
        Draft-Modal
        $draftLabel='viorademo'
        $name=Wait-Owned $owner 'actual display name field' 6 { Field-Peer $edit '显示名称' }
        $kind=Wait-Owned $owner 'actual server type field' 6 { Field-Peer $combo '服务器类型' }
        if ($null -eq $kind) { throw 'Server type missing.' }
        Real-Click $name $client
        Wait-Focus $name 'actual display-name input focus'
        [OwnedDraftRouteInputs]::TypeSyntheticLabel($win,$owner.Id)
        try {
            $null=Wait-Owned $owner 'native typed synthetic label' 5 {
                $actualField=Field-Peer $edit '显示名称'
                $current=$actualField.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
                $current.Current.Value -ceq $draftLabel
            }
        } catch {
            $current=(Field-Peer $edit '显示名称').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
            $value=[string]$current.Current.Value
            $units=($value.ToCharArray() | ForEach-Object { '{0:X4}' -f [int]$_ }) -join ' '
            throw "Fixed hosted label was not received, length=$($value.Length), code units=$units. $_"
        }
        $save=Wait-Owned $owner 'actual explicit save draft' 5 { Peer $button '保存草稿' }
        No-Draft 'typing synthetic label, before clicking save'
        Real-Click $save $client
        $rowName="编辑服务器草稿：$draftLabel  ·  Emby  ·  未连接"
        $row=Wait-Owned $owner 'real offline draft row after explicit save' 8 { Peer $button $rowName }
        Wait-Focus $row 'save focuses the exact newly persisted offline draft'
        $found=@(Existing-Draft)
        if($found.Count -ne 1) { throw 'Expected exactly one host-owned persistent draft file.' }
        $file=$found[0]; $hash=Validate-OnlyDraft $file $draftLabel
        Write-Output ('HOME_DRAFT_SAVE actual row Offline; persisted one type + synthetic display name; PID={0}' -f $firstPid)
        Close-Verified $first
    } finally { $first.Dispose() }
    $second=[WindowsReleaseDesktop+Launch]::new($exe,$stage,$profile)
    try {
        $owner=$second.Process
        if($owner.Id -eq $firstPid){throw 'Must reopen a separate new process.'}
        $win=Own-Window
        [void][WindowsReleaseDesktop]::ShowWindow($win,9); [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
        $uia=[Windows.Automation.AutomationElement]::FromHandle($win)
        $client=Set-Viewport 960 540
        $null=Home-Route $client $false
        foreach($size in @(@{w=960;h=540},@{w=1600;h=900})) {
            $client=Set-Viewport $size.w $size.h
            $row=Wait-Owned $owner 'normal restarted process renders exact persisted offline row' 8 { Peer $button $rowName }
            if(-not $row.Current.IsEnabled -or (Validate-OnlyDraft $file $draftLabel) -cne $hash) {
                throw 'Offline row was not available or reopened draft bytes changed.'
            }
            Write-Output ('HOME_DRAFT_REOPEN {0}x{1} actual persisted row Offline, unchanged bytes; PID={2}' -f $size.w,$size.h,$owner.Id)
        }
        Close-Verified $second
    } finally { $second.Dispose() }
} finally { $desktop.Dispose() }
Write-Output 'VIORA_ORDINARY_RELEASE_HOME_DRAFT_ROUTE=passed'
