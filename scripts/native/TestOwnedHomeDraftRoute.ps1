[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$ExpectedStageTree)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$exact='0ed671ad8e63df7ad101809c3746735494326dda'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:GITHUB_REF -cne 'refs/heads/native/review-winui-home-draft-modified-proof-8a9' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_JOB -cne 'draft-route' -or $PSVersionTable.PSEdition -cne 'Desktop' -or
    -not [Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0 -or
    $ExpectedStageTree -cnotmatch '^[0-9a-f]{64}$') { throw 'Exact disposable offline Windows Release runner only.' }
if ((git rev-parse HEAD~2).Trim() -cne $exact -or (git -C helpers rev-parse HEAD).Trim() -cne '89a1c444da4b35748e3f425773a04c6bb934c3f2') {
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
Add-Type -AssemblyName System.Drawing,System.Windows.Forms,UIAutomationClient,UIAutomationTypes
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

function Check-NotActivated([string]$Message) {
    Start-Sleep -Milliseconds 145
    if ($null -eq (Peer $text '欢迎使用 Viora') -or $null -ne (Peer $button '保存草稿') -or
        $null -ne (Peer $button '添加本地视频')) { throw "Rejected Home activation opened a route: $Message." }
    No-Draft $Message
}
function Chord-Edge([int]$Key,[bool]$Down) {
    [OwnedDraftRouteInputs]::Chord($win,$owner.Id,[uint16]$Key,$Down)
    Start-Sleep -Milliseconds 85
}
function Modified-Home($Hero,[int]$Modifier,[int]$Key,[bool]$ReleaseModifierFirst) {
    Tab-HomeAdd $Hero
    $md=$false; $kd=$false
    try {
        Chord-Edge $Modifier $true; $md=$true
        Chord-Edge $Key $true; $kd=$true
        if($ReleaseModifierFirst) { Chord-Edge $Modifier $false; $md=$false }
        Chord-Edge $Key $false; $kd=$false
    } finally {
        if($kd) { Chord-Edge $Key $false }
        if($md) { Chord-Edge $Modifier $false }
    }
    Check-NotActivated "modified chord $Modifier+$Key, released modifier first=$ReleaseModifierFirst"
}
function Same-Focus-Escape($Hero) {
    Tab-HomeAdd $Hero
    $down=$false; $escape=$false
    try {
        Chord-Edge 13 $true; $down=$true
        Chord-Edge 27 $true; $escape=$true
        Chord-Edge 27 $false; $escape=$false
        Wait-Focus $Hero 'real routed Escape retained the already-at-top Home hero focus while Enter is held'
    } finally {
        if($escape){Chord-Edge 27 $false}
        if($down){Chord-Edge 13 $false}
    }
    Check-NotActivated 'ancestor-handled Escape with unchanged Home Add focus retired Enter'
}
function Same-Button-Pointer($Hero,[Drawing.Rectangle]$Client) {
    Tab-HomeAdd $Hero
    $r=$Hero.Current.BoundingRectangle
    $x=[int][Math]::Floor($r.Left+$r.Width/2); $y=[int][Math]::Floor($r.Top+$r.Height/2)
    if(-not $Client.Contains($x,$y) -or -not [WindowsReleaseDesktop]::OwnsLibraryPoint($win,$owner.Id,$x,$y)){
        throw 'Expected a point on the same actual Home button.'
    }
    [WindowsReleaseDesktop]::PointAtLibraryRow($win,$owner.Id,$x,$y)
    $keyDown=$false; $mouseDown=$false
    try {
        Chord-Edge 13 $true; $keyDown=$true
        [OwnedDraftRouteInputs]::LeftEdge($win,$owner.Id,$x,$y,$true); $mouseDown=$true
        Start-Sleep -Milliseconds 130
        Chord-Edge 13 $false; $keyDown=$false
        Check-NotActivated 'same-button native-handled pointer press retired key release while pointer remains down'
    } finally {
        if($keyDown) { Chord-Edge 13 $false }
        if($mouseDown) { [OwnedDraftRouteInputs]::LeftEdge($win,$owner.Id,$x,$y,$false) }
    }
    Draft-Modal
    $null=Exact-SafeHomeModal
    [OwnedDraftRouteInputs]::Escape($win,$owner.Id)
    $null=Wait-NoDialog 'one real pointer release opened once after canceled old keyboard arm'
    No-Draft 'mixed pointer/Enter, no file'
}
function Reactivation-Retires($Hero) {
    Tab-HomeAdd $Hero
    $fixtureWindow=[Windows.Forms.Form]::new()
    $fixtureWindow.Text='Viora proof-owned activation decoy'
    $fixtureWindow.ShowInTaskbar=$false
    $fixtureWindow.Width=280; $fixtureWindow.Height=110
    $keyDown=$false
    try {
        Chord-Edge 13 $true; $keyDown=$true
        $fixtureWindow.Show()
        [Windows.Forms.Application]::DoEvents()
        $other=$fixtureWindow.Handle
        if(-not [WindowsReleaseDesktop]::Owns($other,$PID)){throw 'Proof activation decoy is not owned.'}
        [void][WindowsReleaseDesktop]::SetForegroundWindow($other)
        $null=Wait-Owned $owner 'real foreground leaves Viora for only the fixture window' 5 {
            [WindowsReleaseDesktop]::GetForegroundWindow() -eq $other
        }
        Start-Sleep -Milliseconds 150
        [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
        $null=Wait-Owned $owner 'real native foreground returns to exact owner' 5 {
            [WindowsReleaseDesktop]::OwnsLibraryKeyboard($win,$owner.Id)
        }
        Wait-Focus $Hero 'real reactivation retained the prior Home control before releasing Enter'
    } finally {
        try {
            if($keyDown) {
                if(-not [WindowsReleaseDesktop]::OwnsLibraryKeyboard($win,$owner.Id)) {
                    [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
                }
                Chord-Edge 13 $false
            }
        } finally { $fixtureWindow.Dispose() }
    }
    Check-NotActivated 'real deactivation and reactivation retained focus but not an armed press'
}
function System-Menu-Flow($Hero,[Drawing.Rectangle]$Client) {
    Tab-HomeAdd $Hero
    $alt=$false; $space=$false
    try {
        Chord-Edge 18 $true; $alt=$true
        Chord-Edge 32 $true; $space=$true
        $null=Wait-Owned $owner 'real standard Windows Alt+Space system menu remains reachable' 5 {
            [OwnedDraftRouteInputs]::SystemMenu($win,$owner.Id)
        }
        Write-Output 'HOME_DRAFT_ALT_MENU actual native Alt+Space menu owned by exact Release shell, before either key release.'
        Chord-Edge 18 $false; $alt=$false
        Chord-Edge 32 $false; $space=$false
        if([OwnedDraftRouteInputs]::SystemMenu($win,$owner.Id)) {
            if([WindowsReleaseDesktop]::GetForegroundWindow() -ne $win) {
                [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
                $null=Wait-Owned $owner 'foreground for the exact owned menu' 5 {
                    [WindowsReleaseDesktop]::GetForegroundWindow() -eq $win
                }
            }
            if([OwnedDraftRouteInputs]::SystemMenu($win,$owner.Id)) {
                Chord-Edge 27 $true
                Chord-Edge 27 $false
            }
        }
        $null=Wait-Owned $owner 'native system menu is closed under its original owned window' 5 {
            -not [OwnedDraftRouteInputs]::SystemMenu($win,$owner.Id)
        }
    } finally {
        if($space){Chord-Edge 32 $false}
        if($alt){Chord-Edge 18 $false}
    }
    Check-NotActivated 'actual Alt+Space system menu did not become draft activation'
    # Windows may leave XAML focus unset after closing a native system
    # menu. Reacquire the real shell and click only an inert Home heading,
    # then use ordinary Tab to verify re-entry to the exact Home control.
    [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
    $null=Wait-Owned $owner 'exact shell foreground after system menu closed' 5 {
        [WindowsReleaseDesktop]::GetForegroundWindow() -eq $win
    }
    $welcome=Wait-Owned $owner 'verified inert Home heading for focus recovery' 5 { Peer $text '欢迎使用 Viora' }
    Real-Click $welcome $Client
    $null=Wait-Owned $owner 'exact native shell owns keyboard after inert click' 5 {
        [WindowsReleaseDesktop]::OwnsLibraryKeyboard($win,$owner.Id)
    }
    Tab-HomeAdd $Hero
    Check-NotActivated 'ordinary focus recovery after system menu cause no extra Home action'
    Write-Output 'HOME_DRAFT_ALT_MENU native system menu closed; actual heading click and Tab restored exact Home, no draft route.'
}
function Bare-Space($Hero) {
    Tab-HomeAdd $Hero
    $space=$false
    try {
        Chord-Edge 32 $true; $space=$true
        Check-NotActivated 'holding plain Space before release never opens'
    } finally {
        if($space){Chord-Edge 32 $false}
    }
    Draft-Modal
    $null=Exact-SafeHomeModal
    [OwnedDraftRouteInputs]::Escape($win,$owner.Id)
    $null=Wait-NoDialog 'native plain Space route opens exactly on release'
    No-Draft 'plain Space canceled without save'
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
            if($size.w -eq 1600) { Go-Home $client }
            $hero=Home-Add
            Real-Click $hero $client
            Draft-Modal
            $cancel=Exact-SafeHomeModal
            No-Draft 'one physical Home action with its modal mounted'
            if($size.w -eq 960) { [OwnedDraftRouteInputs]::Escape($win,$owner.Id); $method='Escape' }
            else { Real-Click $cancel $client; $method='pointer Cancel' }
            $libraryAdd=Wait-NoDialog 'one-action Home modal canceled'
            No-Draft $method

            Go-Home $client
            $hero=Home-Add
            Held-HomeEnter $hero
            Draft-Modal
            $null=Exact-SafeHomeModal
            [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
            Start-Sleep -Milliseconds 180
            No-Draft 'fresh Enter from initial harmless selector performs no Save'
            for($i=0;$i -lt 2 -and $null -ne (Peer $button '保存草稿');$i++) {
                [OwnedDraftRouteInputs]::Escape($win,$owner.Id)
                Start-Sleep -Milliseconds 160
            }
            $libraryAdd=Wait-NoDialog 'Home keyboard proves Cancel and one-use activation'
            No-Draft 'Home keyboard release opens once, further Enter on initial harmless control does not save'
            Write-Output ('HOME_DRAFT_SHORTCUT {0}x{1} one physical Home pointer; {2}; actual Tab then held/repeated Enter stays Home until release; harmless initial type; further Enter no write; exact Cancel restoration.' -f $size.w,$size.h,$method)
        }
        Go-Home $client
        $hero=Home-Add
        foreach($ordinaryOrder in @($true,$false)) {
            Modified-Home $hero 17 32 $ordinaryOrder
            Modified-Home $hero 16 13 $ordinaryOrder
        }
        Write-Output 'HOME_DRAFT_MODIFIED actual Ctrl+Space and Shift+Enter each rejected with both modifier release orders.'
        Same-Focus-Escape $hero
        Write-Output 'HOME_DRAFT_SAME_FOCUS_ESC actual handled Escape canceled old Enter without losing Home Add focus.'
        System-Menu-Flow $hero $client
        Reactivation-Retires $hero
        Same-Button-Pointer $hero $client
        Go-Home $client
        Bare-Space (Home-Add)
        Write-Output 'HOME_DRAFT_INPUT_GUARD real Ctrl+Space and Shift+Enter both modifier orders; same-focus Escape; native Alt+Space system menu; true deactivation/reactivation; same-button mixed pointer; bare Space; no files.'
        Go-Home $client
        $hero=Home-Add
        Tab-HomeAdd $hero
        $nav=Wait-Owned $owner 'actual Library nav from Home' 5 { Peer $button '资源库' }
        $pressed=$false
        try {
            [OwnedDraftRouteInputs]::EnterDown($win,$owner.Id,$false)
            $pressed=$true
            Start-Sleep -Milliseconds 100
            Real-Click $nav $client
            $libraryAdd=Library-Add
        } finally {
            if($pressed){[OwnedDraftRouteInputs]::EnterRelease($win,$owner.Id)}
        }
        Start-Sleep -Milliseconds 320
        if($null -ne (Peer $button '保存草稿')) { throw 'A retired Home key release opened a stale modal.' }
        No-Draft 'Home activation retired by other navigation before key release'
        Wait-Focus $libraryAdd 'ordinary Library Add after Home invocation was retired'
        [WindowsReleaseDesktop]::ExactProofTabAfterServerButton($win,$owner.Id)
        $local=Wait-Owned $owner 'ordinary Local Video Picker button' 6 { Peer $button '添加本地视频' }
        Wait-Focus $local 'ordinary Add→Tab existing local picker order'
        [OwnedDraftRouteInputs]::ReverseTab($win,$owner.Id)
        Wait-Focus $libraryAdd 'ordinary Library Add after reverse Tab'
        [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
        Draft-Modal
        $oldType=Wait-Owned $owner 'ordinary Library mode server-type initial target' 6 { Field-Peer $combo '服务器类型' }
        Wait-Focus $oldType 'ordinary Library sibling still focuses type rather than Home Cancel'
        [OwnedDraftRouteInputs]::Escape($win,$owner.Id)
        $null=Wait-NoDialog 'ordinary Library sibling canceled'
        No-Draft 'ordinary sibling did not mutate after Cancel'
        $libraryAdd=Library-Add
        Wait-Focus $libraryAdd 'sibling dialog restores ordinary Add Server'
        [WindowsReleaseDesktop]::ExactProofTabAfterServerButton($win,$owner.Id)
        $local=Wait-Owned $owner 'ordinary existing LocalVideo action' 6 { Peer $button '添加本地视频' }
        Wait-Focus $local 'exact existing local picker action focus'
        $priorWindows=@([WindowsReleaseDesktop]::Windows())
        [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
        $picker=Wait-Owned $owner 'ordinary exact owned File Open Picker' 7 {
            $hits=@([WindowsReleaseDesktop]::Windows() | Where-Object {
                $_ -notin $priorWindows -and [WindowsReleaseDesktop]::PickerTarget($_,$owner.Id,$win) -and
                [WindowsReleaseDesktop]::Title($_) -cin @('Open','Open a file','Select a file')
            })
            if($hits.Count -gt 1) { throw 'Ambiguous owned Library picker.' }
            if($hits.Count -eq 1) { $hits[0] }
        }
        [WindowsReleaseDesktop]::CancelExactProofLibraryPicker($picker,$owner.Id,$win)
        $null=Wait-Owned $owner 'normal picker restores the exact current local button after Library remount' 7 {
            if($picker -notin [WindowsReleaseDesktop]::Windows()) {
                $restored=Peer $button '添加本地视频'
                if($null -ne $restored -and (Focus-Is $restored)) { $restored }
            }
        }
        No-Draft 'normal local picker cancel never touches server drafts'
        Write-Output 'HOME_DRAFT_RETIRE old key release does not reopen after navigation; sibling Library dialog and real owned local picker/Cancel unchanged; zero files.'

        function Type-SyntheticName([Drawing.Rectangle]$Client) {
            $name=Wait-Owned $owner 'actual display name field' 6 { Field-Peer $edit '显示名称' }
            Real-Click $name $Client
            Wait-Focus $name 'actual display-name input focus'
            [OwnedDraftRouteInputs]::TypeSyntheticLabel($win,$owner.Id)
            $null=Wait-Owned $owner 'native typed fixed synthetic label' 5 {
                $actualField=Field-Peer $edit '显示名称'
                $current=$actualField.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
                $current.Current.Value -ceq 'viorademo'
            }
        }
        $draftLabel='viorademo'
        Go-Home $client
        Real-Click (Home-Add) $client
        Draft-Modal
        $cancel=Exact-SafeHomeModal
        Type-SyntheticName $client
        [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
        Start-Sleep -Milliseconds 280
        No-Draft 'ordinary Enter from a valid filled name does not save a Home draft'
        if ($null -eq (Peer $button '保存草稿')) { $defaultBehavior='closed by non-mutating default' }
        else {
            $defaultBehavior='editor retained Enter, explicit Cancel still no write'
            $cancel=Wait-Owned $owner 'exact named Cancel with valid typed name' 5 { Peer $button '取消' }
            Real-Click $cancel $client
        }
        $null=Wait-NoDialog 'filled Home form closes without saving on Enter/Cancel'
        No-Draft 'filled form canceled without any server draft storage'
        Write-Output "HOME_DRAFT_SAFE_DEFAULT valid typed name, Enter no file: $defaultBehavior."

        Go-Home $client
        $hero=Home-Add
        # This explicit standard UIA Invoke is only an accessibility assertion;
        # the product never uses UI Automation or simulates a second click.
        $automationInvoke=$hero.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
        $automationInvoke.Invoke()
        Draft-Modal
        $null=Exact-SafeHomeModal
        No-Draft 'normal accessibility Invoke opens the same Home modal'
        Type-SyntheticName $client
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
        $hero=Home-Add
        Real-Click $hero $client
        Draft-Modal
        $null=Exact-SafeHomeModal
        [OwnedDraftRouteInputs]::Escape($win,$owner.Id)
        $null=Wait-NoDialog 'fresh process opens and cancels the same Home shortcut with an existing stored draft'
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
Write-Output 'VIORA_ORDINARY_RELEASE_HOME_DRAFT_SHORTCUT=passed'
