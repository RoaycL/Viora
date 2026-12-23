[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$StableBuild,
    [Parameter(Mandatory)][string]$NativeBuild
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or
    $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:GITHUB_REF -cne 'refs/heads/proof/home-routed-mouse-a066e2c' -or
    $env:GITHUB_EVENT_NAME -cne 'push' -or $env:GITHUB_JOB -cne 'exact-empty-home') {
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
$out = Join-Path $env:RUNNER_TEMP 'viora-exact-empty-home'
if (Test-Path -LiteralPath $out) { throw 'Evidence directory already exists.' }
[void](New-Item -ItemType Directory -Path $out)
Add-Type -Path @((Join-Path $PSScriptRoot 'WindowsReleaseDesktop.cs'),
    (Join-Path $PSScriptRoot 'WindowsExactEmptyHome.cs')) -ReferencedAssemblies @('System.dll', 'System.Core.dll', 'System.Drawing.dll')
Add-Type -AssemblyName System.Drawing,UIAutomationClient,UIAutomationTypes
$nativeTitle = 'Viora ' + [char]0x00b7 + ' ' + (-join @([char]0x539f, [char]0x751f, [char]0x9884, [char]0x89c8))
$apps = @(
    @{ Name='flutter'; Build=$StableBuild; Exe='Viora.exe'; Title='Viora'; Commit='bff4dbf6e10d79bee4f220e919477af76dce3feb' },
    @{ Name='winui'; Build=$NativeBuild; Exe='Viora.Native.Windows.exe'; Title=$nativeTitle; Commit='a066e2c7eff932a668524974fe0588aeecb94ae2' }
)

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
function Measure-AddInk($window,$owner,$size,$app,$origin,[double]$left,[double]$top,[double]$w,[double]$h) {
    # Front buffer of exactly this application's controlled foreground window. Restrict
    # to the focused Add control; record the white rounded pill rather than text metrics.
    $image=[WindowsExactEmptyHome]::Capture($window,$owner.Id,$size.w,$size.h)
    try {
        $bright=0; $minx=$size.w;$miny=$size.h;$maxx=-1;$maxy=-1
        $x0=[int][Math]::Max(0,[Math]::Floor($left)-4); $x1=[int][Math]::Min($size.w-1,[Math]::Ceiling($left+$w*1.05)+3)
        $y0=[int][Math]::Max(0,[Math]::Floor($top)-3); $y1=[int][Math]::Min($size.h-1,[Math]::Ceiling($top+$h)+3)
        for($y=$y0;$y -le $y1;$y++){for($x=$x0;$x -le $x1;$x++){
            $p=$image.GetPixel($x,$y)
            if($p.R -lt 238 -or $p.G -lt 238 -or $p.B -lt 238){continue}
            $bright++;$minx=[Math]::Min($x,$minx);$maxx=[Math]::Max($x,$maxx);$miny=[Math]::Min($y,$miny);$maxy=[Math]::Max($y,$maxy)
        }}
        $record=[ordered]@{renderer=$app.Name;size=$size.w;role='add-server';box=@($left,$top,$w,$h);observedBright=$bright;rgb238Bounds=@($minx,$miny,$maxx,$maxy)}
        Write-Host ('OWNED_FOCUSED_ADD '+($record|ConvertTo-Json -Compress))
    }finally{$image.Dispose()}
}

$proof = @()
$phaseErrors=@()
$desktop = [WindowsExactEmptyHome+CaptureDesktop]::new()
try {
    Write-Host "VIORA_CAPTURE_DESKTOP_WORK_AREA: $($desktop.Width)x$($desktop.Height)"
    foreach ($app in $apps) {
        $build = (Resolve-Path -LiteralPath $app.Build).Path
        $exe = Join-Path $build $app.Exe
        if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Expected the pinned built executable.' }
        $profile = Join-Path $env:RUNNER_TEMP "viora-parity-empty-profile-$($app.Name)"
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
                    if($v.focus -ceq 'home-rail'){[WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x27); Start-Sleep -Milliseconds 650; $v=Get-OldState $profile $owner $size}
                    if($v.focus -cne 'add-server'){throw "unexpected initial Flutter focus $($v.focus)"}
                    Start-Sleep -Milliseconds 700
                    $v=Get-OldState $profile $owner $size
                    Measure-AddInk $window $owner $size $app $origin $v.left $v.top $v.w $v.h
                    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25); Start-Sleep -Milliseconds 750
                    $b=Get-OldState $profile $owner $size
                    if($b.focus -cne 'home-rail' -or !$b.hit){throw "Flutter prereq: $($b|ConvertTo-Json -Compress)"}
                    # First enter from chrome through the VIEW at a neutral point; then two distinct
                    # absolute positions within the very same target. The working pointer stream, not
                    # SetCursorPos or a Dart hit-test lookup, is the evidence.
                    function FMove([int]$lx,[int]$ly){
                        $sx=$origin.X+$lx; $sy=$origin.Y+$ly
                        [WindowsReleaseDesktop]::HomeProofMove($window,$owner.Id,$sx,$sy)
                        Start-Sleep -Milliseconds 500
                        if(![WindowsReleaseDesktop]::HomeProofCursorEquals($sx,$sy)){throw 'Flutter absolute input not landed'}
                        return (Get-OldState $profile $owner $size)
                    }
                    $warm=FMove ([int]($size.w*.70)) ([int]($size.h*.36))
                    if($warm.focus -cne 'home-rail' -or !$warm.hit){throw ('Legacy warm-up changed role/hit: '+($warm|ConvertTo-Json -Compress -Depth 5))}
                    $b=$warm
                    $first=FMove $b.x $b.y
                    $second=FMove $b.x2 $b.y2
                    foreach($v0 in @($b,$warm,$first,$second)){Write-Host ('LEGACY_ROUTE '+($v0|ConvertTo-Json -Compress -Depth 5))}
                    if($second.hits -le $first.hits -or $null -eq $second.hx -or $null -eq $second.hy -or [Math]::Abs($second.hx-$b.x2) -gt 1 -or [Math]::Abs($second.hy-$b.y2) -gt 1){throw 'No actual second old Add callback at requested location'}
                    if($second.focus -cne 'add-server'){throw 'Actual legacy move did not focus Add'}
                    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25);Start-Sleep -Milliseconds 550
                    $stationary=Get-OldState $profile $owner $size
                    if($stationary.focus -cne 'home-rail' -or $stationary.hits -ne $second.hits){throw 'Flutter: stationary pointer reclaimed focus'}
                    Write-Host "LEGACY_HOME_ROUTED_OK $($size.w) second-real-move=$($second.hits) stationary=$($stationary.focus)"
                }else{
                    $root=$ae::FromHandle($window)
                    $rail=Wait-Probe $owner 'Home rail' { Find-HomeButton $root $owner.Id '首页' }
                    $add=Wait-Probe $owner 'Home Add' { Find-HomeButton $root $owner.Id '添加服务器' }
                    if(Owns-Focus $rail $owner.Id){[WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x27)}
                    $null=Wait-Probe $owner 'initial Home Add' {Owns-Focus $add $owner.Id}
                    Start-Sleep -Milliseconds 700; $inkbox=$add.Current.BoundingRectangle
                    Measure-AddInk $window $owner $size $app $origin ($inkbox.Left-$origin.X) ($inkbox.Top-$origin.Y) $inkbox.Width $inkbox.Height
                    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25)
                    $null=Wait-Probe $owner 'keyboard rail' {Owns-Focus $rail $owner.Id}
                    Start-Sleep -Milliseconds 750
                    $b=$add.Current.BoundingRectangle
                    $xx=[int]($b.Left+$b.Width*.85)
                    $yy=[int]($b.Top+$b.Height*.49)
                    $file=Join-Path (Join-Path $profile 'Temp') 'owned-mouse.ndjson'
                    function NMove([int]$sx,[int]$sy){
                        [WindowsReleaseDesktop]::HomeProofMove($window,$owner.Id,$sx,$sy)
                        Start-Sleep -Milliseconds 500
                        if(![WindowsReleaseDesktop]::HomeProofCursorEquals($sx,$sy)){throw 'Native absolute input not landed'}
                    }
                    NMove ([int]($origin.X+$size.w*.70)) ([int]($origin.Y+$size.h*.36))
                    if(!(Owns-Focus $rail $owner.Id)){throw 'Native warm-up already changed role'}
                    $b=$add.Current.BoundingRectangle; $xx=[int]($b.Left+$b.Width*.85); $yy=[int]($b.Top+$b.Height*.49)
                    NMove $xx $yy
                    $seq=0
                    if(Test-Path $file){$seq=@(Get-Content $file).Count}
                    NMove ($xx-3) ($yy+1)
                    if(!(Test-Path $file)){throw 'No actual native root/add events; do not assume no hover'}
                    $events=@(Get-Content $file | ForEach-Object {$_|ConvertFrom-Json})
                    $events|% {Write-Host ('NATIVE_ROUTE '+($_|ConvertTo-Json -Compress))}
                    $second=@($events|Where-Object {$_.seq -gt $seq -and $_.pid -eq $owner.Id -and $_.kind -ceq 'add-move' -and $_.target -and !$_.press -and $_.device -ceq 'Mouse' -and [Math]::Abs($_.x-($xx-3-$origin.X)) -le 1 -and [Math]::Abs($_.y-($yy+1-$origin.Y)) -le 1})
                    if(!$second.Count){throw 'Second actual native routed movement not observed on Add'}
                    if(!(Owns-Focus $rail $owner.Id)){throw 'Real native Add movement did not preserve role as hypothesized'}
                    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x27)
                    $null=Wait-Probe $owner 'positive controls: focus Add by keyboard' {Owns-Focus $add $owner.Id}
                    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25)
                    $null=Wait-Probe $owner 'stationary controls: restored rail' {Owns-Focus $rail $owner.Id}
                    if(![WindowsReleaseDesktop]::HomeProofCursorEquals(($xx-3),($yy+1))){throw 'Mouse moved during stationary control.'}
                    Write-Host "NATIVE_HOME_ROUTED_OK $($size.w) routed=add-move second=$($second.Count) stationary=home-rail"
                }
            }
            [void][WindowsReleaseDesktop]::Close($window, $owner.Id)
            [void]$owner.WaitForExit(4000)
        } catch {
            $phaseErrors+=($app.Name + ': ' + $_.Exception.Message)
            Write-Warning ($phaseErrors[-1])
        } finally { $launch.Dispose() }
    }
    if ($phaseErrors.Count -ne 0) { throw ($phaseErrors -join '; ') }
    if ($env:VIORA_TEST_WIDTH -notin @('960','1600')) {throw 'Unexpected size'}
    Write-Host 'VIORA_STOCK_EMPTY_HOME_PROOF: one independent matrix size, pinned old and native, genuine alternate keyboard focus + mouse + stationary control.'
} finally { $desktop.Dispose() }
