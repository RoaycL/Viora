[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Prepare','Capture')][string]$Phase,
    [Parameter(Mandatory)][string]$Native,
    [Parameter(Mandatory)][string]$Tools)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_REF -cne 'refs/heads/native/windows-detail-color-stack-verify' -or
    $env:GITHUB_JOB -cne 'detail-color') { throw 'This test only supports the exact isolated hosted Windows job.' }

$legacySha = 'bff4dbf6e10d79bee4f220e919477af76dce3feb'
$nativeSha = '36c599b15613106f97fe3afc198bd67fed0369ad'
function Get-ExactCheckout([string]$Path, [string]$Sha) {
    $full = (Resolve-Path -LiteralPath $Path).Path
    $observed = (git -C $full rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $observed -cne $Sha -or
        -not $full.StartsWith(([IO.Path]::GetFullPath($env:GITHUB_WORKSPACE).TrimEnd('\') + '\'),
            [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected disposable fixture checkout.' }
    return $full
}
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
    $cs = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'WindowsDetailColorProof.cs'), $utf8)
    $cs = Replace-Exact $cs '__OWNED_DETAIL_JPEG_BASE64__' $base64
    [IO.File]::WriteAllText((Join-Path $Native 'native\windows\DetailColorProof.cs'), $cs, $utf8)
    $app = Join-Path $Native 'native\windows\App.xaml.cs'
    $src = [IO.File]::ReadAllText($app, $utf8)
    $src = Replace-Exact $src '        var arguments = System.Environment.GetCommandLineArgs();' @'
        if (DetailColorProofProfile() is { } proofProfile)
        {
            RunDetailColorProof(proofProfile);
            return;
        }
        var arguments = System.Environment.GetCommandLineArgs();
'@
    [IO.File]::WriteAllText($app, $src, $utf8)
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
$sync = Join-Path $env:RUNNER_TEMP 'viora-detail-color-control'
$out = Join-Path $env:RUNNER_TEMP 'viora-detail-color-evidence'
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
        if ($Owner.HasExited) { throw "Owned color process exited before $([IO.Path]::GetFileName($File)); exit=$($Owner.ExitCode)." }
        if (Test-Path -LiteralPath $File -PathType Leaf) {
            $id = [IO.File]::ReadAllText($File).Trim()
            if ($id -cnotmatch '^[1-9][0-9]{0,8}$' -or [int]$id -ne $Owner.Id) { throw 'Wrong owned window proof identity.' }
            return
        }
        Start-Sleep -Milliseconds 125
    }
    throw "No owned color marker: $([IO.Path]::GetFileName($File))."
}
function Send-State([string]$Path) { [IO.File]::WriteAllText($Path,'capture') }
function Read-Rgb([Drawing.Bitmap]$Image, [double]$X, [double]$Y) {
    $c = $Image.GetPixel([int]($Image.Width * $X),[int]($Image.Height * $Y))
    return @([int]$c.R,[int]$c.G,[int]$c.B)
}
function Assert-Rgb([int[]]$Seen, [int[]]$Expected, [int]$Tolerance, [string]$Stage) {
    foreach ($n in 0..2) {
        if ([Math]::Abs($Seen[$n] - $Expected[$n]) -gt $Tolerance) {
            throw "$Stage RGB $($Seen -join ',') != $($Expected -join ',') (tolerance $Tolerance)."
        }
    }
}
$desktop = [WindowsExactEmptyHome+CaptureDesktop]::new()
try {
    $nativeBuild = Join-Path $Native 'native\windows\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64'
    $profile = Join-Path $sync 'winui-profile'
    $temp = Join-Path $profile 'Temp'
    [void](New-Item -ItemType Directory -Path $temp -Force)
    [IO.File]::WriteAllText((Join-Path $temp 'fixture-only'), 'owned detail colors only')
    $app = Join-Path $nativeBuild 'Viora.Native.Windows.exe'
    if (-not (Test-Path -LiteralPath $app -PathType Leaf)) { throw 'Expected the exact isolated color proof executable.' }
    $manifest = [Collections.Generic.List[object]]::new()
    $owned = [WindowsReleaseDesktop+Launch]::new($app,$nativeBuild,$profile)
    try {
        $process = $owned.Process
        Wait-OwnedProof $process (Join-Path $temp 'color-ready') 25
        $windows = @([WindowsReleaseDesktop]::Windows() | Where-Object {
            [WindowsReleaseDesktop]::Owns($_, $process.Id) -and
            [WindowsReleaseDesktop]::Title($_) -ceq 'Viora owned detail color'
        })
        if ($windows.Count -ne 1) { throw 'Expected one owned detail color window.' }
        $win = $windows[0]
        [void][WindowsReleaseDesktop]::ShowWindow($win,9)
        [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
        foreach ($size in @(@{w=960;h=540}, @{w=1600;h=900})) {
            $key = "$($size.w)x$($size.h)"
            [WindowsExactEmptyHome]::Resize($win,$process.Id,$size.w,$size.h)
            Start-Sleep -Milliseconds 500
            if (-not ([WindowsExactEmptyHome]::HasClientSize($win,$process.Id,$size.w,$size.h))) { throw "Exact client unavailable $key." }
            $image = [WindowsExactEmptyHome]::Capture($win,$process.Id,$size.w,$size.h)
            $base = @(7,8,11)
            $rest = Join-Path $out "winui-detail-color-$key-rest.png"
            try {
                $floor = Read-Rgb $image 0.85 0.92
                $art = Read-Rgb $image 0.85 0.22
                $fade = Read-Rgb $image 0.85 0.53
                Assert-Rgb $floor $base 0 'Fully faded legacy canvas'
                Assert-Rgb $art @(27,167,121) 2 'Unchanged top artwork'
                Assert-Rgb $fade @(18,99,74) 2 'Unchanged middle fade'
                $image.Save($rest,[Drawing.Imaging.ImageFormat]::Png)
            } finally { $image.Dispose() }
            Send-State (Join-Path $temp "scroll-$($size.w)")
            Wait-OwnedProof $process (Join-Path $temp "scrolled-$($size.w)") 6
            Start-Sleep -Milliseconds 350
            $image = [WindowsExactEmptyHome]::Capture($win,$process.Id,$size.w,$size.h)
            $scrolled = Join-Path $out "winui-detail-color-$key-scrolled.png"
            try {
                $afterFloor = Read-Rgb $image 0.85 0.92
                $afterArt = Read-Rgb $image 0.85 0.22
                $half = @(0..2 | ForEach-Object { [int][Math]::Round(($art[$_] + $base[$_]) / 2.0) })
                Assert-Rgb $afterFloor $base 0 'Scroll floor remains target color'
                Assert-Rgb $afterArt $half 2 '50-percent scroll scrim'
                $image.Save($scrolled,[Drawing.Imaging.ImageFormat]::Png)
            } finally { $image.Dispose() }
            Send-State (Join-Path $temp "reset-$($size.w)")
            Wait-OwnedProof $process (Join-Path $temp "reset-done-$($size.w)") 6
            $hashes = @(Get-FileHash -LiteralPath @($rest,$scrolled) -Algorithm SHA256 | ForEach-Object {
                [ordered]@{ file=[IO.Path]::GetFileName($_.Path); sha256=$_.Hash.ToLowerInvariant() }
            })
            $manifest.Add([ordered]@{ size=$key; dpi=96; floor=$floor; upper=$art; mid_fade=$fade; post_scroll_floor=$afterFloor;
                post_scroll_upper=$afterArt; expected_50_percent=$half; images=$hashes })
            Write-Host "VIORA_DETAIL_COLOR: $key exact 96 DPI; floor=$($floor -join ','); top=$($art -join ','); mid=$($fade -join ','); scrim-top=$($afterArt -join ','); scrim-floor=$($afterFloor -join ',')"
        }
        Send-State (Join-Path $temp 'color-done')
        Wait-OwnedProof $process (Join-Path $temp 'color-confirmed') 6
        [void]$process.CloseMainWindow()
        [void]$process.WaitForExit(3000)
    } finally { $owned.Dispose() }
    $evidence = [ordered]@{ scope='shape-only detail paint'; production_route=$false; CTA_parity=$false; source_sha=$nativeSha;
        legacy_reference_sha=$legacySha; owned_art_sha256=$artSha; original_shape_artifact=17267857696;
        captures=@($manifest.ToArray()) }
    [IO.File]::WriteAllText((Join-Path $out 'detail-color-capture.json'),($evidence | ConvertTo-Json -Depth 8),$utf8)
} finally { $desktop.Dispose() }
