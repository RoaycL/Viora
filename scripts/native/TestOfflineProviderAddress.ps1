[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
  $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
  $env:GITHUB_REF -cne 'refs/heads/parity/proof-offline-provider-address-62' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
  $env:GITHUB_JOB -cne 'windows-library-proof' -or $env:VIORA_DRAFT_FOCUS_PROOF -notin @('candidate','baseline') -or
  $PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
  [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0){throw 'Disposable hosted desktop only.'}
$nativeSha='8dc721c1d6d9bba032f3c0d2a163232ed9011570'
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
function Set-ExactViewport([IntPtr]$Window,[int]$OwnerPid,[int]$Width,[int]$Height){
    for($i=0;$i -lt 3;$i++){
        [WindowsExactPlayerHeader]::Resize($Window,$OwnerPid,$Width,$Height)
        Start-Sleep -Milliseconds 350
        if([WindowsExactPlayerHeader]::HasClientSize($Window,$OwnerPid,$Width,$Height)){return}
    }
    throw 'Exact 96-DPI client size was not accepted.'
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
function ClickPeer($Peer) {
    $Peer.SetFocus();Wait-ExactFocus $Peer 'owned action'
    [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
}
function Peer($t,[string]$label) {
    Wait-Proof $owner 'owned control' 8 {Native-Peer $uia $t $label $owner.Id}
}
function Field([string]$label) {
    $el=Peer $editType $label
    $val=$null
    if(-not $el.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern,[ref]$val)){throw 'Missing editor value'}
    return ([Windows.Automation.ValuePattern]$val)
}
function OwnedBytes {
    $roots=@((Join-Path $control 'winui-profile\Local'),([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)))
    $files=@($roots|ForEach-Object {Join-Path $_ 'Viora.Native.Windows\ServerDrafts\drafts-v1.bin'}|Where-Object {Test-Path -LiteralPath $_ -PathType Leaf}|Sort-Object -Unique)
    if($files.Count -ne 1){throw 'Expected a single owned in-app draft store'}
    $f=Get-Item -LiteralPath $files[0]
    if($f.Length -gt 8192 -or $f.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Unexpected test file'}
    for($d=$f.Directory;$null -ne $d;$d=$d.Parent){if($d.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Unexpected reparse point'}}
    [Convert]::ToBase64String([IO.File]::ReadAllBytes($f.FullName))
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
            Native-Peer $uia $text '草稿仅保存在本机，不连接服务器。' $owner.Id
        }
        $zero=Wait-Proof $owner 'verified empty ordinary Library' 8 {Native-Peer $uia $text '还没有媒体服务器' $owner.Id}
        $add=Wait-Proof $owner 'initial enabled Add button' 8 {$a=Native-Peer $uia $button '添加服务器' $owner.Id;if($a -and $a.Current.IsEnabled){$a}}
        Wait-ExactFocus $add 'empty Library still starts on Add'
        # Use the real offline editor for every row, not a mock provider or an open network connection.
        $editType=[Windows.Automation.ControlType]::Edit
        $head='HTTPS 服务器地址（可选）'
        foreach($s in @(@{w=960;h=540},@{w=1600;h=900})){
            Set-ExactViewport $win $owner.Id $s.w $s.h
            $label='Owned '+$s.w
            $row='编辑服务器草稿：'+$label+'  ·  Emby  ·  未连接'
            ClickPeer (Peer $button '添加服务器')
            (Field '显示名称').SetValue($label)
            ClickPeer (Peer $button '保存草稿')
            $entry=Peer $button $row
            $before=OwnedBytes
            ClickPeer $entry
            (Field $head).SetValue('https://user@example.invalid')
            ClickPeer (Peer $button '保存草稿')
            $null=Peer $text '请输入 HTTPS 地址（域名或 IPv4，可含端口与路径），不带账号、查询参数或片段。'
            if((OwnedBytes) -cne $before){throw 'Invalid address changed saved records'}
            (Field $head).SetValue('HTTPS://MEDIA.EXAMPLE.INVALID:443/my-proxy/')
            ClickPeer (Peer $button '保存草稿')
            $entry=Peer $button $row
            $after=OwnedBytes
            if($after -ceq $before){throw 'No new endpoint committed'}
            ClickPeer $entry
            $a=Field $head
            if($a.Current.Value -cne 'https://media.example.invalid/my-proxy'){throw 'Did not reload canonical endpoint'}
            $a.SetValue('https://not-saved.example.invalid')
            ClickPeer (Peer $button '取消')
            $entry=Peer $button $row
            Wait-ExactFocus $entry 'cancel restored focus'
            if((OwnedBytes) -cne $after){throw 'Cancel changed saved bytes'}
            Write-Host ("DRAFT_ENDPOINT_PASS {0} {1}x{2}" -f $env:VIORA_DRAFT_FOCUS_PROOF,$s.w,$s.h)
        }
        if(-not [WindowsReleaseDesktop]::Close($win,$owner.Id) -or -not $owner.WaitForExit(6000)){throw 'Owned shell did not close normally.'}
    }finally{$native.Dispose()}
}finally{$desktop.Dispose()}
Write-Output 'viora_ordinary_endpoint_proof=passed'