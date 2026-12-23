param([ValidateSet('flutter','stock','candidate')][string]$Mode,[ValidateSet(960,1600)][int]$Width,[string]$Stage)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REF -cne 'refs/heads/proof/win-seek-choice-1677769' -or $env:GITHUB_EVENT_NAME -cne 'push' -or ![Environment]::UserInteractive -or (Get-Process -Id $PID).SessionId -le 0 -or (Get-Process -Name 'Viora','Viora.Native.Windows' -ErrorAction SilentlyContinue)){throw 'Requires a fresh isolated hosted Windows desktop'}
$base="$PWD/proof-tools/scripts/native"
Add-Type -AssemblyName System.Drawing,UIAutomationClient,UIAutomationTypes
Add-Type -Path @("$base/WindowsReleaseDesktop.cs","$base/WindowsExactPlayerHeader.cs","$PSScriptRoot/SeekChooserProof.cs") -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
# Parse and resolve literal type names in the actual Desktop PowerShell host before any UI actions.
$tokens=$null;$errors=$null
$ast=[System.Management.Automation.Language.Parser]::ParseFile($PSCommandPath,[ref]$tokens,[ref]$errors)
if($errors.Length -ne 0){throw ('Desktop PowerShell parse errors: '+($errors -join '; '))}
$types=$ast.FindAll({param($node) $node -is [System.Management.Automation.Language.TypeConstraintAst] -or $node -is [System.Management.Automation.Language.TypeExpressionAst]},$true)
foreach($tn in $types){if($null -eq $tn.TypeName.GetReflectionType()){throw ('Unresolved Desktop PowerShell type: '+$tn.TypeName.FullName)}}
$desktop=[WindowsExactPlayerHeader+CaptureDesktop]::new()
$known=Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'Viora.NativePreview'
$profile=Join-Path $env:RUNNER_TEMP 'viora-seek-reference'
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
  Write-Host "SEEK_CLIENT mode=$Mode w=$Width h=$height actual=$($client.Width)x$($client.Height) owner=$appPid @96DPI"
}
function CloseOwned {
  if(![WindowsReleaseDesktop]::Close($shell,$appPid)){throw 'Failed to close owned shell'}
  $exitCode=$job.NativeExitCode(9000)
  if($null -eq $exitCode -or $exitCode -ne 0){throw "App did not exit normally: $exitCode"}
  $job.Dispose();$script:job=$null
}
function Key([int]$vk){[WindowsReleaseDesktop]::SeekProofKey($shell,$appPid,[System.UInt16]$vk)}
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
function Settings {
  $n=Wait 'ordinary Settings navigation' {Item '' '设置'};MakeFocus $n;Key 13
  $s=Wait 'actual native seek setting' {Item 'VioraSettingsSeekStep'};return $s
}
function Tally{($watch|ForEach-Object {$_.Count}|Measure-Object -Sum).Sum}
function CountIs([int]$n,[string]$tag){
  Start-Sleep -Milliseconds 280
  $v=Tally;if($v -ne $n){throw "Real seek save attempts at $tag expected $n, got $v"}
}
function SeekFile {
  $p=@(@($known,$iso)|ForEach-Object {Join-Path $_ 'seek-step-v1'}|Where-Object {Test-Path -LiteralPath $_ -PathType Leaf})
  if($p.Count -gt 1){throw 'Extra preview preference'};if($p.Count -eq 1){$p[0]}
}
function Current([int]$v){
  $q=Item 'VioraSettingsSeekStep'
  if($q -and $q.Current.Name -ceq ('快进 / 快退步长：'+$v+' 秒') -and $q.Current.ItemStatus -ceq ('当前 '+$v+' 秒') -and $q.Current.HelpText -clike '*下次打开视频时生效。'){$q}
}
function OpenMenu {
  $row=Wait 'enabled seek row' {Item 'VioraSettingsSeekStep'};MakeFocus $row;Key 13
  $null=Wait 'visible native menu peers' {(Item 'VioraSettingsSeekOption5') -and (Item 'VioraSettingsSeekOption30')}
}
function OptionSet([int]$expected){
  $checked=@();$bounds=@()
  foreach($v in @(5,10,15,30)){
    $e=Item ("VioraSettingsSeekOption"+$v)
    if(!$e -or $e.Current.Name -cne ("$v 秒")){throw "Missing or wrong real menu item $v"}
    $pat=$null
    if($e.TryGetCurrentPattern([Windows.Automation.TogglePattern]::Pattern,[ref]$pat)){$selected=($pat.Current.ToggleState -eq [Windows.Automation.ToggleState]::On)}
    elseif($e.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern,[ref]$pat)){$selected=$pat.Current.IsSelected}
    else{throw "Real $v option has neither native toggle nor selection semantics"}
    if($selected){$checked+=$v};$rect=$e.Current.BoundingRectangle
    if($rect.Width -lt 60 -or $rect.Height -lt 12 -or $rect.Top -lt $client.Top -or $rect.Bottom -gt $client.Bottom+1){throw 'Popup clipped in the owned window'}
    $bounds+=("$v="+$rect.X+','+$rect.Y+','+$rect.Width+','+$rect.Height)
  }
  if($checked.Count -ne 1 -or $checked[0] -ne $expected){throw ('Actual radio check '+($checked -join ',')+' expected '+$expected)}
  Write-Host ("SEEK_RADIOS checked="+$expected+" screen="+($bounds -join ';'))
}
function SelectOption([int]$v){
  $choice=Item ("VioraSettingsSeekOption"+$v);MakeFocus $choice;Key 13
  $null=Wait 'closed flyout after one real Enter' {!(Item 'VioraSettingsSeekOption5')}
}
function Returned([int]$v){
  $null=Wait "original owning selector focus and value $v" { $q=Current $v;if($q){Focused $q}}
}
function ParseOld {
  $script:serial++;$dir=Join-Path $profile 'Temp'
  [IO.File]::WriteAllText((Join-Path $dir 'seek-request.txt'),[string]$serial)
  $res=Join-Path $dir ('seek-response-'+$serial+'.json')
  $null=Wait 'unique legacy observer' {Test-Path -LiteralPath $res -PathType Leaf} 3500
  $r=Get-Content -LiteralPath $res -Raw -Encoding UTF8|ConvertFrom-Json
  if($r.n -ne $serial -or $r.pid -ne $appPid){throw 'Stale legacy observer'}
  if(!$r.ready){throw ('Legacy observer: '+$r.reason)}
  if($r.width -ne $Width -or $r.height -ne $height){throw 'Wrong legacy client dimension'};return $r
}
function PointAt([int]$x,[int]$y){[WindowsReleaseDesktop]::PointAtLibraryRow($shell,$appPid,$x,$y);Start-Sleep -Milliseconds 100}
function ClickRect($r,[bool]$rail=$false){
  $offset=if($rail){[Math]::Min($r[2],$r[3])*.5}else{$r[2]*.70}
  $x=[int]($client.X+$r[0]+$offset);$y=[int]($client.Y+$r[1]+$r[3]*.50)
  PointAt $x $y;[WindowsReleaseDesktop]::ClickLibraryRow($shell,$appPid,$x,$y)
  Start-Sleep -Milliseconds 350
}
try {
  Launch
  if($Mode -ceq 'flutter'){
    Start-Sleep -Milliseconds 900
    $r=ParseOld;if($r.page -cne 'home'){throw 'Ordinary Flutter did not start at Home'}
    ClickRect $r.nav $true
    $r=Wait 'old ordinary Playback seek control' {$x=ParseOld;if($x.page -ceq 'settings' -and $x.PSObject.Properties['row']){$x}}
    if(!$r.compact -or $r.selected -ne 10){throw 'Legacy profile is not clean compact desktop Playback'}
    for($k=0;$k -lt 45;$k++){
      $c=$r.clip;$a=$r.row;$cy=$a[1]+$a[3]/2
      if($cy -gt $c[1]+18 -and $cy -lt $c[1]+$c[3]-18){break}
      $x=[int]($client.X+$c[0]+$c[2]*.66);$y=[int]($client.Y+$c[1]+$c[3]*.55);PointAt $x $y
      $d=if($cy -ge $c[1]+$c[3]-18){-120}else{120}
      [WindowsReleaseDesktop]::SeekProofWheel($shell,$appPid,$x,$y,$d)
      Start-Sleep -Milliseconds 165;$r=ParseOld
    }
    if($cy -le $c[1]+18 -or $cy -ge $c[1]+$c[3]-18){throw 'Seek row never scrolled into view'}
    ClickRect $r.row
    $r=Wait 'old real four-choice popup' {$a=ParseOld;if($a.menu.Count -eq 4){$a}}
    $values=@($r.menu|ForEach-Object {$_.value});$selected=@($r.menu|Where-Object {$_.check})
    if(($values -join ',') -cne '5 秒,10 秒,15 秒,30 秒' -or $selected.Count -ne 1 -or $selected[0].value -cne '10 秒' -or $r.selected -ne 10){throw 'Old real choices or no-write-open value wrong'}
    Write-Host ('SEEK_LEGACY_OPTIONS '+($r.menu|ConvertTo-Json -Compress)+' actual row='+($r.row -join ','))
    # Barrier is explicitly dismissible. Click inside the owned window outside menu and without hitting a real option.
    $mx=$r.menu[0].rect[0];$fixedX=$r.clip[0]+5
    if($fixedX -ge $mx-4){throw 'No owned barrier point'}
    ClickRect @($fixedX,$r.menu[0].rect[1]+3,2,2)
    $r=Wait 'legacy dismissal, current still ten' {$a=ParseOld;if(!$a.menu.Count -and $a.selected -eq 10){$a}}
    ClickRect $r.row
    $r=Wait 'reopened old 4 choices' {$a=ParseOld;if($a.menu.Count -eq 4){$a}}
    ClickRect ($r.menu|Where-Object {$_.value -ceq '30 秒'}).rect
    $null=Wait 'legacy changed only on explicit choice' {$a=ParseOld;(!$a.menu.Count -and $a.selected -eq 30)}
    Write-Host 'SEEK_LEGACY_PASS actual old Settings open → inspect → dismiss unchanged → directly choose 30 seconds'
    # The stable desktop can close to tray; disposal owns only this fresh job.
  }else{
    # These two directories began absent; create only the disposable test watch roots, never a preference file.
    foreach($dir in @($known,$iso)){[void][IO.Directory]::CreateDirectory($dir);$watch+=([SeekTransactions]::new($dir))}
    $null=Settings;$q=Wait 'ten second default' {Current 10}
    if(SeekFile){throw 'Settings navigation created the preference'};CountIs 0 'launch'
    if($Mode -ceq 'stock'){
      MakeFocus $q;Key 13
      $null=Wait 'stock directly writes fifteen seconds' { $p=SeekFile;if($p -and (Current 15) -and [IO.File]::ReadAllText($p).Trim() -ceq '15'){$true}}
      if(Item 'VioraSettingsSeekOption5'){throw 'Stock unexpectedly has picker'};CountIs 1 'stock single activation';CloseOwned
      Write-Host 'SEEK_STOCK_REPRODUCED fresh value 10; one Enter wrote 15 without first asking which value'
    }else{
      OpenMenu;OptionSet 10
      # Genuine arrow input changes keyboard focus, never selection or disk.
      $first=Item 'VioraSettingsSeekOption5';MakeFocus $first;Key 40
      $null=Wait 'arrow truly moved focus to next radio' {Focused (Item 'VioraSettingsSeekOption10')}
      OptionSet 10;CountIs 0 'open+direction'
      Key 27;Returned 10;CountIs 0 'Escape'
      OpenMenu;OptionSet 10;SelectOption 10;Returned 10;CountIs 0 'choose already-selected option'
      if(SeekFile){throw 'A cancelled/same-value attempt created the setting'}
      OpenMenu;SelectOption 30;Returned 30
      $path=Wait 'one nondefault actual file' {$p=SeekFile;if($p -and [IO.File]::ReadAllText($p).Trim() -ceq '30'){$p}}
      CountIs 1 'direct 10 to 30';$before=[IO.File]::GetLastWriteTimeUtc($path);$bytes=[Convert]::ToBase64String([IO.File]::ReadAllBytes($path))
      CloseOwned;Launch;$null=Settings;$q=Wait 'saved value survives fresh process' {Current 30}
      OpenMenu;OptionSet 30;Key 27;Returned 30;CountIs 1 'restart'
      # Deny atomic replacement of just this test-owned destination; no ACL or system changes.
      $held=[IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
      try {
        OpenMenu;SelectOption 5
        $null=Wait 'visible useful save error, earlier value still active' {
          $cond=[Windows.Automation.PropertyCondition]::new($ae::NameProperty,'保存失败，播放仍使用此前的设置。')
          $e=$ui.FindFirst($ts,$cond);$e -and !$e.Current.IsOffscreen -and (Current 30)
        }
        Returned 30
      }finally{$held.Dispose()}
      if([IO.File]::GetLastWriteTimeUtc($path) -ne $before -or [Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) -cne $bytes){throw 'Failed save changed previous bytes/time'}
      CountIs 2 'one failed write';OpenMenu;OptionSet 30;Key 27;Returned 30;CloseOwned
      if(@(@($known,$iso)|ForEach-Object {Get-ChildItem -LiteralPath $_ -Force}|Where-Object {$_.FullName -cne $path}).Count){throw 'Unexpected extra native settings output'}
      Write-Host 'SEEK_CHOOSER_PASS no change on open/navigation/Esc/reselection; one real write for 30; remembered after restart; refused replacement reported and retained 30; focus returned'
    }
  }
}finally{foreach($w in $watch){$w.Dispose()};if($job){$job.Dispose()};$desktop.Dispose()}
