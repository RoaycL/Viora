# CI comparison only. Run the published build on a separate disposable Windows runner.
param([string]$NativeExe, [switch]$MigratedLibrary)
$ErrorActionPreference = 'Stop'
$dir = if ($NativeExe) { "$env:RUNNER_TEMP/windows-native" } else { "$env:RUNNER_TEMP/windows-reference" }
New-Item -ItemType Directory -Path $dir -Force | Out-Null
if ($NativeExe) {
    $exe = Get-Item $NativeExe
} else {
    $zip = "$env:RUNNER_TEMP/reference.zip"
    Invoke-WebRequest 'https://github.com/RoaycL/Viora/releases/download/beta-v0.17.9-beta3/Viora-0.17.9-beta3-windows-portable.zip' -OutFile $zip
    if ((Get-FileHash $zip).Hash -ne '61a49ee143079ffbe6a9bdd364895f80fd039d7a470d5abc6c0bdd34d21fa642') {
        throw 'Unexpected reference build checksum'
    }
    Expand-Archive $zip "$env:RUNNER_TEMP/reference"
    $exe = Get-ChildItem -Path "$env:RUNNER_TEMP/reference" -Recurse -Filter Viora.exe | Select-Object -First 1
}
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class WindowCapture {
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out System.Drawing.Rectangle rect);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out System.Drawing.Rectangle rect);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr h, ref System.Drawing.Point point);
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int ht, bool paint);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint action, uint dx, uint dy, uint data, UIntPtr extra);
}
'@
$p = Start-Process -FilePath $exe.FullName -WorkingDirectory $exe.DirectoryName -PassThru
try {
    Start-Sleep 14
    $p.Refresh()
    $hw = $p.MainWindowHandle
    if (!$hw) { throw "Viora window unavailable, exited=$($p.HasExited)" }
    [void][WindowCapture]::SetForegroundWindow($hw)
    $client = [Drawing.Rectangle]::Empty
    $frame = [Drawing.Rectangle]::Empty
    [void][WindowCapture]::GetWindowRect($hw, [ref]$frame)
    [void][WindowCapture]::GetClientRect($hw, [ref]$client)
    # RECT here contains the right and bottom coordinates in its last two fields.
    $dw = $frame.Width - $frame.X - $client.Width
    $dh = $frame.Height - $frame.Y - $client.Height
    [void][WindowCapture]::MoveWindow($hw, 0, 0, (1000+$dw), (700+$dh), $true)
    Start-Sleep 2
    [void][WindowCapture]::GetClientRect($hw, [ref]$client)
    $origin = [Drawing.Point]::Empty
    [void][WindowCapture]::ClientToScreen($hw, [ref]$origin)
    Write-Output "Viora client $client at $origin"
    function Save-VioraWindow($name, $x = 0, $y = 0) {
        if ($x) {
            [void][WindowCapture]::SetCursorPos(($origin.X + $x), ($origin.Y + $y))
            Start-Sleep -Milliseconds 500
            [WindowCapture]::mouse_event(2,0,0,0,0)
            Start-Sleep -Milliseconds 100
            [WindowCapture]::mouse_event(4,0,0,0,0)
        }
        [void][WindowCapture]::SetCursorPos(($origin.X + 745), ($origin.Y + 22))
        Start-Sleep 2
        $bitmap = [Drawing.Bitmap]::new($client.Width, $client.Height)
        $g = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $dc = $g.GetHdc()
            try { $ok = [WindowCapture]::PrintWindow($hw, $dc, 3) } finally { $g.ReleaseHdc($dc) }
            if ($ok) { $bitmap.Save("$dir/$name.png", [Drawing.Imaging.ImageFormat]::Png) }
            $g.CopyFromScreen($origin, [Drawing.Point]::Empty, $client.Size)
            $bitmap.Save("$dir/$name-screen.png", [Drawing.Imaging.ImageFormat]::Png)
        } finally { $g.Dispose(); $bitmap.Dispose() }
    }
    if ($MigratedLibrary) {
        Save-VioraWindow migrated-home
        Save-VioraWindow migrated-library 41 154
        if ($p.HasExited) { throw "Library click exited the app with code $($p.ExitCode)" }
        Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
        $root = [Windows.Automation.AutomationElement]::FromHandle($hw)
        foreach ($server in 'ci-from-stable','ci-with-badge') {
            $match = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $server)
            $card = $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $match)
            if (!$card -or $card.Current.IsOffscreen) { throw "Missing library card $server" }
            Write-Output "Visible library card: $server"
        }
        return
    }
    Save-VioraWindow 0-first-run
    Save-VioraWindow 2-library 41 154
    Save-VioraWindow 7-favorites 41 196
    Save-VioraWindow 6-history 41 238
    Save-VioraWindow 8b-downloads 41 280
    Save-VioraWindow 8-search-start 927 48
    Save-VioraWindow 9-settings 41 634
    foreach ($i in 1..8) { Save-VioraWindow "9-settings-$i" 178 (182 + $i * 35) }
    Save-VioraWindow 2-library-return 41 154
    Save-VioraWindow 2d-server-add 879 99
} finally {
    if (!$p.HasExited) { Stop-Process -Id $p.Id -Force; $p.WaitForExit() }
}
