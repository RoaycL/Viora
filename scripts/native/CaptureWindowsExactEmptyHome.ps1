[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$NativeBuild
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or
    $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:GITHUB_REF -cne 'refs/heads/proof/home-genuine-movement-clean-1223' -or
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
                $root=$ae::FromHandle($window)
                $rail=Wait-Probe $owner 'Home rail' {Find-HomeButton $root $owner.Id '首页'}
                $add=Wait-Probe $owner 'Home Add' {Find-HomeButton $root $owner.Id '添加服务器'}
                $disabled=Wait-Probe $owner 'Home TMDB' {Find-HomeButton $root $owner.Id '设置 TMDB'}
                if($disabled.Current.IsEnabled){throw 'TMDB unexpectedly enabled'}
                function NMove([int]$sx,[int]$sy){
                    [WindowsReleaseDesktop]::HomeProofMove($window,$owner.Id,$sx,$sy)
                    Start-Sleep -Milliseconds 440
                    if(![WindowsReleaseDesktop]::HomeProofCursorEquals($sx,$sy)){throw 'Native cursor position mismatch'}
                }
                function Expect-No-Activation {
                    if($owner.HasExited -or ![WindowsReleaseDesktop]::Owns($window,$owner.Id) -or
                       [WindowsReleaseDesktop]::GetForegroundWindow() -ne $window -or
                        (Find-HomeButton $root $owner.Id '保存草稿') -or !(Find-HomeButton $root $owner.Id '设置 TMDB')){
                        throw 'Hover activated an editor, left Home or changed the foreground window.'
                    }
                }
                function Reset-Role {
                    if(Owns-Focus $rail $owner.Id){[WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x27)}
                    $null=Wait-Probe $owner 'keyboard Add control' {Owns-Focus $add $owner.Id}
                    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25)
                    $null=Wait-Probe $owner 'keyboard rail control' {Owns-Focus $rail $owner.Id}
                    Start-Sleep -Milliseconds 550
                }
                Reset-Role
                $nx=[int]($origin.X+$size.w*.72);$ny=[int]($origin.Y+$size.h*.33)
                NMove $nx $ny
                if(!(Owns-Focus $rail $owner.Id)){throw 'Warm-up unexpectedly changed focus'}
                $db=$disabled.Current.BoundingRectangle
                NMove ([int]($db.Left+$db.Width*.82)) ([int]($db.Top+$db.Height*.52))
                if(!(Owns-Focus $rail $owner.Id)){throw 'Disabled TMDB changed focus'}
                Expect-No-Activation
                NMove $nx $ny
                $b=$add.Current.BoundingRectangle; $xx=[int]($b.Left+$b.Width*.85);$yy=[int]($b.Top+$b.Height*.49)
                [WindowsReleaseDesktop]::DragAcrossOwnedHome($window,$owner.Id,$nx,$ny,$xx,$yy,[Action]{
                    if(Owns-Focus $add $owner.Id){throw 'Dragging across the Add button stole focus'}
                    Expect-No-Activation
                })
                if(!(Owns-Focus $rail $owner.Id)){
                    # Click of a neutral surface may clear focus; ordinary left/right only.
                    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25)
                    $null=Wait-Probe $owner 'rail after neutral drag' {Owns-Focus $rail $owner.Id}
                }
                $b=$add.Current.BoundingRectangle; $xx=[int]($b.Left+$b.Width*.85);$yy=[int]($b.Top+$b.Height*.49)
                NMove $xx $yy
                $expected=if($env:VIORA_TEST_REV -ceq 'candidate'){$add}else{$rail}
                $null=Wait-Probe $owner 'first normal movement role' {Owns-Focus $expected $owner.Id}
                Expect-No-Activation
                NMove ($xx-3) ($yy+1)
                $null=Wait-Probe $owner 'second normal movement role' {Owns-Focus $expected $owner.Id}
                if(Owns-Focus $rail $owner.Id){[WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x27); $null=Wait-Probe $owner 'stock positive keyboard control' {Owns-Focus $add $owner.Id}}
                [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25)
                $null=Wait-Probe $owner 'stationary went to rail' {Owns-Focus $rail $owner.Id}
                Start-Sleep -Milliseconds 700
                $same=[WindowsReleaseDesktop]::HomeProofCursorEquals(($xx-3),($yy+1));$onRail=Owns-Focus $rail $owner.Id
                Write-Host "STATIONARY_PIXEL sameCursor=$same rail=$onRail actual=$($ae::FocusedElement.Current.Name)"
                if(!$same -or !$onRail){throw 'Unchanged pointer/rail gate failed'}
                # A real new move just inside the button must work again after a LEFT with no pointer movement.
                NMove ($xx-2) $yy
                $null=Wait-Probe $owner 'new movement after keyboard role' {Owns-Focus $expected $owner.Id}
                Expect-No-Activation
                if(Owns-Focus $add $owner.Id){[WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25)}
                $null=Wait-Probe $owner 'rail before original player' {Owns-Focus $rail $owner.Id}
                $initial=[WindowsReleaseDesktop]::Windows()
                [WindowsReleaseDesktop]::OpenHomeShortcut($window,$owner.Id)
                $player=Wait-Probe $owner 'own distinct empty player' {
                    $matches=@([WindowsReleaseDesktop]::Windows()|Where-Object {$_ -ne $window -and $_ -notin $initial -and [WindowsReleaseDesktop]::Owns($_,$owner.Id) -and [WindowsReleaseDesktop]::Title($_) -ceq 'Viora · 本地播放预览'})
                    if($matches.Count -eq 1){$matches[0]}
                }
                $picker=Wait-Probe $owner 'own fully titled player picker' {
                    $p=[WindowsReleaseDesktop]::GetForegroundWindow()
                    if($p -ne $window -and $p -ne $player -and $p -notin $initial -and [WindowsReleaseDesktop]::PickerTarget($p,$owner.Id,$player) -and [WindowsReleaseDesktop]::Title($p) -cin @('Open','Open a file','Select a file')){$p}
                }
                $pr=$ae::FromHandle($picker)
                $cancelFile=Wait-Probe $owner 'picker-owned ready Cancel' {Find-HomeButton $pr $owner.Id 'Cancel'}
                if(!$cancelFile.Current.IsEnabled -or ![WindowsReleaseDesktop]::PickerTarget($picker,$owner.Id,$player)){throw 'File picker Cancel not ready or no longer foreground'}
                Write-Host ("PICKER_READY player="+$player+" picker="+$picker+" cancelRuntime="+($cancelFile.GetRuntimeId() -join ','))
                # Invoke this exact picker-owned Cancel after it is fully present, without entering a filename.
                $cancelFile.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
                $null=Wait-Probe $owner 'file picker genuinely dismissed' {$picker -notin [WindowsReleaseDesktop]::Windows()}
                # Foreground player is the A/B *precondition*, not an outcome of this test.
                # It is allowed to restore and activate only these two owned windows BEFORE sending the real background probe.
                [void][WindowsReleaseDesktop]::ShowWindow($player,9)
                [void][WindowsReleaseDesktop]::SetForegroundWindow($player)
                $null=Wait-Probe $owner 'real restored foreground player before any test motion' {
                    [WindowsReleaseDesktop]::GetForegroundWindow() -eq $player -and [WindowsReleaseDesktop]::Owns($player,$owner.Id)
                }
                Write-Host ("PLAYER_READY foreground="+[WindowsReleaseDesktop]::GetForegroundWindow()+" ownedLauncher="+$window)
                [WindowsExactEmptyHome]::PutOwnedPlayerAside($player,$owner.Id); Start-Sleep -Milliseconds 400
                $pf=$ae::FocusedElement
                if($null -eq $pf -or $pf.Current.ProcessId -ne $owner.Id){throw 'No owned player keyboard focus'}
                $pfid=$pf.GetRuntimeId() -join ','
                $bb=$add.Current.BoundingRectangle;$ax=[int]($bb.Left+$bb.Width*.82);$ay=[int]($bb.Top+$bb.Height*.46)
                [WindowsReleaseDesktop]::HoverBehindOwnedPlayer($window,$player,$owner.Id,$ax,$ay)
                Start-Sleep -Milliseconds 290
                [WindowsReleaseDesktop]::HoverBehindOwnedPlayer($window,$player,$owner.Id,($ax-2),($ay+2))
                Start-Sleep -Milliseconds 480
                $af=$ae::FocusedElement
                if(![WindowsReleaseDesktop]::HomeProofCursorEquals(($ax-2),($ay+2)) -or [WindowsReleaseDesktop]::GetForegroundWindow() -ne $player -or $af.Current.ProcessId -ne $owner.Id -or ($af.GetRuntimeId() -join ',') -cne $pfid){throw 'Background Home changed active player or its actual focus'}
                if(![WindowsReleaseDesktop]::SetForegroundWindow($window)){throw 'No ordinary reactivation for retained-focus check'}
                $null=Wait-Probe $owner 'no recalled Add on background hover' {[WindowsReleaseDesktop]::GetForegroundWindow() -eq $window -and (Owns-Focus $rail $owner.Id)}
                Write-Host 'BACKGROUND_PLAYER verified own HWND, exposed same-process Home point, same player runtime ID, recalled Home rail'
                if(![WindowsReleaseDesktop]::Close($player,$owner.Id)){throw 'Cannot close owned player'}
                $null=Wait-Probe $owner 'player closed before next Home step' {$player -notin [WindowsReleaseDesktop]::Windows() -and [WindowsReleaseDesktop]::GetForegroundWindow() -eq $window}
                if(!(Owns-Focus $rail $owner.Id) -and !(Owns-Focus $add $owner.Id)){
                    [WindowsReleaseDesktop]::HomeProofArrow($window,$owner.Id,0x25)
                    $null=Wait-Probe $owner 'home rail after closing independent player' {Owns-Focus $rail $owner.Id}
                }
                $bb=$add.Current.BoundingRectangle; $xx=[int]($bb.Left+$bb.Width*.85);$yy=[int]($bb.Top+$bb.Height*.49)
                NMove ($xx-2) $yy
                [WindowsReleaseDesktop]::ClickLibraryRow($window,$owner.Id,($xx-2),$yy)
                $cancel=Wait-Probe $owner 'ordinary click opened draft' {Find-HomeButton $root $owner.Id '取消'}
                $save=Wait-Probe $owner 'draft save visible, never invoked' {Find-HomeButton $root $owner.Id '保存草稿'}
                $dialogFocus=$ae::FocusedElement
                $id=$dialogFocus.GetRuntimeId() -join ','
                NMove ($xx-6) ($yy-1)
                $after=$ae::FocusedElement
                if($after.Current.ProcessId -ne $owner.Id -or ($after.GetRuntimeId() -join ',') -cne $id -or !(Find-HomeButton $root $owner.Id '取消')){throw 'Pointer stole modal focus'}
                $cancel.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
                $null=Wait-Probe $owner 'cancel finished and restored real Library origin' {
                    $originControl=Find-HomeButton $root $owner.Id '添加服务器'
                    $null -ne $originControl -and (Owns-Focus $originControl $owner.Id) -and !(Find-HomeButton $root $owner.Id '保存草稿')
                }
                Write-Host ("CLEAN_GENUINE_MOVEMENT {0} {1}: disabled-inert; drag-inert; real-twice={2}; stationary=rail; second-entry={2}; hover-no-activation; ordinary-click=draft; modal-focus-stable; cancel-no-save" -f $env:VIORA_TEST_REV,$size.w,$(if($env:VIORA_TEST_REV -ceq 'candidate'){'Add'}else{'Rail'}))

            }
            [void][WindowsReleaseDesktop]::Close($window, $owner.Id)
            $code=$launch.NativeExitCode(6000); Write-Host ("NATIVE_CLOSE_EXIT="+$code)
            if($null -eq $code -or $code -ne 0){throw "Original owned process did not exit normally ($code)"}
            foreach($dir in @((Join-Path $profile 'Local'),(Join-Path $profile 'Roaming'),[Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData),[Environment]::GetFolderPath([Environment+SpecialFolder]::ApplicationData))){foreach($name in @('Viora.NativePreview','Viora.Native.Windows')){if(Test-Path -LiteralPath (Join-Path $dir $name)){throw 'Unexpected preference root in no-save scenario'}}}
        } catch {
            $fg=[WindowsReleaseDesktop]::GetForegroundWindow(); if([WindowsReleaseDesktop]::Owns($fg,$owner.Id)){Write-Host ('OWNED_FOREGROUND_DIAGNOSTIC '+$fg+' title='+[WindowsReleaseDesktop]::Title($fg))}else{Write-Host 'Foreground not owned'}
            $phaseErrors+=($app.Name + ': ' + $_.Exception.Message)
            Write-Warning ($phaseErrors[-1])
        } finally { $launch.Dispose() }
    }
    if ($phaseErrors.Count -ne 0) { throw ($phaseErrors -join '; ') }
    if ($env:VIORA_TEST_WIDTH -notin @('960','1600')) {throw 'Unexpected size'}
    Write-Host 'VIORA_CLEAN_PROBE_PASSED ordinary release, owned windows, no-save and normal close.'
} finally { $desktop.Dispose() }
