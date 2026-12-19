[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Prepare','Verify')][string]$Phase,
    [Parameter(Mandatory)][string]$Baseline, [Parameter(Mandatory)][string]$Native,
    [Parameter(Mandatory)][string]$Tools)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_REF -cne 'refs/heads/native/windows-settings-subtitle-help-copy-proof' -or
    $env:GITHUB_JOB -cne 'settings-help') { throw 'This test only supports the exact isolated hosted Windows job.' }

$baselineSha = 'd5cecae8d0f81067f70c5e3ee867fb8725f57fae'
$nativeSha = '3c8830eafd89bdee815cb9573bcbb93f1c3ebf5f'
function Get-ExactCheckout([string]$Path, [string]$Sha) {
    $full = (Resolve-Path -LiteralPath $Path).Path
    $observed = (git -C $full rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $observed -cne $Sha -or
        -not $full.StartsWith(([IO.Path]::GetFullPath($env:GITHUB_WORKSPACE).TrimEnd('\') + '\'),
            [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected disposable fixture checkout.' }
    return $full
}

$Baseline = Get-ExactCheckout $Baseline $baselineSha
$Native = Get-ExactCheckout $Native $nativeSha
$Tools = Get-ExactCheckout $Tools '951044748ffbd590720ce5198d74a5df7437820b'
$utf8 = [Text.UTF8Encoding]::new($false)
if ($Phase -eq 'Prepare') {
    foreach ($tree in @($Baseline,$Native)) {
        $probe = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'WindowsSettingsHelpAcceptance.cs'), $utf8)
        if ($tree -eq $Native) { $probe = "#define VIORA_HELP_PROOF_CANDIDATE`n" + $probe }
        [IO.File]::WriteAllText((Join-Path $tree 'native\windows\SettingsHelpAcceptance.cs'), $probe, $utf8)
        $location = Join-Path $tree 'native\windows\App.xaml.cs'
        $app = [IO.File]::ReadAllText($location, $utf8)
        $anchor = '        var arguments = System.Environment.GetCommandLineArgs();'
        if ([regex]::Matches($app,[regex]::Escape($anchor)).Count -ne 1) { throw 'Proof hook drifted.' }
        $app = $app.Replace($anchor, @'
        if (SettingsHelpProofProfile() is { } settingsHelpProof)
        {
            RunSettingsHelpProof(settingsHelpProof);
            return;
        }
        var arguments = System.Environment.GetCommandLineArgs();
'@
)
        [IO.File]::WriteAllText($location, $app, $utf8)
    }
    return
}

if (Get-Process -Name 'Viora.Native.Windows' -ErrorAction SilentlyContinue) { throw 'Expected a dedicated fixture desktop.' }
$sync = Join-Path $env:RUNNER_TEMP 'viora-settings-help-control'
if (Test-Path -LiteralPath $sync) { throw 'Expected a fresh proof directory.' }
[void](New-Item -ItemType Directory -Path $sync)
# The reusable process helper deliberately drops the shell environment.
# Allow only the six non-secret runner identity fields required by the guarded input proof.
$launcherSource = [IO.File]::ReadAllText((Join-Path $Tools 'scripts\native\WindowsReleaseDesktop.cs'),$utf8)
$launchAnchor = '"ProgramFiles", "ProgramFiles(x86)", "CommonProgramFiles", "CommonProgramFiles(x86)" })'
if ([regex]::Matches($launcherSource,[regex]::Escape($launchAnchor)).Count -ne 1) { throw 'Launcher whitelist drifted.' }
$launcher = Join-Path $sync 'WindowsOwnedSettingsLauncher.cs'
$launcherSource = $launcherSource.Replace($launchAnchor,
    '"ProgramFiles", "ProgramFiles(x86)", "CommonProgramFiles", "CommonProgramFiles(x86)", "GITHUB_ACTIONS", "RUNNER_ENVIRONMENT", "RUNNER_OS", "GITHUB_REPOSITORY", "GITHUB_REF", "GITHUB_JOB" })')
[IO.File]::WriteAllText($launcher, $launcherSource, $utf8)
Add-Type -Path @($launcher,(Join-Path $Tools 'scripts\native\WindowsExactEmptyHome.cs')) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
$results = @{}
function Wait-File($Process, [string]$Temp, [string]$Name, [int]$Seconds) {
    $path = Join-Path $Temp $Name
    $failed = Join-Path $Temp 'failed'
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($watch.Elapsed.TotalSeconds -lt $Seconds) {
        if (Test-Path -LiteralPath $failed) {
            $progress = Join-Path $Temp 'progress'
            if (Test-Path -LiteralPath $progress) { Write-Host ([IO.File]::ReadAllText($progress)) }
            throw "App assertion: $([IO.File]::ReadAllText($failed))"
        }
        $Process.Refresh()
        if ($Process.HasExited) { throw "Owned Settings probe exited $($Process.ExitCode) before $Name." }
        if (Test-Path -LiteralPath $path -PathType Leaf) { return [IO.File]::ReadAllText($path).Trim() }
        Start-Sleep -Milliseconds 100
    }
    throw "Owned Settings probe did not emit $Name."
}
$desktop = [WindowsExactEmptyHome+CaptureDesktop]::new()
try {
    foreach ($key in @('before','after')) {
        $tree = if ($key -eq 'before') { $Baseline } else { $Native }
        $dir = Join-Path $tree 'native\windows\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64'
        $app = Join-Path $dir 'Viora.Native.Windows.exe'
        $profile = Join-Path $sync ($key + '-profile')
        $temp = Join-Path $profile 'Temp'
        [void](New-Item -ItemType Directory -Path $temp -Force)
        [IO.File]::WriteAllText((Join-Path $temp 'fixture-only'), 'owned local subtitle fixture')
        $owned = [WindowsReleaseDesktop+Launch]::new($app,$dir,$profile)
        try {
            $process = $owned.Process
            $ownerId = $process.Id
            if ((Wait-File $process $temp 'ready' 20) -cne "$ownerId") { throw 'Wrong readiness PID.' }
            $windows = @([WindowsReleaseDesktop]::Windows() | Where-Object {
                [WindowsReleaseDesktop]::Owns($_, $ownerId) -and
                [WindowsReleaseDesktop]::Title($_) -ceq 'Viora owned subtitle help aperture'
            })
            if ($windows.Count -ne 1) { throw 'Expected exactly one fresh owned Settings window.' }
            $hwnd = $windows[0]
            [void][WindowsReleaseDesktop]::ShowWindow($hwnd,9)
            [void][WindowsReleaseDesktop]::SetForegroundWindow($hwnd)
            foreach ($size in @(@{w=960;h=540}, @{w=1600;h=900})) {
                [WindowsExactEmptyHome]::Resize($hwnd, $ownerId, $size.w, $size.h)
                Start-Sleep -Milliseconds 420
                if (-not [WindowsExactEmptyHome]::HasClientSize($hwnd, $ownerId, $size.w, $size.h)) { throw 'Exact 96-DPI client window is unavailable.' }
                $tag = "$($size.w)x$($size.h)"
                [IO.File]::WriteAllText((Join-Path $temp "request-$tag"), '1')
                $proof = Wait-File $process $temp "state-$tag" 28 | ConvertFrom-Json
                if ($proof.pid -ne $ownerId -or $proof.width -ne $size.w -or $proof.height -ne $size.h -or $proof.dpi -ne 96 -or
                    -not $proof.focusAndWritesSafe -or $proof.realPointerAndKeyboard -ne ($key -eq 'after')) { throw 'Wrong proof context.' }
                if ($key -eq 'after' -and (-not $proof.exactCopy -or $proof.hoverGeometry.Count -ne 3 -or
                    $proof.flyoutGeometry.Count -ne 3)) { throw 'Exact copy or measured wrapping is missing.' }
                $results["$key-$tag"] = $proof
            }
            [IO.File]::WriteAllText((Join-Path $temp 'done'),'1')
            if ((Wait-File $process $temp 'confirmed' 6) -cne "$ownerId") { throw 'Wrong final PID.' }
            [void]$process.CloseMainWindow()
            [void]$process.WaitForExit(3000)
        } finally { $owned.Dispose() }
    }
    foreach ($tag in @('960x540','1600x900')) {
        $a = @($results["before-$tag"].controls.PSObject.Properties)
        $b = @($results["after-$tag"].controls.PSObject.Properties)
        if ($a.Count -ne 16 -or $b.Count -ne 16) { throw 'Both snapshots must contain the same 16 controls.' }
        $max = 0.0
        foreach ($entry in $a) {
            $name = $entry.Name
            $old = $entry.Value
            $new = $results["after-$tag"].controls.$name
            if ($old.Count -ne 4 -or $new.Count -ne 4) { throw "Wrong bounds for $name." }
            for ($i = 0; $i -lt 4; $i++) {
                # The old TextBlock used a full-width slot; the new inline
                # row gives the icon its own column. Pin label origin/height.
                if ($name -ceq 'subtitle-label' -and $i -eq 2) { continue }
                $errorDip = [Math]::Abs($old[$i] - $new[$i])
                if ($errorDip -gt .25) { throw "$tag moved ${name}: before=$old, after=$new." }
                $max = [Math]::Max($max, $errorDip)
            }
        }
        $help = $results["after-$tag"]
        Write-Host "VIORA_SUBTITLE_COPY_WRAP: $tag exactAccessibleAndVisibleCopy=$($help.exactCopy) hover=$($help.hoverGeometry -join 'x') flyout=$($help.flyoutGeometry -join 'x')"
        Write-Host "VIORA_SUBTITLE_HELP_HOSTED: $tag DPI=96 routedHoverExit routedPointerClick routedUpEnterEscapeDown selectedEnglish=unchanged preferencesWritten=0 unchangedControls=15 labelOriginHeight=unchanged maxDeltaDIP=$max"
    }
} finally { $desktop.Dispose() }
