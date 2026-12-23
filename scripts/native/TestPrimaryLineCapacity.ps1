[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
  $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
  $env:GITHUB_REF -cne 'refs/heads/proof/dec23-primary-line-capacity' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
  $env:GITHUB_JOB -cne 'windows-library-proof' -or $env:VIORA_DRAFT_FOCUS_PROOF -notin @('candidate','baseline') -or
  $PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
  [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0){throw 'Disposable hosted desktop only.'}
$nativeSha=$env:VIORA_FOCUS_PRODUCT
if(($env:VIORA_DRAFT_FOCUS_PROOF -ceq 'baseline' -and $nativeSha -cne '878e6ccde4a9569cc20bd3aa6e394a38683dd1bc') -or ($env:VIORA_DRAFT_FOCUS_PROOF -ceq 'candidate' -and $nativeSha -cne '4be6838c697e386395c9f12f3fee5cbd5069cb65')){throw 'Unexpected product ref for lane'}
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
$full='服务器草稿已达上限。仍可编辑已保存的草稿。'
$failed='无法读取该草稿的线路。未改动原文件；请重新进入资源库。'
$success='主线路已保存。尚未连接服务器。'
$chosen='第二个受检草稿'
$row='编辑服务器草稿：'+$chosen+'  ·  Emby  ·  未连接'
$otherRow='编辑服务器草稿：第一个草稿  ·  Emby  ·  未连接'
function DisabledAdd {
    $null=Wait-Proof $owner 'disabled Add at capacity' 8 {
        $x=Native-Peer $uia $button '添加服务器' $owner.Id
        $null -ne $x -and -not $x.Current.IsEnabled
    }
}
function PlainCapacity {
    $null=Peer $text $full
    DisabledAdd
}
function ResetLibrary {
    InvokeOwned (Peer $button '首页')
    $null=Peer $text '欢迎使用 Viora'
    InvokeOwned (Peer $button '资源库')
    PlainCapacity
}
function OpenChosen {
    $entry=Peer $button $row
    ClickPeer $entry
    $shortcut=ById 'DraftPrimaryLineOpen'
    if((ValueOf 'DraftDisplayName').Current.Value -cne $chosen){throw 'Wrong owned editor was opened'}
    InvokeOwned $shortcut
}
function ObserveReport([string]$outcome) {
    # A stale status from a preceding action cannot count: each error begins
    # after a fresh Library entry, and the edit dialog had to open on row two.
    $wanted=if($env:VIORA_DRAFT_FOCUS_PROOF -ceq 'candidate'){$outcome+' '+$full}else{$full}
    $entry=Wait-Proof $owner 'row two regained OS keyboard focus' 8 {
        $p=Native-Peer $uia $button $row $owner.Id
        $focus=[Windows.Automation.AutomationElement]::FocusedElement
        if($p -and $focus -and $focus.Current.ProcessId -eq $owner.Id -and
          ($p.GetRuntimeId()-join ',') -ceq ($focus.GetRuntimeId()-join ',') -and
          [WindowsReleaseDesktop]::OwnsLibraryKeyboard($win,$owner.Id)){$p}
    }
    Wait-ExactFocus $entry 'same logical row two, not first entry or Add'
    $status=Peer $text $wanted
    $sb=$status.Current.BoundingRectangle;$wb=$uia.Current.BoundingRectangle
    if($sb.IsEmpty -or $sb.Height -lt 10 -or $sb.Width -lt 50 -or $status.Current.IsOffscreen -or
        $sb.Left -lt ($wb.Left-1) -or $sb.Top -lt ($wb.Top-1) -or $sb.Right -gt ($wb.Right+1) -or $sb.Bottom -gt ($wb.Bottom+1)){throw 'Operation status is not fully inside the owned window'}
    if($env:VIORA_DRAFT_FOCUS_PROOF -ceq 'baseline' -and
       ((Native-Peer $uia $text ($outcome+' '+$full) $owner.Id) -or (Native-Peer $uia $text $outcome $owner.Id))){throw 'Stock unexpectedly showed operation feedback'}
    DisabledAdd
    $null=Peer $button $otherRow
    Write-Host ('VISIBLE_STATUS '+$env:VIORA_DRAFT_FOCUS_PROOF+' '+$wanted)
}
function AddDraft([string]$display){
    ClickPeer (Peer $button '添加服务器')
    (ValueOf 'DraftDisplayName').SetValue($display)
    InvokeOwned (Peer $button '保存草稿')
    $null=Peer $button ('编辑服务器草稿：'+$display+'  ·  Emby  ·  未连接')
}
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
                AddDraft '第一个草稿'
                AddDraft $chosen
                OpenChosen
                (ValueOf 'DraftLineName').SetValue('客厅')
                (ValueOf 'DraftLineAddress').SetValue('127.0.0.1:8096')
                InvokeOwned (Peer $button '保存线路')
                $null=Peer $text $success
                $index=(IndexFile).FullName
                $rows=[IO.File]::ReadAllBytes($index)
                if($rows.Length -lt 45 -or [Text.Encoding]::ASCII.GetString($rows,0,4) -cne 'VPD1' -or $rows[4] -ne 2){throw 'Expected two real editor-owned VPD1 rows'}
                $pos=24+[BitConverter]::ToUInt16($rows,22)
                $id=([guid]::new([byte[]]($rows[$pos..($pos+15)]))).ToString('N')
                if($rows[$pos+16] -ne 1 -or [Text.Encoding]::UTF8.GetString($rows,$pos+19,[BitConverter]::ToUInt16($rows,$pos+17)) -cne $chosen){throw 'Selected identity not second VPD1 row'}
                $line=$index+'.'+$id+'.line'
                $canonical='VPL1 '+$id+' 1'+[char]10+'客厅'+[char]10+'http://127.0.0.1:8096'
                $null=Wait-Proof $owner 'confirmed saved entry and exact target' 8 {
                    (Test-Path -LiteralPath $line) -and [IO.File]::ReadAllText($line,[Text.UTF8Encoding]::new($false,$true)) -ceq $canonical
                }
                $good=[IO.File]::ReadAllBytes($line)
            }else{
                PlainCapacity
                # The corruption is limited to our second owned test file.
                OpenChosen; ObserveReport $failed
                if((Bytes $index) -cne $capped -or (Bytes $line) -cne [Convert]::ToBase64String($damaged)){throw 'Corrupt line or VPD1 overwritten'}
                [IO.File]::WriteAllBytes($line,$good)
                ResetLibrary
                $held=[IO.File]::Open($line,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::None)
                try { OpenChosen; ObserveReport $failed }
                finally { $held.Dispose() }
                if((Bytes $index) -cne $capped -or (Bytes $line) -cne [Convert]::ToBase64String($good)){throw 'Locked entry or index changed'}
                ResetLibrary
                OpenChosen
                if((ValueOf 'DraftLineAddress').Current.Value -cne '127.0.0.1:8096'){throw 'Wrong original route on recovery'}
                (ValueOf 'DraftLineAddress').SetValue('127.0.0.1:8097')
                InvokeOwned (Peer $button '保存线路')
                ObserveReport $success
                $new=$canonical.Replace(':8096',':8097')
                if((Bytes $index) -cne $capped -or [IO.File]::ReadAllText($line,[Text.UTF8Encoding]::new($false,$true)) -cne $new){throw 'Successful edit of exact route did not preserve index'}
                OpenChosen
                if((ValueOf 'DraftLineAddress').Current.Value -cne '127.0.0.1:8097'){throw 'Wrong saved value on reopen'}
                InvokeOwned (Peer $button '取消')
                Wait-ExactFocus (Peer $button $row) 'cancel after recovery returns to row two'
                DisabledAdd
            }
            if(-not [WindowsReleaseDesktop]::Close($win,$owner.Id) -or -not $owner.WaitForExit(6000)){throw 'Owned shell did not close'}
        }finally{$native.Dispose()}
        if($phase -eq 1){
            # The first two rows are genuine UI saves. Fill only this fresh hosted
            # VPD1 after that process exits, never a real profile or running store.
            $fs=[IO.File]::Open($index,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
            try{
                [void]$fs.Seek(0,[IO.SeekOrigin]::End)
                $bw=[IO.BinaryWriter]::new($fs,[Text.UTF8Encoding]::new($false,$true),$true)
                try{
                    foreach($n in 3..32){
                        $bytes=[Text.Encoding]::UTF8.GetBytes(('填充 {0:d2}' -f $n))
                        $bw.Write([byte[]]([guid]::NewGuid().ToByteArray()));$bw.Write([byte]1)
                        $bw.Write([uint16]$bytes.Length);$bw.Write([byte[]]$bytes)
                    }
                    $bw.Flush();[void]$fs.Seek(4,[IO.SeekOrigin]::Begin);$bw.Write([byte]32);$bw.Flush();$fs.Flush($true)
                }finally{$bw.Dispose()}
            }finally{$fs.Dispose()}
            $capped=Bytes $index
            $damaged=[Text.Encoding]::UTF8.GetBytes('invalid owned test line')
            [IO.File]::WriteAllBytes($line,$damaged)
        }
    }
}finally{$desktop.Dispose()}
Write-Output ("DRAFT_CAPACITY_PASS {0} {1}x{2}" -f $env:VIORA_DRAFT_FOCUS_PROOF,$w,$h)
