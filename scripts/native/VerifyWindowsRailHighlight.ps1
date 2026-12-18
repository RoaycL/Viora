Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:GITHUB_REF -cne 'refs/heads/native/windows-home-rail-highlight-ci') {
    throw 'The rail pixel verifier requires the isolated hosted CI.'
}
function Read-Rgb($Bitmap, [int]$X, [int]$Y) {
    $p = $Bitmap.GetPixel($X, $Y)
    @([int]$p.R, [int]$p.G, [int]$p.B)
}
function Get-RgbError([int[]]$A, [int[]]$B) {
    [Math]::Abs($A[0] - $B[0]) + [Math]::Abs($A[1] - $B[1]) + [Math]::Abs($A[2] - $B[2])
}
function Assert-Highlight($Bitmap, [int]$X, [int]$Y, [int[]]$Legacy, [int[]]$Before) {
    $after = Read-Rgb $Bitmap $X $Y
    $oldError = Get-RgbError $Before $Legacy
    $newError = Get-RgbError $after $Legacy
    Write-Host "VIORA_RAIL_HIGHLIGHT $($Bitmap.Width)x$($Bitmap.Height) at $X,${Y}: before=$($Before -join ',') after=$($after -join ',') flutter=$($Legacy -join ',') RGB error=$oldError->$newError"
    if ($oldError -lt 12 -or $newError -gt [Math]::Max(12, .40 * $oldError)) {
        throw "Collapsed rail top tint did not approach legacy at $X,$Y."
    }
}
function Assert-Anchor($Bitmap, [int]$X, [int]$Y, [int[]]$Expected) {
    $actual = Read-Rgb $Bitmap $X $Y
    $errorDistance = Get-RgbError $actual $Expected
    Write-Host "VIORA_RAIL_ANCHOR $($Bitmap.Width)x$($Bitmap.Height) at $X,${Y}: rgb=$($actual -join ',') expected=$($Expected -join ',')"
    if ($errorDistance -gt 3) {
        throw "A control, rail edge, or surrounding pixel outside the highlight changed at $X,$Y."
    }
}
$out = Join-Path $env:RUNNER_TEMP 'viora-exact-empty-home'
foreach ($size in @('1600x900', '960x540')) {
    $bitmap = [System.Drawing.Bitmap]::new((Join-Path $out "winui-home-empty-$size.png"))
    try {
        # Both reference sets were sampled in the original full-client paired PNGs from artifact 17258705892.
        if ($size -ceq '1600x900') {
            Assert-Highlight $bitmap 50 42 @(53,58,69) @(34,38,45)
            Assert-Highlight $bitmap 50 46 @(46,52,63) @(34,38,45)
            Assert-Highlight $bitmap 50 50 @(40,46,57) @(34,38,45)
            Assert-Anchor $bitmap 50 58 @(34,38,45)
            Assert-Anchor $bitmap 16 100 @(15,19,28)
            Assert-Anchor $bitmap 17 100 @(44,48,56)
            Assert-Anchor $bitmap 50 100 @(34,38,45)
            Assert-Anchor $bitmap 79 100 @(44,48,55)
            Assert-Anchor $bitmap 80 100 @(15,19,27)
            Assert-Anchor $bitmap 50 133 @(255,255,255)
        } else {
            Assert-Highlight $bitmap 40 35 @(50,56,66) @(34,38,45)
            Assert-Highlight $bitmap 40 37 @(44,50,60) @(34,38,45)
            Assert-Highlight $bitmap 40 40 @(36,42,53) @(34,38,45)
            Assert-Anchor $bitmap 40 47 @(34,38,45)
            Assert-Anchor $bitmap 13 85 @(15,19,28)
            Assert-Anchor $bitmap 14 85 @(44,48,56)
            Assert-Anchor $bitmap 40 85 @(34,38,45)
            Assert-Anchor $bitmap 66 85 @(44,48,55)
            Assert-Anchor $bitmap 67 85 @(15,19,27)
            Assert-Anchor $bitmap 42 110 @(255,255,255)
        }
    } finally { $bitmap.Dispose() }
}
