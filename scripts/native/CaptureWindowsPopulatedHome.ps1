[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Prepare','Capture')][string]$Phase,
    [Parameter(Mandatory)][string]$Stable, [Parameter(Mandatory)][string]$Native)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_REF -cne 'refs/heads/native/review-windows-populated-viewport-measure' -or
    $env:GITHUB_JOB -cne 'populated-home') { throw 'This test only supports the exact isolated hosted Windows job.' }

$legacySha = 'bff4dbf6e10d79bee4f220e919477af76dce3feb'
$nativeSha = '078888a2807a515573db1a812bb3d429b5b0caa4'
function Get-ExactCheckout([string]$Path, [string]$Sha) {
    $full = (Resolve-Path -LiteralPath $Path).Path
    $observed = (git -C $full rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $observed -cne $Sha -or
        -not $full.StartsWith(([IO.Path]::GetFullPath($env:GITHUB_WORKSPACE).TrimEnd('\') + '\'),
            [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected disposable fixture checkout.' }
    return $full
}
$Stable = Get-ExactCheckout $Stable $legacySha
$Native = Get-ExactCheckout $Native $nativeSha
function Replace-Exact([string]$Before, [string]$Anchor, [string]$Replacement) {
    if ([regex]::Matches($Before, [regex]::Escape($Anchor)).Count -ne 1) { throw 'Fixture hook anchor changed.' }
    return $Before.Replace($Anchor, $Replacement)
}
$utf8 = [Text.UTF8Encoding]::new($false)
$catalog = [IO.File]::ReadAllText((Join-Path $Native 'native\windows\tests\HttpsCatalogCases.cs'), $utf8)
$owned = [regex]::Match($catalog, '(?s)byte\[\] owned = Convert\.FromBase64String\((.*?)\);')
if (-not $owned.Success -or -not $catalog.Contains('"Id":"film-tv"') -or
    -not $catalog.Contains('"Id":"film-decoy-a"') -or -not $catalog.Contains('"Id":"film-decoy-b"')) {
    throw 'The exact owned catalog/art fixture changed.'
}
$base64 = -join @([regex]::Matches($owned.Groups[1].Value, '"([a-zA-Z0-9/+=]+)"') | ForEach-Object { $_.Groups[1].Value })
$jpg = [Convert]::FromBase64String($base64)
if ($jpg.Length -lt 300 -or $jpg.Length -gt 4096 -or $jpg[0] -ne 255 -or $jpg[1] -ne 216) { throw 'Unexpected fixture art.' }
$sha = [Security.Cryptography.SHA256]::Create()
try { $artSha = [BitConverter]::ToString($sha.ComputeHash($jpg)).Replace('-', '').ToLowerInvariant() }
finally { $sha.Dispose() }

if ($Phase -ceq 'Prepare') {
    $data = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'windows_legacy_populated_fixture.dart'), $utf8)
    $data = Replace-Exact $data '__SYNTHETIC_ART_BASE64__' $base64
    [IO.File]::WriteAllText((Join-Path $Stable 'lib\ci_populated_fixture_data.dart'), $data, $utf8)
    $main = [IO.File]::ReadAllText((Join-Path $Stable 'lib\main.dart'), $utf8)
    $main = Replace-Exact $main '  final container = ProviderContainer();' '  final container = await fixture.makeContainer();'
    $main = "import 'ci_populated_fixture_data.dart' as fixture;" + [char]10 + $main
    [IO.File]::WriteAllText((Join-Path $Stable 'lib\ci_populated_reference.dart'), $main, $utf8)

    $legacyHomeFile = Join-Path $Stable 'lib\features\home\home_page.dart'
    $src = [IO.File]::ReadAllText($legacyHomeFile,$utf8)
    $src = "import '../../ci_populated_fixture_data.dart' as ownedFixture;" + [char]10 + $src
    $src = Replace-Exact $src '    _focus.order = [for (final section in sections) section.row];' @'
    _focus.order = [for (final section in sections) section.row];
    ownedFixture.observeHome(() {
      if (!mounted) return false;
      if (!_anchor.hasFocus) { _anchor.requestFocus(); return false; }
      return _focus.focusRow(2, index: 2);
    }, () => _scroll.hasClients ? _scroll.offset : null, () {
      if (_scroll.hasClients) _scroll.jumpTo(0);
    });
'@
    $src = Replace-Exact $src '                if (!_focus.remember(2, i)) return;' @'
                if (!_focus.remember(2, i)) return;
                ownedFixture.noteSelection(i, recent[i].primary.id);
'@
    [IO.File]::WriteAllText($legacyHomeFile, $src, $utf8)

    # Observe the stock Debug fixture only after existing focus and visible artwork assertions.
    # Write these source changes only to the otherwise untouched disposable checkouts.
    $homeSourceFile = Join-Path $Native 'native\windows\HttpsFixtureCatalog.Home.cs'
    $src = [IO.File]::ReadAllText($homeSourceFile, $utf8)
    $src = Replace-Exact $src '        Invoke(buttons[2]);' @'
        if (System.Environment.GetEnvironmentVariable("VIORA_MATCHED_HOME_SYNC") is { } proof)
        {
            var scroll = home.Children.OfType<ScrollViewer>().Single();
            System.IO.File.WriteAllText(System.IO.Path.Combine(proof, "winui-natural-scroll"),
                scroll.VerticalOffset.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
            if (Math.Abs(scroll.VerticalOffset) > .30)
                scroll.ChangeView(null, 0, null, disableAnimation: true);
            bool CurrentZero() => Math.Abs(scroll.VerticalOffset) <= .30 &&
                ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[2]) &&
                ReferenceEquals(preview.Applied?.Target, selection.Entries[2]) &&
                preview.Applied?.Artwork is not null && Pixel(artwork: true);
            await WaitFor("owned film-tv at the zero-DIP Home anchor", CurrentZero);
            string ready = System.IO.Path.Combine(proof, "winui-home-ready");
            string finished = System.IO.Path.Combine(proof, "winui-home-done");
            System.IO.File.WriteAllText(ready, System.Environment.ProcessId.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
            var evidenceTime = System.Diagnostics.Stopwatch.StartNew();
            string? lastMeasure = null;
            while (!System.IO.File.Exists(finished) && evidenceTime.Elapsed.TotalSeconds < 15)
            {
                if (home.XamlRoot?.Size is { } bounds && scroll.Content is StackPanel content &&
                    content.Children.OfType<LegacyMediaPosterRail>().SingleOrDefault() is { } shelf &&
                    scroll.ViewportHeight > 0 && shelf.ActualHeight > 0 && CurrentZero())
                {
                    int width = (int)Math.Round(bounds.Width);
                    int height = (int)Math.Round(bounds.Height);
                    string request = System.IO.Path.Combine(proof, "native-viewport-requested");
                    string? tag = System.IO.File.Exists(request) ? System.IO.File.ReadAllText(request) : null;
                    if ((tag == "960x540" && Math.Abs(bounds.Width - 960) <= 1 && Math.Abs(bounds.Height - 540) <= 2) ||
                        (tag == "1600x900" && Math.Abs(bounds.Width - 1600) <= 1 && Math.Abs(bounds.Height - 900) <= 2))
                    {
                        var origin = shelf.TransformToVisual(content).TransformPoint(new Windows.Foundation.Point(0, 0));
                        var scale = ShellLayout.Scale(bounds.Width);
                        double planned = Math.Clamp(origin.Y - (scroll.ViewportHeight - shelf.ActualHeight) * .32,
                            0, scroll.ScrollableHeight);
                        double alphaAtMax = .45 * Math.Clamp(scroll.ScrollableHeight / (scale * 500), 0, 1);
                        string measure = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                            $"client={tag} root={bounds.Width:F2}x{bounds.Height:F2} view={scroll.ViewportWidth:F2}x{scroll.ViewportHeight:F2} extent={scroll.ExtentHeight:F2} max={scroll.ScrollableHeight:F2} offset={scroll.VerticalOffset:F2} shelfTop={origin.Y:F2} shelfHeight={shelf.ActualHeight:F2} scale={scale:F5} legacyPlannedDip={planned:F2} legacyAlphaAtNativeMax={alphaAtMax:F5}");
                        if (measure != lastMeasure)
                        {
                            lastMeasure = measure;
                            System.IO.File.WriteAllText(System.IO.Path.Combine(proof, $"native-viewport-{tag}"), measure);
                        }
                    }
                }
                await Task.Delay(45);
            }
            if (!System.IO.File.Exists(finished) || !CurrentZero())
                throw new InvalidOperationException("Owned selected Home changed before visual evidence completed.");
        }
        Invoke(buttons[2]);
'@
    $src = Replace-Exact $src '        await WaitFor("fixture titles in both catalog pages on Home", () =>' @'
        if (System.Environment.GetEnvironmentVariable("VIORA_MATCHED_HOME_SYNC") is { } activation)
            System.IO.File.WriteAllText(System.IO.Path.Combine(activation, "winui-home-started"),
                System.Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await WaitFor("fixture titles in both catalog pages on Home", () =>
'@
    [IO.File]::WriteAllText($homeSourceFile, $src, $utf8)
    $cases = Join-Path $Native 'native\windows\tests\HttpsFixtureWindowCases.cs'
    $src = [IO.File]::ReadAllText($cases, $utf8)
    $src = Replace-Exact $src '        foreach (var (provider, mode, relogin) in cases)' @'
        if (Environment.GetEnvironmentVariable("VIORA_MATCHED_HOME_SYNC") is not null)
            cases = [(2, "shell-home-smoke", false)];
        foreach (var (provider, mode, relogin) in cases)
'@
    $argsAnchor = '            foreach (string arg in new[] { HttpsFixtureLaunch.Flag,'
    $src = Replace-Exact $src $argsAnchor @'
            if (Environment.GetEnvironmentVariable("VIORA_MATCHED_HOME_SYNC") is { } evidenceDirectory)
            {
                start.Environment.Clear();
                foreach (string key in new[] { "SystemRoot", "SystemDrive", "windir", "PATH", "PATHEXT",
                    "COMSPEC", "USERNAME", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "ALLUSERSPROFILE", "DOTNET_ROOT", "DOTNET_ROOT_X64",
                    "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "CommonProgramFiles", "CommonProgramFiles(x86)",
                    "GITHUB_ACTIONS", "RUNNER_ENVIRONMENT", "RUNNER_OS", "GITHUB_REPOSITORY" })
                    if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
                start.Environment["VIORA_MATCHED_HOME_SYNC"] = evidenceDirectory;
                start.Environment["APPDATA"] = Directory.CreateDirectory(Path.Combine(evidenceDirectory, "Roaming")).FullName;
                start.Environment["LOCALAPPDATA"] = Directory.CreateDirectory(Path.Combine(evidenceDirectory, "Local")).FullName;
                start.Environment["TEMP"] = start.Environment["TMP"] =
                    Directory.CreateDirectory(Path.Combine(evidenceDirectory, "Temp")).FullName;
            }
            foreach (string arg in new[] { HttpsFixtureLaunch.Flag,
'@
    [IO.File]::WriteAllText($cases, $src, $utf8)
    return
}
foreach ($kind in @([Environment+SpecialFolder]::ApplicationData, [Environment+SpecialFolder]::LocalApplicationData)) {
    $known = [Environment]::GetFolderPath($kind)
    $userRoot = [IO.Path]::GetFullPath($env:USERPROFILE).TrimEnd('\') + '\'
    if ([string]::IsNullOrWhiteSpace($known) -or -not $known.StartsWith($userRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Expected clean known folders on only the hosted runner.'
    }
    foreach ($name in @('Viora', 'Viora.NativePreview', 'Viora.Native.Windows')) {
        if (Test-Path -LiteralPath (Join-Path $known $name)) { throw 'A known-folder fixture profile is not fresh.' }
    }
}
if (Get-Process -Name 'Viora','Viora.Native.Windows' -ErrorAction SilentlyContinue) { throw 'Expected no other Viora windows.' }
$sync = Join-Path $env:RUNNER_TEMP 'viora-populated-home-control'
$out = Join-Path $env:RUNNER_TEMP 'viora-populated-scroll-evidence'
foreach ($folder in @($sync,$out)) {
    if (Test-Path -LiteralPath $folder) { throw 'Fixture folder is not fresh.' }
    [void](New-Item -ItemType Directory -Path $folder)
}
Add-Type -Path @((Join-Path $PSScriptRoot 'WindowsReleaseDesktop.cs'),
    (Join-Path $PSScriptRoot 'WindowsExactEmptyHome.cs')) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
Add-Type -AssemblyName System.Drawing
function Wait-ReadyPid([string]$File, $Controller, [int]$Seconds, [string]$ExpectedExe) {
    $started = Join-Path $sync 'winui-home-started'
    $activationTried = $false
    $age = [Diagnostics.Stopwatch]::StartNew()
    while ($age.Elapsed.TotalSeconds -lt $Seconds) {
        $Controller.Refresh()
        if ($Controller.HasExited) { throw 'The fixture controller exited before verified Home.' }
        if (Test-Path -LiteralPath $File -PathType Leaf) {
            $id = [IO.File]::ReadAllText($File).Trim()
            if ($id -cmatch '^[1-9][0-9]{0,8}$') { return [int]$id }
        }
        if ($ExpectedExe -and -not $activationTried -and (Test-Path -LiteralPath $started -PathType Leaf)) {
            $knownPid = [IO.File]::ReadAllText($started).Trim()
            if ($knownPid -cmatch '^[1-9][0-9]{0,8}$') {
                $process = Get-Process -Id ([int]$knownPid) -ErrorAction SilentlyContinue
                if ($null -ne $process -and [string]::Equals($process.Path,$ExpectedExe,[StringComparison]::OrdinalIgnoreCase)) {
                    try {
                        $owned = @([WindowsReleaseDesktop]::Windows() | Where-Object { [WindowsReleaseDesktop]::Owns($_,$process.Id) })
                        if ($owned.Count -eq 1) {
                            $activationTried = $true
                            [void][WindowsReleaseDesktop]::SetForegroundWindow($owned[0])
                            Write-Host 'VIORA_NATIVE_MATCHED_CAPTURE: exact owned fixture window arrived'
                        }
                    } finally { $process.Dispose() }
                }
            }
        }
        Start-Sleep -Milliseconds 125
    }
    throw 'No verified selected Home marker.'
}
$manifest = [Collections.Generic.List[object]]::new()
function Save-OwnedPair([Diagnostics.Process]$Owner, [string]$Title, [string]$Label, [string]$Sha) {
    $windows = @([WindowsReleaseDesktop]::Windows() | Where-Object {
        [WindowsReleaseDesktop]::Owns($_, $Owner.Id) -and [WindowsReleaseDesktop]::Title($_) -ceq $Title
    })
    if ($windows.Count -ne 1) { throw "Expected one owned $Label Home." }
    $win = $windows[0]
    [void][WindowsReleaseDesktop]::ShowWindow($win, 9)
    [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
    # Leave WinUI at 1600x900 for the rest of its existing fixture assertions.
    foreach ($size in @(@{w=960;h=540}, @{w=1600;h=900})) {
        $exact = $false
        for ($i = 0; $i -lt 3; $i++) {
            [WindowsExactEmptyHome]::Resize($win, $Owner.Id, $size.w, $size.h)
            Start-Sleep -Milliseconds 350
            if ([WindowsExactEmptyHome]::HasClientSize($win, $Owner.Id, $size.w, $size.h)) {
                $exact = $true
                break
            }
        }
        if (-not $exact) { throw "Exact viewport unavailable for $Label." }
        Start-Sleep -Milliseconds 650
        $viewport = "$($size.w)x$($size.h)"
        $request = Join-Path $sync 'native-viewport-requested'
        $scratchRequest = "$request.tmp"
        [IO.File]::WriteAllText($scratchRequest, $viewport)
        Move-Item -LiteralPath $scratchRequest -Destination $request -Force
        $measurementFile = Join-Path $sync "native-viewport-$viewport"
        $observe = [Diagnostics.Stopwatch]::StartNew()
        while (-not (Test-Path -LiteralPath $measurementFile -PathType Leaf) -and
            $observe.Elapsed.TotalSeconds -lt 3) { Start-Sleep -Milliseconds 100 }
        if (-not (Test-Path -LiteralPath $measurementFile -PathType Leaf)) {
            throw 'No visible WinUI layout measurement for the verified client viewport.'
        }
        $reading = [IO.File]::ReadAllText($measurementFile).Trim()
        if ($reading -cnotmatch '^client=[0-9xA-Za-z= .]+$') { throw 'Unexpected native viewport measure.' }
        Write-Host "VIORA_NATIVE_VIEWPORT_REFERENCE: $reading"
        [IO.File]::Delete($request) # prevent later renders from amending this viewport sample
        $image = [WindowsExactEmptyHome]::Capture($win, $Owner.Id, $size.w, $size.h)
        $png = "$Label-home-populated-$($size.w)x$($size.h).png"
        $path = Join-Path $out $png
        try {
            # The owned JPEG's teal half rejects accidental captures of blank Home.
            $teal = 0
            foreach ($x in 58,65,70,75,80,85,90,94) {
                foreach ($y in 7,11,15,20,25,30,35) {
                    $p = $image.GetPixel([int]($size.w * $x / 100),[int]($size.h * $y / 100))
                    if ($p.G -ge 40 -and $p.G -ge $p.B + 9 -and $p.B -ge $p.R + 8) { $teal++ }
                }
            }
            if ($teal -lt 5) { throw "The selected $Label owned synthetic backdrop is not visible." }
            $image.Save($path, [Drawing.Imaging.ImageFormat]::Png)
        } finally { $image.Dispose() }
        $reopened = [Drawing.Image]::FromFile($path)
        try {
            if ($reopened.Width -ne $size.w -or $reopened.Height -ne $size.h) { throw 'PNG changed exact dimensions.' }
        } finally { $reopened.Dispose() }
        $manifest.Add([ordered]@{ renderer=$Label; sha=$Sha; width=$size.w; height=$size.h; dpi=96;
            full_client=$true; selected='film-tv'; vertical_anchor_dip=0; backdrop_sha256=$artSha; file=$png;
            file_sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() })
        Write-Host "VIORA_SELECTED_HOME_CLIENT: $Label $($size.w)x$($size.h), 96 DPI, third card and owned backdrop"
    }
}
$desktop = [WindowsExactEmptyHome+CaptureDesktop]::new()
try {
    $nativeApp = Join-Path $Native 'native\windows\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\Viora.Native.Windows.exe'
    if (-not (Test-Path -LiteralPath $nativeApp -PathType Leaf)) { throw 'Expected the exact native Debug fixture.' }
    $env:VIORA_MATCHED_HOME_SYNC = $sync
    $fixtureArguments = @('run','--file','native/windows/tests/VerifyHttpsLogin.cs','--',
        'native/core/target/release/viora_core.dll','native/fixtures/https-range-sample.mp4.gz.b64','--window', ('"' + $nativeApp + '"'))
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = (Get-Command dotnet).Source
    $start.Arguments = $fixtureArguments -join ' '
    $start.WorkingDirectory = $Native
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $controller = [Diagnostics.Process]::Start($start)
    # Retain the exact process handle and drain output concurrently, not a
    # Start-Process wrapper whose early exit may expose a null ExitCode.
    $null = $controller.Handle
    $stdoutTask = $controller.StandardOutput.ReadToEndAsync()
    $stderrTask = $controller.StandardError.ReadToEndAsync()
    try {
        $fixturePid = Wait-ReadyPid (Join-Path $sync 'winui-home-ready') $controller 120 $nativeApp
        $owner = Get-Process -Id $fixturePid
        try {
            if (-not [string]::Equals($owner.Path,$nativeApp,[StringComparison]::OrdinalIgnoreCase)) {
                throw 'WinUI marker did not name the exact tested binary.'
            }
            $nativeTitle = 'Viora ' + [char]0x00b7 + ' ' + (-join @([char]0x539f,[char]0x751f,[char]0x9884,[char]0x89c8))
            Save-OwnedPair $owner $nativeTitle 'winui-selected-zero' $nativeSha
            $nativeMeasured = [IO.File]::ReadAllText((Join-Path $sync 'winui-natural-scroll')).Trim()
            if ($nativeMeasured -cnotmatch '^[0-9]{1,5}\.[0-9]{3}$') { throw 'Native natural scroll reading was invalid.' }
            Write-Host "VIORA_MATCHED_ANCHOR: native real focused row original DIP offset=$nativeMeasured; capture viewport offset=0"
        } finally { $owner.Dispose() }
        [IO.File]::WriteAllText((Join-Path $sync 'winui-home-done'),'captured')
        if (-not $controller.WaitForExit(20000)) { throw 'Native fixture did not finish in time.' }
        $output = ($stdoutTask.GetAwaiter()).GetResult()
        $count = @($output -split '\r?\n' | Where-Object { $_ -ceq 'viora_https_winui_home_handoff_jellyfin=passed' }).Count
        $code = $controller.ExitCode
        Write-Host "VIORA_NATIVE_MATCHED_CONTROLLER: exit=$code home-ownership-markers=$count"
        if ($null -eq $code -or $code -ne 0 -or $count -ne 1) {
            throw 'The original native TLS/ownership fixture did not pass after its screenshot.'
        }
    } catch {
        $logs = @(@($stdoutTask,$stderrTask) | ForEach-Object {
            if ($_.IsCompleted -and -not $_.IsFaulted -and -not $_.IsCanceled) { ($_.GetAwaiter()).GetResult() }
        }) -join [char]10
        $known = @([regex]::Matches($logs,
            '(?m)^viora_[a-z0-9_]+=passed\r?$|[A-Z]{2,6}\d{4,5}(?=[:\s])|Unhandled exception\. System\.[A-Za-z]+Exception|Hosted HTTPS fixture window failed \(provider 2, shell-home-smoke, exit=0x[0-9A-F]{8}, proof=\d+|Synthetic HTTPS window failed: (?:\w+Exception|[a-zA-Z -]{8,80})') |
            ForEach-Object { $_.Value.Trim() } | Sort-Object -Unique)
        Write-Host "VIORA_NATIVE_MATCHED_FAILURE_STAGES: $($known -join '; ')"
        throw
    } finally {
        $controller.Refresh()
        if (-not $controller.HasExited) { [void]$controller.WaitForExit(20000) }
        if (-not $controller.HasExited) { $controller.Kill() }
        $controller.Dispose()
        Remove-Item Env:\VIORA_MATCHED_HOME_SYNC -ErrorAction SilentlyContinue
    }
    if ($manifest.Count -ne 2 -or @($manifest.file_sha256 | Sort-Object -Unique).Count -ne 2) {
        throw 'Expected two distinct native screenshot viewport probes.'
    }
    ConvertTo-Json -InputObject ([ordered]@{ scenario='stock-native-scroll-extent-observation'; native_original_dip_offset=$nativeMeasured; images=$manifest }) -Depth 5 |
        Set-Content -LiteralPath (Join-Path $out 'populated-home-capture.json') -Encoding ASCII
} finally { $desktop.Dispose() }
