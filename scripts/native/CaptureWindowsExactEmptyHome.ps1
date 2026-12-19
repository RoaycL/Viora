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
    $env:GITHUB_REF -cne 'refs/heads/native/review-empty-home-pointer-stock-0b1f819' -or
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
    @{ Name='winui'; Build=$NativeBuild; Exe='Viora.Native.Windows.exe'; Title=$nativeTitle; Commit='0b1f819c56815be38d939309da216f9818fba2c7' }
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
    $point=[Drawing.Point]::new([int]($box.Left+$box.Width*0.80),[int]($box.Top+$box.Height/2))
    if ($point.X -lt ($origin.X + 8) -or $point.X -ge ($origin.X + $size.w - 8) -or
        $point.Y -lt ($origin.Y + 8) -or $point.Y -ge ($origin.Y + $size.h - 8) -or
        -not [WindowsReleaseDesktop]::OwnsLibraryPoint($window,$owner.Id,$point.X,$point.Y)) {
        throw 'Button center is not in the owned exact full client.'
    }
    # The expanded rail overlaps part of the CTA. Verify UIA point ownership
    # past its edge, not just Win32 ownership of the containing HWND.
    $hit=$ae::FromPoint([Windows.Point]::new($point.X,$point.Y))
    $mine=($peer.GetRuntimeId() -join ',')
    for ($depth=0; $null -ne $hit -and ($hit.GetRuntimeId() -join ',') -cne $mine -and $depth -lt 16; $depth++) {
        $hit=[Windows.Automation.TreeWalker]::RawViewWalker.GetParent($hit)
    }
    if ($null -eq $hit -or $hit.Current.ProcessId -ne $owner.Id -or ($hit.GetRuntimeId() -join ',') -cne $mine) {
        throw ("Actual screen point is not owned by the exact accessible button: " + $peer.Current.Name)
    }
    [WindowsReleaseDesktop]::HomeProofMove($window,$owner.Id,$point.X,$point.Y)
    $null=Wait-Probe $owner 'exact real mouse-only screen position' {
        [WindowsReleaseDesktop]::HomeProofCursorEquals($point.X,$point.Y)
    }
    return $point
}

$proof = @()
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
        } finally { $launch.Dispose() }
    }
    if ($proof.Count -ne 18) { throw 'Expected 18 exact observations; incomplete proof.' }
    Write-Host 'VIORA_STOCK_EMPTY_HOME_PROOF: 2 sizes, pinned old and native, genuine alternate keyboard focus + mouse + stationary control.'
} finally { $desktop.Dispose() }
