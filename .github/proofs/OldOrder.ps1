[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('PrepareLegacy','Capture')][string]$Phase)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$oldSha='bff4dbf6e10d79bee4f220e919477af76dce3feb'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
   $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
   $env:GITHUB_REF -cne 'refs/heads/proof/dec23-draft-order' -or
   $env:GITHUB_EVENT_NAME -cne 'push' -or $env:GITHUB_JOB -cne 'legacy'){
   throw 'The zero-server Library proof only runs on the isolated disposable hosted worker.'
}
$base=(Resolve-Path -LiteralPath $env:PROOF_ROOT).Path
$old=(Resolve-Path -LiteralPath (Join-Path $base 'legacy-reference')).Path
if((git -C $old rev-parse HEAD).Trim() -cne $oldSha){throw 'Wrong published legacy source.'}
$utf8=[Text.UTF8Encoding]::new($false)
if($Phase -eq 'PrepareLegacy'){
    if(@(git -C $old status --porcelain).Count -ne 0){throw 'Legacy scratch checkout initially dirty.'}
    $path=Join-Path $old 'lib\app\router.dart'
    $code=[IO.File]::ReadAllText($path)
    $from='return GoRouter('
    if([Regex]::Matches($code,[Regex]::Escape($from)).Count -ne 1){throw 'Legacy bootstrap route anchor drifted.'}
    [IO.File]::WriteAllText($path,$code.Replace($from,($from+[char]10+"    initialLocation: '/library',")),$utf8)
    $helper=Join-Path $base '.github/proofs/OldOrder.dart'
    [IO.File]::WriteAllText((Join-Path $old 'lib\ci_owned_empty_library.dart'),[IO.File]::ReadAllText($helper),$utf8)
    exit 0
}
if($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
   [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0){throw 'Exact evidence needs hosted STA desktop.'}
$changed=@(git -C $old diff --name-only)
if($changed.Count -ne 1 -or $changed[0] -cne 'lib/app/router.dart'){throw 'Legacy renderer changed outside scratch location seed.'}
foreach($kind in @([Environment+SpecialFolder]::ApplicationData,[Environment+SpecialFolder]::LocalApplicationData)){
    $known=[Environment]::GetFolderPath($kind)
    $ownerRoot=[IO.Path]::GetFullPath($env:USERPROFILE).TrimEnd('\')+'\'
    if(-not $known.StartsWith($ownerRoot,[StringComparison]::OrdinalIgnoreCase)){throw 'Runner known folder is not isolated.'}
    foreach($folder in @('Viora','Viora.NativePreview','Viora.Native.Windows')){
       if(Test-Path -LiteralPath (Join-Path $known $folder)){throw 'A pre-existing Viora profile was found.'}
    }
}
if(Get-Process -Name 'Viora','Viora.Native.Windows' -ErrorAction SilentlyContinue){throw 'Expected no other Viora process.'}
$control=Join-Path $env:RUNNER_TEMP 'viora-exact-empty-library-control'
$out=Join-Path $env:RUNNER_TEMP 'viora-matched-empty-library'
foreach($folder in @($control,$out)){
    if(Test-Path -LiteralPath $folder){throw 'Proof root is not new.'}
    [void](New-Item -ItemType Directory -Path $folder)
}
$flutterProfile=Join-Path $control 'flutter-profile'
$flutterTemp=Join-Path $flutterProfile 'Temp'
[void](New-Item -ItemType Directory -Path $flutterTemp -Force)
[IO.File]::WriteAllText((Join-Path $flutterTemp 'owned-empty-library'),'isolated-hosted-empty-library-v1',$utf8)
$flutterBuild=Join-Path $old 'build\windows\x64\runner\Release'
Add-Type -AssemblyName System.Drawing,UIAutomationClient,UIAutomationTypes
Add-Type -Path @((Join-Path $base 'helpers/scripts/native/WindowsLibraryProofDesktop.cs'),(Join-Path $base 'helpers/scripts/native/WindowsExactPlayerHeader.cs'),(Join-Path $base '.github/proofs/OrderInput.cs')) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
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
function Read-Flutter([Diagnostics.Process]$Owner,[string]$Leaf){
    Wait-Proof $Owner $Leaf 20 {
        $err=Join-Path $flutterTemp 'flutter-library-error.json'
        if(Test-Path -LiteralPath $err){
           $failure=ConvertFrom-Json ([IO.File]::ReadAllText($err))
           throw ('Legacy UI proof: '+$failure.message)
        }
        $file=Join-Path $flutterTemp $Leaf
        if(Test-Path -LiteralPath $file){
            $v=ConvertFrom-Json ([IO.File]::ReadAllText($file))
            if($v.pid -ne $Owner.Id -or $v.route -cne '/library'){throw 'Legacy proof identity or zero-server route changed.'}
            return $v
        }
    }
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
function Step([string]$action){
 $part=$width.ToString()+'-'+$action
 [IO.File]::WriteAllText((Join-Path $flutterTemp ($part+'.go')),'1',$utf8)
 Read-Flutter $owner ($part+'.json')
}
function Point($r,[bool]$right){
 $x=[int]($client.Left+$r.left+$r.width/2);$y=[int]($client.Top+$r.top+$r.height/2)
 if($x -lt $client.Left -or $x -ge $client.Right -or $y -lt $client.Top -or $y -ge $client.Bottom){throw 'Old target clipped.'}
 [WindowsReleaseDesktop]::PointAtLibraryRow($win,$owner.Id,$x,$y)
 if($right){[WindowsReleaseDesktop]::MoveProofRight($win,$owner.Id,$x,$y)}else{[WindowsReleaseDesktop]::ClickLibraryRow($win,$owner.Id,$x,$y)}
}
$desktop=[WindowsExactPlayerHeader+CaptureDesktop]::new()
try{
 $runner=[WindowsReleaseDesktop+Launch]::new((Join-Path $flutterBuild 'Viora.exe'),$flutterBuild,$flutterProfile)
 try{
  $owner=$runner.Process; $null=Read-Flutter $owner 'ready.json'
  $win=Find-Window $owner 'Viora';[void][WindowsReleaseDesktop]::ShowWindow($win,9);[void][WindowsReleaseDesktop]::SetForegroundWindow($win)
  Start-Sleep -Milliseconds 300
  foreach($width in @(960,1600)){
   $height=if($width -eq 960){540}else{900}
   for($i=0;$i -lt 3;$i++){[WindowsExactPlayerHeader]::Resize($win,$owner.Id,$width,$height);Start-Sleep -Milliseconds 300;if([WindowsExactPlayerHeader]::HasClientSize($win,$owner.Id,$width,$height)){break}}
   if(-not [WindowsExactPlayerHeader]::HasClientSize($win,$owner.Id,$width,$height)){throw 'Legacy viewport mismatch.'}
   $client=[WindowsExactPlayerHeader]::ClientOnScreen($win,$owner.Id,$width,$height)
   $rows=Step 'rows'
   [WindowsReleaseDesktop]::MoveProofKey($win,$owner.Id,1);$null=Step 'first';[WindowsReleaseDesktop]::MoveProofKey($win,$owner.Id,2);$null=Step 'first-closed'
   Point $rows.last $true;$null=Step 'last';[WindowsReleaseDesktop]::MoveProofKey($win,$owner.Id,2);$null=Step 'last-closed'
   Point $rows.middle $true;$menu=Step 'middle';Point $menu.before $false;$changed=Step 'middle-closed'
   if($changed.order -cne '102'){throw 'Actual old reorder not observed.'}
   Point $changed.moved $true;$menu=Step 'back';Point $menu.after $false;$back=Step 'back-closed'
   if($back.order -cne '012'){throw 'Old roundtrip not observed.'}
   Write-Output "OLD_ORDER_PASS $width"
  }
  if(-not [WindowsReleaseDesktop]::Close($win,$owner.Id) -or $runner.NativeExitCode(6000) -ne 0){throw 'Old app close failed.'}
 }finally{$runner.Dispose()}
}finally{$desktop.Dispose()}
