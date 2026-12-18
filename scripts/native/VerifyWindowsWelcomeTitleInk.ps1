Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:GITHUB_REF -cne 'refs/heads/native/windows-home-welcome-title-ci') {
    throw 'The title pixel verifier requires the isolated hosted CI.'
}
function Assert-Ink {
    param($Bitmap, [string]$Name, [int[]]$Area, [int]$Light, [int[]]$Expected, [int]$Tolerance)
    [int]$left = [int]::MaxValue; [int]$top = [int]::MaxValue; [int]$right = -1; [int]$bottom = -1
    for ([int]$y = $Area[1]; $y -lt $Area[3]; $y++) {
        for ([int]$x = $Area[0]; $x -lt $Area[2]; $x++) {
            $pixel = $Bitmap.GetPixel($x, $y)
            if ($pixel.R -lt $Light -or $pixel.G -lt $Light -or $pixel.B -lt $Light) { continue }
            if ($x -lt $left) { $left = $x }; if ($x -gt $right) { $right = $x }
            if ($y -lt $top) { $top = $y }; if ($y -gt $bottom) { $bottom = $y }
        }
    }
    $actual = @($left, $top, $right, $bottom)
    Write-Host "VIORA_HOME_WELCOME_INK $($Bitmap.Width)x$($Bitmap.Height) ${Name}: $($actual -join ','), target=$($Expected -join ',')"
    for ($index = 0; $index -lt 4; $index++) {
        if ($right -lt 0 -or [Math]::Abs([long]$actual[$index] - $Expected[$index]) -gt $Tolerance) {
            throw "Welcome $Name differed at $($Bitmap.Width)x$($Bitmap.Height) beyond $Tolerance px."
        }
    }
}
$basePath = Join-Path $env:RUNNER_TEMP 'viora-exact-empty-home'
foreach ($size in @('1600x900', '960x540')) {
    $bitmap = [System.Drawing.Bitmap]::new((Join-Path $basePath "winui-home-empty-$size.png"))
    try {
        if ($size -ceq '1600x900') {
            # Reference title is the exact Flutter v0.17.8 hosted PNG from artifact 17258705892;
            # anchor targets are the unmodified WinUI 402623c PNG in that same artifact.
            Assert-Ink $bitmap title @(110,325,850,425) 238 @(130,337,735,413) 3
            Assert-Ink $bitmap badge @(110,293,225,320) 230 @(136,300,191,312) 2
            Assert-Ink $bitmap primary @(105,507,315,581) 248 @(128,518,306,570) 2
            Assert-Ink $bitmap row @(100,607,270,653) 235 @(128,625,204,642) 2
        } else {
            Assert-Ink $bitmap title @(90,122,760,209) 238 @(110,136,617,199) 3
            Assert-Ink $bitmap badge @(90,98,188,120) 230 @(115,105,160,114) 2
            Assert-Ink $bitmap primary @(88,276,264,342) 248 @(108,289,256,332) 2
            Assert-Ink $bitmap row @(95,366,270,400) 235 @(107,379,171,393) 2
        }
    } finally { $bitmap.Dispose() }
}
