# Exact-side harness extension only; no source-tree or binary instrumentation.
[CmdletBinding()]
param(
    [string]$StageSha,
    [ValidateSet('added','recent')][string]$Mode
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:GITHUB_REF -cne 'refs/heads/native/review-windows-home-standalone-back-clip' -or
    $env:GITHUB_EVENT_NAME -cne 'push' -or $StageSha -cnotmatch '\A[0-9a-f]{64}\z') {
    throw 'Only the isolated hosted exact Release job may run this synthetic Windows input check.'
}
$encoding = [Text.UTF8Encoding]::new($true)
$script = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'VerifyWindowsReleaseUi.ps1'))
$injectStart = "        "+'$list'+ " = Wait-For 'visible native local video list'"
$injectEnd = "        Close-NativeShell 'Library shell' "+'$launchAge'
$start = $script.IndexOf($injectStart, [StringComparison]::Ordinal)
$end = $script.IndexOf($injectEnd, [StringComparison]::Ordinal)
if ($start -lt 0 -or $end -lt $start) { throw 'The previously reviewed local file picker flow changed.' }
$insert = @'
        if ($env:VIORA_HOME_BACK_PROOF -cnotin @('added','recent')) {
            throw 'An exact local Home Back proof mode is required.'
        }
        $libraryNavId = $library.GetRuntimeId() -join ','
        Focus-Control 'same Library rail before off-Home Back' $shell $library
        if (-not (Has-ExactFocus $shell $library $libraryNavId)) { throw 'Lost the Library rail.' }
        [WindowsReleaseDesktop]::HomeBackProbeKey($shell, $appPid, 0x1b)
        $null = Wait-For 'ordinary Library rail Back returns to current Library content, not Home' 4000 {
            ($null -ne (Get-LocalLibraryRow $sampleName)) -and
            (-not (Has-ExactFocus $shell $library $libraryNavId)) -and
            ([WindowsReleaseDesktop]::GetForegroundWindow() -eq $shell)
        }
        $nav = Wait-For 'native Home rail' 3000 { Get-Control $shellUi $button '首页' }
        Activate-Button 'native Home rail' $shell $nav
        $hero = Wait-For 'existing ordinary Home Hero action' 5000 { Get-Control $shellUi $button '添加服务器' }
        $heroId = $hero.GetRuntimeId() -join ','
        $homeWindow = [WindowsReleaseDesktop]::HomeBackProbeClient($shell, $appPid)
        $null = Wait-For 'same real Hero focus at top' 4000 { Has-ExactFocus $shell $hero $heroId }

        function Get-HomeY {
            $bounds = $hero.Current.BoundingRectangle
            if ([WindowsReleaseDesktop]::HomeBackProbeClient($shell, $appPid) -cne $homeWindow) {
                throw 'Shell visibility, ownership or client rectangle changed during the Home Back proof.'
            }
            if ($bounds.IsEmpty) { return }
            if ([double]::IsNaN($bounds.Top) -or [double]::IsInfinity($bounds.Top)) { throw 'Invalid Hero geometry.' }
            return [double]$bounds.Top
        }
        $zeroY = Get-HomeY
        if ($null -eq $zeroY) { throw 'The initially settled Hero has no actual layout bounds.' }

        function Get-VerticalHomeAutomation($Card) {
            $stopId = $shellUi.GetRuntimeId() -join ','
            $walk = [Windows.Automation.TreeWalker]::RawViewWalker
            $owner = $null
            $node = $walk.GetParent($Card)
            for ($depth = 0; $depth -lt 20 -and $null -ne $node; $depth++) {
                if (($node.GetRuntimeId() -join ',') -ceq $stopId) { return $owner }
                if ($node.Current.ProcessId -ne $appPid) { throw 'Unexpected ancestor in the owned Home automation chain.' }
                $scroll = $null
                if ($node.TryGetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern, [ref]$scroll) -and
                    $null -ne $scroll -and $scroll.Current.VerticallyScrollable) {
                    if ($null -ne $owner) { throw 'Ambiguous vertical Home scroll provider.' }
                    $owner = $scroll
                }
                $node = $walk.GetParent($node)
            }
            throw 'Cannot tie the vertical scroll provider to the exact owned Home shell.'
        }
        function Get-FocusedLocalCard([string]$HelpText) {
            $focused = [Windows.Automation.AutomationElement]::FocusedElement
            if ($null -eq $focused) { return }
            $info = $focused.Current
            if ($info.ProcessId -eq $appPid -and $info.ControlType -eq $button -and
                $info.Name -cin @($sampleName, [IO.Path]::GetFileNameWithoutExtension($sampleName)) -and
                $info.HelpText -ceq $HelpText -and -not $info.IsOffscreen -and
                (Is-UiaDescendant $focused ($shellUi.GetRuntimeId() -join ','))) { return $focused }
        }
        function Move-ToLocalCard([string]$HelpText) {
            if (-not (Has-ExactFocus $shell $hero $heroId)) { throw 'Lost the actual Hero; no Down sent.' }
            [WindowsReleaseDesktop]::HomeBackProbeKey($shell, $appPid, 0x28)
            $open = Wait-For 'ordinary welcome Open Video focus' 3000 {
                $candidate = Get-Control $shellUi $button '打开视频'
                if ($candidate -and (Has-ExactFocus $shell $candidate ($candidate.GetRuntimeId() -join ','))) { $candidate }
            }
            if (-not $open) { throw 'Lost Open Video during native two-Down admission.' }
            [WindowsReleaseDesktop]::HomeBackProbeKey($shell, $appPid, 0x28)
            $rowTarget = Wait-For 'actual admitted local shelf keyboard focus' 4000 { Get-FocusedLocalCard $HelpText }
            return $rowTarget
        }
        $help = '打开本次加入的本地视频'
        if ($env:VIORA_HOME_BACK_PROOF -ceq 'recent') {
            $card = Move-ToLocalCard $help
            if (-not (Has-ExactFocus $shell $card ($card.GetRuntimeId() -join ','))) {
                throw 'Cannot start the actual exact added clip to populate Recent.'
            }
            [WindowsReleaseDesktop]::ActivateFocusedButton($shell, $appPid, [IntPtr]::Zero)
            $player = Wait-For 'owned native local player only to populate the Recent shelf' 9000 {
                Get-ExactWindow 'Viora · 本地播放预览'
            }
            $playerUi = [Windows.Automation.AutomationElement]::FromHandle($player)
            $null = Wait-For 'owned player opened the selected local clip' 6000 {
                Get-Control $playerUi $button '关闭视频'
            }
            $recentHelp = '重新打开本次会话的视频'
            $recentCondition = [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, $button),
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $sampleName),
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::HelpTextProperty, $recentHelp)
            ))
            $playWait = [Diagnostics.Stopwatch]::StartNew()
            $liveRecent = 0
            while ($playWait.ElapsedMilliseconds -lt 6500 -and $liveRecent -eq 0) {
                $liveRecent = $shellUi.FindAll([Windows.Automation.TreeScope]::Descendants, $recentCondition).Count
                if ($liveRecent -eq 0) { Start-Sleep -Milliseconds 150 }
            }
            Write-Host "viora_home_back_recent live-admitted=$liveRecent wait-ms=$($playWait.ElapsedMilliseconds)"
            if ([WindowsReleaseDesktop]::GetForegroundWindow() -ne $player -or
                -not [WindowsReleaseDesktop]::Close($player, $appPid)) {
                throw 'Cannot return from the exact owned player used for Recent admission.'
            }
            $null = Wait-For 'same Home focus restored after local player' 6000 {
                $player -notin [WindowsReleaseDesktop]::Windows() -and
                [WindowsReleaseDesktop]::GetForegroundWindow() -eq $shell -and
                $null -ne (Get-FocusedLocalCard $help)
            }
            $recentCount = $shellUi.FindAll([Windows.Automation.TreeScope]::Descendants, $recentCondition).Count
            $bookmarkPositive = 0
            foreach ($root in @((Join-Path $scratch 'Local\Viora.Native.Windows'), (Join-Path $known 'Viora.Native.Windows'))) {
                $directory = Join-Path $root 'Resume\v1'
                if (-not (Test-Path -LiteralPath $directory -PathType Container)) { continue }
                $entries = @(Get-ChildItem -LiteralPath $directory -Force | Select-Object -First 2)
                if ($entries.Count -gt 1) { throw 'Unexpected multiple records in the exact synthetic playback profile.' }
                foreach ($entry in $entries) {
                    if ($entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                        $entry.Name -cnotmatch '\A[0-9A-F]{64}\.ms\z' -or $entry.Length -lt 1 -or $entry.Length -gt 16) {
                        throw 'Unexpected record in the exact synthetic playback profile.'
                    }
                    $value = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($entry.FullName))
                    if ($value -cmatch '\A[1-9][0-9]{0,4}\z' -and [int]$value -le 14000) { $bookmarkPositive++ }
                }
            }
            Write-Host "viora_home_back_recent stopped-admitted=$recentCount positive-bookmark=$bookmarkPositive"
            if ($recentCount -ne 1) { throw 'Stock native player did not populate exactly one real Recent card; Back not exercised on Recent.' }
            # The first native Up from the actual Added card goes to Recent.
            $help = '重新打开本次会话的视频'
            [WindowsReleaseDesktop]::HomeBackProbeKey($shell, $appPid, 0x26)
            $null = Wait-For 'player truly populated the Recent shelf, no injected history' 4000 { Get-FocusedLocalCard $help }
        } else {
            $null = Move-ToLocalCard $help
        }
        function Assert-Reset([string]$Signal) {
            $card = Wait-For 'same exact local card before Back' 3000 { Get-FocusedLocalCard $help }
            $cardId = $card.GetRuntimeId() -join ','
            $outer = Get-VerticalHomeAutomation $card
            $evidence = Wait-For 'positive outer vertical scroll before Back' 3000 {
                $pointY = Get-HomeY
                $delta = if ($null -ne $pointY) { [Math]::Round($zeroY - $pointY, 2) }
                $pct = if ($null -ne $outer) { $outer.Current.VerticalScrollPercent }
                # Native UIA hides clipped children. Prove the same actual
                # viewport scrolled by its unique vertical Scroll provider.
                if (($null -ne $delta -and $delta -ge 8) -or
                    ($null -eq $pointY -and $null -ne $pct -and $pct -gt .5 -and $pct -le 100)) {
                    [pscustomobject]@{ Pixels=$delta; Percent=$pct }
                }
            }
            if (-not (Has-ExactFocus $shell $card $cardId)) { throw 'Exact local card lost focus before Back.' }
            if ($Signal -ceq 'XButton1') {
                $point = $card.Current.BoundingRectangle
                if ($point.IsEmpty) { throw 'The owned exact card has no live pointer bounds.' }
                $x = [int][Math]::Floor($point.Left + $point.Width * .5)
                $y = [int][Math]::Floor($point.Top + $point.Height * .30)
                [WindowsReleaseDesktop]::PointAtLibraryRow($shell, $appPid, $x, $y)
                if (-not (Has-ExactFocus $shell $card $cardId)) { throw 'Pointer motion changed exact card focus.' }
                [WindowsReleaseDesktop]::HomeBackProbeMouse($shell, $appPid, $x, $y)
            } else {
                [WindowsReleaseDesktop]::HomeBackProbeKey($shell, $appPid, 0x1b)
            }
            try {
                $null = Wait-For "$Signal returns to the exact Hero focus and previous top position" 4000 {
                    if (Has-ExactFocus $shell $hero $heroId) {
                        $atY = Get-HomeY
                        ($null -ne $atY -and [Math]::Abs($zeroY - $atY) -lt .75) -and
                            ($null -eq $outer -or [Math]::Abs($outer.Current.VerticalScrollPercent) -lt .1)
                    }
                }
            } catch {
                try {
                    $afterPct = if ($null -ne $outer) { $outer.Current.VerticalScrollPercent } else { 'unavailable' }
                    $afterY = Get-HomeY
                    $afterDelta = if ($null -ne $afterY) { [Math]::Round($zeroY - $afterY, 2) } else { 'clipped' }
                    $atHero = Has-ExactFocus $shell $hero $heroId
                    $atCard = Has-ExactFocus $shell $card $cardId
                    Write-Host "viora_home_back_failure hero-focus=$atHero card-focus=$atCard before-pct=$($evidence.Percent) after-pct=$afterPct after-px=$afterDelta"
                } catch {}
                throw
            }
            Start-Sleep -Milliseconds 300
            $settledY = Get-HomeY
            if ($null -eq $settledY) { throw 'Hero is still clipped after Back.' }
            $after = [Math]::Round($zeroY - $settledY, 2)
            if (-not (Has-ExactFocus $shell $hero $heroId) -or [Math]::Abs($after) -ge .75 -or
                ($null -ne $outer -and [Math]::Abs($outer.Current.VerticalScrollPercent) -ge .1)) {
                throw 'Hero reset did not settle at the same top position and focus.'
            }
            if ($null -ne (Get-ExactWindow 'Viora · 本地播放预览') -or
                $null -ne (Get-Control $shellUi $button '添加本地视频')) {
                throw 'Back activated another page or player, rather than only returning to the exact Home Hero.'
            }
            $startPx = if ($null -ne $evidence.Pixels) { $evidence.Pixels } else { 'clipped' }
            $startPct = if ($null -ne $evidence.Percent) { [Math]::Round($evidence.Percent, 2) } else { 'unavailable' }
            $endPct = if ($null -ne $outer) { [Math]::Round($outer.Current.VerticalScrollPercent, 2) } else { 'unavailable' }
            Write-Host "viora_home_back_measure mode=$env:VIORA_HOME_BACK_PROOF signal=$Signal before-px=$startPx after-px=$after before-pct=$startPct after-pct=$endPct client=$homeWindow"
        }
        Assert-Reset 'Escape'
        $null = Move-ToLocalCard $help
        Assert-Reset 'XButton1'
        for ($i = 1; $i -le 2; $i++) {
            [WindowsReleaseDesktop]::HomeBackProbeKey($shell, $appPid, 0x1b)
            Start-Sleep -Milliseconds 260
            if (-not (Has-ExactFocus $shell $hero $heroId) -or [Math]::Abs($zeroY - (Get-HomeY)) -ge .75 -or
                $null -ne (Get-ExactWindow 'Viora · 本地播放预览')) {
                throw 'Standalone Back on the settled Hero must neither route, minimize nor exit.'
            }
        }
        Close-NativeShell 'Home shell' $launchAge
'@
$script = $script.Substring(0, $start) + $insert + $script.Substring($end + $injectEnd.Length)
$script = $script.Replace("'WindowsReleaseDesktop.cs'","'WindowsReleaseHomeBackScratch.cs'")
$script = $script.Replace("'viora_winui_release_library_offline=passed'","'viora_winui_release_home_back=passed'")
$helper = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'WindowsReleaseDesktop.cs'))
$helper += @'


public static partial class WindowsReleaseDesktop
{
    [DllImport("user32")] private static extern bool IsIconic(IntPtr window);

    public static string HomeBackProbeClient(IntPtr shell, int pid)
    {
        Rect c;
        Point origin = new Point();
        if (!Owns(shell, pid) || !IsWindowVisible(shell) || IsIconic(shell) ||
            GetForegroundWindow() != shell || !InputDesktopReady() ||
            Title(shell) != "Viora · 原生预览" || !GetClientRect(shell, out c) ||
            !ClientToScreen(shell, ref origin) || c.Right < 800 || c.Bottom < 500)
            throw new InvalidOperationException("The owned active Viora client is not measurable.");
        return c.Right + "x" + c.Bottom + "@" + origin.X + "," + origin.Y;
    }

    public static void HomeBackProbeKey(IntPtr shell, int pid, ushort key)
    {
        if (key != 0x1b && key != 0x28 && key != 0x26 || !OwnsLibraryKeyboard(shell, pid))
            throw new InvalidOperationException("Unexpected keyboard destination/key; no input sent.");
        HomeBackProbeClient(shell, pid);
        SendKey(shell, pid, IntPtr.Zero, key);
    }

    public static void HomeBackProbeMouse(IntPtr shell, int pid, int x, int y)
    {
        HomeBackProbeClient(shell, pid);
        Point cursor;
        var point = new Point { X = x, Y = y };
        if (!OwnsLibraryPoint(shell, pid, x, y) || !GetCursorPos(out cursor) ||
            cursor.X != x || cursor.Y != y)
            throw new InvalidOperationException("The known local card point is no longer owned.");
        foreach (int key in new[] { 1, 2, 4, 5, 6, 0x10, 0x11, 0x12, 0x5b, 0x5c })
            if (GetAsyncKeyState(key) < 0) throw new InvalidOperationException("Unexpected held key or button.");
        var inputs = new[]
        {
            new Input { Data = new InputData { Mouse = new MouseData { Flags = 0x80, Data = 1 } } },
            new Input { Data = new InputData { Mouse = new MouseData { Flags = 0x100, Data = 1 } } },
        };
        int size = Marshal.SizeOf(typeof(Input));
        if (IntPtr.Size != 8 || size != 40 || !OwnsLibraryPoint(shell, pid, x, y))
            throw new InvalidOperationException("Unexpected mouse ABI or owner.");
        uint sent = SendInput(2, inputs, size);
        if (sent != 2)
        {
            int error = Marshal.GetLastWin32Error();
            if (sent == 1 && GetForegroundWindow() == shell && GetAncestor(WindowFromPoint(point), 2) == shell)
                SendInput(1, new[] { inputs[1] }, size);
            throw new Win32Exception(error, "Exact XButton1 delivery did not complete; no retry.");
        }
    }
}
'@
$test = Join-Path $PSScriptRoot 'VerifyWindowsReleaseHomeBackScratch.ps1'
$inputSource = Join-Path $PSScriptRoot 'WindowsReleaseHomeBackScratch.cs'
if ((Test-Path -LiteralPath $test) -or (Test-Path -LiteralPath $inputSource)) { throw 'A scratch input file already exists.' }
try {
    [IO.File]::WriteAllText($test, $script, $encoding)
    [IO.File]::WriteAllText($inputSource, $helper, $encoding)
    $env:VIORA_HOME_BACK_PROOF = $Mode
    $result = @(& powershell.exe -NoProfile -NonInteractive -Sta -File $test -ExpectedStageTree $StageSha)
    if ($LASTEXITCODE -ne 0) { $result | Write-Output; exit $LASTEXITCODE }
    $result | Write-Output
    if (@($result | Where-Object { $_ -ceq 'viora_winui_release_home_back=passed' }).Count -ne 1) {
        throw 'No exact end-to-end Release Home Back marker.'
    }
} finally {
    if (Test-Path -LiteralPath $test) { Remove-Item -LiteralPath $test }
    if (Test-Path -LiteralPath $inputSource) { Remove-Item -LiteralPath $inputSource }
}
