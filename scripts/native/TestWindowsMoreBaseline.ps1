Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_REF -cne 'refs/heads/native/windows-local-more-baseline-proof' -or $env:GITHUB_JOB -cne 'baseline') {
    throw 'Dedicated hosted baseline fixture only.'
}
if ((git -C tools rev-parse HEAD).Trim() -cne '951044748ffbd590720ce5198d74a5df7437820b') { throw 'Wrong fixture helper source.' }
if (Get-Process -Name Viora.Native.Windows -ErrorAction SilentlyContinue) { throw 'Existing app process on runner.' }
Add-Type -Path @(
    (Resolve-Path 'tools/scripts/native/WindowsReleaseDesktop.cs').Path,
    (Resolve-Path 'tools/scripts/native/WindowsExactEmptyHome.cs').Path,
    (Join-Path $PSScriptRoot 'WindowsMoreBaselineProcessProof.cs')
) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll')
$work = (New-Item (Join-Path $env:RUNNER_TEMP 'viora-local-more-baseline') -ItemType Directory).FullName
$app = (Resolve-Path 'native/windows/bin/x64/Debug/net10.0-windows10.0.26100.0/win-x64/Viora.Native.Windows.exe').Path
function Wait-WithOwner($Proc,[string]$Dir,[string]$File,[int]$Seconds) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($watch.Elapsed.TotalSeconds -lt $Seconds) {
        if (Test-Path -LiteralPath (Join-Path $Dir 'failed')) {
            throw ([IO.File]::ReadAllText((Join-Path $Dir 'failed')))
        }
        if (Test-Path -LiteralPath (Join-Path $Dir $File)) {
            return [IO.File]::ReadAllText((Join-Path $Dir $File)).Trim()
        }
        if ($Proc.HasExited) { throw "Owned process exited before $File." }
        Start-Sleep -Milliseconds 75
    }
    throw "Owned proof did not signal $File."
}
$desktop = [WindowsExactEmptyHome+CaptureDesktop]::new()
try {
    foreach ($width in @(960,1600)) {
        $height = if ($width -eq 960) { 540 } else { 900 }
        $dir = (New-Item (Join-Path $work "$width") -ItemType Directory).FullName
        [IO.File]::WriteAllText((Join-Path $dir 'owned-fixture'), 'synthetic locked local-source reachability')
        $env:VIORA_MORE_BASELINE_WIDTH = "$width"
        $env:VIORA_DEBUG_LOCAL_MORE_BASELINE = '1'
        $log = Join-Path $dir 'output.txt'
        $errors = Join-Path $dir 'error.txt'
        $proc = Start-Process -FilePath $app -WorkingDirectory (Split-Path $app) -PassThru -RedirectStandardOutput $log -RedirectStandardError $errors
        $handle = [WindowsTimelinePixels]::PinFixtureExit($proc.Id)
        try {
            if ((Wait-WithOwner $proc $dir 'ready' 15) -cne "$($proc.Id)") { throw 'Wrong ready PID.' }
            $seen = @([WindowsReleaseDesktop]::Windows() | Where-Object {
                [WindowsReleaseDesktop]::Owns($_,$proc.Id) -and [WindowsReleaseDesktop]::Title($_) -ceq 'Viora owned More baseline'
            })
            if ($seen.Count -ne 1) { throw 'Expected one exact owned player.' }
            [void][WindowsReleaseDesktop]::ShowWindow($seen[0],9)
            [void][WindowsReleaseDesktop]::SetForegroundWindow($seen[0])
            $age = [Diagnostics.Stopwatch]::StartNew()
            while ([WindowsReleaseDesktop]::GetForegroundWindow() -ne $seen[0] -and $age.Elapsed.TotalSeconds -lt 5) {
                Start-Sleep -Milliseconds 75
            }
            [WindowsExactEmptyHome]::Resize($seen[0],$proc.Id,$width,$height)
            Start-Sleep -Milliseconds 350
            if (-not [WindowsExactEmptyHome]::HasClientSize($seen[0],$proc.Id,$width,$height)) { throw 'Wrong actual viewport.' }
            [IO.File]::WriteAllText((Join-Path $dir 'start'),'owned')
            if ((Wait-WithOwner $proc $dir 'result' 35) -cne "$($proc.Id)") { throw 'Wrong final PID.' }
            $exit = [WindowsTimelinePixels]::WaitFixtureExit($handle)
            'VIORA_OWNED_MORE_BASELINE_EXIT {0}x{1} status=0x{2:x8}' -f $width,$height,$exit
            if ($exit -ne 0 -or (Get-Item -LiteralPath $errors).Length -ne 0 -or
                (@(Get-Content -LiteralPath $log | Where-Object { $_ -ceq "VIORA_OWNED_MORE_BASELINE ${width}x${height} pid=$($proc.Id) pointer=on/off keyboard=on/off" })).Count -ne 1) {
                throw 'No successful actual baseline reachability outcome.'
            }
        } finally {
            [WindowsTimelinePixels]::ReleaseFixtureExit($handle)
            if (-not $proc.HasExited -and $proc.Path -ceq $app) { $proc.Kill() }
            Get-Content -LiteralPath (Join-Path $dir 'state.txt') -ErrorAction SilentlyContinue
            Get-Content -LiteralPath $errors -ErrorAction SilentlyContinue
        }
    }
}
finally { $desktop.Dispose() }
