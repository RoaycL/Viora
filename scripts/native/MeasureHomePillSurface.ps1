[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$StableBuild,
    [Parameter(Mandatory)][string]$NativeBuild,
    [Parameter(Mandatory)][string]$CandidateBuild,
    [Parameter(Mandatory)][ValidateSet('normal','reduced','contrast')][string]$mode
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or
    $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:GITHUB_REF -cne 'refs/heads/proof/home-pill-surface-1677769' -or
    $env:GITHUB_EVENT_NAME -cne 'push' -or $env:GITHUB_JOB -cne 'home-pill') {
    throw 'Exact empty Home capture is only for the isolated hosted parity branch.'
}
# Path providers may resolve real Windows known folders despite process env overrides.
# Never use or clear a pre-existing profile, even on a disposable worker.
foreach ($kind in @([Environment+SpecialFolder]::ApplicationData, [Environment+SpecialFolder]::LocalApplicationData)) {
    $known = [Environment]::GetFolderPath($kind)
    $userRoot = [IO.Path]::GetFullPath($env:USERPROFILE).TrimEnd('\') + '\'
    if ([string]::IsNullOrWhiteSpace($known) -or
        -not $known.StartsWith($userRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The runner application data folders are not isolated to the fresh runner profile.'
    }
    foreach ($name in @('Viora', 'Viora.NativePreview', 'Viora.Native.Windows')) {
        if (Test-Path -LiteralPath (Join-Path $known $name)) { throw 'A known-folder app profile is not fresh.' }
    }
}
if (Get-Process -Name 'Viora', 'Viora.Native.Windows' -ErrorAction SilentlyContinue) {
    throw 'Expected no existing Viora process on the isolated desktop.'
}
$out = Join-Path $env:RUNNER_TEMP ('viora-pill-'+$mode)
if (Test-Path -LiteralPath $out) { throw 'Evidence directory already exists.' }
[void](New-Item -ItemType Directory -Path $out)
Add-Type -Path @((Join-Path "$PWD/proof-tools/scripts/native" 'WindowsReleaseDesktop.cs'),
    (Join-Path "$PWD/proof-tools/scripts/native" 'WindowsExactEmptyHome.cs')) -ReferencedAssemblies @('System.dll', 'System.Core.dll', 'System.Drawing.dll')
Add-Type -AssemblyName System.Drawing,UIAutomationClient,UIAutomationTypes
$nativeTitle = 'Viora ' + [char]0x00b7 + ' ' + (-join @([char]0x539f, [char]0x751f, [char]0x9884, [char]0x89c8))
$apps = @(
    @{Name='flutter'; Build=$StableBuild; Exe='Viora.exe'; Title='Viora'},
    @{Name='stock'; Build=$NativeBuild; Exe='Viora.Native.Windows.exe'; Title=$nativeTitle},
    @{Name='candidate'; Build=$CandidateBuild; Exe='Viora.Native.Windows.exe'; Title=$nativeTitle}
)
if($mode -ceq 'contrast'){ $apps = @($apps|Where-Object {$_.Name -cne 'flutter'}) }
$ae = [Windows.Automation.AutomationElement]
$buttonType = [Windows.Automation.ControlType]::Button
function Find-HomeButton($root, [int]$ownerPid, [string]$name) {
    $cond = [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
        [Windows.Automation.PropertyCondition]::new($ae::NameProperty, $name),
        [Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty, $ownerPid),
        [Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty, $buttonType),
        [Windows.Automation.PropertyCondition]::new($ae::IsOffscreenProperty, $false)
    ))
    $matches = @($root.FindAll([Windows.Automation.TreeScope]::Descendants, $cond) |
       Where-Object { -not $_.Current.BoundingRectangle.IsEmpty })
    if ($matches.Count -gt 1) { throw "Ambiguous owned button: $name" }
    if ($matches.Count -eq 1) { return $matches[0] }
}
function Wait-Probe($owner, [string]$step, [scriptblock]$predicate) {
    $limit = [Diagnostics.Stopwatch]::StartNew()
    while ($limit.Elapsed.TotalSeconds -lt 8) {
        if ($owner.HasExited) { throw "Owned app exited: $step" }
        try {
            $value = & $predicate
            if ($null -ne $value -and $value -ne $false) { return $value }
        } catch [Windows.Automation.ElementNotAvailableException] {}
        Start-Sleep -Milliseconds 100
    }
    throw "No comparable UIA peer/focus for: $step"
}
function Owns-Focus($node, [int]$ownerPid) {
    $focused = $ae::FocusedElement
    return ($null -ne $focused -and $focused.Current.ProcessId -eq $ownerPid -and
        $focused.Current.Name -ceq $node.Current.Name -and
        ($focused.GetRuntimeId() -join ',') -ceq ($node.GetRuntimeId() -join ',') -and
        $node.Current.HasKeyboardFocus -and $node.Current.IsEnabled -and -not $node.Current.IsOffscreen)
}
$script:oldSerial=0
function Get-OldState($profile,$owner,$size) {
    if ($owner.HasExited) {throw 'Flutter exited before responding.'}
    $script:oldSerial++
    $tmp=Join-Path $profile 'Temp'
    $req=Join-Path $tmp 'hover-request.txt'
    [IO.File]::WriteAllText($req,[string]$script:oldSerial,[Text.Encoding]::ASCII)
    $file=Join-Path $tmp ("hover-response-{0}.json" -f $script:oldSerial)
    $sw=[Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $file -PathType Leaf) -and $sw.ElapsedMilliseconds -lt 4000) {Start-Sleep -Milliseconds 45}
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) {throw "No owned Flutter observer response (nonce $script:oldSerial)."}
    $v=Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($v.serial -ne $script:oldSerial -or $v.pid -ne $owner.Id) {throw 'Stale/wrong-owner Flutter response'}
    if (!$v.ready) {throw ("Flutter role observation unavailable: " + $v.reason)}
    if ($v.width -ne $size.w -or $v.height -ne $size.h) {throw ("Flutter view/Win32 client differ: " + $v.width + 'x' + $v.height)}
    return $v
}
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.ComponentModel;
public static class DisplayPrefs {
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    public struct HC { public uint size, flags; public IntPtr scheme; }
    [DllImport("user32",EntryPoint="SystemParametersInfoW",SetLastError=true)] static extern bool Read(uint a,uint u,out int b,uint flags);
    [DllImport("user32",EntryPoint="SystemParametersInfoW",SetLastError=true)] static extern bool Set(uint a,uint u,IntPtr b,uint flags);
    [DllImport("user32",EntryPoint="SystemParametersInfoW",SetLastError=true)] static extern bool Contrast(uint a,uint u,ref HC h,uint flags);
    static void Check(bool ok){ if(!ok) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    public static bool Motion(){ int b;Check(Read(0x1042,0,out b,0));return b!=0; }
    public static void Motion(bool enabled){Check(Set(0x1043,0,new IntPtr(enabled?1:0),3));if(Motion()!=enabled)throw new Exception("SPI animation change not applied");}
    static HC Info(){var h=new HC();h.size=(uint)Marshal.SizeOf(h);Check(Contrast(0x42,h.size,ref h,0));return h;}
    public static bool High(){ return (Info().flags & 1)!=0; }
    public static void High(bool enabled){var h=Info();if(enabled)h.flags|=1;else h.flags&=~1U;
      Check(Contrast(0x43,h.size,ref h,3));if(High()!=enabled)throw new Exception("SPI contrast change not applied");}
}
'@
function RectFor($node,$origin) {
    $r=$node.Current.BoundingRectangle
    return ,@(($r.Left-$origin.X),($r.Top-$origin.Y),$r.Width,$r.Height)
}
function Ink($window,$owner,$size,$app,$r) {
    $image=[WindowsExactEmptyHome]::Capture($window,$owner.Id,$size.w,$size.h)
    try {
        $x0=[int][Math]::Max(0,[Math]::Floor($r[0])-4); $x1=[int][Math]::Min($size.w-1,[Math]::Ceiling($r[0]+$r[2]*1.05)+3)
        $y0=[int][Math]::Max(0,[Math]::Floor($r[1])-3); $y1=[int][Math]::Min($size.h-1,[Math]::Ceiling($r[1]+$r[3])+3)
        $bright=0; $mx=$size.w;$my=$size.h;$xx=-1;$yy=-1
        $bytes=[Collections.Generic.List[byte]]::new()
        for($y=$y0;$y -le $y1;$y++){for($x=$x0;$x -le $x1;$x++){
            $p=$image.GetPixel($x,$y)
            $bytes.Add($p.R);$bytes.Add($p.G);$bytes.Add($p.B)
            if($p.R -lt 238 -or $p.G -lt 238 -or $p.B -lt 238){continue}
            $bright++;$mx=[Math]::Min($x,$mx);$xx=[Math]::Max($x,$xx);$my=[Math]::Min($y,$my);$yy=[Math]::Max($y,$yy)
        }}
        $hasher=[Security.Cryptography.SHA256]::Create()
        try{$hash=[BitConverter]::ToString($hasher.ComputeHash($bytes.ToArray())).Replace('-','')}finally{$hasher.Dispose()}
        $isolated=($bright -ge 1500 -and $mx -gt $x0 -and $my -gt $y0 -and $xx -lt $x1 -and $yy -lt $y1)
        return @{renderer=$app.Name; size=$size.w; isolated=$isolated; box=$r; white=$bright; edges=@($mx,$my,$xx,$yy); sha256=$hash}
    } finally {$image.Dispose()}
}
function StableInk($window,$owner,$size,$app,$r) {
    $previous=$null
    for($j=0;$j -lt 6;$j++){
        $now=Ink $window $owner $size $app $r
        Write-Host ("FRONT_SAMPLE mode=$mode renderer="+$app.Name+' sample='+$j+' '+($now|ConvertTo-Json -Compress))
        if(($mode -ceq 'contrast' -or $now.isolated) -and $null -ne $previous -and $previous.sha256 -ceq $now.sha256){return $now}
        $previous=$now; Start-Sleep -Milliseconds 300
    }
    throw 'No two stable, owned foreground pill frames in the expected role'
}
$size=@{w=[int]$env:VIORA_TEST_WIDTH;h=0}
if($size.w -eq 960){$size.h=540}elseif($size.w -eq 1600){$size.h=900}else{throw 'size'}
$records=@{}; $phaseErrors=@()
$oldMotion=[DisplayPrefs]::Motion(); $oldContrast=[DisplayPrefs]::High();
if($oldContrast){throw 'Expected default contrast on a disposable runner; not overwriting custom theme'}
$desktop = [WindowsExactEmptyHome+CaptureDesktop]::new()
try {
    if($mode -eq 'contrast'){[DisplayPrefs]::High($true)}
    [DisplayPrefs]::Motion($mode -cne 'reduced')
    Start-Sleep -Milliseconds 1200
    Write-Host "SPI mode=$mode animations=$([DisplayPrefs]::Motion()) highContrast=$([DisplayPrefs]::High())"
    foreach ($app in $apps) {
        $build = (Resolve-Path -LiteralPath $app.Build).Path
        $exe = Join-Path $build $app.Exe
        if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Expected the pinned built executable.' }
        $profile = Join-Path $out "viora-parity-empty-profile-$($app.Name)"
        if (Test-Path -LiteralPath $profile) { throw 'An app profile is not new.' }
        # Starts suspended and enters a kill-on-close job before any app code runs;
        # only an allowlisted process environment, no runner tokens or fixture flags.
        $launch = [WindowsReleaseDesktop+Launch]::new($exe, $build, $profile)
        try {
            $owner = $launch.Process
            $window = [IntPtr]::Zero
            $limit = [Diagnostics.Stopwatch]::StartNew()
            while ($limit.Elapsed.TotalSeconds -lt 30) {
                $owner.Refresh()
                if ($owner.HasExited) { throw "$($app.Name) exited before it displayed its Home window." }
                $matches = @([WindowsReleaseDesktop]::Windows() | Where-Object {
                    [WindowsReleaseDesktop]::Owns($_, $owner.Id) -and
                    [WindowsReleaseDesktop]::Title($_) -ceq $app.Title
                })
                if ($matches.Count -gt 1) { throw 'More than one matching owned window.' }
                if ($matches.Count -eq 1) { $window = $matches[0]; break }
                Start-Sleep -Milliseconds 200
            }
            if ($window -eq [IntPtr]::Zero) { throw "$($app.Name) had no matching owned Home window." }
            [void][WindowsReleaseDesktop]::ShowWindow($window, 9) # SW_RESTORE, never maximize.
            [void][WindowsReleaseDesktop]::SetForegroundWindow($window)
            Start-Sleep -Milliseconds 1200
            foreach ($size in @(@(@{w=1600;h=900}, @{w=960;h=540}) | Where-Object {$_.w -eq [int]$env:VIORA_TEST_WIDTH})) {
                # Bounded corrective iterations if non-client extents change on the first resize.
                $exact = $false
                for ($i = 0; $i -lt 3; $i++) {
                    [WindowsExactEmptyHome]::Resize($window, $owner.Id, $size.w, $size.h)
                    Start-Sleep -Milliseconds 400
                    if ([WindowsExactEmptyHome]::HasClientSize($window, $owner.Id, $size.w, $size.h)) {
                        $exact = $true
                        break
                    }
                }
                if (-not $exact) { throw "$($app.Name) refused the exact $($size.w)x$($size.h) client." }
                Start-Sleep -Milliseconds 900
                $origin=[WindowsExactEmptyHome]::VerifiedOrigin($window,$owner.Id,$size.w,$size.h)
                if ($app.Name -ceq 'flutter') {
                    $v=Get-OldState $profile $owner $size
                    if($v.focus -ceq 'home-rail'){[WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x27);Start-Sleep -Milliseconds 700}
                    $v=Get-OldState $profile $owner $size
                    if($v.focus -cne 'add-server' -or $v.reduced -ne ($mode -ceq 'reduced')){throw ('Unexpected old focus or motion setting: '+($v|ConvertTo-Json -Compress))}
                    $r=StableInk $window $owner $size $app @($v.left,$v.top,$v.w,$v.h)
                    $v=Get-OldState $profile $owner $size
                    if($v.focus -cne 'add-server'){throw 'Old role changed during capture'}
                    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25); Start-Sleep -Milliseconds 750
                    $v=Get-OldState $profile $owner $size
                    if($v.focus -cne 'home-rail'){throw 'Flutter did not reach rail'}
                    $r.idle=@($v.left,$v.top,$v.w,$v.h)
                }else{
                    $root=$ae::FromHandle($window)
                    $rail=Wait-Probe $owner 'Home rail' { Find-HomeButton $root $owner.Id '首页' }
                    $add=Wait-Probe $owner 'Home Add' { Find-HomeButton $root $owner.Id '添加服务器' }
                    $other=Wait-Probe $owner 'unavailable TMDB' { Find-HomeButton $root $owner.Id '设置 TMDB' }
                    if($other.Current.IsEnabled){throw 'Expected honest disabled TMDB'}
                    if(Owns-Focus $rail $owner.Id){[WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x27)}
                    $null=Wait-Probe $owner 'Home Add focused' {Owns-Focus $add $owner.Id}
                    Start-Sleep -Milliseconds 750
                    $otherFocused=RectFor $other $origin
                    $r=StableInk $window $owner $size $app (RectFor $add $origin)
                    if(!(Owns-Focus $add $owner.Id)){throw 'Native role changed during capture'}
                    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25)
                    $null=Wait-Probe $owner 'Return to rail' {Owns-Focus $rail $owner.Id}
                    Start-Sleep -Milliseconds 750
                    $r.idle=RectFor $add $origin;$r.other=RectFor $other $origin
                    if((ConvertTo-Json -Compress ($r.other)) -cne (ConvertTo-Json -Compress $otherFocused)){throw 'Neighbor moved'}
                }
                Write-Host ("PILL_FRAME mode="+$mode+' '+($r|ConvertTo-Json -Compress))
                $records[$app.Name]=$r
            }
            if(![WindowsReleaseDesktop]::Close($window,$owner.Id)){throw 'Owned shell did not accept WM_CLOSE'}
            if($app.Name -cne 'flutter') {
                $code=$launch.NativeExitCode(6000)
                Write-Host ("NATIVE_CLOSE_EXIT "+$app.Name+' '+$code)
                if($null -eq $code -or $code -ne 0){throw "Retained original process handle did not report clean exit ($code)"}
            }
            # Legacy may minimize to tray. Its temporary kill-on-close job owns the complete process tree.
        } catch {
            Write-Warning ($app.Name+': '+$_.Exception.Message)
            $phaseErrors+=($app.Name+': '+$_.Exception.Message)
        } finally {$launch.Dispose()}
    }
    if($phaseErrors.Count){throw ($phaseErrors -join '; ')}
    foreach($kind in @([Environment+SpecialFolder]::ApplicationData,[Environment+SpecialFolder]::LocalApplicationData)){
        $k=[Environment]::GetFolderPath($kind)
        if(Test-Path -LiteralPath (Join-Path $k 'Viora.NativePreview')){throw 'A settings-free run created native preview preferences.'}
    }
    $s=$records.stock;$n=$records.candidate
    foreach($k in @('idle','other')){if((ConvertTo-Json -Compress ($s[$k])) -cne (ConvertTo-Json -Compress ($n[$k]))){throw "Neighbor or idle reflow: $k"}}
    if($mode -ceq 'contrast'){
        if($s.sha256 -cne $n.sha256 -or (ConvertTo-Json -Compress $s.box) -cne (ConvertTo-Json -Compress $n.box)){throw 'High-contrast front-buffer pixels or extents changed'}
        Write-Host "PILL_OUTCOME high contrast identical entire focused crop $($n.sha256)"
    }else {
        $o=$records.flutter
        function Distance($a,$b){$total=0;for($i=0;$i -lt 4;$i++){$total+=[Math]::Abs($a.edges[$i]-$b.edges[$i])};$total}
        $ds=Distance $o $s;$dn=Distance $o $n
        $as=[Math]::Abs($s.white-$o.white);$an=[Math]::Abs($n.white-$o.white)
        Write-Host "PILL_DISTANCE mode=$mode edges $ds -> $dn area $as -> $an; compare threshold RGB>=238 inclusive"
        if($dn -ge $ds -or $an -gt $as){throw 'Focused silhouette did not improve without increasing area error'}
        if($mode -ceq 'reduced' -and [Math]::Abs($n.box[2]-$n.idle[2]) -gt 1){throw 'Reduced-motion layout still zooms'}
        Write-Host "PILL_OUTCOME verified geometry and reduced-motion setting mode=$mode"
    }
} finally {
    try {
        if([DisplayPrefs]::High() -ne $oldContrast){[DisplayPrefs]::High($oldContrast)}
        if([DisplayPrefs]::Motion() -ne $oldMotion){[DisplayPrefs]::Motion($oldMotion)}
    }finally{$desktop.Dispose()}
}
