Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_REF -cne 'refs/heads/native/windows-settings-local-search-v2-proof' -or $env:GITHUB_JOB -cne 'runtime') {
    throw 'Only the exact owned hosted Settings fixture.'
}
if ((git -C tools rev-parse HEAD).Trim() -cne '951044748ffbd590720ce5198d74a5df7437820b') { throw 'Wrong fixed fixture helpers.' }
if (Get-Process -Name Viora.Native.Windows -ErrorAction SilentlyContinue) { throw 'Existing app on desktop.' }
Add-Type -Path @(
    (Resolve-Path 'tools/scripts/native/WindowsReleaseDesktop.cs').Path,
    (Resolve-Path 'tools/scripts/native/WindowsExactEmptyHome.cs').Path,
    (Join-Path $PSScriptRoot 'WindowsSettingsSearchProcessProof.cs')
) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll')
$app = (Resolve-Path 'native/windows/bin/x64/Debug/net10.0-windows10.0.26100.0/win-x64/Viora.Native.Windows.exe').Path
$work = (New-Item (Join-Path $env:RUNNER_TEMP 'viora-settings-search-proof') -ItemType Directory).FullName
foreach ($profile in @('profile-960','profile-1600','isolated-appearance')) { New-Item (Join-Path $work $profile) -ItemType Directory | Out-Null }
function Wait-WithOwner($Proc,[string]$Dir,[string]$Name,[int]$Seconds) {
    $time = [Diagnostics.Stopwatch]::StartNew()
    while ($time.Elapsed.TotalSeconds -lt $Seconds) {
        if (Test-Path -LiteralPath (Join-Path $Dir 'failed')) { throw ([IO.File]::ReadAllText((Join-Path $Dir 'failed'))) }
        if (Test-Path -LiteralPath (Join-Path $Dir $Name)) { return [IO.File]::ReadAllText((Join-Path $Dir $Name)).Trim() }
        if ($Proc.HasExited) { throw "Owned process exited before $Name." }
        Start-Sleep -Milliseconds 75
    }
    throw "Owned fixture did not emit $Name."
}
$desktop = [WindowsExactEmptyHome+CaptureDesktop]::new()
$persistencePid = 0
try {
    $cases = @(
        @{ phase='search'; width=960; height=540 }, @{ phase='search'; width=1600; height=900 },
        @{ phase='appearance-save'; width=1600; height=900 }, @{ phase='appearance-reopen'; width=1600; height=900 }
    )
    foreach ($case in $cases) {
        $phase = $case.phase; $width = $case.width; $height = $case.height
        $dir = (New-Item (Join-Path $work "$phase-$width") -ItemType Directory).FullName
        [IO.File]::WriteAllText((Join-Path $dir 'owned-fixture'), 'local synthetic settings only')
        $env:VIORA_SETTINGS_SEARCH_WIDTH = "$width"
        $env:VIORA_SETTINGS_SEARCH_PHASE = $phase
        $env:VIORA_DEBUG_SETTINGS_SEARCH_PROOF = '1'
        $out = Join-Path $dir 'out.txt'; $errors = Join-Path $dir 'err.txt'
        $proc = Start-Process -FilePath $app -WorkingDirectory (Split-Path $app) -PassThru -RedirectStandardOutput $out -RedirectStandardError $errors
        $pin = [WindowsTimelinePixels]::PinFixtureExit($proc.Id)
        try {
            if ($phase -ceq 'appearance-save') { $persistencePid = $proc.Id }
            if ($phase -ceq 'appearance-reopen' -and ($persistencePid -eq 0 -or $proc.Id -eq $persistencePid)) { throw 'No fresh ordinary appearance process.' }
            if ((Wait-WithOwner $proc $dir 'ready' 15) -cne "$($proc.Id)") { throw 'Wrong ready PID.' }
            $wins = @([WindowsReleaseDesktop]::Windows() | Where-Object {
                [WindowsReleaseDesktop]::Owns($_,$proc.Id) -and [WindowsReleaseDesktop]::Title($_) -ceq 'Viora owned Settings search aperture'
            })
            if ($wins.Count -ne 1) { throw 'No exact owned shell.' }
            [void][WindowsReleaseDesktop]::ShowWindow($wins[0],9)
            [void][WindowsReleaseDesktop]::SetForegroundWindow($wins[0])
            $age = [Diagnostics.Stopwatch]::StartNew()
            while ([WindowsReleaseDesktop]::GetForegroundWindow() -ne $wins[0] -and $age.Elapsed.TotalSeconds -lt 5) {
                Start-Sleep -Milliseconds 70
            }
            [WindowsExactEmptyHome]::Resize($wins[0],$proc.Id,$width,$height)
            Start-Sleep -Milliseconds 350
            if (-not [WindowsExactEmptyHome]::HasClientSize($wins[0],$proc.Id,$width,$height)) { throw 'Wrong actual Settings viewport.' }
            [IO.File]::WriteAllText((Join-Path $dir 'start'),'owned')
            if ((Wait-WithOwner $proc $dir 'result' 75) -cne "$($proc.Id)") { throw 'Wrong Settings result PID.' }
            $exit = [WindowsTimelinePixels]::WaitFixtureExit($pin)
            'VIORA_OWNED_SETTINGS_SEARCH_EXIT {0} {1}x{2} 0x{3:x8}' -f $phase,$width,$height,$exit
            $marker = "VIORA_OWNED_SETTINGS_SEARCH $phase ${width}x${height} pid=$($proc.Id)"
            if ($exit -ne 0 -or (Get-Item -LiteralPath $errors).Length -ne 0 -or
                (@(Get-Content -Encoding UTF8 -LiteralPath $out | Where-Object { $_ -ceq $marker })).Count -ne 1) { throw 'Missing clean actual Settings proof.' }
            Write-Output $marker
        } finally {
            [WindowsTimelinePixels]::ReleaseFixtureExit($pin)
            if (-not $proc.HasExited -and $proc.Path -ceq $app) { $proc.Kill() }
            Get-Content -Encoding UTF8 -LiteralPath (Join-Path $dir 'trace.txt') -ErrorAction SilentlyContinue
            Get-Content -Encoding UTF8 -LiteralPath $errors -ErrorAction SilentlyContinue
        }
    }
} finally { $desktop.Dispose() }
