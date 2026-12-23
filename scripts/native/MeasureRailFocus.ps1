param([ValidateSet('flutter','stock','candidate')][string]$Mode,[ValidateSet(960,1600)][int]$Width,[string]$Stage)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REF -cne 'refs/heads/proof/win-rail-focus-8d12814' -or $env:GITHUB_EVENT_NAME -cne 'push' -or ![Environment]::UserInteractive -or (Get-Process -Id $PID).SessionId -le 0 -or (Get-Process -Name 'Viora','Viora.Native.Windows' -ErrorAction SilentlyContinue)){throw 'Requires a fresh isolated hosted Windows desktop'}
$base="$PWD/proof-tools/scripts/native"
Add-Type -AssemblyName WindowsBase,System.Drawing,System.Windows.Forms,UIAutomationClient,UIAutomationTypes
Add-Type -Path @("$base/WindowsReleaseDesktop.cs","$base/WindowsExactPlayerHeader.cs","$PSScriptRoot/RailInputProof.cs") -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
# Parse and resolve literal type names in the actual Desktop PowerShell host before any UI actions.
$tokens=$null;$errors=$null
$ast=[System.Management.Automation.Language.Parser]::ParseFile($PSCommandPath,[ref]$tokens,[ref]$errors)
if($errors.Length -ne 0){throw ('Desktop PowerShell parse errors: '+($errors -join '; '))}
$types=$ast.FindAll({param($node) $node -is [System.Management.Automation.Language.TypeConstraintAst] -or $node -is [System.Management.Automation.Language.TypeExpressionAst]},$true)
foreach($tn in $types){if($null -eq $tn.TypeName.GetReflectionType()){throw ('Unresolved Desktop PowerShell type: '+$tn.TypeName.FullName)}}
$desktop=[WindowsExactPlayerHeader+CaptureDesktop]::new()
$known=Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'Viora.NativePreview'
$profile=Join-Path $env:RUNNER_TEMP 'viora-rail-proof'
$iso=Join-Path $profile 'Local\Viora.NativePreview'
if((Test-Path $profile) -or (Test-Path $known)){throw 'No existing profile is permitted'}
$ae=[Windows.Automation.AutomationElement];$ts=[Windows.Automation.TreeScope]::Descendants
$height=if($Width -eq 960){540}else{900}
$watch=@();$job=$null;$appPid=0;$shell=[IntPtr]::Zero;$serial=0
function Wait([string]$label,[scriptblock]$check,[int]$ms=5000){
  $sw=[Diagnostics.Stopwatch]::StartNew()
  do{
    if($job -and $null -ne $job.NativeExitCode(0)){throw "Owner exited: $label"}
    try{$r=&$check;if($r){return $r}}catch [Windows.Automation.ElementNotAvailableException]{}
    Start-Sleep -Milliseconds 70
  }while($sw.ElapsedMilliseconds -lt $ms)
  $f=$ae::FocusedElement
  $n=if($f -and $f.Current.ProcessId -eq $appPid){$f.Current.Name}else{'<outside>'}
  throw "Timed out: $label; focus=$n"
}
function Launch {
  $exe=if($Mode -ceq 'flutter'){'Viora.exe'}else{'Viora.Native.Windows.exe'}
  $ttl=if($Mode -ceq 'flutter'){'Viora'}else{'Viora · 原生预览'}
  $script:job=[WindowsReleaseDesktop+Launch]::new((Join-Path $Stage $exe),$Stage,$profile)
  $script:appPid=$job.Process.Id
  $script:shell=Wait 'unique owned application top-level window' {
    $w=@([WindowsReleaseDesktop]::Windows()|Where-Object {[WindowsReleaseDesktop]::Owns($_,$appPid) -and [WindowsReleaseDesktop]::Title($_) -ceq $ttl})
    if($w.Count -gt 1){throw 'Ambiguous owned window'};if($w.Count -eq 1){$w[0]}
  } 30000
  $null=[WindowsReleaseDesktop]::ShowWindow($shell,9);$null=[WindowsReleaseDesktop]::SetForegroundWindow($shell)
  $null=Wait 'real owner foreground' {[WindowsReleaseDesktop]::GetForegroundWindow() -eq $shell}
  for($k=0;$k -lt 3;$k++){
    [WindowsExactPlayerHeader]::Resize($shell,$appPid,$Width,$height)
    Start-Sleep -Milliseconds 400
    if([WindowsExactPlayerHeader]::HasClientSize($shell,$appPid,$Width,$height)){break}
  }
  $script:client=[WindowsExactPlayerHeader]::ClientOnScreen($shell,$appPid,$Width,$height)
  $script:ui=$ae::FromHandle($shell)
  Write-Host "RAIL_CLIENT mode=$Mode w=$Width h=$height actual=$($client.Width)x$($client.Height) owner=$appPid @96DPI"
}
function CloseOwned {
  if(![WindowsReleaseDesktop]::Close($shell,$appPid)){throw 'Failed to close owned shell'}
  $exitCode=$job.NativeExitCode(6000)
  if($null -eq $exitCode -or $exitCode -ne 0){throw "App did not exit normally: $exitCode"}
  $job.Dispose();$script:job=$null
}
function Key([int]$vk){[WindowsReleaseDesktop]::RailKey($shell,$appPid,[System.UInt16]$vk)}
function Item([string]$id,[string]$name=''){
  $cond=[Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty,$id)
  if(!$id){$cond=[Windows.Automation.PropertyCondition]::new($ae::NameProperty,$name)}
  $wins=@($shell)+@([WindowsReleaseDesktop]::Windows()|Where-Object {$_ -ne $shell -and [WindowsReleaseDesktop]::Owns($_,$appPid)})
  $matches=@{}
  foreach($h in $wins){
    try{$p=$ae::FromHandle($h);if(!$p){continue}
      foreach($el in $p.FindAll($ts,$cond)){
        if($el.Current.ProcessId -ne $appPid -or $el.Current.IsOffscreen -or !$el.Current.IsEnabled -or $el.Current.BoundingRectangle.IsEmpty){continue}
        if(!$id -and $el.Current.ControlType -ne [Windows.Automation.ControlType]::Button){continue}
        $matches[($el.GetRuntimeId() -join ',')]=$el
      }
    }catch [Windows.Automation.ElementNotAvailableException]{}
  }
  if($matches.Count -gt 1){throw "Ambiguous UIA target $id $name"}
  foreach($v in $matches.Values){return $v}
}
function Focused($el){
  if(!$el){return $false};$f=$ae::FocusedElement
  return $f -and $f.Current.ProcessId -eq $appPid -and ($f.GetRuntimeId() -join ',') -ceq ($el.GetRuntimeId() -join ',') -and $el.Current.HasKeyboardFocus
}
function MakeFocus($el){
  if(!$el -or $el.Current.ProcessId -ne $appPid -or !$el.Current.IsEnabled){throw 'Bad focus target'};$el.SetFocus()
  $null=Wait 'exact owned UIA focus before input' {Focused $el}
}

function Old {
  $script:serial++;$t=Join-Path $profile 'Temp'
  [IO.File]::WriteAllText((Join-Path $t 'rail-request'),[string]$serial)
  $p=Join-Path $t ("rail-response-"+$serial+".json")
  $null=Wait 'nonce-owned old observer response' {Test-Path -LiteralPath $p -PathType Leaf} 3500
  $v=Get-Content -LiteralPath $p -Raw -Encoding UTF8|ConvertFrom-Json
  if($v.seq -ne $serial -or $v.pid -ne $appPid){throw 'Wrong observer pid/nonce'}
  if(!$v.ready){Write-Verbose ('Transitional old state: '+$v.reason);return}
  if($v.w -ne $Width -or $v.h -ne $height){throw 'Old view size disagrees with actual client'};return $v
}
function MoveRailCursor([int]$x,[int]$y,[IntPtr]$fg=$shell,[bool]$held=$false){
  [WindowsReleaseDesktop]::RailMove($shell,$appPid,$x,$y,$fg,$held)
  Start-Sleep -Milliseconds 130
}
function Neutral {
  # Empty-background point; UIA cannot be a button, editor, list item or nav row.
  $x=[int]($client.X+$Width*.86);$y=[int]($client.Y+$height*.76)
  $n=$ae::FromPoint([System.Windows.Point]::new($x,$y))
  if(!$n -or $n.Current.ProcessId -ne $appPid -or $n.Current.ControlType.ProgrammaticName -in @('ControlType.Button','ControlType.Edit','ControlType.ListItem')){throw 'No neutral, owned content point'}
  return ,@($x,$y)
}
function RailPoint($e){
  if(!$e -or $e.Current.ProcessId -ne $appPid -or !$e.Current.IsEnabled){throw 'Missing owned rail target'}
  $r=$e.Current.BoundingRectangle
  if($r.Width -lt 12 -or $r.Height -lt 12 -or $r.X -gt $client.X+$Width*.19){throw 'Rail geometry unexpected'}
  return ,@([int]($r.X+[Math]::Min($r.Width,$r.Height)*.47),[int]($r.Y+$r.Height*.5))
}
function Button([string]$name){Wait ("owned "+$name) {Item '' $name}}
function Nav([string]$label){
  $q=Button $label; $pt=RailPoint $q
  MoveRailCursor $pt[0] $pt[1];MoveRailCursor ($pt[0]+2) $pt[1]
  Start-Sleep -Milliseconds 360
  return $q
}
function RequireFocus($el,[string]$label){$null=Wait $label {Focused $el}}
function Go([string]$name){$q=Button $name;MakeFocus $q;Key 13}
function IsLibrary { $e=Item '' '添加本地视频';return $e -and !(Item 'DraftDisplayName') }
function WhiteRail($el){
  $r=$el.Current.BoundingRectangle;$b=[WindowsExactPlayerHeader]::Capture($shell,$appPid,$Width,$height)
  try{
    $n=0;$count=0
    for($u=.16;$u -lt .9;$u+=.075){foreach($v in @(.25,.5,.75)){
      $x=[int]($r.X-$client.X+$u*$r.Width);$y=[int]($r.Y-$client.Y+$v*$r.Height)
      $p=$b.GetPixel($x,$y);$count++;if($p.R -ge 230 -and $p.G -ge 230 -and $p.B -ge 230){$n++}
    }}
    if($n -lt $count*.58){throw "Rail is not visually hovered: actual bright samples $n/$count"}
    return "$n/$count"
  }finally{$b.Dispose()}
}
function FocusAddByMouse {
  $a=Button '添加服务器';$homeNav=Button '首页'
  MakeFocus $homeNav
  $n=Neutral; MoveRailCursor $n[0] $n[1]
  # Outside the expanded rail; do not force focus on Add. Clicks are forbidden.
  $r=$a.Current.BoundingRectangle
  foreach($f in @(.84,.90,.96,.65,.50)){
    $x=[int]($r.Left+$r.Width*$f);$y=[int]($r.Top+$r.Height*.5)
    MoveRailCursor $x $y
    if(Focused $a){return $a}
  }
  throw 'A genuine mouse movement could not restore old, existing Add focus'
}
function NoSavedProfile {
  foreach($base in @((Join-Path $profile 'Local'),(Join-Path $profile 'Roaming'),[Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData),[Environment]::GetFolderPath([Environment+SpecialFolder]::ApplicationData))){
    foreach($leaf in @('Viora.NativePreview','Viora.Native.Windows')){
      $p=Join-Path $base $leaf
      if((Test-Path $p) -and @(Get-ChildItem -LiteralPath $p -File -Recurse).Count){throw 'Unexpected saved native preference/draft'}
    }
  }
}
try {
  Launch
  Start-Sleep -Milliseconds 650
  if($Mode -ceq 'flutter'){
    $v=Wait 'real v0.17.8 empty Home and actual Add focus' {$s=Old;if($s -and $s.page -ceq 'home' -and $s.roles.add.focus){$s}}
    $addId=$v.roles.add.id
    function OldTrace($v,[string]$tag){
      if(!$v){Write-Host "RAIL_LEGACY_TRACE $tag unavailable";return}
      Write-Host ("RAIL_LEGACY_TRACE "+$tag+" origin="+$client.X+","+$client.Y+" "+($v|ConvertTo-Json -Compress -Depth 5))
    }
    function ReadOldWithRoles([string]$tag){$t=Wait $tag {$z=Old;if($z -and $z.page -ceq 'home' -and $z.roles.library -and $z.roles.add){$z}};OldTrace $t $tag;return $t}
    function WaitRailEndpoint([double]$target,[string]$tag){
      # Measured in the verified bff4 1600x900, 96-DPI run, not a transient frame.
      # Require three distinct observer replies at the true geometric endpoint, not a duration since a move.
      if($Width -ne 1600){throw 'This final proof only samples the unresolved 1600 reference'}
      $sw=[Diagnostics.Stopwatch]::StartNew();$stable=0;$lastWidth=[double]-1;$prev=-1
      do{
        $v=Old
        if($v -and $v.location -ceq '/' -and $v.roles.library -and $v.roles.add){
          $now=[double]$v.roles.library.rw
          if(($v.seq -gt $prev) -and [Math]::Abs($now-$target) -lt .04){$stable++}else{$stable=0}
          $lastWidth=$now;$prev=$v.seq
          if($stable -ge 3){OldTrace $v $tag;return $v}
        }else{$stable=0}
        Start-Sleep -Milliseconds 85
      }while($sw.ElapsedMilliseconds -lt 9000)
      throw "Real rail endpoint not reached: $tag target=$target last=$lastWidth stable=$stable"
    }
    function HoverLibraryFromHome($v,[string]$phase){
      $q=$v.roles.library;if($null -eq $q.x2){throw 'Missing two verified old Library MouseRegion targets'}
      $before=$v.moves;$collapsed=$q.rw;OldTrace $v ($phase+'-before')
      # First move enters the collapsed rail. The rail animates before individual row hover is comparable.
      MoveRailCursor ([int]($client.X+$q.x)) ([int]($client.Y+$q.y))
      $entered=WaitRailEndpoint $expectedExpanded ($phase+'-after-enter')
      if($entered.roles.library.rw -le $collapsed+4){throw "Rail did not measurably expand: $collapsed -> $($entered.roles.library.rw)"}
      $q=$entered.roles.library
      if($null -eq $q.x -or $null -eq $q.x2 -or $q.x -eq $q.x2){throw 'Expanded real row lacks two distinct physically hittable points'}
      MoveRailCursor ([int]($client.X+$q.x)) ([int]($client.Y+$q.y))
      $middle=ReadOldWithRoles ($phase+'-first-inside')
      $q=$middle.roles.library
      if($null -eq $q.x2){throw 'Lost verified second target'}
      # No coordinate offsets: Flutter own hit test above verified x2/y2 and its event must agree below.
      MoveRailCursor ([int]($client.X+$q.x2)) ([int]($client.Y+$q.y2))
      $actual=ReadOldWithRoles ($phase+'-second-inside')
      if($actual.moves -le $before -or !$actual.roles.library.focus -or !$actual.roles.library.lastHit -or
         $actual.location -cne '/' -or [Math]::Abs($actual.mx-$q.x2) -gt .01 -or [Math]::Abs($actual.my-$q.y2) -gt .01){
         throw 'Two in-row movements did not produce actual FlutterView-local hover at the OS-mapped point and primary Library focus without navigation'
      }
      return $actual
    }
    # Exact endpoint values already observed on this same 1600 reference, job 158371027605.
    $expectedCollapsed=38.57142857142858;$expectedExpanded=175.71428571428572
    $v=WaitRailEndpoint $expectedCollapsed 'initial-closed';if(!$v.roles.add.focus -or $v.roles.add.id -ne $addId){throw 'Original Add focus changed before moving'}
    $v=HoverLibraryFromHome $v 'first'
    MoveRailCursor ([int]($client.X+$Width*.84)) ([int]($client.Y+$height*.76))
    $v=WaitRailEndpoint $expectedCollapsed 'first-exit'
    if($v.roles.add.id -ne $addId -or !$v.roles.add.focus){throw 'Old original Add focus was not restored on physical exit'}
    $v=HoverLibraryFromHome $v 'repeat';$q=$v.roles.library
    Key 13
    $v=Wait 'exact old normal library (not overlay / no nav on hover)' {$s=Old;if($s -and $s.page -ceq 'library' -and $s.location -ceq '/library'){$s}}
    Write-Host "RAIL_OLD_PASS pinned=0.17.8+81 width=$Width origin=$addId libraryFocusId=$($q.id) physicalHoverMoves=$($v.moves) final=$($v.location)"
    [void][WindowsReleaseDesktop]::Close($shell,$appPid)
  }else{
    $a=FocusAddByMouse;RequireFocus $a 'actual Home Add precondition'
    $lib=Nav '资源库';$white=WhiteRail $lib;$aFocus=(Focused $a);$libFocus=(Focused $lib)
    if((Item '' '添加本地视频') -or (Item 'DraftDisplayName')){throw 'Hover navigated or opened a modal without Enter'}
    Key 13
    if($Mode -ceq 'stock'){
      $editor=Wait 'actual baseline erroneously opened draft editor' {Item 'DraftDisplayName'}
      if(!$aFocus -or $libFocus){throw 'Wrong-focus bug was not reproduced in baseline'}
      $cancel=Button '取消';MakeFocus $cancel;Key 13
      $null=Wait 'baseline unsaved draft closed' {!(Item 'DraftDisplayName')}
      Write-Host "RAIL_STOCK_REPRODUCED width=$Width whiteSamples=$white focusedAdd=$aFocus focusedLibrary=$libFocus EnterOpenedDraft=true"
    }else{
      $null=Wait 'one Enter entered Library without opening editor' {IsLibrary}
      Start-Sleep -Milliseconds 450
      if(!(IsLibrary) -or !$libFocus -or $aFocus){throw 'Candidate did not enter the ordinary library by real hover then Enter'}
      Write-Host "RAIL_CANDIDATE_ENTER width=$Width whiteSamples=$white oneEnter=Library noDraft=true"
      Go '设置';$null=Wait 'real settings controls' {Item 'VioraSettingsSeekStep'}
      $first=Button '跟随片源';MakeFocus $first;Key 39;Key 39;Key 39
      $en=Button '英文';RequireFocus $en 'keyboard established third nondefault subtitle choice without activation'
      $id=$en.GetRuntimeId() -join ','
      $lib=Nav '资源库';RequireFocus $lib 'actual Library hover on settings without route change'
      $below=Button '收藏';$rr=$lib.Current.BoundingRectangle;$bb=$below.Current.BoundingRectangle
      if($bb.Y-$rr.Bottom -lt 2){throw 'No actual gap inside rail'}
      $x=[int]($rr.X+[Math]::Min($rr.Width,$rr.Height)*.5);$y=[int](($rr.Bottom+$bb.Y)/2)
      MoveRailCursor $x $y;RequireFocus $lib 'rail gap retains its last focused row'
      $fav=Nav '收藏';RequireFocus $fav 'second actual rail row, no navigation'
      $n=Neutral;MoveRailCursor $n[0] $n[1];RequireFocus $en 'leaving rail restores exact original English control'
      if(($en.GetRuntimeId() -join ',') -cne $id){throw 'Replaced original settings focus peer'}
      # Re-enter, then keyboard Up wins despite Windows receiving another mouse move at the identical pixel.
      $lib=Nav '资源库';RequireFocus $lib 'physical Library before keyboard takeover'
      $pt=RailPoint $lib;MoveRailCursor $pt[0] $pt[1];Key 38
      $homeNav=Button '首页';RequireFocus $homeNav 'keyboard Up moved to Home row'
      MoveRailCursor $pt[0] $pt[1];Start-Sleep -Milliseconds 360;RequireFocus $homeNav 'same physical point cannot steal keyboard focus'
      # Modal: physically hover a known rail row with the real, unsaved, ordinary dialog present.
      Go '首页';$a=FocusAddByMouse;Key 13
      $edit=Wait 'actual unsaved draft modal' {Item 'DraftDisplayName'};MakeFocus $edit
      # Underlying buttons are inaccessible while modal; use previous observed owned top-level rail coordinates.
      MoveRailCursor $pt[0] $pt[1];MoveRailCursor ($pt[0]+2) $pt[1];RequireFocus $edit 'real modal retains its original editor'
      $cancel=Button '取消';MakeFocus $cancel;Key 13
      $null=Wait 'actual modal dismissed without saving' {!(Item 'DraftDisplayName')}
      Go '首页';$a=FocusAddByMouse;$n=Neutral;MoveRailCursor $n[0] $n[1]
      $lib=Button '资源库';$pt=RailPoint $lib
      [WindowsReleaseDesktop]::RailButton($shell,$appPid,$n[0],$n[1],$true)
      try {
        $before=$ae::FocusedElement
        MoveRailCursor $pt[0] $pt[1] $shell $true;MoveRailCursor ($pt[0]+2) $pt[1] $shell $true
        if((Focused $lib) -or ($ae::FocusedElement.GetRuntimeId() -join ',') -cne ($before.GetRuntimeId() -join ',')){throw 'Held drag stole focus'}
        MoveRailCursor $n[0] $n[1] $shell $true
      }finally{[WindowsReleaseDesktop]::EndHeld($shell,$appPid)}
      $a=FocusAddByMouse;$pt=RailPoint (Button '资源库')
      # Fresh separate test-owned Win32 top-level window, no media/device. Keep rail exposed.
      $form=[Windows.Forms.Form]::new()
      try {
        $form.Text='Viora hosted foreground witness';$form.StartPosition='Manual';$form.FormBorderStyle='FixedToolWindow'
        $form.Bounds=[Drawing.Rectangle]::new([int]($client.Right-230),[int]($client.Top+75),170,120)
        $form.Show();$form.Activate();[Windows.Forms.Application]::DoEvents()
        $w=$form.Handle;if($w -eq $shell -or ![WindowsReleaseDesktop]::Owns($w,$PID)){throw 'No separate witness HWND'}
        $null=[WindowsReleaseDesktop]::SetForegroundWindow($w)
        $null=Wait 'genuine foreign foreground, no app popup' {[Windows.Forms.Application]::DoEvents();[WindowsReleaseDesktop]::GetForegroundWindow() -eq $w}
        MoveRailCursor $pt[0] $pt[1] $w;MoveRailCursor ($pt[0]+2) $pt[1] $w
        $form.Close();[Windows.Forms.Application]::DoEvents()
        $null=[WindowsReleaseDesktop]::SetForegroundWindow($shell)
        $null=Wait 'returning to shell with original Add, never library' {([WindowsReleaseDesktop]::GetForegroundWindow() -eq $shell) -and (Focused $a)}
      }finally{$form.Dispose()}
      Write-Host "RAIL_NEGATIVES_PASS width=$Width origin=$id retainedGap=yes trueExitReturn=yes stationary=yes heldDrag=yes unsavedModal=yes otherForegroundHWND=yes"
    }
    NoSavedProfile; CloseOwned; NoSavedProfile
  }
}finally{if($job){$job.Dispose()};$desktop.Dispose()}
