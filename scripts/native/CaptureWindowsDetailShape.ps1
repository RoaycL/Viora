[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Prepare','Capture')][string]$Phase,
    [Parameter(Mandatory)][string]$Stable, [Parameter(Mandatory)][string]$Native,
    [Parameter(Mandatory)][string]$Tools)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_REF -cne 'refs/heads/native/review-windows-detail-back-62-repro' -or
    $env:GITHUB_JOB -cne 'detail-shape') { throw 'This test only supports the exact isolated hosted Windows job.' }

$legacySha = 'bff4dbf6e10d79bee4f220e919477af76dce3feb'
$nativeSha = '97af57ca5266b5a80e82d5a54b2cbc1f3a5c4077'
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
$Tools = Get-ExactCheckout $Tools '951044748ffbd590720ce5198d74a5df7437820b'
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
    $dart = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'windows_legacy_detail_shape.dart'), $utf8)
    $dart = Replace-Exact $dart '__OWNED_DETAIL_JPEG_BASE64__' $base64
    [IO.File]::WriteAllText((Join-Path $Stable 'lib\ci_detail_shape_reference.dart'), $dart, $utf8)
    $cs = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'WindowsDetailShapeProof.cs'), $utf8)
    $cs = Replace-Exact $cs '__OWNED_DETAIL_JPEG_BASE64__' $base64
    [IO.File]::WriteAllText((Join-Path $Native 'native\windows\DetailShapeProof.cs'), $cs, $utf8)
    $app = Join-Path $Native 'native\windows\App.xaml.cs'
    $src = [IO.File]::ReadAllText($app, $utf8)
    $src = Replace-Exact $src '        var arguments = System.Environment.GetCommandLineArgs();' @'
        if (DetailShapeProofProfile() is { } proofProfile)
        {
            RunDetailShapeProof(proofProfile);
            return;
        }
        var arguments = System.Environment.GetCommandLineArgs();
'@
    [IO.File]::WriteAllText($app, $src, $utf8)

    $homeFile = Join-Path $Native 'native\windows\HttpsFixtureCatalog.Home.cs'
    $detailHomeSource = [IO.File]::ReadAllText($homeFile, $utf8)
    $ending = '    internal async Task VerifyFixtureHomeHandoffAsync'
    $extra = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'DetailBackInputProof.txt'), $utf8)
    $detailHomeSource = Replace-Exact $detailHomeSource $ending ($extra + "`n" + $ending)
    $routeStages = [ordered]@{
        '        if (!ReferenceEquals(_syntheticCatalog, owner) || _selected != ShellPage.Library || _verifiedFixtureHome is not null)' = 'start';
        '        var home = _populatedHome!;' = 'home-mounted';
        '        if (!ReferenceEquals(FocusManager.GetFocusedElement(home.XamlRoot), buttons[2]))' = 'image-mounted';
        '        if (_syntheticLaunch is { HomePlaySmoke: true } playLaunch)' = 'real-play-ready';
        '        await WaitFor("returning leaves the owned Home ImageSource intact", () =>' = 'first-close';
        '        if (selection.Entries[0].HasBackdrop || !selection.Entries[2].HasBackdrop ||' = 'before-artless';
        '        await WaitFor("same-name Detail renders fallback while the other Home image is committed", () =>' = 'artless-ready';
    }
    foreach ($routeStage in $routeStages.GetEnumerator()) {
        $stageLine = ('        Console.WriteLine("viora_detail_back_probe=route-' + $routeStage.Value + '");')
        $detailHomeSource = Replace-Exact $detailHomeSource $routeStage.Key ($stageLine + "`n" + $routeStage.Key)
    }
    $kbd = '            ReferenceEquals(preview.Applied, committed) && Detail(0, null));'
    $mouse = '        await WaitFor("matching artless Detail has no borrowed image", () => Detail(0, null));'
    foreach ($proof in @(@{line=$kbd;call='false'}, @{line=$mouse;call='true'})) {
        $anchor = [regex]::Escape($proof.line) + '\r?\n        BackTo\(0\);'
        if ([regex]::Matches($detailHomeSource, $anchor).Count -ne 1) { throw 'Unexpected owned Back route.' }
        $replacement = $proof.line + "`n" + '        if (_syntheticLaunch is { HomePlaySmoke: false })' + "`n" +
            "            await VerifyFixtureRealDetailBackAsync(buttons[0], $($proof.call), WaitFor);" + "`n" + '        else BackTo(0);'
        $detailHomeSource = [regex]::Replace($detailHomeSource, $anchor, $replacement)
    }
    [IO.File]::WriteAllText($homeFile, $detailHomeSource, $utf8)
    $playPath = Join-Path $Native 'native\windows\HttpsFixtureCatalog.HomePlayback.cs'
    $playSource = [IO.File]::ReadAllText($playPath, $utf8)
    $playAnchor = '        await wait("initial Detail Play keyboard focus", FocusedPlay);'
    $playProof = @'
        await wait("initial Detail Play keyboard focus", FocusedPlay);
        if (VisualTreeHelper.GetParent(play) is not StackPanel row || row.Children.Count != 2 ||
            !ReferenceEquals(row.Children[0], play) ||
            row.Children[1] is not Button { Content: "返回首页" } sibling ||
            sibling.ReadLocalValue(FrameworkElement.StyleProperty) != DependencyProperty.UnsetValue ||
            sibling.ReadLocalValue(FrameworkElement.HeightProperty) != DependencyProperty.UnsetValue)
            throw new InvalidOperationException("The real Detail Play row or its original native Back sibling changed.");
'@
    $playSource = Replace-Exact $playSource $playAnchor $playProof
    [IO.File]::WriteAllText($playPath, $playSource, $utf8)
    $externalPath = Join-Path $Native 'native\windows\tests\HttpsFixtureWindowCases.cs'
    $external = [IO.File]::ReadAllText($externalPath, $utf8)
    $route = '                markers.Count(row => row == "viora_https_winui_home_handoff=passed") != (homeOnly ? 1 : 0) ||'
    $markers = @'
                markers.Count(row => row == "viora_detail_pill_back_enter=passed") != (homeOnly && !homePlay ? 1 : 0) ||
                markers.Count(row => row == "viora_detail_pill_back_mouse=passed") != (homeOnly && !homePlay ? 1 : 0) ||
                markers.Count(row => row == "viora_https_winui_home_handoff=passed") != (homeOnly ? 1 : 0) ||
'@
    $external = Replace-Exact $external $route $markers
    $stageSet = '                string trace = string.Join(", ", markers.Where(allowedStages.Contains));'
    $stageReport = @'
                string[] backStages = ["started", "owned-detail", "owned-action", "named", "name-mismatch", "invoke-absent", "invokable",
                    "focused", "focus-mismatch", "point-resolved", "point-owned", "sent", "closed-and-returned"];
                foreach (var modeLabel in new[] { "enter", "mouse" })
                    foreach (var stage in backStages) allowedStages.Add($"viora_detail_back_probe={modeLabel}-{stage}");
                foreach (var stage in new[] { "start", "home-mounted", "image-mounted", "real-play-ready", "first-close", "before-artless", "artless-ready" })
                    allowedStages.Add($"viora_detail_back_probe=route-{stage}");
                string trace = string.Join(", ", markers.Where(allowedStages.Contains));
'@
    $external = Replace-Exact $external $stageSet $stageReport
    $verified = '            server.Verify(); // Rejects wrong accounts, redirects, requests outside Range, all progress writes.'
    $emit = @'
            server.Verify(); // Rejects wrong accounts, redirects, requests outside Range, all progress writes.
            if (homeOnly && !homePlay)
            {
                Console.WriteLine("viora_detail_pill_back_enter=passed");
                Console.WriteLine("viora_detail_pill_back_mouse=passed");
            }
'@
    $external = Replace-Exact $external $verified $emit
    [IO.File]::WriteAllText($externalPath, $external, $utf8)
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
$sync = Join-Path $env:RUNNER_TEMP 'viora-detail-shape-control'
$out = Join-Path $env:RUNNER_TEMP 'viora-detail-shape-evidence'
foreach ($folder in @($sync,$out)) {
    if (Test-Path -LiteralPath $folder) { throw 'Fixture folder is not fresh.' }
    [void](New-Item -ItemType Directory -Path $folder)
}
Add-Type -Path @((Join-Path $Tools 'scripts\native\WindowsReleaseDesktop.cs'),
    (Join-Path $Tools 'scripts\native\WindowsExactEmptyHome.cs')) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
Add-Type -AssemblyName System.Drawing

function Wait-OwnedProof([Diagnostics.Process]$Owner, [string]$File, [int]$Seconds) {
    $age = [Diagnostics.Stopwatch]::StartNew()
    while ($age.Elapsed.TotalSeconds -lt $Seconds) {
        $Owner.Refresh()
        if ($Owner.HasExited) { throw "Owned shape process exited before $([IO.Path]::GetFileName($File)); exit=$($Owner.ExitCode)." }
        if (Test-Path -LiteralPath $File -PathType Leaf) {
            $id = [IO.File]::ReadAllText($File).Trim()
            if ($id -cnotmatch '^[1-9][0-9]{0,8}$' -or [int]$id -ne $Owner.Id) { throw 'Wrong owned window proof identity.' }
            return
        }
        Start-Sleep -Milliseconds 125
    }
    throw "No owned shape marker: $([IO.Path]::GetFileName($File))."
}
$manifest = [Collections.Generic.List[object]]::new()
function Save-OwnedDetailPair([Diagnostics.Process]$Owner, [string]$Title, [string]$Renderer, [string]$Sha) {
    $windows = @([WindowsReleaseDesktop]::Windows() | Where-Object {
        [WindowsReleaseDesktop]::Owns($_, $Owner.Id) -and [WindowsReleaseDesktop]::Title($_) -ceq $Title
    })
    if ($windows.Count -ne 1) { throw "Expected one owned $Renderer detail window." }
    $win = $windows[0]
    [void][WindowsReleaseDesktop]::ShowWindow($win, 9)
    [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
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
        if (-not $exact) { throw "Exact viewport unavailable for $Renderer." }
        Start-Sleep -Milliseconds 650
        $measurePath = Join-Path (Join-Path $sync "$Renderer-profile\Temp") "$Renderer-measure-$($size.w)x$($size.h)"
        [IO.File]::WriteAllText($measurePath, 'owned fixed client')
        $measureWatch = [Diagnostics.Stopwatch]::StartNew()
        while (-not (Test-Path -LiteralPath "$measurePath.json" -PathType Leaf)) {
            if ($Owner.HasExited -or $measureWatch.Elapsed.TotalSeconds -gt 3) {
                throw "Exact $Renderer title, action and scroll were not measured."
            }
            Start-Sleep -Milliseconds 60
        }
        $geometry = Get-Content -Raw -LiteralPath "$measurePath.json" | ConvertFrom-Json
        if ($geometry.pid -ne $Owner.Id -or $geometry.renderer -cne $Renderer -or
            $geometry.viewport -cne "$($size.w)x$($size.h)" -or -not $geometry.focused) {
                throw "Geometry did not come from the owned focused shape."
        }
        $image = [WindowsExactEmptyHome]::Capture($win, $Owner.Id, $size.w, $size.h)
        $png = "$Renderer-detail-shape-$($size.w)x$($size.h).png"
        $path = Join-Path $out $png
        try {
            # Only sample the provably owned exact client area. Reject blank/
            # fallback frames: these specific JPEG teal pixels must be rendered.
            $teal = 0
            foreach ($x in 58,65,70,75,80,85,90,94) {
                foreach ($y in 7,11,15,20,25,30,35) {
                    $p = $image.GetPixel([int]($size.w * $x / 100),[int]($size.h * $y / 100))
                    if ($p.G -ge 40 -and $p.G -ge $p.B + 9 -and $p.B -ge $p.R + 8) { $teal++ }
                }
            }
            if ($teal -lt 5) { throw "The same owned JPEG is not visible inside $Renderer detail." }
            $image.Save($path, [Drawing.Imaging.ImageFormat]::Png)
        } finally { $image.Dispose() }
        $reopened = [Drawing.Image]::FromFile($path)
        try {
            if ($reopened.Width -ne $size.w -or $reopened.Height -ne $size.h) { throw 'PNG changed exact dimensions.' }
        } finally { $reopened.Dispose() }
        $manifest.Add([ordered]@{ renderer=$Renderer; source_sha=$Sha; width=$size.w; height=$size.h; dpi=96;
            geometry=$geometry; full_client=$true; item='film-tv'; title='夜航'; metadata='电影 · 只读片库';
            action='返回首页'; action_enabled=$true; action_focused_before_after=$true; backdrop_sha256=$artSha;
            teal_samples=$teal; file=$png; file_sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() })
        Write-Host "VIORA_DETAIL_SHAPE_CLIENT: $Renderer $($size.w)x$($size.h), exact 96 DPI, title/action/JPEG"
    }
}

$desktop = [WindowsExactEmptyHome+CaptureDesktop]::new()
try {
    $legacyBuild = Join-Path $Stable 'build\windows\x64\runner\Release'
    $nativeBuild = Join-Path $Native 'native\windows\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64'
    $cases = @(
        @{ renderer='winui-base'; file='Viora.Native.Windows.exe'; dir=$nativeBuild; title='Viora owned detail shape'; sha=$nativeSha },
        @{ renderer='winui'; file='Viora.Native.Windows.exe'; dir=$nativeBuild; title='Viora owned detail shape'; sha=$nativeSha }
    )
    foreach ($case in $cases) {
        $tag = $case.renderer
        $profile = Join-Path $sync "$tag-profile"
        $temp = Join-Path $profile 'Temp'
        [void](New-Item -ItemType Directory -Path $temp -Force)
        [IO.File]::WriteAllText((Join-Path $temp 'fixture-only'), 'owned shape only')
        $app = Join-Path $case.dir $case.file
        if (-not (Test-Path -LiteralPath $app -PathType Leaf)) { throw 'Expected the exact isolated detail proof executable.' }
        $owned = [WindowsReleaseDesktop+Launch]::new($app,$case.dir,$profile)
        try {
            $process = $owned.Process
            Wait-OwnedProof $process (Join-Path $temp "$tag-detail-ready") 25
            Save-OwnedDetailPair $process $case.title $tag $case.sha
            [IO.File]::WriteAllText((Join-Path $temp "$tag-detail-done"), 'captured')
            Wait-OwnedProof $process (Join-Path $temp "$tag-detail-confirmed") 6
            [void]$process.CloseMainWindow()
            [void]$process.WaitForExit(3000)
        } finally { $owned.Dispose() }
    }
    if ($manifest.Count -ne 4) { throw 'Expected one exact screenshot per renderer and size.' }
    $evidence = [ordered]@{ scope='shape-only detail components'; production_route=$false; real_media_or_accounts=$false;
        jpeg_sha256=$artSha; note='Same controlled artwork, title, read-only metadata and focused neutral action; no product routes, CTA behavior, or full parity asserted.';
        captures=@($manifest.ToArray()) }
    [IO.File]::WriteAllText((Join-Path $out 'detail-shape-capture.json'),($evidence | ConvertTo-Json -Depth 7),$utf8)
} finally { $desktop.Dispose() }
