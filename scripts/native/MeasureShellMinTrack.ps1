param([ValidateSet('flutter','stock','candidate')][string]$Mode,[string]$Stage)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_REF -cne 'refs/heads/proof/win-shell-mintrack-8d12814' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_EVENT_NAME -cne 'push' -or ![Environment]::UserInteractive -or (Get-Process -Id $PID).SessionId -le 0 -or (Get-Process -Name 'Viora','Viora.Native.Windows' -ErrorAction SilentlyContinue)){throw 'Fresh hosted Windows desktop only'}
Add-Type -AssemblyName System.Drawing,UIAutomationClient,UIAutomationTypes
$base="$PWD/proof-tools/scripts/native"
Add-Type -Path @("$base/WindowsReleaseDesktop.cs","$base/WindowsExactPlayerHeader.cs","$PSScriptRoot/ShellMinimumProbe.cs") -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
$job=$null;$appId=0;$shell=[IntPtr]::Zero
$known=Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'Viora.NativePreview'
if(Test-Path -LiteralPath $known){throw 'Existing profile not allowed'}
function Await([string]$label,[scriptblock]$check,[int]$ms=5000){
 $sw=[Diagnostics.Stopwatch]::StartNew()
 do{
  if($job -and $null -ne $job.NativeExitCode(0)){throw "Process exited while waiting for $label"}
  $r=&$check;if($r){return $r};Start-Sleep -Milliseconds 80
 }while($sw.ElapsedMilliseconds -lt $ms)
 throw "Timeout: $label"
}
function StartOwned([string]$label){
 $exe=if($Mode -ceq 'flutter'){'Viora.exe'}else{'Viora.Native.Windows.exe'}
 $title=if($Mode -ceq 'flutter'){'Viora'}else{'Viora · 原生预览'}
 $profile=Join-Path $env:RUNNER_TEMP ("mintrack-"+$label)
 if(Test-Path -LiteralPath $profile){throw 'Existing isolated profile'}
 $script:job=[WindowsReleaseDesktop+Launch]::new((Join-Path $Stage $exe),$Stage,$profile)
 $script:appId=$job.Process.Id
 $script:shell=Await 'unique real shell' {
   $w=@([WindowsReleaseDesktop]::Windows()|Where-Object {[WindowsReleaseDesktop]::Owns($_,$appId) -and [WindowsReleaseDesktop]::Title($_) -ceq $title})
   if($w.Count -gt 1){throw 'Ambiguous owned shell'};if($w.Count -eq 1){$w[0]}
 } 30000
 $null=[WindowsReleaseDesktop]::SetForegroundWindow($shell)
 $null=Await 'Shell foreground' {[WindowsReleaseDesktop]::GetForegroundWindow() -eq $shell}
 Start-Sleep -Milliseconds 750
 Write-Host "LAUNCH mode=$Mode fixture=$label $([ShellMinimumProbe]::Geometry($shell,$appId)) work=$([ShellMinimumProbe]::Work())"
}
function EndOwned {
 if(![WindowsReleaseDesktop]::Close($shell,$appId)){throw 'Cannot close Shell'}
 $code=$job.NativeExitCode(6000)
 if($null -eq $code -or $code -ne 0){throw "Unexpected normal exit: $code"}
 $job.Dispose();$script:job=$null
}
function Place([IntPtr]$window){
 [ShellMinimumProbe]::Position($window,$appId,1250,730)
 $null=Await 'known restored/pre-drag outer rectangle' {$r=[ShellMinimumProbe]::Outer($window,$appId);$r.Width -eq 1250 -and $r.Height -eq 730}
}
function VerifyShell {
 $dpi=[ShellMinimumProbe]::Dpi($shell,$appId)
 if($dpi -ne 96){throw "Hosted comparison is explicitly 96 DPI, observed $dpi"}
 foreach($ht in @(11,15,17)){
  Place $shell
  $v=[ShellMinimumProbe]::Drag($shell,$appId,$ht,736,420)
  if($Mode -ceq 'stock'){
   if(($ht -ne 15 -and $v.Width -ge 960) -or ($ht -ne 11 -and $v.Height -ge 540)){throw "Unmodified native does not reproduce below-minimum drag: $ht $v"}
  }else{
   if(($ht -ne 15 -and $v.Width -ne 960) -or ($ht -ne 11 -and $v.Height -ne 540)){throw "Old/candidate external track bound is not exactly 960x540 on active axes: $ht $v"}
  }
 }
 # A genuine drag back outward must work; presenter may not freeze the window at minimum.
 $v=[ShellMinimumProbe]::Drag($shell,$appId,17,1110,680)
 if([Math]::Abs($v.Width-1110) -gt 1 -or [Math]::Abs($v.Height-680) -gt 1){throw "Failed larger real drag: $v"}
 [ShellMinimumProbe]::MaxRestore($shell,$appId)
 Write-Host "SHELL_DRAG_PASS mode=$Mode axes=right,bottom,corner growth=yes maximizeRestore=yes dpi=$dpi"
}
function VerifyPlayer {
 $null=Await 'foreground Shell before opening ordinary player' {[WindowsReleaseDesktop]::OwnsLibraryKeyboard($shell,$appId)}
 [WindowsReleaseDesktop]::OpenHomeShortcut($shell,$appId)
 $player=Await 'separate normal Player HWND' {
   $wins=@([WindowsReleaseDesktop]::Windows()|Where-Object {[WindowsReleaseDesktop]::Owns($_,$appId) -and [WindowsReleaseDesktop]::Title($_) -ceq 'Viora · 本地播放预览' -and $_ -ne $shell})
   if($wins.Count -gt 1){throw 'Ambiguous player'};if($wins.Count -eq 1){$wins[0]}
 } 20000
 $picker=Await 'visible named picker owned by the separate Player' {
   $fg=[WindowsReleaseDesktop]::GetForegroundWindow()
   if([WindowsReleaseDesktop]::Title($fg) -cin @('Open','Open a file','Select a file') -and [WindowsReleaseDesktop]::PickerTarget($fg,$appId,$player)){$fg}
 } 16000
 # Wait for a real, enabled Cancel button instead of sending Escape too early
 # to a newly created dialog that may not yet be ready to dismiss.
 $ae=[Windows.Automation.AutomationElement]
 $cancel=Await 'unique enabled visible Cancel target' {
   $root=$ae::FromHandle($picker)
   $cond=[Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
     [Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty,[Windows.Automation.ControlType]::Button),
     [Windows.Automation.PropertyCondition]::new($ae::NameProperty,'Cancel')))
   $buttons=@($root.FindAll([Windows.Automation.TreeScope]::Descendants,$cond) | Where-Object {$_.Current.IsEnabled -and !$_.Current.IsOffscreen -and $_.Current.ProcessId -eq $appId})
   if($buttons.Count -gt 1){throw 'Ambiguous owned Cancel'}
   if($buttons.Count -eq 1){$buttons[0]}
 } 9000
 if(![WindowsReleaseDesktop]::PickerTarget($picker,$appId,$player)){throw 'Picker lost owner/foreground before Cancel'}
 $invoke=[Windows.Automation.InvokePattern]$cancel.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
 $invoke.Invoke()
 $null=Await 'Cancel actually dismissed owned picker' {$picker -notin [WindowsReleaseDesktop]::Windows()} 8000
 $openDialogs=@([WindowsReleaseDesktop]::Windows()|Where-Object {[WindowsReleaseDesktop]::OwnedDialog($_,$player)})
 if($openDialogs.Count -ne 0 -or $player -notin [WindowsReleaseDesktop]::Windows() -or ![WindowsReleaseDesktop]::Owns($player,$appId)){throw 'Player is missing or still modal'}
 $null=[WindowsReleaseDesktop]::SetForegroundWindow($player)
 $null=Await 'actual separate Player foreground before drag' {[WindowsReleaseDesktop]::GetForegroundWindow() -eq $player}
 Write-Host "PLAYER_PREP mode=$Mode owner=$appId player=$player picker=$picker dismissed=true foreground=$([WindowsReleaseDesktop]::GetForegroundWindow())"
 $before=[ShellMinimumProbe]::Outer($shell,$appId)
 Place $player
 $v=[ShellMinimumProbe]::Drag($player,$appId,17,736,420)
 if($v.Width -ge 960 -or $v.Height -ge 540 -or [ShellMinimumProbe]::Outer($shell,$appId) -ne $before){throw 'Shell constraint leaked or shell changed'}
 if(![WindowsReleaseDesktop]::Close($player,$appId)){throw 'Cannot close exact empty Player'}
 $null=Await 'back to foreground Shell' {[WindowsReleaseDesktop]::GetForegroundWindow() -eq $shell}
 Write-Host "PLAYER_DRAG_PASS mode=$Mode actual=$v no_file_selected=yes"
}
$desktop=[WindowsExactPlayerHeader+CaptureDesktop]::new();$fail=@()
try{
 StartOwned 'normal'
 try{VerifyShell}catch {$fail+=('shell: '+$_.Exception.Message);Write-Warning $fail[-1]}
 if($Mode -cne 'flutter'){
  try{VerifyPlayer}catch {$fail+=('player: '+$_.Exception.Message);Write-Warning $fail[-1]}
 }
 EndOwned
 $small=$null
 try{
  $small=[ShellMinimumProbe+Small]::new()
  StartOwned 'small'
  $r=[ShellMinimumProbe]::Outer($shell,$appId);$work=[ShellMinimumProbe]::Work()
  if($Mode -cne 'flutter'){
   # Both new and previous native startup must fit the physical work area, not overflow
   # to meet the normal 960-DIP contract. Compare with the actual fitted placement.
   $fit=[Math]::Min($work.Width/1600.0,$work.Height/900.0)
   $w=[int][Math]::Floor(1600*$fit);$h=[int][Math]::Floor(900*$fit)
   if(!$work.Contains($r) -or [Math]::Abs($r.Width-$w) -gt 1 -or [Math]::Abs($r.Height-$h) -gt 1){throw "Lost whole-window small-workarea placement: $r in $work expected=$w,$h"}
  }
  Write-Host "SMALL_WORKSPACE mode=$Mode actual=$r work=$work"
  EndOwned
 }catch{$fail+=('small: '+$_.Exception.Message);Write-Warning $fail[-1]}finally{if($job){$job.Dispose();$job=$null};if($small){$small.Dispose()}}
 if($fail.Count){throw ($fail -join '; ')}
 if(Test-Path -LiteralPath $known){throw 'Real runner profile written'}
}finally{if($job){$job.Dispose()};$desktop.Dispose()}
