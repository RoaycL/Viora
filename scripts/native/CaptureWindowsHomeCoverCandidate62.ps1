[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Prepare','Capture')][string]$Phase,
    [Parameter(Mandatory)][string]$Native)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_REF -cne 'refs/heads/native/review-windows-home-cover-candidate-62' -or
    $env:GITHUB_JOB -cne 'populated-home') { throw 'This test only supports the exact isolated hosted Windows job.' }

$nativeSha = '73008f019042f38f9ded0cef447ab64c7d67a670'
function Get-ExactCheckout([string]$Path, [string]$Sha) {
    $full = (Resolve-Path -LiteralPath $Path).Path
    $observed = (git -C $full rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $observed -cne $Sha -or
        -not $full.StartsWith(([IO.Path]::GetFullPath($env:GITHUB_WORKSPACE).TrimEnd('\') + '\'),
            [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected disposable fixture checkout.' }
    return $full
}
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
Write-Host "VIORA_POSTER_OWNED_BACKDROP: SHA256=$artSha"

if ($Phase -ceq 'Prepare') {
    # Observe the stock Debug fixture only after existing focus and visible artwork assertions.
    # Write these source changes only to the otherwise untouched disposable checkouts.
    $homeSourceFile = Join-Path $Native 'native\windows\HttpsFixtureCatalog.Home.cs'
    $src = [IO.File]::ReadAllText($homeSourceFile, $utf8)
    $src = $src.Replace([string][char]13,'')
    $invokeAnchor = @'
        Invoke(buttons[2]);
        await WaitFor("matching Detail renders the committed Home image", () => Detail(2, committedImage));
'@
    $src = Replace-Exact $src $invokeAnchor.Replace([string][char]13,'') @'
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

            // Proof-only observations against the real buttons; this is not a production test hook.
            if (LegacyMediaPosterRail.CatalogNoCoverPalette("film-decoy-a") != 3 ||
                LegacyMediaPosterRail.CatalogNoCoverPalette("film-decoy-b") != 4 ||
                LegacyMediaPosterRail.CatalogNoCoverPalette("film-tv") != 1 ||
                LegacyMediaPosterRail.CatalogNoCoverPalette("\uD83D\uDE03") != 4)
                throw new InvalidOperationException("Flutter UTF-16 palette identity changed.");
            Grid Art(int index) => (Grid)buttons[index].Content;
            Grid Placeholder(int index) => Art(index).Children.OfType<Grid>().Single();
            for (int i = 0; i < 3; ++i)
            {
                var target = buttons[i];
                var expected = selection.Entries[i].Label;
                if (VisualTreeHelper.GetParent(target) is not Grid frame ||
                    VisualTreeHelper.GetParent(frame) is not StackPanel slot ||
                    slot.Children.OfType<TextBlock>().Single() is not { } caption ||
                    caption.Text != expected || AutomationProperties.GetAccessibilityView(caption) != AccessibilityView.Raw ||
                    new ButtonAutomationPeer(target).GetName() != expected ||
                    Art(i).Children.OfType<TextBlock>().Count(t => t.Text == expected) != (i == 2 ? 1 : 0))
                    throw new InvalidOperationException("Provider caption or accessible button name changed.");
            }
            if (Art(2).Children.OfType<Grid>().Any() || selection.Entries[0].HasPoster ||
                selection.Entries[1].HasPoster || !selection.Entries[2].HasPoster)
                throw new InvalidOperationException("An advertised Primary was treated as missing.");
            foreach (int index in new[] { 0, 1 })
            {
                var placeholder = Placeholder(index);
                if (placeholder.IsHitTestVisible || AutomationProperties.GetAccessibilityView(placeholder) != AccessibilityView.Raw ||
                    placeholder.Children.Count != 3 || placeholder.Visibility != Visibility.Visible ||
                    Art(index).Children.OfType<Border>().First().Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("No-cover decoration must be passive and replace only empty art.");
            }
            string ready = System.IO.Path.Combine(proof, "winui-home-ready");
            string finished = System.IO.Path.Combine(proof, "winui-home-done");
            System.IO.File.WriteAllText(ready, System.Environment.ProcessId.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
            var evidenceTime = System.Diagnostics.Stopwatch.StartNew();
            while (!System.IO.File.Exists(finished) && evidenceTime.Elapsed.TotalSeconds < 15)
                await Task.Delay(45);
            if (!System.IO.File.Exists(finished) || !CurrentZero())
                throw new InvalidOperationException("Owned selected Home changed before visual evidence completed.");
            if (!home.TrySetPosterArtwork(preview.Cards[0], committedImage))
                throw new InvalidOperationException("Owned cover replacement was not admitted by the mounted surface.");
            var cover = Art(0).Children.OfType<Border>().First();
            if (Placeholder(0).Visibility != Visibility.Collapsed ||
                cover is not { Visibility: Visibility.Visible, Background: ImageBrush coverBrush } ||
                !ReferenceEquals(coverBrush.ImageSource, committedImage))
                throw new InvalidOperationException("Prepared artwork did not exclusively supersede the no-cover placeholder.");
            ready = System.IO.Path.Combine(proof, "winui-cover-ready");
            finished = System.IO.Path.Combine(proof, "winui-cover-done");
            System.IO.File.WriteAllText(ready, System.Environment.ProcessId.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
            evidenceTime.Restart();
            while (!System.IO.File.Exists(finished) && evidenceTime.Elapsed.TotalSeconds < 15)
                await Task.Delay(45);
            if (!System.IO.File.Exists(finished) || !CurrentZero() ||
                !home.TrySetPosterArtwork(preview.Cards[0], null) ||
                Placeholder(0).Visibility != Visibility.Visible || cover.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Cover clear did not restore the same placeholder/focus/hero.");
            Console.WriteLine("viora_https_winui_home_no_cover_owned_visual=passed");

        }
        Invoke(buttons[2]);
        await WaitFor("matching Detail renders the committed Home image", () => Detail(2, committedImage));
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
    $markerAnchor = '            string[] markers = output.Split([''\r'', ''\n''], StringSplitOptions.RemoveEmptyEntries);'
    $src = Replace-Exact $src $markerAnchor @'
            string[] markers = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (Environment.GetEnvironmentVariable("VIORA_MATCHED_HOME_SYNC") is not null &&
                markers.Count(row => row == "viora_https_winui_home_no_cover_owned_visual=passed") == 1)
                Console.WriteLine("viora_https_winui_home_no_cover_owned_visual=passed");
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

        if ($Label -match '^winui-selected|^winui-prepared') {
            $positions = if ($size.w -eq 1600) {
                @(@(180,790),@(220,810),@(255,824),@(350,790),@(400,810),@(435,824),@(530,790),@(570,810),@(610,824))
            } else {
                @(@(145,473),@(184,486),@(215,500),@(290,473),@(335,486),@(360,500),@(440,473),@(480,486),@(505,500))
            }
            $samples = @($positions | ForEach-Object {
                $at = $image.GetPixel($_[0],$_[1]); "$($_[0]),$($_[1])=$($at.R),$($at.G),$($at.B)"
            })
            Write-Host "VIORA_POSTER_RAW: $Label $($size.w)x$($size.h) $($samples -join ' ')"
        }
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
        $coverPid = Wait-ReadyPid (Join-Path $sync 'winui-cover-ready') $controller 8 $nativeApp
        if ($coverPid -ne $fixturePid) { throw 'Prepared cover changed owner.' }
        $owner = Get-Process -Id $coverPid
        try { Save-OwnedPair $owner $nativeTitle 'winui-prepared' $nativeSha } finally { $owner.Dispose() }
        [IO.File]::WriteAllText((Join-Path $sync 'winui-cover-done'),'captured')
        if (-not $controller.WaitForExit(20000)) { throw 'Native fixture did not finish in time.' }
        $output = ($stdoutTask.GetAwaiter()).GetResult()
        $count = @($output -split '\r?\n' | Where-Object { $_ -ceq 'viora_https_winui_home_handoff_jellyfin=passed' }).Count
        $code = $controller.ExitCode
        Write-Host "VIORA_NATIVE_MATCHED_CONTROLLER: exit=$code home-ownership-markers=$count"
        $coverMarker = @($output -split '\r?\n' | Where-Object { $_ -ceq 'viora_https_winui_home_no_cover_owned_visual=passed' }).Count
        Write-Host "VIORA_POSTER_BOUND_SCOPE: named-buttons/one-caption/cover-replaces-and-clears=$coverMarker"
        if ($null -eq $code -or $code -ne 0 -or $count -ne 1 -or $coverMarker -ne 1) {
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
    if ($manifest.Count -ne 4 -or @($manifest.file_sha256 | Sort-Object -Unique).Count -ne 4) {
        throw 'Expected four distinct real native screenshots (fallback and prepared cover at both sizes).'
    }
    ConvertTo-Json -InputObject ([ordered]@{ scenario='owned-zero-anchor-native-no-cover-and-prepared-image'; native_original_dip_offset=$nativeMeasured; images=$manifest }) -Depth 5 |
        Set-Content -LiteralPath (Join-Path $out 'populated-home-capture.json') -Encoding ASCII
} finally { $desktop.Dispose() }
