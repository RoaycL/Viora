[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{64}\z')][string]$ExpectedStageTree)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_JOB -cne 'ordinary-continue' -or $env:GITHUB_REF -cne 'refs/heads/native/review-ordinary-continue-row-0b1f819') {
    throw 'This proof runs only on the exact disposable hosted Windows worker.'
}
$checkout=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'ordinary-candidate')).Path
if ((git -C $checkout rev-parse HEAD).Trim() -cne '0b1f819c56815be38d939309da216f9818fba2c7' -or @(git -C $checkout diff --name-only).Count -ne 0){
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
        $priorRange=$beforeTimeline.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
        $stored=[double]$priorRange.Current.Value
        $whole=[double]$priorRange.Current.Maximum
        if ($whole -lt 13500 -or $whole -gt 14500 -or [Math]::Abs($stored - $whole*0.8) -gt 450) { throw "Unproven pre-close owned 80% position: $stored/$whole" }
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
        [WindowsReleaseDesktop]::SizeContinueClient($replay,$appPid,[int]$env:VIORA_PROOF_W,[int]$env:VIORA_PROOF_H)
        $continue = Wait-For 'ordinary owned bookmark dialog offers both Continue and Start Over after one Enter' 4000 {
            if (-not [WindowsReleaseDesktop]::OwnsLibraryKeyboard($replay,$appPid)) { return }
            $resume = Get-Control $replayUi $button '继续播放'
            $restart = Get-Control $replayUi $button '从头播放'
            if ($null -ne $resume -and $null -ne $restart -and
                $resume.Current.ProcessId -eq $appPid -and $restart.Current.ProcessId -eq $appPid) { return $resume }
        }
        Write-Host "VIORA_RELEASE_FOCUS_REPLAY_MODAL: shell=$shell player=$replay one-Enter=true owned-Continue-and-Start-Over=true"
        Focus-Control 'owned saved-position dialog: 继续播放' $replay $continue
        $age=[Diagnostics.Stopwatch]::StartNew()
        [WindowsReleaseDesktop]::ActivateFocusedButton($replay,$appPid,[IntPtr]::Zero)
        $firstMs=-1; $position=-1.0; $seenRange=$false; $polls=0
        while ($age.ElapsedMilliseconds -lt 4000) {
            if ($replay -ne [WindowsReleaseDesktop]::GetForegroundWindow() -or -not [WindowsReleaseDesktop]::Owns($replay,$appPid)) { throw 'Lost owned replay window during observation.' }
            $polls++
            $chapter=[WindowsReleaseDesktop]::FixtureChapter($replay,$appPid)
            if ($chapter -in @(0,1) -and $firstMs -lt 0) { throw "Observed replay from zero/wrong initial chapter $chapter after $($age.ElapsedMilliseconds) ms." }
            if ($chapter -eq 2) {
                if($firstMs -lt 0) { $firstMs=$age.ElapsedMilliseconds }
                $peer=Get-Control $replayUi $sliderType '播放进度' 'VioraLocalTimeline'
                if($null -ne $peer -and $peer.Current.ProcessId -eq $appPid) {
                    $range=$peer.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
                    $position=[double]$range.Current.Value
                    if ([Math]::Abs([double]$range.Current.Maximum - $whole) -le 100 -and
                        $position -ge ($stored-450) -and $position -le ($stored+$age.ElapsedMilliseconds+500) -and 
                        $position -le $whole -and $age.ElapsedMilliseconds -lt 4000) { $seenRange=$true; break }
                }
            }
            Start-Sleep -Milliseconds 25
        }
        if (-not $seenRange -or $firstMs -lt 0 -or $firstMs -ge 4000) { throw "Continue not proven within 4s: firstRedMs=$firstMs state=$position/$whole expected=$stored polls=$polls" }
        Write-Host "VIORA_RELEASE_TRUE_CONTINUE: client=$($env:VIORA_PROOF_W)x$($env:VIORA_PROOF_H) hwnd=$replay pid=$appPid firstObservedFixtureFrame=red firstMs=$firstMs measuredMs=$($age.ElapsedMilliseconds) savedMs=$stored actualMs=$position durationMs=$whole polls=$polls stockNinePixels=true oneContinue=true"
        if (-not [WindowsReleaseDesktop]::Close($replay, $appPid)) { throw 'Could not close owned replay window.' }
        $null = Wait-For 'original row and exact keyboard focus restored again after replay closes' 5000 {
            $replay -notin [WindowsReleaseDesktop]::Windows() -and (Test-ExactLibraryKeyTarget $sampleName $rowId $listId)
        }
        Write-Host 'viora_release_exact_continue_return_original_row=passed'

'@
$methods=@'
    [DllImport("user32")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32", SetLastError=true)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    public static void SizeContinueClient(IntPtr hwnd, int pid, int w, int h)
    {
        var title = Title(hwnd);
        if (!Owns(hwnd,pid) || (title != "Viora · 原生预览" && title != "Viora · 本地播放预览") ||
            !((w==960 && h==540) || (w==1600 && h==900))) throw new InvalidOperationException("Invalid owned HWND or matrix case.");
        ShowWindow(hwnd, 9); // restore; resize this disposable owned window only
        for(int n=0;n<4;n++) {
            Rect c, outer;
            if (!GetClientRect(hwnd,out c) || !GetWindowRect(hwnd,out outer)) throw new InvalidOperationException("Cannot measure exact client.");
            int width=w+(outer.Right-outer.Left)-(c.Right-c.Left), height=h+(outer.Bottom-outer.Top)-(c.Bottom-c.Top);
            if(!SetWindowPos(hwnd,IntPtr.Zero,16,22,width,height,0x14)) throw new InvalidOperationException("Could not size owned HWND.");
            System.Threading.Thread.Sleep(70);
            if(GetClientRect(hwnd,out c) && c.Right-c.Left==w && c.Bottom-c.Top==h) {
                var a=new Point{X=2,Y=2}; var z=new Point{X=w-3,Y=h-3};
                if(ClientToScreen(hwnd,ref a) && ClientToScreen(hwnd,ref z) && a.X>=0 && a.Y>=0 && 
                   z.X<GetSystemMetrics(0) && z.Y<GetSystemMetrics(1)) return;
                throw new InvalidOperationException("Matrix client is outside the disposable primary display.");
            }
        }
        throw new InvalidOperationException("Actual HWND client size does not match matrix.");
    }
    public static int FixtureChapter(IntPtr hwnd,int pid)
    {
        var probe=new ColorFailureProbe();
        Color(hwnd,pid,'R',probe); // exact stock nine-pixel single read, no screenshots or re-sampling
        return probe.LastProofBin;
    }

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
$cs=Replace-Once $cs '        private bool capped;' ('        internal int LastProofBin = -1;'+[Environment]::NewLine+'        private bool capped;')
$cs=Replace-Once $cs '            if (read != ColorRead.Full) return;' ('            LastProofBin=read==ColorRead.Full?(int)frame:-1;'+[Environment]::NewLine+'            if (read != ColorRead.Full) return;')
$shellMoment="        Write-Host 'Release UI: Library offline playback; Home Open Video/Ctrl+O is outside this gate'"
$shellNew='        [WindowsReleaseDesktop]::SizeContinueClient($shell,$appPid,[int]$env:VIORA_PROOF_W,[int]$env:VIORA_PROOF_H)'
$src=Replace-Once $src $shellMoment ($shellNew+[Environment]::NewLine+$shellMoment)
$videoMoment="        Write-Host 'Release UI: verify visible playback chapters'"
$videoNew='        [WindowsReleaseDesktop]::SizeContinueClient($player,$appPid,[int]$env:VIORA_PROOF_W,[int]$env:VIORA_PROOF_H)'
$src=Replace-Once $src $videoMoment ($videoNew+[Environment]::NewLine+$videoMoment)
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
        foreach($key in @('viora_winui_release_library_offline=passed','viora_release_exact_continue_return_original_row=passed')) {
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
