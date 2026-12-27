# Run only in a disposable Windows CI user profile. The installer writes per-user shortcuts
# and an uninstall entry. The old application directory below contains only synthetic files.
param(
    [Parameter(Mandatory)] [string] $Installer,
    [Parameter(Mandatory)] [string] $Version
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Use an isolated GitHub-hosted Windows runner for the installer test.'
}
$uninstall = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{1E6A7C84-E0FD-473C-8D9B-D76936AB5E5B}_is1'
$links = @('Programs', 'DesktopDirectory') | ForEach-Object {
    Join-Path ([Environment]::GetFolderPath($_)) 'Viora.lnk'
}
if ((Test-Path -LiteralPath $uninstall) -or ($links | Where-Object { Test-Path -LiteralPath $_ })) {
    throw 'An existing Viora installation or shortcut would interfere with this test.'
}
$app = Join-Path $env:RUNNER_TEMP "viora upgrade $([guid]::NewGuid())"
$legacy = 'Viora.exe', 'flutter_windows.dll', 'data\app.so', 'data\icudtl.dat', 'data\flutter_assets\AssetManifest.bin'
New-Item -ItemType Directory -Path "$app\data\flutter_assets" -Force | Out-Null
foreach ($file in $legacy) { Set-Content -LiteralPath "$app\$file" -Value 'legacy' }
Set-Content -LiteralPath "$app\data\keep.txt" -Value 'user-data'
$shell = New-Object -ComObject WScript.Shell
foreach ($link in $links) {
    New-Item -ItemType Directory -Path (Split-Path $link) -Force | Out-Null
    $shortcut = $shell.CreateShortcut($link)
    $shortcut.TargetPath = "$app\Viora.exe"
    $shortcut.Save()
}

$setup = Start-Process -FilePath $Installer -ArgumentList @(
    '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/TASKS=desktopicon', ('/DIR="{0}"' -f $app)
) -PassThru
if (!$setup.WaitForExit(240000) -or $setup.ExitCode -ne 0) {
    throw "Silent Viora setup failed (exit $($setup.ExitCode))"
}
$exe = "$app\Viora.Native.Windows.exe"
if ((Get-ItemProperty -LiteralPath $uninstall).DisplayVersion -cne $Version -or
    (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion -cne $Version) {
    throw 'The installer and native application must have the same display version.'
}
foreach ($file in $legacy) {
    if (Test-Path -LiteralPath "$app\$file") { throw "Obsolete installation file left behind: $file" }
}
if ((Get-Content -LiteralPath "$app\data\keep.txt") -cne 'user-data') { throw 'Unexpected user file removal' }
foreach ($link in $links) {
    if ($shell.CreateShortcut($link).TargetPath -ne $exe) { throw "Wrong shortcut target: $link" }
}
Start-Sleep -Seconds 10
$running = Get-Process -Name 'Viora.Native.Windows' -ErrorAction SilentlyContinue | Where-Object Path -eq $exe
if (!$running) { throw 'Silent upgrade did not restart the installed Windows app.' }
$running | Stop-Process -Force
Write-Output "Viora $Version installer passed: native launch, shortcuts, cleanup and upgrade identity."
