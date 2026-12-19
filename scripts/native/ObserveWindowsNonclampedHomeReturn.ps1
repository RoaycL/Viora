[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Prepare','Run')][string]$Phase,
    [Parameter(Mandatory)][string]$Native)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_REF -cne 'refs/heads/native/review-windows-home-detail-return-nonclamped' -or
    $env:GITHUB_EVENT_NAME -cne 'push' -or $env:GITHUB_JOB -cne 'nonclamped-return') {
    throw 'Unsupported scope for this isolated read-only transition proof.'
}
$Native = (Resolve-Path -LiteralPath $Native).Path
$head = (git -C $Native rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0 -or $head -cne 'eb76ac64fb37aee5ddd8eac6fc95867dbec5731e' -or
    -not $Native.StartsWith(([IO.Path]::GetFullPath($env:GITHUB_WORKSPACE).TrimEnd('\') + '\'),
        [StringComparison]::OrdinalIgnoreCase)) { throw 'Expected exact disposable candidate checkout.' }
function Replace-Exact([string]$Before,[string]$Anchor,[string]$Replacement) {
    if ([regex]::Matches($Before, [regex]::Escape($Anchor)).Count -ne 1) { throw 'Proof hook anchor changed.' }
    return $Before.Replace($Anchor,$Replacement)
}
$utf8 = [Text.UTF8Encoding]::new($false)
if ($Phase -ceq 'Prepare') {
    $fixture = Join-Path $Native 'native\windows\ShellWindow.HttpsFixturePointer.cs'
    $source = [IO.File]::ReadAllText($fixture,$utf8)
    $source = Replace-Exact $source '        Console.WriteLine("viora_https_winui_home_vertical_reveal=passed");' @'
        Console.WriteLine("viora_https_winui_home_vertical_reveal=passed");
        if (Environment.GetEnvironmentVariable("VIORA_NONCLAMPED_RETURN_DIRECTORY") is { } proofRoot)
        {
            string ready = System.IO.Path.Combine(proofRoot, "window-pid");
            System.IO.File.WriteAllText(ready, Environment.ProcessId.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
            foreach (var (width, height) in new[] { (960, 540), (1600, 900) })
            {
                string size = $"{width}x{height}";
                var request = System.IO.Path.Combine(proofRoot, $"use-{size}");
                var requestClock = Stopwatch.StartNew();
                while (!System.IO.File.Exists(request) && requestClock.Elapsed.TotalSeconds < 14)
                    await Task.Delay(40);
                if (!System.IO.File.Exists(request) || home.XamlRoot?.Size is not { } current ||
                    Math.Abs(current.Width - width) > 1 || Math.Abs(current.Height - height) > 2)
                    throw new InvalidOperationException("The measured detail-return viewport is not exact.");
                if (!Focused(poster) || scroll.ScrollableHeight < 6)
                    throw new InvalidOperationException("The nonclamped test requires the exact focused card and a positive range.");
                var tile = poster.TransformToVisual(sections).TransformBounds(
                    new Rect(0, 0, poster.ActualWidth, poster.ActualHeight));
                double tileTop = tile.Top + sections.Margin.Top;
                double tileBottom = tile.Bottom + sections.Margin.Top;
                double minimumFullyVisible = tileBottom - scroll.ViewportHeight;
                double placement = Math.Min(minimumFullyVisible, scroll.ScrollableHeight) * .5;
                if (placement <= 1 || tileTop - placement >= scroll.ViewportHeight - 1)
                    throw new InvalidOperationException("The owned card cannot be placed partially visible in the measured range.");
                scroll.ChangeView(null, placement, null, disableAnimation: true);
                await wait("the owned before-Detail midpoint settled", () =>
                    Focused(poster) && Math.Abs(scroll.VerticalOffset - placement) <= .75);
                double before = scroll.VerticalOffset;
                double available = scroll.ScrollableHeight;
                double viewport = scroll.ViewportHeight;
                if (before <= 0 || before >= available || tileBottom - before <= viewport + 1)
                    throw new InvalidOperationException("The before-Detail owned card was not genuinely clipped at a non-clamped offset.");

                Key(VirtualKey.Enter);
                await wait("Enter opened exact owned Detail at intermediate Home offset", () =>
                    _populatedDetail is { IsLoaded: true } owned &&
                    Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(owned) == "SyntheticHomeDetail-0");
                Key(VirtualKey.Escape);
                await wait("Esc returned to the exact owned poster", () =>
                    _populatedDetail is null && Focused(poster));
                double initialReturn = scroll.VerticalOffset;
                await Task.Delay(350);
                if (_populatedDetail is not null || !Focused(poster) || home.XamlRoot?.Size is not { } afterView ||
                    afterView.Width != current.Width || afterView.Height != current.Height)
                    throw new InvalidOperationException("The returned card owner or viewport changed during settling.");
                double after = scroll.VerticalOffset;
                var line = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"client={size} root={current.Width:F2}x{current.Height:F2} viewport={viewport:F2} max={available:F2} posterBottom={tileBottom:F2} before={before:F2} first={initialReturn:F2} settled={after:F2} diff={after-before:F2} focus=exact");
                var output = System.IO.Path.Combine(proofRoot,$"measured-{size}");
                System.IO.File.WriteAllText(output + ".tmp", line);
                System.IO.File.Move(output + ".tmp", output);
            }
        }
'@
    [IO.File]::WriteAllText($fixture,$source,$utf8)
    $caseFile = Join-Path $Native 'native\windows\tests\HttpsFixtureWindowCases.cs'
    $source = [IO.File]::ReadAllText($caseFile,$utf8)
    $source = Replace-Exact $source '        foreach (var (provider, mode, relogin) in cases)' @'
        if (Environment.GetEnvironmentVariable("VIORA_NONCLAMPED_RETURN_DIRECTORY") is not null)
            cases = [(2, "shell-home-smoke", false)];
        foreach (var (provider, mode, relogin) in cases)
'@
    $source = Replace-Exact $source '            foreach (string arg in new[] { HttpsFixtureLaunch.Flag,' @'
            if (Environment.GetEnvironmentVariable("VIORA_NONCLAMPED_RETURN_DIRECTORY") is { } evidenceDirectory)
            {
                start.Environment.Clear();
                foreach (string key in new[] { "SystemRoot", "SystemDrive", "windir", "PATH", "PATHEXT",
                    "COMSPEC", "USERNAME", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "ALLUSERSPROFILE",
                    "DOTNET_ROOT", "DOTNET_ROOT_X64", "ProgramData", "ProgramFiles", "ProgramFiles(x86)",
                    "CommonProgramFiles", "CommonProgramFiles(x86)", "GITHUB_ACTIONS", "RUNNER_ENVIRONMENT",
                    "RUNNER_OS", "GITHUB_REPOSITORY" })
                    if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
                start.Environment["VIORA_NONCLAMPED_RETURN_DIRECTORY"] = evidenceDirectory;
                start.Environment["APPDATA"] = Directory.CreateDirectory(Path.Combine(evidenceDirectory,"Roaming")).FullName;
                start.Environment["LOCALAPPDATA"] = Directory.CreateDirectory(Path.Combine(evidenceDirectory,"Local")).FullName;
                start.Environment["TEMP"] = start.Environment["TMP"] =
                    Directory.CreateDirectory(Path.Combine(evidenceDirectory,"Temp")).FullName;
            }
            foreach (string arg in new[] { HttpsFixtureLaunch.Flag,
'@
    [IO.File]::WriteAllText($caseFile,$source,$utf8)
    return
}

Add-Type -Path @((Join-Path $PSScriptRoot 'WindowsReleaseDesktop.cs'),
    (Join-Path $PSScriptRoot 'WindowsExactEmptyHome.cs')) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
$sync = Join-Path $env:RUNNER_TEMP 'viora-nonclamped-return'
if ((Test-Path -LiteralPath $sync) -or (Get-Process -Name 'Viora.Native.Windows' -ErrorAction SilentlyContinue)) {
    throw 'Expected fresh isolated native app state.'
}
[void](New-Item -ItemType Directory -Path $sync)
$exe = Join-Path $Native 'native\windows\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\Viora.Native.Windows.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Expected exact candidate native binary.' }
$env:VIORA_NONCLAMPED_RETURN_DIRECTORY = $sync
$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = (Get-Command dotnet).Source
$start.Arguments = 'run --file native/windows/tests/VerifyHttpsLogin.cs -- native/core/target/release/viora_core.dll native/fixtures/https-range-sample.mp4.gz.b64 --window "' + $exe + '"'
$start.WorkingDirectory = $Native
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$p = [Diagnostics.Process]::Start($start)
$null = $p.Handle
$out = $p.StandardOutput.ReadToEndAsync()
$err = $p.StandardError.ReadToEndAsync()
function Read-Probe([string]$Name,[int]$MaxSeconds) {
    $file = Join-Path $sync $Name
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed.TotalSeconds -lt $MaxSeconds) {
        if (Test-Path -LiteralPath $file -PathType Leaf) { return [IO.File]::ReadAllText($file).Trim() }
        $p.Refresh()
        if ($p.HasExited) { throw "Fixture ended before $Name." }
        Start-Sleep -Milliseconds 65
    }
    throw "Fixture timed out waiting for $Name."
}
try {
    # Let stock pointer/rail checks finish before changing display or viewport.
    $ownerId = Read-Probe 'window-pid' 120
    if ($ownerId -cnotmatch '^[1-9][0-9]{0,8}$') { throw 'Invalid isolated app PID.' }
    $owner = Get-Process -Id ([int]$ownerId)
    try {
        if (-not [string]::Equals($owner.Path,$exe,[StringComparison]::OrdinalIgnoreCase)) { throw 'Wrong app owner.' }
        $windows = @([WindowsReleaseDesktop]::Windows() | Where-Object { [WindowsReleaseDesktop]::Owns($_,$owner.Id) })
        if ($windows.Count -ne 1) { throw 'Expected exactly one window in the fixture process.' }
        $win = $windows[0]
        $desktop = [WindowsExactEmptyHome+CaptureDesktop]::new()
        try {
            [void][WindowsReleaseDesktop]::ShowWindow($win,9)
            [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
            foreach ($size in @(@{w=960;h=540},@{w=1600;h=900})) {
                $exact = $false
                for ($i=0; $i -lt 3; $i++) {
                    [WindowsExactEmptyHome]::Resize($win,$owner.Id,$size.w,$size.h)
                    Start-Sleep -Milliseconds 350
                    if ([WindowsExactEmptyHome]::HasClientSize($win,$owner.Id,$size.w,$size.h)) { $exact = $true; break }
                }
                if (-not $exact) { throw 'Exact client unavailable.' }
                Start-Sleep -Milliseconds 650
                $bmp = [WindowsExactEmptyHome]::Capture($win,$owner.Id,$size.w,$size.h)
                $bmp.Dispose() # owned pixels checked only, no screenshots or packages published
                $tag = "$($size.w)x$($size.h)"
                [IO.File]::WriteAllText((Join-Path $sync "use-$tag"),'verified')
                $measure = Read-Probe "measured-$tag" 8
                if ($measure -cnotmatch '^client=[0-9xA-Za-z= .-]+$') { throw 'Unexpected bounded measurement.' }
                Write-Host "VIORA_NONCLAMPED_HOME_DETAIL_RETURN: $measure"
            }
        } finally { $desktop.Dispose() }
    } finally { $owner.Dispose() }
    if (-not $p.WaitForExit(18000)) { throw 'Native control did not retire.' }
    $note = ($out.GetAwaiter()).GetResult()
    if ($p.ExitCode -ne 0 -or @($note -split '\r?\n' |
        Where-Object { $_ -ceq 'viora_https_winui_home_handoff_jellyfin=passed' }).Count -ne 1) {
        throw 'The surrounding native fixture failed.'
    }
} catch {
    $logs = @(@($out,$err) | ForEach-Object {
        if ($_.IsCompleted -and -not $_.IsFaulted -and -not $_.IsCanceled) { ($_.GetAwaiter()).GetResult() }
    }) -join [char]10
    $known = @([regex]::Matches($logs,
        '(?m)^viora_[a-z0-9_]+=passed\r?$|[A-Z]{2,6}\d{4,5}(?=[:\s])|Synthetic HTTPS window failed: (?:\w+Exception|[a-zA-Z -]{8,80})') |
        ForEach-Object { $_.Value.Trim() } | Sort-Object -Unique)
    Write-Host "VIORA_NONCLAMPED_RETURN_STAGES: $($known -join '; ')"
    throw
} finally {
    $p.Refresh()
    if (-not $p.HasExited) { [void]$p.WaitForExit(12000) }
    if (-not $p.HasExited) { $p.Kill() }
    $p.Dispose()
    Remove-Item Env:\VIORA_NONCLAMPED_RETURN_DIRECTORY -ErrorAction SilentlyContinue
}
