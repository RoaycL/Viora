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
$nativeSha='42883c95aa2e9fe044734b23495ca00f570d5d39'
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
$button=[Windows.Automation.ControlType]::Button
$text=[Windows.Automation.ControlType]::Text
$name='合成媒体库'
$row='编辑服务器草稿：'+$name+'  ·  Emby  ·  未连接'
function OpenLine {
    ClickPeer (Peer $button $row)
    InvokeOwned (ById 'DraftPrimaryLineOpen')
    $null=ById 'DraftLineAddress'
}
function OpenAccount {
    ClickPeer (Peer $button $row)
    InvokeOwned (ById 'DraftAccountOpen')
}
function MaskSample {
    $p=ById 'ServerLoginPassword'
    if(-not $p.Current.IsPassword){throw 'Expected a password-protected field'}
    $r=$p.Current.BoundingRectangle
    $client=[WindowsExactPlayerHeader]::ClientOnScreen($win,$owner.Id,$w,$h)
    $img=[WindowsExactPlayerHeader]::Capture($win,$owner.Id,$w,$h)
    try {
        $x=[int]($r.Left-$client.Left+14);$y=[int]($r.Bottom-$client.Top-28)
        $a=New-Object 'System.Collections.Generic.List[int]'
        for($yy=$y;$yy -lt $y+23;$yy++){for($xx=$x;$xx -lt $x+62;$xx++){$a.Add($img.GetPixel($xx,$yy).R)}}
        return ,($a.ToArray())
    }finally{$img.Dispose()}
}
function CountMaskPixelDifference($a,$b){$n=0;for($i=0;$i -lt $a.Length;$i++){if([Math]::Abs($a[$i]-$b[$i]) -gt 40){$n++}};return $n}
function TypeOwnedMask {
    $pw=ById 'ServerLoginPassword';if(-not $pw.Current.IsPassword){throw 'Expected masked control'}
    $pw.SetFocus();Wait-ExactFocus $pw 'owned password field'
    for($i=0;$i -lt 6;$i++){[WindowsReleaseDesktop]::Key($win,$owner.Id,0x38)}
    $edit=ById 'ServerLoginUser';$edit.SetFocus();Wait-ExactFocus $edit 'username after masked typing'
}
$wireDir=Join-Path $env:RUNNER_TEMP 'viora-login-ui-wire'
if(Test-Path -LiteralPath $wireDir){throw 'Expected new TLS fixture root'}
[void](New-Item -ItemType Directory -Path $wireDir)
[IO.File]::WriteAllText((Join-Path $wireDir 'mode'),'tls')
$dot=(Get-Command dotnet -CommandType Application|Select-Object -First 1).Source
$wireSource=Join-Path $PSScriptRoot 'OwnedSignInTls.cs'
$wire=Start-Process -PassThru -NoNewWindow -FilePath $dot -ArgumentList @('run','-c','Release','--file',('"'+$wireSource+'"'),'--',('"'+$wireDir+'"'))
$desktop=[WindowsExactPlayerHeader+CaptureDesktop]::new()
try {
    $portFile=Join-Path $wireDir 'port'
    $null=Wait-Proof $wire 'owned TLS listener ready' 55 { Test-Path -LiteralPath $portFile }
    $port=[int][IO.File]::ReadAllText($portFile);$addr='127.0.0.1:'+$port+'/demo'
    for($phase=1;$phase -le 2;$phase++){
        $native=[WindowsReleaseDesktop+Launch]::new((Join-Path $nativeBuild 'Viora.Native.Windows.exe'),$nativeBuild,(Join-Path $control 'winui-profile'))
        try{
            $owner=$native.Process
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
                ClickPeer (Peer $button '添加服务器');(ValueOf 'DraftDisplayName').SetValue($name)
                InvokeOwned (Peer $button '保存草稿')
                OpenLine;(ValueOf 'DraftLineName').SetValue('本机模拟');(ValueOf 'DraftLineAddress').SetValue($addr)
                InvokeOwned (Peer $button '保存线路');$null=Peer $text '主线路已保存。尚未连接服务器。'
                OpenAccount
                $null=Peer $text '请先配置并保存 HTTPS 主线路再登录。HTTP 线路仅支持匿名检测，不会发送账号或密码。'
                if(Test-Path -LiteralPath (Join-Path $wireDir 'request-1')){throw 'HTTP source contacted fixture'}
                OpenLine;(ValueOf 'DraftLineAddress').SetValue('https://'+$addr)
                InvokeOwned (Peer $button '保存线路');$null=Peer $text '主线路已保存。尚未连接服务器。'
                $index=(IndexFile).FullName;$rows=[IO.File]::ReadAllBytes($index)
                if($rows[4] -ne 2 -or $rows.Length -lt 48 -or [BitConverter]::ToUInt16($rows,22) -ne 5 -or [Text.Encoding]::UTF8.GetString($rows,24,5) -cne 'other'){throw 'Expected exact two-row owned index'}
                if([Text.Encoding]::UTF8.GetString($rows,48,[BitConverter]::ToUInt16($rows,46)) -cne $name){throw 'Selected row is not second'}
                $id=([guid]::new([byte[]]($rows[29..44]))).ToString('N');$line=$index+'.'+$id+'.line'
                $null=Wait-Proof $owner 'correct persisted HTTPS source' 8 { [IO.File]::ReadAllText($line).EndsWith('https://'+$addr) }
                $before=Bytes $index;$lineBefore=Bytes $line
                OpenAccount
                $u=ById 'ServerLoginUser';$pw=ById 'ServerLoginPassword'
                Wait-ExactFocus $u 'username initially focused'
                if(-not $pw.Current.IsPassword -or $u.Current.BoundingRectangle.Right -gt $pw.Current.BoundingRectangle.Left -or
                    [Math]::Abs($u.Current.BoundingRectangle.Top-$pw.Current.BoundingRectangle.Top) -gt 2){throw 'Expected side-by-side labeled credentials'}
                $blank=MaskSample
                (ValueOf 'ServerLoginUser').SetValue('owned-demo-user')
                TypeOwnedMask;Start-Sleep -Milliseconds 350
                $typed=MaskSample;$d=CountMaskPixelDifference $blank $typed
                if($d -lt 20){throw ('Masked input did not render: '+$d)}
                InvokeOwned (Peer $button '连接并登录')
                $null=Peer $text 'HTTPS 安全连接失败。请检查证书和地址，未登录。'
                $null=Wait-Proof $owner 'default TLS reached owned untrusted leaf' 5 {Test-Path -LiteralPath (Join-Path $wireDir 'request-1')}
                $u=ById 'ServerLoginUser';$u.SetFocus();Wait-ExactFocus $u 'restore same focus for mask comparison'
                Start-Sleep -Milliseconds 350;$cleared=MaskSample;$clearDelta=CountMaskPixelDifference $blank $cleared
                if($clearDelta -gt [Math]::Max(12,$d*0.30)){throw ('Password field not visually cleared: '+$d+' / '+$clearDelta)}
                [IO.File]::WriteAllText((Join-Path $wireDir 'mode'),'wait')
                TypeOwnedMask
                InvokeOwned (Peer $button '连接并登录')
                $null=Wait-Proof $owner 'second attempt waiting at owned socket' 4 {Test-Path -LiteralPath (Join-Path $wireDir 'request-2')}
                InvokeOwned (Peer $button '取消')
                $entry=Peer $button $row;Wait-ExactFocus $entry 'cancel returns to disconnected row'
                InvokeOwned (Peer $button '设置');InvokeOwned (Peer $button '资源库')
                OpenAccount
                if((ValueOf 'ServerLoginUser').Current.Value -ne ''){throw 'Reopen retained username'}
                $u=ById 'ServerLoginUser';$u.SetFocus();Wait-ExactFocus $u 'reopened empty form'
                if((CountMaskPixelDifference $blank (MaskSample)) -gt [Math]::Max(12,$d*0.30)){throw 'Reopen retained password'}
                InvokeOwned (Peer $button '取消')
                $entry=Peer $button $row;Wait-ExactFocus $entry 'exact disconnected row'
                if($null -ne (Native-Peer $uia $button '查看媒体库' $owner.Id)){throw 'Unsuccessful authentication exposed authenticated browse'}
                if((Bytes $index) -cne $before -or (Bytes $line) -cne $lineBefore){throw 'Sign-in changed index/line'}
                # Change only the selected synthetic line after the password form captured A.
                # Use the existing per-index writer lock, explicit A bytes and same GUID/provider.
                OpenAccount
                $source=ById 'ServerLoginSource'
                if(-not $source.Current.Name.EndsWith(('https://'+$addr),[StringComparison]::Ordinal)){throw 'Opened line identity not A'}
                (ValueOf 'ServerLoginUser').SetValue('owned-stale-user')
                TypeOwnedMask
                $secondAddr='https://127.0.0.1:'+$port+'/updated'
                $strict=[Text.UTF8Encoding]::new($false,$true)
                $original=$strict.GetString([Convert]::FromBase64String($lineBefore))
                $priorParts=$original.Split([char]10)
                if($priorParts.Count -ne 3 -or $priorParts[0] -cne ('VPL1 '+$id+' 1') -or $priorParts[2] -cne ('https://'+$addr)){throw 'Invalid owned source record'}
                $newData=$strict.GetBytes(($priorParts[0]+[char]10+'本机更改'+[char]10+$secondAddr))
                $expectedUpdated=[Convert]::ToBase64String($newData)
                $lock=[IO.File]::Open(($index+'.lock'),[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
                try {
                    if((Bytes $index) -cne $before -or (Bytes $line) -cne $lineBefore){throw 'Concurrent synthetic source mutation'}
                    $tmp=$line+'.target.tmp';$bak=$line+'.previous.tmp'
                    if((Test-Path -LiteralPath $tmp) -or (Test-Path -LiteralPath $bak)){throw 'Non-fresh fixture files'}
                    [IO.File]::WriteAllBytes($tmp,$newData);[IO.File]::Replace($tmp,$line,$bak)
                    if((Bytes $bak) -cne $lineBefore -or (Bytes $line) -cne $expectedUpdated){throw 'Owned line edit did not commit exact bytes'}
                    [IO.File]::Delete($bak)
                }finally{$lock.Dispose()}
                InvokeOwned (Peer $button '连接并登录')
                $null=Peer $text '无法核对已保存的线路或本机身份，登录已停止。请关闭后重新打开服务器。'
                $close=Peer $button '关闭';Wait-ExactFocus $close 'stale login terminal Close, not password'
                if($null -ne (Native-Peer $uia $button '连接并登录' $owner.Id)){throw 'Stale login still has a submit action'}
                foreach($controlId in @('ServerLoginPassword','ServerLoginUser')){
                    $condition=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$controlId)
                    foreach($el in $uia.FindAll([Windows.Automation.TreeScope]::Descendants,$condition)){
                        if($el.Current.IsEnabled -and -not $el.Current.IsOffscreen){throw 'Obsolete credential input remains usable'}
                    }
                }
                if(@(Get-ChildItem -LiteralPath $wireDir -Filter 'request-*').Count -ne 2){throw 'Stale login dispatched a connection'}
                ClickPeer $close
                $null=Peer $text '登录已停止。重新打开服务器可核对当前线路。'
                $entry=Peer $button $row;Wait-ExactFocus $entry 'return to selected stale-source row'
                OpenAccount
                $source=ById 'ServerLoginSource'
                if(-not $source.Current.Name.EndsWith($secondAddr,[StringComparison]::Ordinal) -or -not $source.Current.Name.Contains('本机更改')){throw 'Reopened wrong saved source'}
                if((ValueOf 'ServerLoginUser').Current.Value -ne ''){throw 'Stale-source reopen retained username'}
                $u=ById 'ServerLoginUser';$u.SetFocus();Wait-ExactFocus $u 'fresh source username'
                if((CountMaskPixelDifference $blank (MaskSample)) -gt [Math]::Max(12,$d*0.30)){throw 'Fresh source retained password'}
                InvokeOwned (Peer $button '取消')
                $entry=Peer $button $row;Wait-ExactFocus $entry 'fresh cancel returns to original source'
                if((Bytes $index) -cne $before -or (Bytes $line) -cne $expectedUpdated){throw 'Stale form overwrote externally changed source'}
                $lineBefore=$expectedUpdated
                Write-Host ('STALE_LINE_TERMINAL_PASS '+$w+' noExtraSocket=1 closedFocus=1 sourceB=1')
                Write-Host ('ACCOUNT_UI_OWNED_TLS_AND_MASK '+$w+' typedDelta='+$d+' clearedDelta='+$clearDelta)
            }else{
                $entry=Peer $button $row
                OpenAccount
                if((ValueOf 'ServerLoginUser').Current.Value -ne ''){throw 'Restart retained username'}
                $u=ById 'ServerLoginUser';$u.SetFocus();Wait-ExactFocus $u 'restart empty form'
                if((CountMaskPixelDifference $blank (MaskSample)) -gt [Math]::Max(12,$d*0.30)){throw 'Restart retained password'}
                InvokeOwned (Peer $button '取消')
                if(@(Get-ChildItem -LiteralPath $wireDir -Filter 'request-*').Count -ne 2 -or (Test-Path -LiteralPath (Join-Path $wireDir 'unexpected-http'))){throw 'Unexpected network or application credentials reached fixture'}
                if((Bytes $index) -cne $before -or (Bytes $line) -cne $lineBefore){throw 'Restart changed persisted source'}
                $stored=@(Get-ChildItem -LiteralPath (Split-Path -Parent $index) -File)
                foreach($f in $stored){if($f.FullName -notin @($index,($index+'.lock'),($index+'.client-id'),$line)){throw 'Unexpected account storage'}}
                $sid=[IO.File]::ReadAllBytes($index+'.client-id')
                if($sid.Length -ne 20 -or [Text.Encoding]::ASCII.GetString($sid,0,4) -cne 'VSI1'){throw 'Wrong install ID storage'}
            }
            if(-not [WindowsReleaseDesktop]::Close($win,$owner.Id) -or -not $owner.WaitForExit(6000)){throw 'Owned shell did not close'}
        }finally{$native.Dispose()}
    }
}finally{
    [IO.File]::WriteAllText((Join-Path $wireDir 'stop'),'1')
    $null=$wire.WaitForExit(12000);$desktop.Dispose()
}
Write-Output ("DRAFT_LOGIN_PASS {0}x{1}" -f $w,$h)
