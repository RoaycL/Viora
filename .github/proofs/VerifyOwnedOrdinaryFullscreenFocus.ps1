[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{64}\z')][string]$ExpectedStageTree)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_JOB -cne 'owned-ordinary-full-focus' -or $env:GITHUB_REF -cne 'refs/heads/native/review-exact-release-fullscreen-row-focus-869fa0e') {
    throw 'This proof runs only on the exact disposable hosted Windows worker.'
}
$checkout=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'ordinary-candidate')).Path
if ((git -C $checkout rev-parse HEAD).Trim() -cne '869fa0e7d34e9ed34f89ac60b57423876734b6c9' -or @(git -C $checkout diff --name-only).Count -ne 0){
    throw 'The original factory checkout was not exact.'
}
$directory=Join-Path $checkout 'scripts\native'
$strict=Join-Path $directory 'VerifyWindowsReleaseUi.ps1'
$desktop=Join-Path $directory 'WindowsReleaseDesktop.cs'
$target=Join-Path $directory 'VerifyOwnedOrdinaryFullscreenFocus.ps1'
$targetDesktop=Join-Path $directory 'WindowsOwnedOrdinaryFullscreenFocus.cs'
$originalStart=(Get-FileHash -Algorithm SHA256 -LiteralPath $strict).Hash
$originalDesktopStart=(Get-FileHash -Algorithm SHA256 -LiteralPath $desktop).Hash
foreach ($path in @($target,$targetDesktop)) { if(Test-Path -LiteralPath $path){throw 'Expected disposable verification scratch source.'} }
function Replace-Once([string]$text,[string]$from,[string]$to) {
    if([Regex]::Matches($text,[Regex]::Escape($from)).Count -ne 1) { throw "Ordinary proof anchor changed: $from" }
    return $text.Replace($from,$to)
}
$src=[IO.File]::ReadAllText($strict).Replace("`r`n","`n")
$cs=[IO.File]::ReadAllText($desktop)
$before=@'

        # Evidence-only extra checks inserted after the unchanged strict red seek/stationarity.
        $sliderType = [Windows.Automation.ControlType]::Slider
        $beforeFull = [WindowsReleaseDesktop]::PinnedFullFocusClient($player, $appPid)
        $display = [WindowsReleaseDesktop]::PinnedFullFocusMonitor($player, $appPid)
        $beforePeer = Get-Control $playerUi $button '全屏' 'VioraLocalFullscreen'
        $beforeTimeline = Get-Control $playerUi $sliderType '播放进度' 'VioraLocalTimeline'
        if ($beforeFull.Count -ne 4 -or $display.Count -ne 4 -or $null -eq $beforePeer -or
            $null -eq $beforeTimeline -or $beforePeer.Current.ProcessId -ne $appPid -or
            $beforeTimeline.Current.ProcessId -ne $appPid -or -not [WindowsReleaseDesktop]::OwnsLibraryKeyboard($player,$appPid)) {
            throw 'Ordinary focused player, windowed fullscreen control and visible owned timeline not proven before F.'
        }
        $timelineId = $beforeTimeline.GetRuntimeId() -join ','
        Write-Host "VIORA_RELEASE_FOCUS_BEFORE_F: hwnd=$player client=$($beforeFull -join ',') monitor=$($display -join ',')"
        [WindowsReleaseDesktop]::PinnedSendFullscreenKey($player, $appPid, $false)
        $null = Wait-For 'owned same-window fullscreen, visible original timeline and exit label after one F' 5000 {
            $expanded = [WindowsReleaseDesktop]::PinnedFullFocusClient($player, $appPid)
            if ($expanded.Count -eq 4 -and ($display[3]-$expanded[3]) -le 6 -and
                [Math]::Abs($display[2]-$expanded[2]) -le 6 -and [Math]::Abs($display[0]-$expanded[0]) -le 3 -and
                [Math]::Abs($display[1]-$expanded[1]) -le 3 -and $expanded[3] -ge ($beforeFull[3]+12) -and
                (Get-ExactWindow 'Viora · 本地播放预览') -eq $player) {
                $exit = Get-Control $playerUi $button '退出全屏' 'VioraLocalFullscreen'
                $timeline = Get-Control $playerUi $sliderType '播放进度' 'VioraLocalTimeline'
                return $null -ne $exit -and $exit.Current.ProcessId -eq $appPid -and
                    $null -ne $timeline -and $timeline.Current.ProcessId -eq $appPid -and
                    ($timeline.GetRuntimeId() -join ',') -ceq $timelineId
            }
        }
        $full = [WindowsReleaseDesktop]::PinnedFullFocusClient($player, $appPid)
        Wait-Color 'R' 3000
        Write-Host "VIORA_RELEASE_FOCUS_FULLSCREEN: hwnd=$player client=$($full -join ',') owned-red=true same-timeline=true"
        [WindowsReleaseDesktop]::PinnedSendFullscreenKey($player, $appPid, $true)
        $null = Wait-For 'one Escape restores all four windowed bounds and keeps the same visible timeline and player' 5000 {
            $restored = [WindowsReleaseDesktop]::PinnedFullFocusClient($player, $appPid)
            if ($restored.Count -ne 4 -or (Get-ExactWindow 'Viora · 本地播放预览') -ne $player) { return }
            for ($n=0; $n -lt 4; $n++) { if ([Math]::Abs($restored[$n]-$beforeFull[$n]) -gt 2) { return } }
            $enter = Get-Control $playerUi $button '全屏' 'VioraLocalFullscreen'
            $timeline = Get-Control $playerUi $sliderType '播放进度' 'VioraLocalTimeline'
            return $null -ne $enter -and $enter.Current.ProcessId -eq $appPid -and
                $null -ne $timeline -and $timeline.Current.ProcessId -eq $appPid -and
                ($timeline.GetRuntimeId() -join ',') -ceq $timelineId
        }
        Assert-Stationary 'R' 2250
        $exitBounds = [WindowsReleaseDesktop]::PinnedFullFocusClient($player, $appPid)
        Write-Host "VIORA_RELEASE_FOCUS_AFTER_ESC: hwnd=$player client=$($exitBounds -join ',') same-timeline=true paused-red=true"

'@
$after=@'

        # Added targeted gate. Do not set foreground/focus or navigate after close.
        try {
            $null = Wait-For 'existing original ListItem exact UIA RuntimeId and native keyboard focus after close' 5000 {
                Test-ExactLibraryKeyTarget $sampleName $rowId $listId
            }
            if (-not (Test-ExactLibraryKeyTarget $sampleName $rowId $listId)) {
                throw 'Returned row lost original focus before Enter; no replay key sent.'
            }
        } catch {
            try { Write-LibraryFocusDiagnostic 'strict original row restoration failed' $row $list } catch {}
            throw
        }
        $returned = Get-LocalLibraryRow $sampleName
        Write-Host "VIORA_RELEASE_FOCUS_RESTORED: shell=$shell closed-player=$player row-runtime=$rowId list-runtime=$listId native-focus=true exact-peer=$($returned.Current.HasKeyboardFocus) forced-refocus=false"
        [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($shell, $appPid)
        $replay = Wait-For 'existing focused Library row opens a new player from one Enter, without moving focus' 10000 {
            Get-ExactWindow 'Viora · 本地播放预览'
        }
        if ($replay -eq $shell -or -not [WindowsReleaseDesktop]::Owns($replay, $appPid) -or
            [WindowsReleaseDesktop]::GetForegroundWindow() -ne $replay) { throw 'Replay is not the actual foreground owned player.' }
        $replayUi = [Windows.Automation.AutomationElement]::FromHandle($replay)
        $startOver = Wait-For 'ordinary owned bookmark dialog offers both Continue and Start Over after one Enter' 4000 {
            if (-not [WindowsReleaseDesktop]::OwnsLibraryKeyboard($replay,$appPid)) { return }
            $resume = Get-Control $replayUi $button '继续播放'
            $restart = Get-Control $replayUi $button '从头播放'
            if ($null -ne $resume -and $null -ne $restart -and
                $resume.Current.ProcessId -eq $appPid -and $restart.Current.ProcessId -eq $appPid) { return $restart }
        }
        Write-Host "VIORA_RELEASE_FOCUS_REPLAY_MODAL: shell=$shell player=$replay one-Enter=true owned-Continue-and-Start-Over=true"
        $null = [WindowsReleaseDesktop]::ShowWindow($replay, 3)
        Activate-Button 'owned saved-position dialog: 从头播放' $replay $startOver
        $frameProbe = [WindowsReleaseDesktop+ColorFailureProbe]::new()
        try {
            $null = Wait-For 'restart from zero produced decoded visible blue chapter' 8000 {
                [WindowsReleaseDesktop]::Color($replay, $appPid, 'B', $frameProbe)
            }
            $null = Wait-For 'replayed native source advanced to visible green chapter' 4000 {
                [WindowsReleaseDesktop]::Color($replay, $appPid, 'G', $frameProbe)
            }
        } catch {
            Write-Host "VIORA_RELEASE_REPLAY_FAILED_PIXEL_PROBE: $($frameProbe.Summary())"
            try {
                $bounds = [WindowsReleaseDesktop]::PinnedFullFocusClient($replay,$appPid)
                $timeline = Get-Control $replayUi $sliderType '播放进度' 'VioraLocalTimeline'
                $state = 'not-observed'
                if ($null -ne (Get-Control $replayUi $button '暂停' 'VioraLocalPlay')) {$state='playing-control'}
                elseif ($null -ne (Get-Control $replayUi $button '播放' 'VioraLocalPlay')) {$state='paused-control'}
                $pos = 'unavailable'
                if ($null -ne $timeline -and $timeline.Current.ProcessId -eq $appPid) {
                    $range = $timeline.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
                    $pos = '{0:0.0}/{1:0.0}' -f $range.Current.Value,$range.Current.Maximum
                }
                Write-Host "VIORA_RELEASE_REPLAY_FAILED_STATE: owned=$([WindowsReleaseDesktop]::Owns($replay,$appPid)) client=$($bounds -join ',') state=$state pos-ms=$pos"
                $automationReferences = @([Windows.Automation.AutomationElement].Assembly.Location,
                    [Windows.Automation.ControlType].Assembly.Location) | Select-Object -Unique
                Add-Type -Path (Join-Path $PSScriptRoot 'WindowsHomeFailureState.cs') -ReferencedAssemblies $automationReferences -WarningAction SilentlyContinue
                Write-Host "VIORA_RELEASE_REPLAY_FAILED_FOOTER: $([WindowsHomeFailureState]::Snapshot($replay,$appPid))"
            } catch { Write-Host 'VIORA_RELEASE_REPLAY_FAILED_STATE: unavailable or partial' }
            throw
        }
        Write-Host "VIORA_RELEASE_FOCUS_REPLAY: shell=$shell player=$replay one-Enter=true ordinary-start-over=true decoded-blue-then-green=true"
        if (-not [WindowsReleaseDesktop]::Close($replay, $appPid)) { throw 'Could not close owned replay window.' }
        $null = Wait-For 'original row and exact keyboard focus restored again after replay closes' 5000 {
            $replay -notin [WindowsReleaseDesktop]::Windows() -and (Test-ExactLibraryKeyTarget $sampleName $rowId $listId)
        }
        Write-Host 'viora_release_current_fullscreen_return_original_row=passed'

'@
$methods=@'
    [StructLayout(LayoutKind.Sequential)]
    private struct FullFocusMonitorInfo { public int Size; public Rect Monitor; public Rect Work; public uint Flags; }
    [DllImport("user32")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32", EntryPoint = "GetMonitorInfoW")] private static extern bool FullFocusGetMonitorInfo(IntPtr monitor, ref FullFocusMonitorInfo info);

    public static int[] PinnedFullFocusMonitor(IntPtr player, int pid)
    {
        if (!OwnsLibraryKeyboard(player, pid) || Title(player) != "Viora · 本地播放预览") return new int[0];
        var monitor = MonitorFromWindow(player, 2);
        var info = new FullFocusMonitorInfo { Size = Marshal.SizeOf(typeof(FullFocusMonitorInfo)) };
        if (monitor == IntPtr.Zero || !FullFocusGetMonitorInfo(monitor, ref info)) return new int[0];
        var r = info.Monitor;
        return new[] { r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top };
    }

    public static int[] PinnedFullFocusClient(IntPtr player, int pid)
    {
        Rect r;
        if (!OwnsLibraryKeyboard(player, pid) || Title(player) != "Viora · 本地播放预览" ||
            !GetClientRect(player, out r)) return new int[0];
        var first = new Point { X = r.Left + 2, Y = r.Top + 2 };
        var last = new Point { X = r.Right - 3, Y = r.Bottom - 3 };
        if (!ClientToScreen(player, ref first) || !ClientToScreen(player, ref last)) return new int[0];
        int w = last.X - first.X + 1, h = last.Y - first.Y + 1;
        if (w < 320 || h < 240 || w > 3840 || h > 2160) return new int[0];
        foreach (int x in new[] { first.X, first.X + w / 2, last.X })
        foreach (int y in new[] { first.Y, first.Y + h / 2, last.Y })
            if (!OwnsLibraryPoint(player, pid, x, y)) return new int[0];
        return new[] { first.X, first.Y, w, h };
    }

    public static void PinnedSendFullscreenKey(IntPtr player, int pid, bool leave)
    {
        if (Title(player) != "Viora · 本地播放预览" || !OwnsLibraryKeyboard(player, pid))
            throw new InvalidOperationException("Expected the exact owned foreground native playback window; no key sent.");
        SendKey(player, pid, IntPtr.Zero, leave ? (ushort)0x1b : (ushort)0x46);
    }


'@
$sourceMarker='    public static void ActivateFocusedLibraryItem(IntPtr shell, int pid)'
$cs=Replace-Once $cs $sourceMarker ($methods+[Environment]::NewLine+$sourceMarker)
$src=Replace-Once $src "'WindowsReleaseDesktop.cs'" "'WindowsOwnedOrdinaryFullscreenFocus.cs'"
$preflightFailure='if ($LASTEXITCODE -ne 0) { throw ''Independent Windows stage preflight failed.'' }'
$src=Replace-Once $src $preflightFailure 'if ($LASTEXITCODE -ne 0) { $report | Write-Host; throw ''Independent Windows stage preflight failed.'' }'
$closeMarker='        $close = Wait-For ''Close Video control enabled'' 3000 { Get-Control $playerUi $button ''关闭视频'' }'
$src=Replace-Once $src $closeMarker ($before+[Environment]::NewLine+$closeMarker)
$returnMarker="        Close-NativeShell 'Library shell' "+'$launchAge'
$src=Replace-Once $src $returnMarker ($after+[Environment]::NewLine+$returnMarker)
$utf8Bom=[Text.UTF8Encoding]::new($true)
[IO.File]::WriteAllText($target,$src,$utf8Bom)
[IO.File]::WriteAllText($targetDesktop,$cs,$utf8Bom)
$proofExit=1
try {

    Push-Location -LiteralPath $checkout
    try {
        $smoke=@(& powershell.exe -NoProfile -NonInteractive -Sta -File $target -ExpectedStageTree $ExpectedStageTree 2>&1)
        $proofExit=$LASTEXITCODE
    } finally { Pop-Location }
    $smoke | Write-Output
    if($proofExit -eq 0) {
        foreach($key in @('viora_winui_release_library_offline=passed','viora_release_current_fullscreen_return_original_row=passed')) {
            if(@($smoke | Where-Object { $_ -ceq $key }).Count -ne 1) {throw "Missing unchanged or targeted strict marker: $key"}
        }
    }
} finally {
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $strict).Hash -cne $originalStart -or
        (Get-FileHash -Algorithm SHA256 -LiteralPath $desktop).Hash -cne $originalDesktopStart) {
        throw 'Original ordinary Release verification inputs changed.'
    }
}
if($proofExit -ne 0) { exit $proofExit }
