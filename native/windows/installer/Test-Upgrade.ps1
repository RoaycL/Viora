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

function Install-Viora {
    $setup = Start-Process -FilePath $Installer -ArgumentList @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/CLOSEAPPLICATIONS', '/TASKS=desktopicon', ('/DIR="{0}"' -f $app)
    ) -PassThru
    try {
        if (!$setup.WaitForExit(240000) -or $setup.ExitCode -ne 0) {
            throw "Silent Viora setup failed (exit $($setup.ExitCode))"
        }
    } finally { $setup.Dispose() }
}
Install-Viora
$exe = "$app\Viora.Native.Windows.exe"
if ((Get-ItemProperty -LiteralPath $uninstall).DisplayVersion -cne $Version -or
    (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion -cne $Version) {
    throw 'The installer and native application must have the same display version.'
}
foreach ($file in $legacy) {
    if (Test-Path -LiteralPath "$app\$file") { throw "Obsolete installation file left behind: $file" }
}
if ((Get-Content -LiteralPath "$app\data\keep.txt") -cne 'user-data') { throw 'Unexpected user file removal' }
# Extract the actual first icon. ExtractAssociatedIcon alone can return a generic
# application icon when no icon resource was embedded in the executable.
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class VioraIcons {
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern uint ExtractIconEx(string path, int index, out IntPtr large, IntPtr small, uint count);
    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr icon);
}
public static class VioraSession {
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hwnd, int command);
    public static void Query(IntPtr hwnd, bool confirm) {
        var closeApp = new IntPtr(1);
        if (hwnd == IntPtr.Zero ||
            SendMessageTimeout(hwnd, 0x11, IntPtr.Zero, closeApp, 2, 5000, out var allowed) == IntPtr.Zero ||
            allowed == IntPtr.Zero) throw new Exception("WM_QUERYENDSESSION rejected or timed out");
        if (!PostMessage(hwnd, 0x16, confirm ? new IntPtr(1) : IntPtr.Zero, closeApp))
            throw new Exception("Cannot deliver WM_ENDSESSION");
    }
}
'@
function Get-VioraIconPixels([string]$Path) {
    $handle = [IntPtr]::Zero
    $count = [VioraIcons]::ExtractIconEx($Path, 0, [ref]$handle, [IntPtr]::Zero, 1)
    if ($count -ne 1 -or $handle -eq [IntPtr]::Zero) { throw "Cannot extract icon from $Path" }
    try {
        $bitmap = [Drawing.Icon]::FromHandle($handle).ToBitmap()
        try {
            $stream = [IO.MemoryStream]::new()
            try {
                $bitmap.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
                return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream.ToArray()))
            } finally { $stream.Dispose() }
        } finally { $bitmap.Dispose() }
    } finally { [void][VioraIcons]::DestroyIcon($handle) }
}

$dark = "$app\Assets\Images\app_icon.ico"
$light = "$app\Assets\Images\app_icon_light.ico"
$expected = Get-VioraIconPixels $dark
if ((Get-VioraIconPixels $light) -eq $expected) { throw 'Light and dark icons must differ.' }
foreach ($binary in $Installer, $exe) {
    if ((Get-VioraIconPixels $binary) -ne $expected) { throw "Embedded Viora icon mismatch: $binary" }
}
$displayIcon = (Get-ItemProperty -LiteralPath $uninstall).DisplayIcon
if (($displayIcon -replace ',\s*0$', '').Trim('"') -ne $exe) { throw "Unexpected uninstall icon: $displayIcon" }

function Assert-VioraLinks([string]$Icon) {
    foreach ($link in $links) {
        $entry = $shell.CreateShortcut($link)
        if ($entry.TargetPath -ne $exe) { throw "Wrong shortcut target: $link" }
        $path = [Environment]::ExpandEnvironmentVariables($entry.IconLocation) -replace ',\s*0$', ''
        if ($path.Trim('"') -ne $Icon) { throw "Wrong icon for $link ($($entry.IconLocation)), expected $Icon" }
    }
}
function Get-VioraWindow {
    Start-Sleep -Seconds 10
    $windows = @(Get-Process -Name 'Viora.Native.Windows' -ErrorAction SilentlyContinue | Where-Object Path -eq $exe)
    if ($windows.Count -ne 1 -or $windows[0].MainWindowHandle -eq [IntPtr]::Zero) {
        throw 'Expected one running installed Windows app.'
    }
    # Open the process handle before the installer replaces it.
    $null = $windows[0].Handle
    return $windows[0]
}
function Assert-VioraShutdown([Diagnostics.Process]$AppProcess) {
    if (!$AppProcess.WaitForExit(15000) -or $AppProcess.ExitCode -ne 0) {
        throw "Windows app did not shut down gracefully (pid $($AppProcess.Id))"
    }
    $messages = Get-Content "$env:LOCALAPPDATA\Viora\logs\viora-*.log" |
        Where-Object { $_.Contains('operation=window') } | ForEach-Object { $_ | ConvertFrom-Json } |
        Where-Object pid -eq $AppProcess.Id | ForEach-Object { $_.data.message }
    if ($messages -notcontains 'operation=window stage=shutdown source=restart_manager' -or
        $messages -notcontains 'operation=window stage=closed') {
        throw "Missing Restart Manager or normal close evidence for pid $($AppProcess.Id)"
    }
}
$running = Get-VioraWindow
Assert-VioraLinks $dark
[VioraSession]::Query($running.MainWindowHandle, $false)
if ($running.WaitForExit(1000)) { throw 'A cancelled shutdown closed the app.' }

# Run real in-place setup while this executable and the engine DLLs are in use.
Install-Viora
Assert-VioraShutdown $running
$restarted = Get-VioraWindow
Assert-VioraLinks $dark
if ($running.Id -eq $restarted.Id) { throw 'Setup did not restart the installed app.' }
$hwnd = $restarted.MainWindowHandle
if (![VioraSession]::ShowWindow($hwnd, 0)) { throw 'Expected a visible window before hiding the app.' }
[VioraSession]::Query($hwnd, $true)
Assert-VioraShutdown $restarted
Write-Output "Restart Manager passed: cancellation, live reinstall, restart and hidden-window shutdown."

# Same installation and EXE timestamp, stale shortcut icons. The next default-style
# launch must notice and repair the links even without a previous light-mode stamp.
foreach ($link in $links) {
    $entry = $shell.CreateShortcut($link)
    $entry.IconLocation = "$light,0"
    $entry.Save()
}
Assert-VioraLinks $light
$reopened = Start-Process -FilePath $exe -PassThru
try {
    Start-Sleep -Seconds 10
    if ($reopened.HasExited) { throw 'Windows app exited during shortcut repair.' }
    Assert-VioraLinks $dark
} finally {
    if (!$reopened.HasExited) {
        [VioraSession]::Query($reopened.MainWindowHandle, $true)
        Assert-VioraShutdown $reopened
    }
}
Write-Output "Viora $Version installer passed: native launch, shortcuts, cleanup and upgrade identity."
Write-Output "Verified app and installer icon pixels, uninstall icon and both shortcut icon locations."
