[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Prepare','Verify')][string]$Phase)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_REF -cne 'refs/heads/native/windows-local-timeline-skin-v2-proof' -or $env:GITHUB_JOB -cne 'runtime') {
    throw 'Owned hosted Windows fixture only.'
}
$checkout = @{stock='4cb20c8639308f6b0d4d50fdfb3d9535c2bad171'; skin='8668aa0e510066bed54e7c09d5b7c9f00726541b'; tools='951044748ffbd590720ce5198d74a5df7437820b'}
foreach ($lane in @('stock','skin','tools')) {
    $sha = (git -C $lane rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $sha -cne $checkout[$lane]) { throw "Wrong fact fixture checkout $lane." }
}
$work = Join-Path $env:RUNNER_TEMP 'viora-local-timeline-proof'
$u8 = [Text.UTF8Encoding]::new($false)
if ($Phase -ceq 'Prepare') {
    foreach ($lane in @('stock','skin')) {
        $dir = (Resolve-Path -LiteralPath "$lane/native/windows").Path
        $proof = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'WindowsTimelineProof.cs'), $u8)
        if ($lane -ceq 'skin') { $proof = "#define VIORA_TIMELINE_SKIN_PROOF`n" + $proof }
        [IO.File]::WriteAllText((Join-Path $dir 'App.LocalTimelineProof.cs'), $proof, $u8)
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'WindowsTimelineProofInput.cs') -Destination (Join-Path $dir 'App.LocalTimelineProofInput.cs')
        $old = Join-Path $dir 'App.xaml.cs'
        $source = [IO.File]::ReadAllText($old, $u8)
        $anchor = '        var arguments = System.Environment.GetCommandLineArgs();'
        if ([regex]::Matches($source,[regex]::Escape($anchor)).Count -ne 1) { throw 'Existing Debug launch guard drifted.' }
        $source = $source.Replace($anchor, @'
        if (System.Environment.GetEnvironmentVariable("VIORA_DEBUG_LOCAL_TIMELINE") == "1")
        {
            RunLocalTimelineProof();
            return;
        }
        var arguments = System.Environment.GetCommandLineArgs();
'@)
        [IO.File]::WriteAllText($old,$source,$u8)
    }
    return
}
if (Get-Process -Name Viora.Native.Windows -ErrorAction SilentlyContinue) { throw 'Not a fresh disposable player desktop.' }
Add-Type -Path @(
    (Resolve-Path 'tools/scripts/native/WindowsReleaseDesktop.cs').Path,
    (Resolve-Path 'tools/scripts/native/WindowsExactEmptyHome.cs').Path,
    (Join-Path $PSScriptRoot 'WindowsTimelinePixels.cs')
) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll')
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
function Wait-Proof($Process, [string]$Dir, [string]$Name, [int]$Seconds) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $path = Join-Path $Dir $Name
    while ($watch.Elapsed.TotalSeconds -lt $Seconds) {
        $failed = Join-Path $Dir 'failed'
        if (Test-Path -LiteralPath $failed) { throw ([IO.File]::ReadAllText($failed)) }
        if (Test-Path -LiteralPath $path -PathType Leaf) { return [IO.File]::ReadAllText($path).Trim() }
        $Process.Refresh()
        if ($Process.HasExited) { throw "Owned app exited $($Process.ExitCode) before $Name." }
        Start-Sleep -Milliseconds 70
    }
    throw "Owned app did not produce $Name."
}
function WhiteBand([Drawing.Bitmap]$Bitmap, [double]$X, [double]$Y) {
    $hits = 0
    foreach ($dy in (-12..12)) {
        $c = $Bitmap.GetPixel([int][Math]::Round($X), ([int][Math]::Round($Y) + $dy))
        if ($c.R -ge 225 -and $c.G -ge 225 -and $c.B -ge 225) { $hits++ }
    }
    return $hits
}
function Tint([Drawing.Bitmap]$Bitmap, [double]$X, [double]$Y) {
    $s = [int][Math]::Round($X); $y0 = [int][Math]::Round($Y)
    $center = $Bitmap.GetPixel($s,$y0)
    $up = $Bitmap.GetPixel($s,$y0-10); $down = $Bitmap.GetPixel($s,$y0+10)
    return [double]$center.R - ([double]$up.R + [double]$down.R)/2
}
$desktop = [WindowsExactEmptyHome+CaptureDesktop]::new()
$anchors = @{}
try {
    foreach ($lane in @('skin','stock')) {
        foreach ($width in @(960,1600)) {
            $height = if ($width -eq 960) { 540 } else { 900 }
            $label = "$lane-$width"
            $dir = (New-Item (Join-Path $work $label) -ItemType Directory).FullName
            [IO.File]::WriteAllText((Join-Path $dir 'owned-fixture'),'pinned local video')
            $env:VIORA_TIMELINE_LANE = $lane
            $env:VIORA_TIMELINE_VIEWPORT = "$width"
            $env:VIORA_DEBUG_LOCAL_TIMELINE = '1'
            $app = (Resolve-Path "$lane/native/windows/bin/x64/Debug/net10.0-windows10.0.26100.0/win-x64/Viora.Native.Windows.exe").Path
            $stdout = Join-Path $dir 'out.txt'; $stderr = Join-Path $dir 'err.txt'
            $proc = Start-Process -FilePath $app -WorkingDirectory (Split-Path $app) -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
            $exitProof = [WindowsTimelinePixels]::PinFixtureExit($proc.Id)
            try {
                if ((Wait-Proof $proc $dir 'ready' 12) -cne "$($proc.Id)") { throw 'Wrong ready PID.' }
                $matches = @([WindowsReleaseDesktop]::Windows() | Where-Object {
                    [WindowsReleaseDesktop]::Owns($_,$proc.Id) -and
                    [WindowsReleaseDesktop]::Title($_) -ceq 'Viora owned timeline aperture'
                })
                if ($matches.Count -ne 1) { throw "No unambiguous owned player $label." }
                $hwnd = $matches[0]
                [void][WindowsReleaseDesktop]::ShowWindow($hwnd,9)
                [void][WindowsReleaseDesktop]::SetForegroundWindow($hwnd)
                $waitFocus = [Diagnostics.Stopwatch]::StartNew()
                while ([WindowsReleaseDesktop]::GetForegroundWindow() -ne $hwnd -and $waitFocus.Elapsed.TotalSeconds -lt 4) { Start-Sleep -Milliseconds 60 }
                [WindowsExactEmptyHome]::Resize($hwnd,$proc.Id,$width,$height)
                Start-Sleep -Milliseconds 350
                if (-not [WindowsExactEmptyHome]::HasClientSize($hwnd,$proc.Id,$width,$height)) { throw "Wrong actual client size $label." }
                [IO.File]::WriteAllText((Join-Path $dir 'start'),'owned')
                $bands = @{}
                foreach ($pose in @('idle','hover','drag','released','leave','keyboard','external-uia')) {
                    $record = (Wait-Proof $proc $dir ($pose+'.state') 23) | ConvertFrom-Json
                    if ($record.pid -ne $proc.Id -or $record.left -lt 0 -or $record.w -lt 700 -or
                        ($record.left+$record.w) -gt $width -or $record.h -lt 20 -or $record.y -gt $height) {
                        throw "Unexpected native timeline aperture at $label/$pose."
                    }
                    if ($pose -ceq 'external-uia') {
                        if (-not [WindowsReleaseDesktop]::Owns($hwnd,$proc.Id) -or [WindowsReleaseDesktop]::GetForegroundWindow() -ne $hwnd) { throw 'Not the owned UIA app.' }
                        $root = [Windows.Automation.AutomationElement]::FromHandle($hwnd)
                        $condition = [Windows.Automation.PropertyCondition]::new(
                            [Windows.Automation.AutomationElement]::AutomationIdProperty, 'VioraLocalTimeline')
                        $found = $root.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)
                        if ($found.Count -ne 1 -or $found[0].Current.ProcessId -ne $proc.Id -or
                            $found[0].Current.ControlType -ne [Windows.Automation.ControlType]::Slider -or
                            $found[0].Current.Name -cne ([string][char]0x64ad+[char]0x653e+[char]0x8fdb+[char]0x5ea6)) {
                            throw 'The owned UIA tree did not retain the one real named Slider.'
                        }
                        $pattern = [Windows.Automation.RangeValuePattern]$found[0].GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
                        if ($pattern.Current.IsReadOnly -or $pattern.Current.Minimum -ne 0 -or
                            [Math]::Abs($pattern.Current.Maximum-$record.max) -gt 1 -or
                            [Math]::Abs($pattern.Current.Value-$record.value) -gt 3) { throw 'Actual UIA range metadata changed.' }
                        $pattern.SetValue([Math]::Round($record.max * .60))
                        Write-Host "$label actual external UIA RangeValue accepted."
                    }
                    else {
                        $roiX = [int][Math]::Floor($record.left) - 10
                        $roiY = [int][Math]::Round($record.y) - 18
                        $roiW = [int][Math]::Ceiling($record.left + $record.w) + 10 - $roiX
                        Write-Host "Capture exact owned timeline ROI $label/$pose at $roiX,$roiY $roiW x36 (client $width x $height) state=$($record.state) focus=$($record.focus)"
                        $deadline = [Diagnostics.Stopwatch]::StartNew()
                        $bmp = $null
                        do {
                            try { $bmp = [WindowsTimelinePixels]::Capture($hwnd,$proc.Id,$width,$height,$roiX,$roiY,$roiW) }
                            catch {
                                if ($deadline.ElapsedMilliseconds -ge 3500 -or
                                    [WindowsReleaseDesktop]::GetForegroundWindow() -ne $hwnd -or
                                    -not $_.Exception.Message.Contains('Another process intersects the timeline ROI')) { throw }
                                Start-Sleep -Milliseconds 220
                            }
                        } until ($null -ne $bmp)
                        try {
                            $bmp.Save((Join-Path $dir ($pose + '-timeline.png')), [Drawing.Imaging.ImageFormat]::Png)
                            $anchor = $record.left + $record.w * .28 - $roiX
                            $knob = $record.left + $record.w * $record.value / $record.max - $roiX
                            $axisY = $record.y - $roiY
                            $bands[$pose] = [ordered]@{
                                white = (WhiteBand $bmp $anchor $axisY)
                                thumb = (WhiteBand $bmp $knob $axisY)
                                tint = (Tint $bmp ($record.left+$record.w*.88-$roiX) $axisY)
                            }
                        } finally { $bmp.Dispose() }
                    }
                    if ($pose -ceq 'idle') { $anchors[$label] = @($record.left,$record.w,$record.y,$record.h) }
                    [IO.File]::WriteAllText((Join-Path $dir ($pose+'.done')),'ok')
                }
                $verdict = (Wait-Proof $proc $dir 'result' 23) | ConvertFrom-Json
                if ($verdict.pid -ne $proc.Id -or $verdict.width -ne $width -or $verdict.height -ne $height -or
                    $verdict.multiplier -ne 1 -or -not $verdict.livePointer -or -not $verdict.liveKeyboard -or
                    -not $verdict.liveRangeValue -or -not $verdict.ownerCancel -or -not $verdict.fullscreen -or -not $verdict.deactivation) {
                    throw "Unexpected $label actual-input verdict."
                }
                $bands | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $dir 'pixels.json')
                Write-Host "VIORA_OWNED_TIMELINE_PIXELS $label $($bands | ConvertTo-Json -Compress)"
                $exit = [WindowsTimelinePixels]::WaitFixtureExit($exitProof)
                Write-Host ('VIORA_OWNED_TIMELINE_EXIT {0} 0x{1:x8}' -f $label,$exit)
                if ($exit -ne 0) { throw "Owned ordinary close returned a nonzero exit for $label." }
                $out = Get-Content -LiteralPath $stdout
                if (@($out | Where-Object { $_ -ceq 'viora_owned_local_timeline=passed' }).Count -ne 1 -or
                    (Get-Item -LiteralPath $stderr).Length -ne 0) { throw "No clean hosted process marker $label." }
                if ($lane -ceq 'skin') {
                    if ($bands.idle.white -lt 2 -or $bands.leave.white -ne $bands.idle.white -or
                        $bands.hover.white -le $bands.idle.white -or $bands.drag.white -le $bands.idle.white -or
                        $bands.idle.thumb -gt $bands.idle.white+1 -or $bands.hover.thumb -lt $bands.hover.white+4 -or
                        $bands.drag.thumb -lt $bands.drag.white+4 -or $bands.released.thumb -lt $bands.released.white+4 -or
                        $bands.keyboard.thumb -lt $bands.idle.white+4 -or
                        $bands.idle.tint -lt 35 -or $bands.idle.tint -gt 65) { 
                        throw "Actual rendered rail or thumb states differ ${label}: $($bands | ConvertTo-Json -Compress)."
                    }
                }
                Write-Host "VIORA_OWNED_TIMELINE $label 96 DPI input+RangeValue+cancel+fullscreen pixels=$($bands | ConvertTo-Json -Compress)"
            } finally {
                [WindowsTimelinePixels]::ReleaseFixtureExit($exitProof)
                if (-not $proc.HasExited -and $proc.Path -ceq $app) { $proc.Kill() }
                Get-Content -LiteralPath (Join-Path $dir 'trace.txt') -ErrorAction SilentlyContinue
                Get-Content -LiteralPath $stderr -ErrorAction SilentlyContinue
            }
        }
    }
    foreach ($width in @(960,1600)) {
        $base = $anchors["stock-$width"]; $test = $anchors["skin-$width"]
        for ($i = 0; $i -lt 4; $i++) {
            if ([Math]::Abs($base[$i]-$test[$i]) -gt .1) { throw "The input aperture moved at ${width}: $base -> $test." }
        }
        Write-Host "VIORA_TIMELINE_APERTURE $width exact stock x,width,y,height=$($test -join ',')"
    }
} finally { $desktop.Dispose() }
