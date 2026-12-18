[CmdletBinding()]
param([Parameter(Mandatory)][string]$StableBuild)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop' -or -not [Environment]::UserInteractive -or
    $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:GITHUB_REF -cne 'refs/heads/native/windows-stable-shell-ui' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_JOB -cne 'flutter-windows-empty-home-reference') {
    throw 'The visual baseline is only for the disposable scoped Windows runner.'
}
if (Get-Process -Name 'Viora' -ErrorAction SilentlyContinue) { throw 'Expected no running Viora.' }
$exe = Join-Path $StableBuild 'Viora.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Stable baseline was not built.' }
Add-Type -AssemblyName System.Drawing
Add-Type -Path (Join-Path $PSScriptRoot 'WindowsReleaseDesktop.cs')
$p = Start-Process -FilePath $exe -WorkingDirectory $StableBuild -PassThru
try {
    $window = [IntPtr]::Zero
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    while ($deadline.Elapsed.TotalSeconds -lt 30) {
        $p.Refresh()
        if ($p.HasExited) { throw 'Stable baseline exited before its window opened.' }
        $matches = @([WindowsReleaseDesktop]::Windows() | Where-Object {
            [WindowsReleaseDesktop]::Owns($_, $p.Id) -and [WindowsReleaseDesktop]::Title($_) -ceq 'Viora'
        })
        if ($matches.Count -gt 1) { throw 'Stable baseline had ambiguous owned windows.' }
        if ($matches.Count -eq 1) { $window = $matches[0]; break }
        Start-Sleep -Milliseconds 150
    }
    if ($window -eq [IntPtr]::Zero) { throw 'No owned stable window.' }
    $null = [WindowsReleaseDesktop]::ShowWindow($window, 3)
    $null = [WindowsReleaseDesktop]::SetForegroundWindow($window)
    Start-Sleep -Milliseconds 1100
    $rect = [WindowsReleaseDesktop]::OwnedClientCaptureBounds($window, $p.Id)
    if ($rect.Count -ne 4) { throw 'Stable baseline client was not completely visible and owned.' }
    $bitmap = [Drawing.Bitmap]::new($rect[2], $rect[3], [Drawing.Imaging.PixelFormat]::Format32bppRgb)
    try {
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $graphics.CopyFromScreen($rect[0], $rect[1], 0, 0, [Drawing.Size]::new($rect[2], $rect[3]),
                [Drawing.CopyPixelOperation]::SourceCopy)
        } finally { $graphics.Dispose() }
        $after = [WindowsReleaseDesktop]::OwnedClientCaptureBounds($window, $p.Id)
        if (($after -join ',') -cne ($rect -join ',')) { throw 'Baseline ownership changed during capture.' }
        $palette = [System.Collections.Generic.HashSet[int]]::new()
        for ($row = 1; $row -le 24; $row++) {
            for ($col = 1; $col -le 40; $col++) {
                $null = $palette.Add($bitmap.GetPixel([int]($rect[2] * $col / 41), [int]($rect[3] * $row / 25)).ToArgb())
            }
        }
        if ($palette.Count -lt 12) { throw 'Baseline capture did not contain rendered UI.' }
        $dir = Join-Path $env:RUNNER_TEMP 'viora-stable-ui-evidence'
        $null = New-Item -ItemType Directory -Path $dir
        $bitmap.Save((Join-Path $dir 'windows-flutter-v0178-empty-home.png'), [Drawing.Imaging.ImageFormat]::Png)
        Write-Host "VIORA_STABLE_EMPTY_HOME_IMAGE: $($rect[2])x$($rect[3]) owned client, blank offline configuration"
    } finally { $bitmap.Dispose() }
} finally {
    $p.Refresh()
    if (-not $p.HasExited) {
        $null = $p.CloseMainWindow()
        if (-not $p.WaitForExit(4000)) { $p.Kill() }
    }
    $p.Dispose()
}
