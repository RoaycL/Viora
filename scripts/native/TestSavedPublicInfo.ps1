[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
  $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
  $env:GITHUB_REF -cne 'refs/heads/proof/dec23-saved-public-info' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
  $env:GITHUB_JOB -cne 'windows-library-proof' -or $env:VIORA_DRAFT_FOCUS_PROOF -notin @('candidate','baseline') -or
  $PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
  [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0){throw 'Disposable hosted desktop only.'}
$base=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$nativeCheckout=(Resolve-Path -LiteralPath (Join-Path $base 'winui-candidate')).Path
$nativeSha=if($env:VIORA_DRAFT_FOCUS_PROOF -ceq 'baseline'){'1677769e46920091b5f6d299b09ccd89f2696fbc'}else{'773a52e9afc46734986ffc24e617f9b73d29428c'}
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
$button=[Windows.Automation.ControlType]::Button
$text=[Windows.Automation.ControlType]::Text
$name='合成媒体库'
$row='编辑服务器草稿：'+$name+'  ·  Emby  ·  未连接'
function OpenLine {
    ClickPeer (Peer $button $row)
    InvokeOwned (ById 'DraftPrimaryLineOpen')
    $null=ById 'DraftLineAddress'
}

# Only the disposable profile's exact selected, already verified GUID/provider VPL1.
function Write-VerifiedLine([string]$from,[string]$to) {
    $lock=[IO.File]::Open(($index+'.lock'),[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    try {
        if((Bytes $index) -cne $before -or (Bytes $line) -cne $from){throw 'Concurrent fixture mutation'}
        $tmp=$line+'.swap.tmp';$bak=$line+'.swap.prev'
        if((Test-Path -LiteralPath $tmp) -or (Test-Path -LiteralPath $bak)){throw 'Expected fresh swap paths'}
        [IO.File]::WriteAllBytes($tmp,[Convert]::FromBase64String($to));[IO.File]::Replace($tmp,$line,$bak)
        if((Bytes $bak) -cne $from -or (Bytes $line) -cne $to){throw 'Wrong persisted swap bytes'}
        [IO.File]::Delete($bak)
    }finally{$lock.Dispose()}
}
function Assert-ProbeState([bool]$enabled) {
    $null=Wait-Proof $owner 'exact stale button enabled state' 4 {
        $b=Native-Peer $uia $button '检测已保存线路' $owner.Id
        $null -ne $b -and $b.Current.IsEnabled -eq $enabled
    }
}

function CheckStatus([string]$scenario,[string]$expectedStatus,[int]$expectedRequests) {
    $wire.Mode=$scenario
    InvokeOwned (ById 'DraftLineProbe')
    $status=Peer $text $expectedStatus
    if($status.Current.BoundingRectangle.IsEmpty -or $status.Current.IsOffscreen){throw 'Probe result not visible in owned window'}
    if($wire.Requests -ne $expectedRequests -or $wire.Redirects -ne 0 -or $wire.Unexpected -ne 0){throw 'Unexpected requests or headers'}
    $null=ById 'DraftLineProbe'
    Write-Host ('ANONYMOUS_STATUS '+$scenario+' '+$expectedStatus)
}
Add-Type -Path (Join-Path $nativeCheckout 'native\windows\tests\OwnedPublicInfoWire.cs') -ReferencedAssemblies @('System.dll','System.Core.dll')
$wire=[OwnedPublicInfoWire]::new()
$wireB=[OwnedPublicInfoWire]::new()
$addr='127.0.0.1:'+$wire.Port+'/demo'
$desktop=[WindowsExactPlayerHeader+CaptureDesktop]::new()
try{
    for($phase=1;$phase -le 2;$phase++){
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
            if($phase -eq 1){
                $null=Peer $text '还没有媒体服务器'
                ClickPeer (Peer $button '添加服务器');(ValueOf 'DraftDisplayName').SetValue('other')
                InvokeOwned (Peer $button '保存草稿');$null=Peer $button '编辑服务器草稿：other  ·  Emby  ·  未连接'
                ClickPeer (Peer $button '添加服务器')
                (ValueOf 'DraftDisplayName').SetValue($name)
                InvokeOwned (Peer $button '保存草稿')
                OpenLine
                (ValueOf 'DraftLineName').SetValue('本机模拟')
                (ValueOf 'DraftLineAddress').SetValue($addr)
                InvokeOwned (Peer $button '保存线路')
                $null=Peer $text '主线路已保存。尚未连接服务器。'
                $index=(IndexFile).FullName
                $rows=[IO.File]::ReadAllBytes($index)
                if($rows[4] -ne 2 -or $rows.Length -lt 48 -or [BitConverter]::ToUInt16($rows,22) -ne 5 -or [Text.Encoding]::UTF8.GetString($rows,24,5) -cne 'other'){throw 'Expected exact two-row owned index'}
                if([Text.Encoding]::UTF8.GetString($rows,48,[BitConverter]::ToUInt16($rows,46)) -cne $name){throw 'Named source was not second'}
                $id=([guid]::new([byte[]]($rows[29..44]))).ToString('N')
                $line=$index+'.'+$id+'.line'
                $canonical='VPL1 '+$id+' 1'+[char]10+'本机模拟'+[char]10+'http://'+$addr
                $null=Wait-Proof $owner 'durable exact mock line' 8 {
                    (Test-Path -LiteralPath $line) -and [IO.File]::ReadAllText($line,[Text.UTF8Encoding]::new($false,$true)) -ceq $canonical
                }
                $before=Bytes $index;$lineBefore=Bytes $line
                if($wire.Requests -ne 0){throw 'Saving must not probe automatically'}
            }else{
                OpenLine
                if((ValueOf 'DraftLineAddress').Current.Value -cne $addr -or $wire.Requests -ne 0){throw 'Reopen did not preserve line or connected automatically'}
                CheckStatus 'ok' '已识别 Emby 服务。尚未登录。' 1
                CheckStatus 'denied' '服务器拒绝匿名检测。尚未登录。' 2
                CheckStatus 'bad' '服务器响应无法识别。尚未登录。' 3
                CheckStatus 'redirect' '服务器要求重定向，未跟随。请核对线路地址。' 4
                CheckStatus 'unavailable' '线路当前无法访问。尚未登录。' 5
                $wire.Mode='slow'
                InvokeOwned (ById 'DraftLineProbe')
                $null=Wait-Proof $owner 'actual owned request is pending' 4 {$wire.Requests -eq 6}
                (ValueOf 'DraftLineName').SetValue('不保存')
                $null=Wait-Proof $owner 'unsaved edit makes probe unavailable' 4 {
                    $b=Native-Peer $uia $button '检测已保存线路' $owner.Id
                    $null -ne $b -and -not $b.Current.IsEnabled
                }
                InvokeOwned (Peer $button '取消')
                $entry=Peer $button $row
                Wait-ExactFocus $entry 'return to original disconnected row'
                OpenLine
                if((ValueOf 'DraftLineName').Current.Value -cne '本机模拟'){throw 'Probe persisted a cancelled edit'}
                CheckStatus 'ok' '已识别 Emby 服务。尚未登录。' 7
                InvokeOwned (Peer $button '取消')
                $entry=Peer $button $row
                Wait-ExactFocus $entry 'return after anonymous checks'
                if((Bytes $index) -cne $before -or (Bytes $line) -cne $lineBefore){throw 'Anonymous checks must not modify stored drafts or mark connected'}
                # Retryable read error: the disposable writer lock is held, no socket should open.
                OpenLine
                $gate=[IO.File]::Open(($index+'.lock'),[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
                try{
                    InvokeOwned (ById 'DraftLineProbe')
                    $null=Peer $text '无法核对已保存的线路，未采用检测结果。'
                    Assert-ProbeState $true
                    if($wire.Requests -ne 7){throw 'Locked line unexpectedly probed'}
                }finally{$gate.Dispose()}
                CheckStatus 'unavailable' '线路当前无法访问。尚未登录。' 8
                CheckStatus 'ok' '已识别 Emby 服务。尚未登录。' 9
                $candidate=$env:VIORA_DRAFT_FOCUS_PROOF -ceq 'candidate'
                $strict=[Text.UTF8Encoding]::new($false,$true)
                $altRaw='VPL1 '+$id+' 1'+[char]10+'明确修改的第二条'+[char]10+'http://127.0.0.1:'+$wireB.Port+'/demo'
                $alt=[Convert]::ToBase64String($strict.GetBytes($altRaw))
                Write-VerifiedLine $lineBefore $alt
                InvokeOwned (ById 'DraftLineProbe')
                $null=Peer $text '线路已更改，请取消并重新打开。未检测。'
                Assert-ProbeState (!$candidate)
                if($wire.Requests -ne 9 -or $wireB.Requests -ne 0){throw 'Pre-dispatch mismatch opened a socket'}
                Write-VerifiedLine $alt $lineBefore
                # Resync actual text and toggle events; a latched snapshot must remain unusable.
                (ValueOf 'DraftLineName').SetValue('暂时更改')
                (ValueOf 'DraftLineName').SetValue('本机模拟')
                Assert-ProbeState (!$candidate)
                $expected=9
                if(!$candidate){
                    $expected++;CheckStatus 'ok' '已识别 Emby 服务。尚未登录。' $expected
                }else{
                    $null=Peer $text '线路已更改，请取消并重新打开。未检测。'
                }
                InvokeOwned (Peer $button '取消')
                $entry=Peer $button $row;Wait-ExactFocus $entry 'precheck close restores exact edited row'
                if($wire.Requests -ne $expected -or $wireB.Requests -ne 0){throw 'Restored bytes unexpectedly rearmed old editor'}
                OpenLine
                $expected++;CheckStatus 'ok' '已识别 Emby 服务。尚未登录。' $expected
                # Change while the request is in flight, without changing the open form.
                $wire.Mode='slow'
                InvokeOwned (ById 'DraftLineProbe')
                $expected++
                $null=Wait-Proof $owner 'original synthetic endpoint received manual request' 4 {$wire.Requests -eq $expected}
                Write-VerifiedLine $lineBefore $alt
                $post=if($candidate){'线路已更改，已丢弃检测结果。请取消并重新打开。'}else{'线路已更改，已丢弃检测结果。'}
                $null=Peer $text $post
                Assert-ProbeState (!$candidate)
                Write-VerifiedLine $alt $lineBefore
                (ValueOf 'DraftLineName').SetValue('编辑后撤回')
                (ValueOf 'DraftLineName').SetValue('本机模拟')
                Assert-ProbeState (!$candidate)
                if(!$candidate){$expected++;CheckStatus 'ok' '已识别 Emby 服务。尚未登录。' $expected}
                InvokeOwned (Peer $button '取消')
                $entry=Peer $button $row;Wait-ExactFocus $entry 'postcheck close restores exact edited row'
                if($wire.Requests -ne $expected -or $wireB.Requests -ne 0){throw 'Unexpected late, automatic, or alternate endpoint request'}
                OpenLine
                $expected++;CheckStatus 'ok' '已识别 Emby 服务。尚未登录。' $expected
                InvokeOwned (Peer $button '取消')
                $entry=Peer $button $row;Wait-ExactFocus $entry 'fresh reopened source restores focus'
                if((Bytes $index) -cne $before -or (Bytes $line) -cne $lineBefore -or $wireB.Requests -ne 0 -or $wireB.Unexpected -ne 0){throw 'Unrequested fixture write or alternate connection'}
                Write-Host ('STALE_PROBE_AB_PASS '+$env:VIORA_DRAFT_FOCUS_PROOF+' '+$w+' calls='+$expected+' alternate=0 source=restored lockAnd503=retryable')

            }
            if(-not [WindowsReleaseDesktop]::Close($win,$owner.Id) -or -not $owner.WaitForExit(6000)){throw 'Owned shell did not close'}
        }finally{$native.Dispose()}
    }
}finally{$desktop.Dispose();$wire.Dispose();$wireB.Dispose()}
Write-Output ("DRAFT_PROBE_PASS {0}x{1}" -f $w,$h)
