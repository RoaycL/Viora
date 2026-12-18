[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{64}\z')][string]$ExpectedStageTree)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or $PSVersionTable.PSVersion.Major -ne 5 -or
    $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:GITHUB_REF -cne 'refs/heads/native/review-player-osd-render-d4e8914' -or
    $env:GITHUB_EVENT_NAME -cne 'push' -or $env:GITHUB_JOB -cne 'exact-player-header' -or
    -not [Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0) {
    throw 'Player header proof only runs on the isolated fresh hosted Windows job.'
}
$inputPath = Join-Path $PSScriptRoot 'VerifyWindowsReleaseUi.ps1'
$prepared = Join-Path $PSScriptRoot 'VerifyWindowsReleaseUi.ExactPlayerHeader.ci.ps1'
if (Test-Path -LiteralPath $prepared) { throw 'Unexpected previous prepared evidence script.' }
$source = [IO.File]::ReadAllText($inputPath)
$compileAnchor = '    Add-Type -Path $desktopSource'
$captureAnchor = '            Write-Host "Release Home UI: decoded visible synthetic $chapters chapters in the owned player"'
foreach ($anchor in @($compileAnchor, $captureAnchor)) {
    if ([Regex]::Matches($source, [Regex]::Escape($anchor + [Environment]::NewLine)).Count -ne 1 -and
        [Regex]::Matches($source, [Regex]::Escape($anchor + [char]10)).Count -ne 1) {
        throw 'Pinned exact Home fixture evidence hook drifted; not executing.'
    }
}
$compileCode = @'
    Add-Type -AssemblyName System.Drawing
    Add-Type -Path @($desktopSource,(Join-Path $PSScriptRoot 'WindowsExactPlayerHeader.cs')) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
'@
$captureCode = @'
            . (Join-Path $PSScriptRoot 'CaptureWindowsExactPlayerHeader.ps1')
            Invoke-ExactPlayerHeaderEvidence -Window $player -ExpectedPid $appPid -Fixture $sample
'@
# Replace the full syntax line only; the stowed diagnostic overload remains byte-for-byte intact.
$source = [Regex]::Replace($source, '(?m)^' + [Regex]::Escape($compileAnchor) + '\r?$', $compileCode)
$source = $source.Replace($captureAnchor, $captureAnchor + [Environment]::NewLine + $captureCode)
try {
    [IO.File]::WriteAllText($prepared, $source, [Text.UTF8Encoding]::new($true))
    & $prepared -ExpectedStageTree $ExpectedStageTree -Scenario HomeShortcut -PlayHomeFixture
} finally {
    if (Test-Path -LiteralPath $prepared -PathType Leaf) { Remove-Item -LiteralPath $prepared -Force }
}
