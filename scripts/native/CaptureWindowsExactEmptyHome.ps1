[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$StableBuild,
    [Parameter(Mandatory)][string]$NativeBuild
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or
    $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:GITHUB_REF -cne 'refs/heads/native/review-windows-parity-evidence-402623c' -or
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
Add-Type -AssemblyName System.Drawing
$nativeTitle = 'Viora ' + [char]0x00b7 + ' ' + (-join @([char]0x539f, [char]0x751f, [char]0x9884, [char]0x89c8))
$apps = @(
    @{ Name='flutter'; Build=$StableBuild; Exe='Viora.exe'; Title='Viora'; Commit='bff4dbf6e10d79bee4f220e919477af76dce3feb' },
    @{ Name='winui'; Build=$NativeBuild; Exe='Viora.Native.Windows.exe'; Title=$nativeTitle; Commit='402623c8135e3347bb64a4f749fa1cdf48cb9a5e' }
)
$proof = @()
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
            foreach ($size in @(@{w=1600;h=900}, @{w=960;h=540})) {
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
                $file = "$($app.Name)-home-empty-$($size.w)x$($size.h).png"
                $path = Join-Path $out $file
                $bitmap = [WindowsExactEmptyHome]::Capture($window, $owner.Id, $size.w, $size.h)
                try { $bitmap.Save($path, [Drawing.Imaging.ImageFormat]::Png) }
                finally { $bitmap.Dispose() }
                $saved = [Drawing.Image]::FromFile($path)
                try {
                    if ($saved.Width -ne $size.w -or $saved.Height -ne $size.h) {
                        throw 'PNG dimensions did not preserve the exact client viewport.'
                    }
                } finally { $saved.Dispose() }
                $proof += [ordered]@{
                    renderer=$app.Name; sha=$app.Commit; scenario='empty-home-no-server-no-tmdb';
                    width=$size.w; height=$size.h; dpi=96; full_client=$true; file=$file;
                    file_sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
                }
                Write-Host "VIORA_EXACT_HOME_CLIENT: $($app.Name) $($size.w)x$($size.h), 96 DPI, owned PNG"
            }
            [void][WindowsReleaseDesktop]::Close($window, $owner.Id)
            [void]$owner.WaitForExit(4000)
        } finally { $launch.Dispose() }
    }
    if ($proof.Count -ne 4 -or @($proof.file_sha256 | Sort-Object -Unique).Count -ne 4) {
        throw 'Evidence did not contain four distinct, exact-size Home images.'
    }
    ConvertTo-Json -InputObject $proof -Depth 4 |
        Set-Content -LiteralPath (Join-Path $out 'empty-home-capture.json') -Encoding ASCII
} finally { $desktop.Dispose() }
