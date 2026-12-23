Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if($env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_JOB -cne 'draft-order' -or $env:GITHUB_REF -cne 'refs/heads/proof/dec23-draft-order' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or $env:VIORA_WIDTH -notin @('960','1600') -or $env:VIORA_DRAFT_FOCUS_PROOF -notin @('candidate','baseline') -or $PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive){throw 'Disposable hosted desktop only.'}
$base=$env:PROOF_ROOT
$width=[int]$env:VIORA_WIDTH
$height=if($width -eq 960){540}else{900}
$lane=$env:VIORA_DRAFT_FOCUS_PROOF
$expected=if($lane -ceq 'candidate'){$env:GITHUB_SHA}else{'afdeac2772f9f805ae89e277335fca4c11d9a672'}
if((git -C (Join-Path $base 'winui-candidate') rev-parse HEAD).Trim() -cne $expected -or (git -C (Join-Path $base 'library-tools') rev-parse HEAD).Trim() -cne '89a1c444da4b35748e3f425773a04c6bb934c3f2'){throw 'Wrong revision.'}
$known=[Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
foreach($root in @($known,[Environment]::GetFolderPath([Environment+SpecialFolder]::ApplicationData))){
 if(-not $root.StartsWith(([IO.Path]::GetFullPath($env:USERPROFILE).TrimEnd('\')+'\'),[StringComparison]::OrdinalIgnoreCase)){throw 'Not a disposable runner known-folder.'}
 foreach($name in @('Viora','Viora.NativePreview','Viora.Native.Windows')){if(Test-Path -LiteralPath (Join-Path $root $name)){throw 'Refusing an existing Viora profile.'}}
}
if(Get-Process -Name 'Viora','Viora.Native.Windows' -ErrorAction SilentlyContinue){throw 'Another Viora is running.'}
$profile=Join-Path $env:RUNNER_TEMP 'viora-order-profile'
if(Test-Path -LiteralPath $profile){throw 'Not a clean owned profile.'}
$stage=Join-Path $env:RUNNER_TEMP 'viora-native'
$tools=Join-Path $base 'library-tools/scripts/native'
Add-Type -AssemblyName WindowsBase,System.Drawing,UIAutomationClient,UIAutomationTypes
Add-Type -Path @((Join-Path $tools 'WindowsLibraryProofDesktop.cs'),(Join-Path $tools 'WindowsExactPlayerHeader.cs'),(Join-Path $base '.github/proofs/OrderInput.cs')) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
$script:handle=$null;$script:uia=$null;$script:win=[IntPtr]::Zero;$script:owner=$null
$button=[Windows.Automation.ControlType]::Button
$menu=[Windows.Automation.ControlType]::MenuItem
$txt=[Windows.Automation.ControlType]::Text
$ae=[Windows.Automation.AutomationElement]
function WaitFor([string]$label,[scriptblock]$read){
 $tm=[Diagnostics.Stopwatch]::StartNew()
 do{
  if($owner.HasExited){throw "Owned app exited: $label."}
  try{$v=& $read;if($v){return $v}}catch [Windows.Automation.ElementNotAvailableException]{}
  Start-Sleep -Milliseconds 70
 }while($tm.Elapsed.TotalSeconds -lt 8)
 throw "Timed out: $label."
}
function Matches($type,[string]$name,[string]$id=''){
 $cs=@([Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty,$owner.Id),[Windows.Automation.PropertyCondition]::new($ae::IsOffscreenProperty,$false),[Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty,$type))
 if($name){$cs+= [Windows.Automation.PropertyCondition]::new($ae::NameProperty,$name)}
 if($id){$cs+= [Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty,$id)}
 $condition=[Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]$cs)
 # Use only descendants of this PID's owned top-level windows, including a separately hosted XAML popup.
 $unique=@{}
 foreach($h in [WindowsReleaseDesktop]::Windows()){
  if(-not [WindowsReleaseDesktop]::Owns($h,$owner.Id)){continue}
  $rt=$ae::FromHandle($h)
  foreach($el in $rt.FindAll([Windows.Automation.TreeScope]::Descendants,$condition)){
   $unique[($el.GetRuntimeId() -join ',')]=$el
  }
 }
 $unique.Values | Sort-Object {$_.Current.BoundingRectangle.Top},{$_.Current.BoundingRectangle.Left}
}
function One($type,[string]$name,[string]$id=''){
 $els=@(Matches $type $name $id)
 if($els.Count -gt 1){throw "Ambiguous peer $name/$id."}
 if($els.Count -eq 1){$els[0]}
}
function Ready($type,[string]$name,[string]$id=''){ WaitFor "peer $name/$id" {One $type $name $id} }
function EqualPeer($a,$b){$a -and $b -and (($a.GetRuntimeId() -join ',') -ceq ($b.GetRuntimeId() -join ','))}
function Focus($el){$el.SetFocus(); $null=WaitFor 'exact focused peer' {EqualPeer ($ae::FocusedElement) $el}}
function InvokePeer($el){($el.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)).Invoke()}
function StartShell{
 $script:handle=[WindowsReleaseDesktop+Launch]::new((Join-Path $stage 'Viora.Native.Windows.exe'),$stage,$profile)
 $script:owner=$handle.Process
 $script:win=WaitFor 'owned shell' {
  $wins=@([WindowsReleaseDesktop]::Windows() | Where-Object {[WindowsReleaseDesktop]::Owns($_,$owner.Id) -and [WindowsReleaseDesktop]::Title($_) -ceq 'Viora · 原生预览'})
  if($wins.Count -eq 1){$wins[0]}
 }
 [void][WindowsReleaseDesktop]::ShowWindow($win,9);[void][WindowsReleaseDesktop]::SetForegroundWindow($win)
 for($i=0;$i -lt 3;$i++){[WindowsExactPlayerHeader]::Resize($win,$owner.Id,$width,$height);Start-Sleep -Milliseconds 250;if([WindowsExactPlayerHeader]::HasClientSize($win,$owner.Id,$width,$height)){break}}
 if(-not [WindowsExactPlayerHeader]::HasClientSize($win,$owner.Id,$width,$height)){throw 'Viewport is not exact.'}
 $script:uia=$ae::FromHandle($win)
 $lib=Ready $button '资源库';Focus $lib;[WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
}
function FinishShell{
 if(-not [WindowsReleaseDesktop]::Close($win,$owner.Id) -or $handle.NativeExitCode(6000) -ne 0){throw 'Owned app did not exit normally.'}
 $handle.Dispose();$script:handle=$null
}
function Bits([string]$p){[Convert]::ToBase64String([IO.File]::ReadAllBytes($p))}
$ids=@([guid]'11111111-1111-4111-8111-111111111111',[guid]'22222222-2222-4222-8222-222222222222',[guid]'33333333-3333-4333-8333-333333333333')
$labels=@('Move twin','Move twin','Other')
function IndexBits([int[]]$order) {
 $ms=[IO.MemoryStream]::new(); $wr=[IO.BinaryWriter]::new($ms)
 try{$wr.Write([Text.Encoding]::ASCII.GetBytes('VPD1'));$wr.Write([byte]$order.Count)
  foreach($n in $order){$wr.Write($ids[$n].ToByteArray());$wr.Write([byte]1);$b=[Text.Encoding]::UTF8.GetBytes($labels[$n]);$wr.Write([uint16]$b.Length);$wr.Write($b)}
  $wr.Flush();[Convert]::ToBase64String($ms.ToArray())
 }finally{$wr.Dispose();$ms.Dispose()}
}
function Row([int]$index,[int[]]$ord){
 $n=$ord[$index];$same=@(0..$index | Where-Object {$labels[$ord[$_]] -ceq $labels[$n]}).Count - 1
 $rr=@(Matches $button ('编辑服务器草稿：'+$labels[$n]+'  ·  Emby  ·  未连接'))
 if($rr.Count -gt $same){$rr[$same]}
}
function RealRow([int]$i,[int[]]$ord){WaitFor "row $i" {Row $i $ord}}
function OpenOrder($el,[bool]$mouse){
 Focus $el
 if(-not $mouse){[WindowsReleaseDesktop]::MoveProofKey($win,$owner.Id,1);return}
 $r=$el.Current.BoundingRectangle
 $x=[int]($r.Left+$r.Width/2);$y=[int]($r.Top+$r.Height/2)
 $pt=[Windows.Point]::new($x,$y);$hit=$ae::FromPoint($pt);$owned=$false
 for($k=0;$k -lt 8 -and $null -ne $hit;$k++){
  if(EqualPeer $el $hit){$owned=$true;break}
  $hit=[Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($hit)
 }
 if(-not $owned){throw 'Screen point does not hit the owned actual row.'}
 [WindowsReleaseDesktop]::PointAtLibraryRow($win,$owner.Id,$x,$y)
 [WindowsReleaseDesktop]::MoveProofRight($win,$owner.Id,$x,$y)
}
function Shape([bool]$prev,[bool]$next){
 $null=Ready $menu '编辑'
 $a=One $menu '向前移动';$b=One $menu '向后移动'
 if(($null -ne $a) -ne $prev -or ($null -ne $b) -ne $next){throw 'Wrong legal menu directions.'}
}
function ExpectFocus([int]$index,[int[]]$ord){
 $null=WaitFor "restored row focus $index" { $e=Row $index $ord; $e -and (EqualPeer $e ($ae::FocusedElement)) }
}
function NoMenu {$null=WaitFor 'menu closed' {-not (One $menu '编辑')}}
function ConfirmLine([string]$expected){
 [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
 InvokePeer (Ready $button '' 'DraftPrimaryLineOpen')
 $f=Ready ([Windows.Automation.ControlType]::Edit) '' 'DraftLineName'
 if(($f.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)).Current.Value -cne $expected){throw 'Rebuilt focus belongs to another identical draft.'}
 InvokePeer (Ready $button '取消')
 $null=WaitFor 'closed line dialog' {-not (One ([Windows.Automation.ControlType]::Edit) '' 'DraftLineName')}
}
function Snapshot([int[]]$ord){
 if((Bits $indexPath) -cne (IndexBits $ord)){throw 'VPD1 bytes/order differ from exact expected.'}
 foreach($i in 0..2){if((Bits $paths[$i]) -cne $lines[$i]){throw 'Sidecar identity or bytes changed.'}}
 $expectedFiles=@('drafts-v1.bin','drafts-v1.bin.lock')+@($paths | ForEach-Object {[IO.Path]::GetFileName($_)})
 $files=@(Get-ChildItem -LiteralPath $dir -Force | ForEach-Object {$_.Name})
 if(@(Compare-Object ($expectedFiles | Sort-Object) ($files | Sort-Object)).Count -ne 0){throw 'Unintended profile or pending files created.'}
 if($listener.Pending()){throw 'Unexpected TCP connection to configured synthetic source.'}
}
function ExternalOrder([int[]]$ord){
 # Cooperating external writer, owned synthetic fixture only, same writer lock and atomic file replacement.
 $gate=[IO.File]::Open($indexPath+'.lock','Open','ReadWrite','None')
 try{
  $tmp=$indexPath+'.external-tmp'; if([IO.File]::Exists($tmp)){throw 'Unexpected synthetic temp'}
  [IO.File]::WriteAllBytes($tmp,[Convert]::FromBase64String((IndexBits $ord)))
  $bak=$indexPath+'.external-backup';if([IO.File]::Exists($bak)){throw 'Unexpected synthetic backup'}
  [IO.File]::Replace($tmp,$indexPath,$bak);[IO.File]::Delete($bak)
 }finally{$gate.Dispose()}
}
$canvas=[WindowsExactPlayerHeader+CaptureDesktop]::new()
$listener=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
try{
 $listener.Start();$port=$listener.LocalEndpoint.Port
 # Discover the real app's known-folder, never assume it honors LOCALAPPDATA environment redirection.
 StartShell
 $add=Ready $button '添加服务器'
 $null=WaitFor 'empty loaded Add' {$add.Current.IsEnabled}
 InvokePeer $add
 $f=Ready ([Windows.Automation.ControlType]::Edit) '' 'DraftDisplayName'
 ($f.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)).SetValue('Order proof sentinel')
 InvokePeer (Ready $button '保存草稿')
 $null=Ready $button '编辑服务器草稿：Order proof sentinel  ·  Emby  ·  未连接'
 FinishShell
 $ps=@($known,(Join-Path $profile 'Local') | ForEach-Object {Join-Path $_ 'Viora.Native.Windows\ServerDrafts\drafts-v1.bin'} | Where-Object {[IO.File]::Exists($_)} | Sort-Object -Unique)
 if($ps.Count -ne 1){throw 'Ambiguous created fixture.'}
 $indexPath=$ps[0];$dir=[IO.Path]::GetDirectoryName($indexPath)
 if(-not [IO.File]::Exists($indexPath+'.lock') -or [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($indexPath)).IndexOf('Order proof sentinel',[StringComparison]::Ordinal) -lt 0){throw 'Not the owned sentinel.'}
 for($di=[IO.DirectoryInfo]::new($dir);$null -ne $di;$di=$di.Parent){if(($di.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){throw 'Unexpected reparse point'}}
 $utf=[Text.UTF8Encoding]::new($false);$paths=@();$lines=@()
 foreach($n in 0..2){
  $path=$indexPath+'.'+$ids[$n].ToString('N')+'.line'
  if([IO.File]::Exists($path)){throw 'Unexpected pre-existing sidecar.'}
  $bytes=$utf.GetBytes(('VPL1 '+$ids[$n].ToString('N')+' 1')+[char]10+('Line '+$n)+[char]10+('http://127.0.0.1:'+$port+'/'+$n))
  [IO.File]::WriteAllBytes($path,$bytes);$paths+=$path;$lines+=[Convert]::ToBase64String($bytes)
 }
 $original=@(0,1,2);$moved=@(1,0,2)
 [IO.File]::WriteAllBytes($indexPath,[Convert]::FromBase64String((IndexBits $original)))
 Snapshot $original
 StartShell
 if($lane -ceq 'baseline'){
  foreach($mouse in @($false,$true)){
   $row=RealRow 1 $original;OpenOrder $row $mouse;Start-Sleep -Milliseconds 450
   if((One $menu '向前移动') -or (One $menu '向后移动')){throw 'Baseline unexpectedly offers a move.'}
   $null=RealRow 1 $original
   Snapshot $original
  }
  FinishShell
 }else{
  $row=RealRow 0 $original; OpenOrder $row $false;Shape $false $true
  [WindowsReleaseDesktop]::MoveProofKey($win,$owner.Id,2);NoMenu;ExpectFocus 0 $original;Snapshot $original
  $row=RealRow 2 $original;OpenOrder $row $true;Shape $true $false
  [WindowsReleaseDesktop]::MoveProofKey($win,$owner.Id,2);NoMenu;ExpectFocus 2 $original;Snapshot $original
  $row=RealRow 1 $original;OpenOrder $row $false;Shape $true $true
  $move=Ready $menu '向前移动';InvokePeer $move;NoMenu
  $null=Ready $txt '已调整草稿顺序。';ExpectFocus 0 $moved;Snapshot $moved
  ConfirmLine 'Line 1';ExpectFocus 0 $moved;Snapshot $moved
  FinishShell;StartShell
  $row=RealRow 0 $moved;Focus $row;ConfirmLine 'Line 1';ExpectFocus 0 $moved;Snapshot $moved
  # The menu intended to swap ID #1 with ID #0. An external writer inserts ID #2 between the two.
  $row=RealRow 0 $moved;OpenOrder $row $true;Shape $false $true
  $external=@(1,2,0);ExternalOrder $external
  InvokePeer (Ready $menu '向后移动');NoMenu
  $null=Ready $txt '未调整顺序。草稿可能已变更，或文件暂时无法写入。';ExpectFocus 0 $external;Snapshot $external
  # A fresh selection now has the correct immediate neighbour.
  $row=RealRow 0 $external;OpenOrder $row $false;Shape $false $true
  InvokePeer (Ready $menu '向后移动');NoMenu
  $final=@(2,1,0);$null=Ready $txt '已调整草稿顺序。';ExpectFocus 1 $final;Snapshot $final
  ConfirmLine 'Line 1';ExpectFocus 1 $final;Snapshot $final
  FinishShell;Snapshot $final
 }
 Write-Output "ORDER_UI_PASS $lane $width"
}finally{if($handle){$handle.Dispose()};$listener.Stop();$canvas.Dispose()}
