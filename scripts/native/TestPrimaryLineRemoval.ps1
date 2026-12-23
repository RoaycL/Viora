[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
  $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
  $env:GITHUB_REF -cne 'refs/heads/proof/dec23-primary-line-removal' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
  $env:GITHUB_JOB -cne 'windows-library-proof' -or $env:VIORA_DRAFT_FOCUS_PROOF -notin @('candidate','baseline') -or
  $PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
  [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0){throw 'Disposable hosted desktop only.'}
$nativeSha='878e6ccde4a9569cc20bd3aa6e394a38683dd1bc'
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
    Write-Host ('TIMEOUT '+$Label)
    if($null -ne (Get-Variable uia -ErrorAction SilentlyContinue)){
        $chain=@($uia.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition) | Where-Object {$_.Current.ProcessId -eq $Owner.Id -and -not $_.Current.IsOffscreen} | Select-Object -First 48 | ForEach-Object {$_.Current.ControlType.ProgrammaticName+':'+$_.Current.Name+'#'+$_.Current.AutomationId})
        Write-Host ('Visible owned controls: '+($chain -join ' / '))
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
function Peer($t,[string]$wantedName) {
    # Wait-Proof has a dynamically scoped $Label diagnostic; never use that as the UIA peer name.
    Wait-Proof $owner ('visible enabled '+$wantedName) 10 {
        $x=Native-Peer $uia $t $wantedName $owner.Id
        if($x -and $x.Current.IsEnabled){$x}
    }
}
function ById([string]$id) {
    Wait-Proof $owner ('AutomationId '+$id) 10 {
        $c=[Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$id),
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$owner.Id)))
        $peers=@($uia.FindAll([Windows.Automation.TreeScope]::Descendants,$c) | Where-Object {$_.Current.IsEnabled -and -not $_.Current.IsOffscreen})
        if($peers.Count -gt 1){throw "Duplicate owned ID $id"}
        if($peers.Count -eq 1){$peers[0]}
    }
}
function InvokeOwned($x) {
    if($x.Current.ProcessId -ne $owner.Id -or -not $x.Current.IsEnabled -or $x.Current.IsOffscreen){throw 'Action not owned, enabled and visible'}
    $pat=$x.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
    ([Windows.Automation.InvokePattern]$pat).Invoke()
}
function ValueOf([string]$id) {
    $x=ById $id
    [Windows.Automation.ValuePattern]$x.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
}
function IndexFile {
    $roots=@((Join-Path $control 'winui-profile\Local'),([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)))
    $fs=@($roots|ForEach-Object {Join-Path $_ 'Viora.Native.Windows\ServerDrafts\drafts-v1.bin'}|Where-Object {Test-Path -LiteralPath $_ -PathType Leaf}|Sort-Object -Unique)
    if($fs.Count -ne 1){throw 'Expected single owned VPD1 file'}
    $f=Get-Item -LiteralPath $fs[0]
    if($f.Length -gt 8192 -or $f.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Unexpected index'}
    for($d=$f.Directory;$null -ne $d;$d=$d.Parent){if($d.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Unexpected reparse point'}}
    return $f
}
function Bytes([string]$f){[Convert]::ToBase64String([IO.File]::ReadAllBytes($f))}
$w=[int]$env:VIORA_PROOF_WIDTH
if($w -notin @(960,1600)){throw 'Invalid viewport'}
$h=if($w -eq 960){540}else{900}
$label='Owned '+$w
$row='编辑服务器草稿：'+$label+'  ·  Emby  ·  未连接'
$button=[Windows.Automation.ControlType]::Button
$text=[Windows.Automation.ControlType]::Text
function OpenLine {
    $entry=Peer $button $row
    ClickPeer $entry
    InvokeOwned (ById 'DraftPrimaryLineOpen')
    $null=ById 'DraftLineAddress'
}
$desktop=[WindowsExactPlayerHeader+CaptureDesktop]::new()
try {
    for($launch=1;$launch -le 2;$launch++){
        $native=[WindowsReleaseDesktop+Launch]::new((Join-Path $nativeBuild 'Viora.Native.Windows.exe'),$nativeBuild,(Join-Path $control 'winui-profile'))
        try{
            $owner=$native.Process
            $script:activeProofProcess=$owner
            $win=Find-Window $owner 'Viora · 原生预览'
            [void][WindowsReleaseDesktop]::ShowWindow($win,9)
            [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
            Set-ExactViewport $win $owner.Id $w $h
            $uia=[Windows.Automation.AutomationElement]::FromHandle($win)
            InvokeOwned (Peer $button '资源库')
            if($launch -eq 1){
                $null=Peer $text '还没有媒体服务器'
                ClickPeer (Peer $button '添加服务器')
                (ValueOf 'DraftDisplayName').SetValue($label)
                InvokeOwned (Peer $button '保存草稿')
                $null=Peer $button $row
                $index=(IndexFile).FullName
                $before=Bytes $index
                if([Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($index),0,4) -cne 'VPD1'){throw 'Not unmodified legacy format'}
                OpenLine
                (ValueOf 'DraftLineName').SetValue('客厅')
                (ValueOf 'DraftLineAddress').SetValue('media.example.invalid:8096')
                InvokeOwned (Peer $button '保存线路')
                $null=Peer $text '地址无效。HTTP 请输入内网 IPv4 或 localhost；域名可使用 HTTPS。请勿含账号、查询参数或片段。'
                if((Bytes $index) -cne $before -or @(Get-ChildItem (Split-Path $index) -Filter '*.line').Count -ne 0){throw 'Invalid input modified profile'}
                (ValueOf 'DraftLineAddress').SetValue('127.0.0.1:8096')
                InvokeOwned (Peer $button '保存线路')
                $null=Peer $text '主线路已保存。尚未连接服务器。'
                OpenLine
                if((ValueOf 'DraftLineAddress').Current.Value -cne '127.0.0.1:8096' -or (ValueOf 'DraftLineName').Current.Value -cne '客厅'){throw 'Wrong LAN endpoint after reopening'}
                (ValueOf 'DraftLineAddress').SetValue('HTTPS://MEDIA.EXAMPLE.INVALID:443/proxy/')
                InvokeOwned (Peer $button '保存线路')
                $null=Peer $text '主线路已保存。尚未连接服务器。'
                $files=@(Get-ChildItem (Split-Path $index) -Filter '*.line')
                if($files.Count -ne 1 -or (Bytes $index) -cne $before){throw 'Expected exactly one line and untouched old index'}
                $line=$files[0].FullName
                $indexBytes=[IO.File]::ReadAllBytes($index)
                if($indexBytes.Length -lt 25 -or $indexBytes[4] -ne 1){throw 'Expected exactly one synthetic draft'}
                $expectedId=([guid]::new([byte[]]($indexBytes[5..20]))).ToString('N')
                $expectedLine='VPL1 '+$expectedId+' 1'+[char]10+'客厅'+[char]10+'https://media.example.invalid/proxy'
                # Status is shared by two saves. Require actual canonical durable bytes.
                $null=Wait-Proof $owner 'durable HTTPS line for the actual draft GUID' 8 {
                    [IO.File]::ReadAllText($line,[Text.UTF8Encoding]::new($false,$true)) -ceq $expectedLine
                }
                $saved=Bytes $line
                if((Bytes $index) -cne $before){throw 'Saving the confirmed HTTPS line modified VPD1'}
            }else{
                OpenLine
                if((ValueOf 'DraftLineAddress').Current.Value -cne 'media.example.invalid/proxy' -or
                   (ValueOf 'DraftLineName').Current.Value -cne '客厅'){throw 'Wrong canonical line after process restart'}
                $toggle=ById 'DraftLineHttps'
                if(([Windows.Automation.TogglePattern]$toggle.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)).Current.ToggleState -ne [Windows.Automation.ToggleState]::On){throw 'Reopened HTTP/HTTPS switch mismatch'}
                $beforeCancelLine=Bytes $line
                $beforeCancelIndex=Bytes $index
                if($beforeCancelLine -cne $saved){throw 'Committed HTTPS bytes changed on restart before cancel'}
                if($beforeCancelIndex -cne $before){throw 'VPD1 changed on restart before cancel'}
                (ValueOf 'DraftLineName').SetValue('不保存')
                InvokeOwned (Peer $button '取消')
                $entry=Peer $button $row
                Wait-ExactFocus $entry 'cancel restores original row'
                if((Bytes $line) -cne $beforeCancelLine){throw 'Cancel changed canonical HTTPS sidecar'}
                if((Bytes $index) -cne $beforeCancelIndex){throw 'Cancel changed VPD1 index'}
                OpenLine
                InvokeOwned (Peer $button '清除线路')
                $null=Peer $text '主线路已清除。尚未连接服务器。'
                if((Test-Path $line) -or (Bytes $index) -cne $before){throw 'Clear failed or changed old drafts'}
                # Reconfigure the existing row, then one explicit confirmation removes
                # it and only its named route. Cancel before confirming must change neither.
                OpenLine
                (ValueOf 'DraftLineName').SetValue('客厅')
                (ValueOf 'DraftLineAddress').SetValue('https://media.example.invalid/proxy')
                InvokeOwned (Peer $button '保存线路')
                $null=Wait-Proof $owner 'same restored canonical sidecar' 8 {
                    (Test-Path -LiteralPath $line) -and (Bytes $line) -ceq $beforeCancelLine
                }
                $entry=Peer $button $row
                ClickPeer $entry
                InvokeOwned (Peer $button '删除草稿…')
                $confirmText='将删除本机草稿「'+$label+'」及其主线路「客厅」。不会改动服务器或其他设备。'
                $null=Peer $text $confirmText
                InvokeOwned (Peer $button '取消')
                $entry=Peer $button $row
                Wait-ExactFocus $entry 'cancel deletion returns original row'
                if((Bytes $line) -cne $beforeCancelLine -or (Bytes $index) -cne $before){throw 'Cancelling delete changed saved files'}
                ClickPeer $entry
                InvokeOwned (Peer $button '删除草稿…')
                $null=Peer $text $confirmText
                InvokeOwned (Peer $button '删除')
                $null=Peer $text '草稿已删除。'
                $empty=[IO.File]::ReadAllBytes($index)
                if((Test-Path -LiteralPath $line) -or $empty.Length -ne 5 -or $empty[4] -ne 0){throw 'Confirmed normal removal not complete'}
                # A second owned draft with its own GUID: simulate a real Windows
                # delete-sharing denial. The committed index and retained sidecar
                # must be reported separately, then retry just that one file.
                $label='Denied '+$w
                $row='编辑服务器草稿：'+$label+'  ·  Emby  ·  未连接'
                ClickPeer (Peer $button '添加服务器')
                (ValueOf 'DraftDisplayName').SetValue($label)
                InvokeOwned (Peer $button '保存草稿')
                $null=Peer $button $row
                OpenLine
                (ValueOf 'DraftLineName').SetValue('局域网')
                (ValueOf 'DraftLineAddress').SetValue('127.0.0.1:8096')
                InvokeOwned (Peer $button '保存线路')
                $null=Peer $text '主线路已保存。尚未连接服务器。'
                $rows=[IO.File]::ReadAllBytes($index)
                if($rows.Length -lt 25 -or $rows[4] -ne 1){throw 'Expected single new draft'}
                $newId=([guid]::new([byte[]]($rows[5..20]))).ToString('N')
                if($newId -ceq $expectedId){throw 'Fresh row reused deleted identity'}
                $retained=$index+'.'+$newId+'.line'
                $value='VPL1 '+$newId+' 1'+[char]10+'局域网'+[char]10+'http://127.0.0.1:8096'
                $null=Wait-Proof $owner 'committed second local route' 8 {
                    (Test-Path -LiteralPath $retained) -and [IO.File]::ReadAllText($retained,[Text.UTF8Encoding]::new($false,$true)) -ceq $value
                }
                $held=[IO.File]::Open($retained,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
                try{
                    ClickPeer (Peer $button $row)
                    InvokeOwned (Peer $button '删除草稿…')
                    $confirmText='将删除本机草稿「'+$label+'」及其主线路「局域网」。不会改动服务器或其他设备。'
                    $null=Peer $text $confirmText
                    InvokeOwned (Peer $button '删除')
                    $retryPeer=Peer $button '重试清除'
                    $empty=[IO.File]::ReadAllBytes($index)
                    if(-not (Test-Path -LiteralPath $retained) -or $empty.Length -ne 5 -or $empty[4] -ne 0){throw 'Partial removal did not preserve the exact blocked route after index commit'}
                }finally{$held.Dispose()}
                InvokeOwned $retryPeer
                $null=Peer $text '草稿已删除，主线路已清除。'
                if((Test-Path -LiteralPath $retained) -or (Bytes $index) -cne [Convert]::ToBase64String($empty)){throw 'Scoped retry failed'}

            }
            if(-not [WindowsReleaseDesktop]::Close($win,$owner.Id) -or -not $owner.WaitForExit(6000)){throw 'Owned shell did not close'}
        }finally{$native.Dispose()}
    }
}finally{$desktop.Dispose()}
Write-Output ("DRAFT_PRIMARY_PASS {0}x{1}" -f $w,$h)
