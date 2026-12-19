[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Prepare','Capture')][string]$Phase,
    [Parameter(Mandatory)][string]$Stable, [Parameter(Mandatory)][string]$ArtworkSource)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_REF -cne 'refs/heads/native/review-legacy-home-actual-baseline' -or
    $env:GITHUB_JOB -cne 'legacy-no-play') { throw 'Only the isolated legacy no-Play component evidence job is allowed.' }

$legacySha = 'bff4dbf6e10d79bee4f220e919477af76dce3feb'
$artworkSourceSha = '078888a2807a515573db1a812bb3d429b5b0caa4'
function Get-ExactCheckout([string]$Path, [string]$Sha) {
    $full = (Resolve-Path -LiteralPath $Path).Path
    $observed = (git -C $full rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $observed -cne $Sha -or
        -not $full.StartsWith(([IO.Path]::GetFullPath($env:GITHUB_WORKSPACE).TrimEnd('\') + '\'),
            [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected disposable fixture checkout.' }
    return $full
}
$Stable = Get-ExactCheckout $Stable $legacySha
$ArtworkSource = Get-ExactCheckout $ArtworkSource $artworkSourceSha
function Replace-Exact([string]$Before, [string]$Anchor, [string]$Replacement) {
    if ([regex]::Matches($Before, [regex]::Escape($Anchor)).Count -ne 1) { throw 'Fixture hook anchor changed.' }
    return $Before.Replace($Anchor, $Replacement)
}
$utf8 = [Text.UTF8Encoding]::new($false)
$catalog = [IO.File]::ReadAllText((Join-Path $ArtworkSource 'native\windows\tests\HttpsCatalogCases.cs'), $utf8)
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
    # Shape-only: remove exactly one HeroEntry's Play callback in the scratch
    # legacy source. Keep the item kind, source/badge, details action and all
    # input/catalog/rendering code. Nothing here is an old product route claim.
    $src = $src.Replace([string][char]13,'')
    $playBlock = @'
      onPlay: it.playable
          ? () => playMediaItem(context, it)
          : it.kind == MediaKind.series
          ? () => openMediaItem(context, it)
          : null,
'@
    $playBlock = $playBlock.Replace([string][char]13,'')
    $src = Replace-Exact $src $playBlock '      onPlay: null,'
    Write-Host 'VIORA_LEGACY_COMPONENT_ONLY: no Play callback, unchanged owned catalog and art, no product route'
    [IO.File]::WriteAllText($legacyHomeFile, $src, $utf8)

    # Only add a fixture-owned key to the exact existing Text, never a
    # TextStyle or RenderObject wrapper. The profile observes the actual baseline.
    $heroPath = Join-Path $Stable 'lib\features\home\home_hero.dart'
    $hero = [IO.File]::ReadAllText($heroPath,$utf8)
    $hero = "import '../../ci_populated_fixture_data.dart' as ownedFixture;" + [char]10 + $hero
    $hero = Replace-Exact $hero '    final titleText = Text(t.title, maxLines: 2, overflow: TextOverflow.ellipsis, style: titleStyle);' @'
    final titleText = Text(t.title,
      key: t.key == 'item:fixture-server-tv/film-tv' ? ownedFixture.ownedWeightTitleKey : null,
      maxLines: 2, overflow: TextOverflow.ellipsis, style: titleStyle);
'@
    [IO.File]::WriteAllText($heroPath,$hero,$utf8)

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
$out = Join-Path $env:RUNNER_TEMP 'viora-legacy-noplay-shape'
foreach ($folder in @($sync,$out)) {
    if (Test-Path -LiteralPath $folder) { throw 'Fixture folder is not fresh.' }
    [void](New-Item -ItemType Directory -Path $folder)
}
Add-Type -Path @((Resolve-Path 'helpers/scripts/native/WindowsReleaseDesktop.cs').Path,
    (Resolve-Path 'helpers/scripts/native/WindowsExactEmptyHome.cs').Path) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
Add-Type -AssemblyName System.Drawing
function Wait-ReadyPid([string]$File,$Controller,[int]$Seconds) {
    $age = [Diagnostics.Stopwatch]::StartNew()
    while ($age.Elapsed.TotalSeconds -lt $Seconds) {
        $Controller.Refresh()
        if ($Controller.HasExited) { throw 'The fixture controller exited before verified Home.' }
        if (Test-Path -LiteralPath $File -PathType Leaf) {
            $id = [IO.File]::ReadAllText($File).Trim()
            if ($id -cmatch '^[1-9][0-9]{0,8}$') { return [int]$id }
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
    # Use the same 960 then 1600 sequence as the captured Play reference.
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
            $image.Save($path, [Drawing.Imaging.ImageFormat]::Png)
        } finally { $image.Dispose() }
        $reopened = [Drawing.Image]::FromFile($path)
        try {
            if ($reopened.Width -ne $size.w -or $reopened.Height -ne $size.h) { throw 'PNG changed exact dimensions.' }
        } finally { $reopened.Dispose() }
        $manifest.Add([ordered]@{ renderer=$Label; sha=$Sha; width=$size.w; height=$size.h; dpi=96;
            full_client=$true; selected='film-tv'; vertical_anchor_dip=0; backdrop_sha256=$artSha; file=$png;
            file_sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() })
        Write-Host "VIORA_SELECTED_HOME_CLIENT: $Label $($size.w)x$($size.h), 96 DPI, zero-anchor owned JPEG, no-Play component"
    }
}
$desktop = [WindowsExactEmptyHome+CaptureDesktop]::new()
try {
    $legacyBuild = Join-Path $Stable 'build\windows\x64\runner\Release'
    $legacyExe = Join-Path $legacyBuild 'Viora.exe'
    $profile = Join-Path $sync 'flutter-profile'
    if (-not (Test-Path -LiteralPath $legacyExe -PathType Leaf)) { throw 'Expected legacy populated fixture binary.' }
    $legacy = [WindowsReleaseDesktop+Launch]::new($legacyExe,$legacyBuild,$profile)
    try {
        $owner = $legacy.Process
        $profileTemp = Join-Path $profile 'Temp'
        if ((Wait-ReadyPid (Join-Path $profileTemp 'flutter-top-ready') $owner 25) -ne $owner.Id) {
            throw 'Legacy untouched scene has the wrong owner.'
        }
        Save-OwnedPair $owner 'Viora' 'flutter-noplay-untouched-top' $legacySha
        [IO.File]::WriteAllText((Join-Path $profileTemp 'flutter-top-done'),'captured')
        if ((Wait-ReadyPid (Join-Path $profileTemp 'flutter-top-confirmed') $owner 6) -ne $owner.Id) {
            throw 'Legacy untouched top offset changed during capture.'
        }
        if ((Wait-ReadyPid (Join-Path $profileTemp 'flutter-home-ready') $owner 20) -ne $owner.Id) {
            throw 'Legacy selected scene has the wrong owner.'
        }
        Save-OwnedPair $owner 'Viora' 'flutter-noplay-selected-zero' $legacySha
        foreach ($wh in '960x540','1600x900') {
            $row = [IO.File]::ReadAllText((Join-Path $profileTemp "flutter-title-baseline-$wh.json"),$utf8)
            $data = ConvertFrom-Json $row
            if ($data.width.ToString() + 'x' + $data.height.ToString() -cne $wh -or
                $data.dpi -ne 96 -or [Math]::Abs($data.offset) -gt .3 -or $data.pid -ne $owner.Id -or
                $null -eq $data.paragraphLocalBaseline -or $data.actualAlphabeticY -le $data.paragraphTop) {
                throw 'Layout did not report an actual baseline on the corresponding exact owned client.'
            }
            Write-Output "HERO_OLD_ACTUAL_BASELINE $row"
        }
        [IO.File]::WriteAllText((Join-Path $profileTemp 'flutter-home-done'),'captured')
        if ((Wait-ReadyPid (Join-Path $profileTemp 'flutter-home-confirmed') $owner 6) -ne $owner.Id) {
            throw 'Legacy selection or the vertical zero anchor changed during capture.'
        }
        $flutterMeasured = [IO.File]::ReadAllText((Join-Path $profileTemp 'flutter-natural-scroll')).Trim()
        if ($flutterMeasured -cnotmatch '^[0-9]{1,5}\.[0-9]{3}$') { throw 'Legacy natural scroll reading was invalid.' }
        Write-Host "VIORA_MATCHED_ANCHOR: legacy real focused row original raw offset=$flutterMeasured; forced viewport offset=0"
        [void]$owner.CloseMainWindow()
        [void]$owner.WaitForExit(3000)
    } finally { $legacy.Dispose() }

    if ($manifest.Count -ne 4 -or @($manifest.file_sha256 | Sort-Object -Unique).Count -ne 4) {
        throw 'Expected four distinct actual no-Play component captures, including controls.'
    }
    ConvertTo-Json -InputObject ([ordered]@{ scenario='legacy-component-no-play-shape-only'; legacy_original_raw_offset=$flutterMeasured;
        legacy_source=$legacySha; expected_artwork_sha256=$artSha; images=$manifest }) -Depth 5 |
        Set-Content -LiteralPath (Join-Path $out 'legacy-noplay-capture.json') -Encoding ASCII
} finally { $desktop.Dispose() }
