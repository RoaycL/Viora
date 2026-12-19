[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$ExpectedStageTree)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$exact='98b712d6e81d7b9838769ec5233b3feff21251bb'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:GITHUB_REF -cne 'refs/heads/native/review-winui-home-draft-stale-observer-8a9' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_JOB -cne 'draft-route' -or $PSVersionTable.PSEdition -cne 'Desktop' -or
    -not [Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0 -or
    $ExpectedStageTree -cnotmatch '^[0-9a-f]{64}$') { throw 'Exact disposable offline Windows Release runner only.' }
if ((git rev-parse HEAD^).Trim() -cne $exact -or (git -C helpers rev-parse HEAD).Trim() -cne '89a1c444da4b35748e3f425773a04c6bb934c3f2') {
    throw 'Unexpected Release evidence source or owned desktop helpers.'
}
$stage=(Resolve-Path -LiteralPath (Join-Path $env:RUNNER_TEMP 'viora-native')).Path
$report=dotnet run --file scripts/native/VerifyWindowsStage.cs -- $stage 1.0.0.0
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$identity=($report -join "`n") | ConvertFrom-Json
if ($identity.configuration -cne 'Release' -or $identity.tree_sha256 -cne $ExpectedStageTree -or
    $identity.signature_verification -cne 'not-verified') { throw 'Ordinary native Release stage identity changed.' }
$control=Join-Path $env:RUNNER_TEMP 'viora-home-draft-stale-observer'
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
function Home-Add {
    $null=Wait-Owned $owner 'ordinary Welcome hero' 8 { Peer $text '欢迎使用 Viora' }
    Wait-Owned $owner 'visible owned Home Add Server' 6 { Peer $button '添加服务器' }
}
function Library-Add {
    Wait-Owned $owner 'ordinary Library Add Server' 8 {
        $a=Peer $button '添加服务器'
        $local=Peer $button '添加本地视频'
        $status=Peer $text '仅保存服务器类型与显示名称，不连接服务器。'
        if($null -ne $a -and $null -ne $local -and $null -ne $status -and $a.Current.IsEnabled){$a}
    }
}
function Go-Home([Drawing.Rectangle]$Client) {
    $navHome=Wait-Owned $owner 'actual Home navigation rail' 7 { Peer $button '首页' }
    Real-Click $navHome $Client
    $null=Home-Add
}
function Tab-HomeAdd($Hero) {
    [WindowsReleaseDesktop]::ExactProofTabAfterServerButton($win,$owner.Id)
    for($hop=0;$hop -lt 18;$hop++) {
        Start-Sleep -Milliseconds 85
        if(Focus-Is $Hero) { return }
        [WindowsReleaseDesktop]::ExactProofTabAfterServerButton($win,$owner.Id)
    }
    throw 'Ordinary Tabs did not reach the actual Home Add Server action.'
}
function Exact-SafeHomeModal {
    $kind=Wait-Owned $owner 'visible exact harmless Home-origin type field' 5 { Field-Peer $combo '服务器类型' }
    Wait-Focus $kind 'Home-origin initial focus is type, not Save'
    Wait-Owned $owner 'visible exact Home-origin Cancel button' 5 { Peer $button '取消' }
}
function Wait-NoDialog([string]$ProofTag) {
    $null=Wait-Owned $owner $ProofTag 6 { $null -eq (Peer $button '保存草稿') }
    $libraryAdd=Library-Add
    Wait-Focus $libraryAdd 'dismissal restores exact Library Add Server focus'
    return $libraryAdd
}
function Held-HomeEnter($Hero) {
    Tab-HomeAdd $Hero
    $down=$false
    try {
        [OwnedDraftRouteInputs]::EnterDown($win,$owner.Id,$false)
        $down=$true
        Start-Sleep -Milliseconds 95
        for($i=0;$i -lt 3;$i++) {
            [OwnedDraftRouteInputs]::EnterDown($win,$owner.Id,$true)
            Start-Sleep -Milliseconds 90
        }
        if($null -eq (Peer $text '欢迎使用 Viora') -or $null -ne (Peer $button '保存草稿') -or
            $null -ne (Peer $button '添加本地视频')) { throw 'Held/repeated Home Enter left Home before release.' }
        No-Draft 'held and repeated Home Enter'
    } finally {
        if($down) { [OwnedDraftRouteInputs]::EnterRelease($win,$owner.Id) }
    }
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
function Wait-HeldRead([int]$N) {
    $ready=Join-Path $gate "$N.ready"
    $null=Wait-Owned $owner "worker is held before scoped draft Read $N" 6 {
        (Test-Path -LiteralPath $ready -PathType Leaf) -and
        [IO.File]::ReadAllText($ready).Trim() -ceq "$($owner.Id)"
    }
    if($null -ne (Peer $button '保存草稿') -or $null -eq (Peer $text '正在读取服务器草稿…')) {
        throw 'The dialog opened before the intentionally held scoped read.'
    }
}
function Release-Read([int]$N) {
    [IO.File]::WriteAllText((Join-Path $gate "$N.go"),'1')
    $done=Join-Path $gate "$N.read"
    $null=Wait-Owned $owner "worker really completed draft Read $N" 7 {
        (Test-Path -LiteralPath $done -PathType Leaf) -and
        [IO.File]::ReadAllText($done).Trim() -ceq "$($owner.Id)"
    }
}
try {
    No-Draft 'supplemental fresh runner profile'
    $gate=Join-Path $profile 'Temp\owned-home-draft-held-read'
    [void](New-Item -ItemType Directory -Path $gate -Force)
    $app=[WindowsReleaseDesktop+Launch]::new($exe,$stage,$profile)
    try {
        $owner=$app.Process; $win=Own-Window
        [void][WindowsReleaseDesktop]::ShowWindow($win,9); [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
        $uia=[Windows.Automation.AutomationElement]::FromHandle($win)
        $client=Set-Viewport 960 540

        Real-Click (Home-Add) $client
        Wait-HeldRead 1
        Go-Home $client
        Release-Read 1
        Start-Sleep -Milliseconds 380
        if ($null -ne (Peer $button '保存草稿') -or $null -eq (Peer $text '欢迎使用 Viora')) {
            throw 'A retired Library mount reopened its modal after a late held read.'
        }
        No-Draft 'old mount retired before late completion'
        Write-Output 'HOME_DRAFT_HELD_READ old Library mount became Home before read; late completion could not reopen.'

        Real-Click (Home-Add) $client
        Wait-HeldRead 2
        $sameRail=Wait-Owned $owner 'ordinary Library rail while waiting within same mount' 5 { Peer $button '资源库' }
        Real-Click $sameRail $client
        Release-Read 2
        $null=Library-Add
        Start-Sleep -Milliseconds 260
        if ($null -ne (Peer $button '保存草稿')) { throw 'An intervening user action without remount did not retire intent.' }
        No-Draft 'old intent canceled by same-mount user scope change'
        Write-Output 'HOME_DRAFT_HELD_READ intervening real same-Library click retired intent even without remount.'

        Go-Home $client
        Real-Click (Home-Add) $client
        Wait-HeldRead 3
        Release-Read 3
        Draft-Modal
        $cancel=Exact-SafeHomeModal
        Real-Click $cancel $client
        $null=Wait-NoDialog 'new valid intent opens once and cancels'
        Start-Sleep -Milliseconds 260
        if($null -ne (Peer $button '保存草稿')) { throw 'A completed Home intent opened twice.' }
        No-Draft 'new valid intent canceled with zero files'
        Write-Output 'HOME_DRAFT_HELD_READ fresh owned intent opened exactly once; zero files after Cancel.'
        Close-Verified $app
    } finally { $app.Dispose() }
} finally { $desktop.Dispose() }
Write-Output 'VIORA_HOME_DRAFT_CONFINED_STALE_READ_OBSERVER=passed'
