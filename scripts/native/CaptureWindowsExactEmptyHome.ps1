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
    $env:GITHUB_REF -cne 'refs/heads/native/proof-home-hitgrid-1e128ed' -or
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
    @{ Name='winui'; Build=$NativeBuild; Exe='Viora.Native.Windows.exe'; Title=$nativeTitle; Commit='1e128ed621ce06fd4608752d96f1e0fb39a414cd' }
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
function Evidence([string]$phase, $size, $window, $owner, $app, $origin, $box, $add, $rail, $tmdb) {
    $addHere = Owns-Focus $add $owner.Id
    $railHere = Owns-Focus $rail $owner.Id
    if ($addHere -eq $railHere -or $add.Current.IsOffscreen -or $tmdb.Current.IsOffscreen) {
        throw "No unique comparable Home focus peer in phase: $phase"
    }
    $bitmap = [WindowsExactEmptyHome]::Capture($window,$owner.Id,$size.w,$size.h)
    try {
        $rgb = @()
        $levels = @()
        # Flat interior lane above label ink. Same screen-space points each phase.
        foreach ($xRatio in @(0.72,0.76,0.80,0.84,0.88)) {
            foreach ($yRatio in @(0.15,0.19,0.23)) {
                $x=[int]($box.X-$origin.X+$xRatio*$box.Width)
                $y=[int]($box.Y-$origin.Y+$yRatio*$box.Height)
                if ($x -lt 0 -or $x -ge $size.w -or $y -lt 0 -or $y -ge $size.h) { throw 'CTA sample outside client' }
                $p=$bitmap.GetPixel($x,$y)
                $rgb+=("{0},{1},{2}" -f $p.R,$p.G,$p.B)
                $levels+=[Math]::Min([Math]::Min($p.R,$p.G),$p.B)
            }
        }
    } finally { $bitmap.Dispose() }
    $values=@($levels | Sort-Object)
    $row=[ordered]@{
        renderer=$app.Name; sha=$app.Commit; scenario='empty-home-no-server-no-tmdb';
        phase=$phase; width=$size.w; height=$size.h; dpi=96;
        focus_owner=$(if ($addHere) { 'add-server' } else { 'home-rail' });
        tmdb_enabled=[bool]$tmdb.Current.IsEnabled;
        cta_client_box=@([double]($box.X-$origin.X),[double]($box.Y-$origin.Y),[double]$box.Width,[double]$box.Height);
        cta_rgb=$rgb; median_srgb_floor=[int]$values[7]
    }
    $script:proof += $row
    ConvertTo-Json -InputObject $script:proof -Depth 5 |
        Set-Content -LiteralPath (Join-Path $out 'empty-home-pointer.json') -Encoding ASCII
    Write-Host ("VIORA_STOCK_EMPTY_HOME: {0} {1}x{2} {3}; focus={4}; RGB-floor={5}; TMDB enabled={6}" -f
        $row.renderer,$row.width,$row.height,$row.phase,$row.focus_owner,$row.median_srgb_floor,$row.tmdb_enabled)
    return $row
}
function Mouse-Only($window,$owner,$origin,$box,$size,$peer) {
    $point=$null
    $mine=($peer.GetRuntimeId() -join ',')
    $observed=@{}
    foreach ($yr in @(0.50,0.35,0.65)) {
        foreach ($xr in @(0.5,0.65,0.75,0.85,0.90,0.94,0.30,0.10)) {
            $px=[int]($box.Left+$xr*$box.Width)
            $py=[int]($box.Top+$yr*$box.Height)
            if ($px -lt ($origin.X+8) -or $px -ge ($origin.X+$size.w-8) -or $py -lt ($origin.Y+8) -or $py -ge ($origin.Y+$size.h-8) -or
                -not [WindowsReleaseDesktop]::OwnsLibraryPoint($window,$owner.Id,$px,$py)) {continue}
            $hit=$ae::FromPoint([Windows.Point]::new($px,$py))
            if($null -eq $hit){continue}
            $observed[($hit.Current.ControlType.ProgrammaticName + '/' + $hit.Current.Name)] = $true
            for($depth=0; $null -ne $hit -and $depth -lt 32; $depth++){
                if($hit.Current.ProcessId -ne $owner.Id){break}
                if(($hit.GetRuntimeId() -join ',') -ceq $mine){
                    $point=[Drawing.Point]::new($px,$py);break
                }
                $hit=[Windows.Automation.TreeWalker]::RawViewWalker.GetParent($hit)
            }
            if($null -ne $point){break}
        }
        if($null -ne $point){break}
    }
    if($null -eq $point){throw ("No owned button hit across bounded interior grid for " + $peer.Current.Name + ' box=' + $box + ' hits=' + ($observed.Keys -join ';'))}
    Write-Host ("VIORA_EXACT_HIT: " + $peer.Current.Name + ' local=' + ($point.X-$origin.X) + ',' + ($point.Y-$origin.Y))
    [WindowsReleaseDesktop]::HomeProofMove($window,$owner.Id,$point.X,$point.Y)
    $null=Wait-Probe $owner 'exact real mouse-only screen position' {
        [WindowsReleaseDesktop]::HomeProofCursorEquals($point.X,$point.Y)
    }
    return $point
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
function Get-OldEvidence($phase,$window,$owner,$size,$origin,$v,$box) {
    $bitmap=[WindowsExactEmptyHome]::Capture($window,$owner.Id,$size.w,$size.h)
    try {
        $levels=@()
        foreach ($xr in @(0.72,0.76,0.80,0.84,0.88)) {
            foreach ($yr in @(0.15,0.19,0.23)){
                $x=[int]($box.left+$xr*$box.w); $y=[int]($box.top+$yr*$box.h)
                $px=$bitmap.GetPixel($x,$y)
                $levels+=([Math]::Min([Math]::Min($px.R,$px.G),$px.B))
            }
        }
    } finally { $bitmap.Dispose() }
    $values=@($levels|Sort-Object)
    $row=[ordered]@{renderer='flutter';sha='bff4dbf6e10d79bee4f220e919477af76dce3feb';scenario='empty-home-no-server-no-tmdb';
        sensor='fixture-read-only-primaryFocus+renderHit+pointerRouter';phase=$phase;width=$size.w;height=$size.h;dpi=96;
        focus_owner=$v.focus;moves=$v.moves;mouseX=$v.mx;mouseY=$v.my;hitOnAdd=$v.hit; tmdb_enabled=$true;
        cta_client_box=@($box.left,$box.top,$box.w,$box.h);median_srgb_floor=[int]$values[7]}
    $script:proof += $row
    ConvertTo-Json -InputObject $script:proof -Depth 5 | Set-Content -LiteralPath (Join-Path $out 'empty-home-pointer.json') -Encoding ASCII
    Write-Host ("VIORA_OWNED_HOVER {0} {1}x{2} focus={3} moves={4} hit={5} ink={6}" -f $phase,$size.w,$size.h,$v.focus,$v.moves,$v.hit,$values[7])
    return $row
}
function Compare-Old($window,$owner,$size,$origin,$profile) {
    $v=Get-OldState $profile $owner $size
    if ($v.focus -ceq 'home-rail') {
        [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x27)
        Start-Sleep -Milliseconds 650
        $v=Get-OldState $profile $owner $size
    }
    if ($v.focus -cne 'add-server') {throw ("Unexpected initial owned Flutter focus: " + $v.focus)}
    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25)
    Start-Sleep -Milliseconds 650
    $before=Get-OldState $profile $owner $size
    if ($before.focus -cne 'home-rail' -or !$before.hit) {throw ("Flutter pre-move focus/hit: " + $before.focus + '/' +$before.hit)}
    $base=Get-OldEvidence 'rail-focus-pointer-outside' $window $owner $size $origin $before $before
    $x=[int]($origin.X+$before.x); $y=[int]($origin.Y+$before.y)
    [WindowsReleaseDesktop]::HomeProofMove($window,$owner.Id,$x,$y)
    Start-Sleep -Milliseconds 650
    $hover=Get-OldState $profile $owner $size
    $seen=Get-OldEvidence 'one-owned-mouse-move' $window $owner $size $origin $hover $before
    if (!([WindowsReleaseDesktop]::HomeProofCursorEquals($x,$y)) -or $hover.moves -le $before.moves -or
        $null -eq $hover.mx -or $null -eq $hover.my -or
        [Math]::Abs($hover.mx-$before.x) -gt 1 -or [Math]::Abs($hover.my-$before.y) -gt 1) {
        throw 'No uniquely received Flutter hover at verified Win32 and RenderBox point.'
    }
    # Independent positive keyboard control: force nothing; use real Left/Right only.
    if ($hover.focus -ceq 'add-server') {[WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25); Start-Sleep -Milliseconds 550}
    $v=Get-OldState $profile $owner $size
    if ($v.focus -cne 'home-rail') {throw 'Flutter Left failed to return focus to rail.'}
    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x27); Start-Sleep -Milliseconds 550
    $v=Get-OldState $profile $owner $size
    if ($v.focus -cne 'add-server' -or $v.moves -ne $hover.moves) {throw 'No stationary keyboard-positive Flutter control.'}
    $pos=Get-OldEvidence 'cta-focus-pointer-stationary' $window $owner $size $origin $v $before
    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25); Start-Sleep -Milliseconds 650
    $v=Get-OldState $profile $owner $size
    if ($v.focus -cne 'home-rail' -or $v.moves -ne $hover.moves -or !([WindowsReleaseDesktop]::HomeProofCursorEquals($x,$y))) {throw 'No stationary keyboard-negative Flutter control.'}
    $neg=Get-OldEvidence 'rail-focus-pointer-stationary' $window $owner $size $origin $v $before
    if ($seen.focus_owner -cne 'add-server' -or $pos.median_srgb_floor -lt 235 -or ($pos.median_srgb_floor-$base.median_srgb_floor) -lt 80 -or
        [Math]::Abs($seen.median_srgb_floor-$pos.median_srgb_floor) -gt 15 -or
        [Math]::Abs($neg.median_srgb_floor-$base.median_srgb_floor) -gt 15) {throw 'Flutter real pointer/keyboard controls do not support proposed difference.'}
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
            foreach ($size in @(@{w=1600;h=900}, @{w=960;h=540})) {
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
                if ($app.Name -ceq 'flutter') { Compare-Old $window $owner $size $origin $profile; continue }
                $root=$ae::FromHandle($window)
                $rail=Wait-Probe $owner "$($app.Name) 首页 rail button" { Find-HomeButton $root $owner.Id '首页' }
                $add=Wait-Probe $owner "$($app.Name) 添加服务器 button" { Find-HomeButton $root $owner.Id '添加服务器' }
                $tmdb=Wait-Probe $owner "$($app.Name) 设置 TMDB button" { Find-HomeButton $root $owner.Id '设置 TMDB' }
                # Focus must come from ordinary keyboard navigation, not forced UIA focus or invocation.
                if (Owns-Focus $rail $owner.Id) { [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x27) }
                $null=Wait-Probe $owner "$($app.Name) initial Home CTA" { Owns-Focus $add $owner.Id }
                [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25)
                $null=Wait-Probe $owner "$($app.Name) Left onto original Home rail" { Owns-Focus $rail $owner.Id }
                Start-Sleep -Milliseconds 450
                $box=$add.Current.BoundingRectangle
                $before=Evidence 'rail-focus-pointer-outside' $size $window $owner $app $origin $box $add $rail $tmdb
                $point=Mouse-Only $window $owner $origin $box $size $add
                Start-Sleep -Milliseconds 480
                $hover=Evidence 'one-owned-mouse-move' $size $window $owner $app $origin $box $add $rail $tmdb
                if (-not (Owns-Focus $add $owner.Id)) {
                    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x27)
                    $null=Wait-Probe $owner "$($app.Name) Right with pointer over CTA" { Owns-Focus $add $owner.Id }
                    Start-Sleep -Milliseconds 440
                }
                if (-not [WindowsReleaseDesktop]::HomeProofCursorEquals($point.X,$point.Y)) { throw 'Cursor moved during keyboard control.' }
                $positive=Evidence 'cta-focus-pointer-stationary' $size $window $owner $app $origin $box $add $rail $tmdb
                [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25)
                $null=Wait-Probe $owner "$($app.Name) Left with pointer over CTA" { Owns-Focus $rail $owner.Id }
                Start-Sleep -Milliseconds 650
                if (-not [WindowsReleaseDesktop]::HomeProofCursorEquals($point.X,$point.Y)) { throw 'Cursor moved during stationary control.' }
                $stationary=Evidence 'rail-focus-pointer-stationary' $size $window $owner $app $origin $box $add $rail $tmdb
                if ($before.focus_owner -cne 'home-rail' -or $positive.focus_owner -cne 'add-server' -or
                    $stationary.focus_owner -cne 'home-rail' -or $positive.median_srgb_floor -lt 235 -or
                    ($positive.median_srgb_floor-$before.median_srgb_floor) -lt 80 -or
                    [Math]::Abs($stationary.median_srgb_floor-$before.median_srgb_floor) -gt 15) {
                    throw 'Own keyboard focus/paint controls did not establish both CTA states.'
                }
                if ($app.Name -ceq 'flutter') {
                    if ($hover.focus_owner -cne 'add-server' -or
                        [Math]::Abs($hover.median_srgb_floor-$positive.median_srgb_floor) -gt 15 -or
                        -not $hover.tmdb_enabled) { throw 'Stock Flutter did not reproduce the proposed hover/focus split.' }
                } else {
                    if ($hover.focus_owner -cne 'home-rail' -or
                        [Math]::Abs($hover.median_srgb_floor-$before.median_srgb_floor) -gt 15 -or
                        $hover.tmdb_enabled) { throw 'Stock WinUI did not reproduce the proposed no-hover baseline.' }
                    # Native-only inert control: legacy supports TMDB; this never invokes it.
                    $null=Mouse-Only $window $owner $origin $tmdb.Current.BoundingRectangle $size $tmdb
                    Start-Sleep -Milliseconds 500
                    $disabled=Evidence 'native-disabled-tmdb-pointer' $size $window $owner $app $origin $box $add $rail $tmdb
                    if ($disabled.tmdb_enabled -or $disabled.focus_owner -cne 'home-rail') { throw 'Disabled control did not remain inert.' }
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
    if ($proof.Count -ne 18) { throw 'Expected 18 exact observations; incomplete proof.' }
    Write-Host 'VIORA_STOCK_EMPTY_HOME_PROOF: 2 sizes, pinned old and native, genuine alternate keyboard focus + mouse + stationary control.'
} finally { $desktop.Dispose() }
