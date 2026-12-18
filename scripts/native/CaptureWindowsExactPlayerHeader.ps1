# Evidence-only helper for the isolated Windows hosted player fixture.
function Invoke-ExactPlayerHeaderEvidence([IntPtr]$Window, [int]$ExpectedPid, [string]$Fixture) {
    if ($env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
        $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
        $env:GITHUB_REF -cne 'refs/heads/native/review-player-osd-render-d4e8914' -or
        $env:GITHUB_JOB -cne 'exact-player-header' -or $ExpectedPid -ne $appPid -or
        $env:VIORA_EXACT_PLAYER_RUNTIME_SHA -cne 'd4e89143745a065216f3572b7ca0a76c197c137d' -or
        [IO.Path]::GetFileName($Fixture) -cne 'Viora offline synthetic chapters.mp4' -or
        [WindowsReleaseDesktop]::GetForegroundWindow() -ne $Window -or -not [WindowsReleaseDesktop]::Owns($Window, $ExpectedPid)) {
        throw 'Expected the exact disposable hosted foreground fixture, not a user machine.'
    }
    $sha = (Get-FileHash -Algorithm SHA256 -LiteralPath $Fixture).Hash.ToLowerInvariant()
    if ($sha -cne 'bcee013714d5084fc8bcf41a654e66e982d1c25259c563d651d8c7e8ce1c6c87') { throw 'Fixture digest changed.' }
    $out = Join-Path $env:RUNNER_TEMP 'viora-exact-player-header'
    if (Test-Path -LiteralPath $out) { throw 'Expected fresh evidence directory.' }
    [void](New-Item -Path $out -ItemType Directory)
    $button = [Windows.Automation.ControlType]::Button
    $text = [Windows.Automation.ControlType]::Text
    $slider = [Windows.Automation.ControlType]::Slider
    $root = [Windows.Automation.AutomationElement]::FromHandle($Window)
    $pauseLabel = -join @([char]0x6682, [char]0x505c)
    $playLabel = -join @([char]0x64ad, [char]0x653e)
    $pause = Wait-For 'routed clip pause button' 3000 { Get-Control $root $button $pauseLabel 'VioraLocalPlay' }
    if ($pause.Current.ProcessId -ne $ExpectedPid) { throw 'Pause target is not owned; no input sent.' }
    Activate-Button 'pause owned color fixture before capture' $Window $pause
    $null = Wait-For 'exact clip paused' 3000 { Get-Control $root $button $playLabel 'VioraLocalPlay' }
    function Read-Position {
        $timeline = Get-Control $root $slider '' 'VioraLocalTimeline'
        if ($null -eq $timeline -or $timeline.Current.ProcessId -ne $ExpectedPid) { throw 'No owned video timeline.' }
        $range = $timeline.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
        return [Math]::Round($range.Current.Value)
    }
    function Read-Chapter {
        foreach ($candidate in @('B','G','R')) {
            if ([WindowsReleaseDesktop]::Color($Window, $ExpectedPid, [char]$candidate)) { return $candidate }
        }
    }
    function Measure-Element($control, [Drawing.Rectangle]$client, [string]$label) {
        if ($null -eq $control -or $control.Current.ProcessId -ne $ExpectedPid -or
            $control.Current.IsOffscreen -or -not $control.Current.IsEnabled) { throw "Missing visible owned peer: $label." }
        $r = $control.Current.BoundingRectangle
        if ($r.IsEmpty -or $r.Width -lt 2 -or $r.Height -lt 2 -or $r.Left -lt $client.Left -or
            $r.Top -lt $client.Top -or $r.Right -gt $client.Right -or $r.Bottom -gt $client.Bottom) {
            throw "Invalid automation rectangle: $label."
        }
        return [ordered]@{left=[Math]::Round($r.Left-$client.Left,3); top=[Math]::Round($r.Top-$client.Top,3);
            width=[Math]::Round($r.Width,3); height=[Math]::Round($r.Height,3)}
    }
    function Compare-Dip([string]$label, [double]$observed, [double]$expected) {
        if ([Math]::Abs($observed - $expected) -gt 2) {
            throw ('{0}: observed {1:F3} DIP, expected {2:F3} +/- 2.' -f $label, $observed, $expected)
        }
    }
    $desktop = [WindowsExactPlayerHeader+CaptureDesktop]::new()
    $evidence = @()
    try {
        [void][WindowsReleaseDesktop]::ShowWindow($Window, 9)
        [void][WindowsReleaseDesktop]::SetForegroundWindow($Window)
        $null = Wait-For 'owned foreground player after hosted work-area setup' 4000 {
            [WindowsReleaseDesktop]::GetForegroundWindow() -eq $Window
        }
        $initialPosition = Read-Position
        $chapter = Wait-For 'stable paused fixture color' 4000 { Read-Chapter }
        foreach ($size in @(@{width=1600;height=900}, @{width=960;height=540})) {
            $width = $size.width; $height = $size.height; $exact = $false
            for ($i = 0; $i -lt 3; $i++) {
                [WindowsExactPlayerHeader]::Resize($Window, $ExpectedPid, $width, $height)
                Start-Sleep -Milliseconds 350
                if ([WindowsExactPlayerHeader]::HasClientSize($Window, $ExpectedPid, $width, $height)) { $exact = $true; break }
            }
            if (-not $exact) { throw ('Player would not accept the exact {0}x{1} client.' -f $width, $height) }
            $client = [WindowsExactPlayerHeader]::ClientOnScreen($Window, $ExpectedPid, $width, $height)
            $root = [Windows.Automation.AutomationElement]::FromHandle($Window)
            $metrics = [ordered]@{}
            foreach ($target in @(
                @{key='close'; id='VioraCloseVideo'; name=''},
                @{key='fullscreen'; id='VioraLocalFullscreen'; name=''},
                @{key='audio'; id='VioraLocalAudio'; name=''},
                @{key='subtitle'; id='VioraLocalCaptions'; name=''},
                @{key='more'; id=''; name=(-join @([char]0x66f4,[char]0x591a,[char]0x64ad,[char]0x653e,[char]0x9009,[char]0x9879))},
                @{key='open'; id=''; name=(-join @([char]0x6253,[char]0x5f00,[char]0x89c6,[char]0x9891))}
            )) {
                $metrics[$target.key] = Measure-Element (Get-Control $root $button $target.name $target.id) $client $target.key
            }
            $metrics['title'] = Measure-Element (Get-Control $root $text 'Viora offline synthetic chapters') $client 'title'
            $condition = [Windows.Automation.PropertyCondition]::new(
                [Windows.Automation.AutomationElement]::ControlTypeProperty, $text)
            $clocks = @($root.FindAll([Windows.Automation.TreeScope]::Descendants, $condition) | Where-Object {
                $_.Current.ProcessId -eq $ExpectedPid -and -not $_.Current.IsOffscreen -and
                $_.Current.Name -cmatch '^(?:[01][0-9]|2[0-3]):[0-5][0-9]$' -and
                $_.Current.BoundingRectangle.Top -lt ($client.Top + 150) -and
                $_.Current.BoundingRectangle.Left -gt ($client.Left + $width * 0.5)
            })
            if ($clocks.Count -ne 1) { throw 'Expected one visible top-row clock.' }
            $metrics['clock'] = Measure-Element $clocks[0] $client 'clock'
            $scale = [Math]::Max(0.6, $width / 2240.0)
            Compare-Dip 'close x' $metrics.close.left (100 * $scale)
            Compare-Dip 'title x' $metrics.title.left (184 * $scale)
            foreach ($key in @('close','fullscreen','audio','subtitle','more')) {
                Compare-Dip "$key hit width" $metrics[$key].width (64 * $scale)
                Compare-Dip "$key hit height" $metrics[$key].height (64 * $scale)
                Compare-Dip "$key alignment" $metrics[$key].top $metrics.close.top
            }
            $prior = 'fullscreen'
            foreach ($key in @('audio','subtitle','more')) {
                Compare-Dip "$prior to $key pitch" ($metrics[$key].left - $metrics[$prior].left) (72 * $scale)
                $prior = $key
            }
            $clockGap = $metrics.clock.left - $metrics.more.left - $metrics.more.width
            Compare-Dip 'More to clock gap' $clockGap (24 * $scale)
            if ($null -eq (Get-Control $root $button $playLabel 'VioraLocalPlay') -or
                [Math]::Abs((Read-Position) - $initialPosition) -gt 100 -or (Read-Chapter) -cne $chapter) {
                throw 'Owned fixture did not remain paused in the same chapter.'
            }
            $name = 'winui-player-header-{0}x{1}.png' -f $width, $height
            $path = Join-Path $out $name
            $bitmap = [WindowsExactPlayerHeader]::Capture($Window, $ExpectedPid, $width, $height)
            $ink = [ordered]@{}
            try {
                foreach ($key in @('close','fullscreen','audio','subtitle','more')) {
                    $r = $metrics[$key]
                    $ink[$key] = [WindowsExactPlayerHeader]::WhiteInk($bitmap, [int][Math]::Ceiling($r.left),
                        [int][Math]::Ceiling($r.top), [int][Math]::Floor($r.width - 2), [int][Math]::Floor($r.height - 2))
                    if ($ink[$key] -lt 4) { throw "No rendered glyph pixels inside owned $key bounds." }
                }
                $bitmap.Save($path, [Drawing.Imaging.ImageFormat]::Png)
            } finally { $bitmap.Dispose() }
            if ((Read-Chapter) -cne $chapter -or [Math]::Abs((Read-Position) - $initialPosition) -gt 100) {
                throw 'Paused owned fixture changed across the capture.'
            }
            $evidence += [ordered]@{
                runtime_sha=$env:VIORA_EXACT_PLAYER_RUNTIME_SHA; fixture_sha256=$sha; chapter=$chapter;
                position_ms=$initialPosition; width=$width; height=$height; dpi=96; full_client=$true;
                panel='closed'; button_ink_pixels=$ink; screen_relative_dip=$metrics;
                png=$name; png_sha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant()
            }
            Write-Host ('VIORA_EXACT_PLAYER_HEADER: {0}x{1}, 96 DPI, {2}, pause {3} ms, close_x={4}, title_x={5}, clock_gap={6}' -f
                $width, $height, $chapter, $initialPosition, $metrics.close.left, $metrics.title.left, $clockGap)
        }
        if ($evidence.Count -ne 2 -or $evidence[0].png_sha256 -ceq $evidence[1].png_sha256) {
            throw 'Expected two distinct exact-size native player screenshots.'
        }
        ConvertTo-Json -InputObject $evidence -Depth 8 |
            Set-Content -LiteralPath (Join-Path $out 'player-header-render.json') -Encoding ASCII
    } finally { $desktop.Dispose() }
    Write-Output 'viora_exact_winui_player_header=passed'
}
