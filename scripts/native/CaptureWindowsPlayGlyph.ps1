# Only imported after the stock synthetic Home picker and decoded frames were verified.
function Invoke-ExactPlayGlyphEvidence([IntPtr]$Window,[int]$ExpectedPid,[string]$Fixture){
    if($env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
       $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
       $env:GITHUB_REF -cne 'refs/heads/native/review-play-glyph-proof-489e3b0' -or
       $env:GITHUB_JOB -cne 'play-glyph-proof' -or $ExpectedPid -ne $appPid -or
       $env:VIORA_EXACT_PLAYER_RUNTIME_SHA -cne '489e3b044324cbc60bdd66f5f2d356bacf4e1f1a' -or
       [IO.Path]::GetFileName($Fixture) -cne 'Viora offline synthetic chapters.mp4' -or
       [WindowsReleaseDesktop]::GetForegroundWindow() -ne $Window -or -not [WindowsReleaseDesktop]::Owns($Window,$ExpectedPid)){
        throw 'Refusing nonfixture Play glyph evidence.'
    }
    $digest=(Get-FileHash -Algorithm SHA256 -LiteralPath $Fixture).Hash.ToLowerInvariant()
    if($digest -cne 'bcee013714d5084fc8bcf41a654e66e982d1c25259c563d651d8c7e8ce1c6c87'){throw 'Wrong owned clip.'}
    $out=Join-Path $env:RUNNER_TEMP 'viora-round-play-glyph'
    if(Test-Path -LiteralPath $out){throw 'Expected fresh evidence root.'}
    [void](New-Item -ItemType Directory -Path $out)
    $button=[Windows.Automation.ControlType]::Button
    $slider=[Windows.Automation.ControlType]::Slider
    $root=[Windows.Automation.AutomationElement]::FromHandle($Window)
    $pauseLabel=-join @([char]0x6682,[char]0x505c)
    $playLabel=-join @([char]0x64ad,[char]0x653e)
    function Play-Peer([string]$Label){
        $p=Get-Control $root $button $Label 'VioraLocalPlay'
        if($null -ne $p -and $p.Current.ProcessId -eq $ExpectedPid){return $p}
    }
    function Read-Position {
        $p=Get-Control $root $slider '' 'VioraLocalTimeline'
        if($null -eq $p -or $p.Current.ProcessId -ne $ExpectedPid){throw 'No owned timeline range.'}
        return [Math]::Round($p.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern).Current.Value)
    }
    function Owned-Hit($Peer,[Drawing.Rectangle]$Client,[double]$Size,[string]$Id){
        if(-not (Has-ExactFocus $Window $Peer $Id)){throw 'Real focus left the Play button.'}
        $r=$Peer.Current.BoundingRectangle
        if([Math]::Abs($r.Width-$Size) -gt 2 -or [Math]::Abs($r.Height-$Size) -gt 2){throw ('Unchanged hit box expected {0}, measured {1}x{2}.' -f $Size,$r.Width,$r.Height)}
        return [Drawing.Rectangle]::new([int][Math]::Round($r.Left-$Client.Left),[int][Math]::Round($r.Top-$Client.Top),
            [int][Math]::Round($r.Width),[int][Math]::Round($r.Height))
    }
    function Capture-Glyph([string]$Mode,[Drawing.Rectangle]$Hit,[int]$Width,[int]$Height,[bool]$Playing,[double]$Scale){
        $bitmap=[WindowsExactPlayerHeader]::Capture($Window,$ExpectedPid,$Width,$Height)
        try{
            $ink=[WindowsExactPlayerHeader]::MeasureCenteredGlyph($bitmap,$Hit,[int][Math]::Round(50*$Scale))
            $density=$ink.Pixels / ($ink.W*$ink.H)
            if($Playing){
                $wantW=if($Width -eq 1600){18}else{15}
                $wantH=if($Width -eq 1600){20}else{17}
                if($ink.MidSegments -ne 2 -or $ink.MinSegment -lt 3 -or $density -lt 0.40){
                    throw ('Playing icon did not rasterize two filled pause bars ({0}x{1}, ink={2}, segments={3}).' -f $ink.W,$ink.H,$ink.Pixels,$ink.MidSegments)
                }
            } else {
                $wantW=if($Width -eq 1600){15}else{12}
                $wantH=if($Width -eq 1600){18}else{14}
                if($ink.MidSegments -ne 1 -or $ink.LongestCenterRun -lt 0.70*$ink.W -or $density -lt 0.40 -or $density -gt 0.80){
                    throw ('Paused icon did not rasterize a filled play triangle ({0}x{1}, ink={2}, segments={3}).' -f $ink.W,$ink.H,$ink.Pixels,$ink.MidSegments)
                }
            }
            if([Math]::Abs($ink.W-$wantW) -gt 2 -or [Math]::Abs($ink.H-$wantH) -gt 2){
                throw ('Optical {0} at {1}: expected about {2}x{3}, measured {4}x{5}.' -f $Mode,$Width,$wantW,$wantH,$ink.W,$ink.H)
            }
            $name='{0}-{1}x{2}.png' -f $Mode,$Width,$Height
            $path=Join-Path $out $name
            $bitmap.Save($path,[Drawing.Imaging.ImageFormat]::Png)
            return [ordered]@{w=$ink.W;h=$ink.H;ink=$ink.Pixels;mid_segments=$ink.MidSegments;
                center_run=$ink.LongestCenterRun;png=$name;sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()}
        } finally {$bitmap.Dispose()}
    }

    $initial=Wait-For 'live original player Pause button' 3500 {Play-Peer $pauseLabel}
    Activate-Button 'pause the owned source via its exact Play button' $Window $initial
    $null=Wait-For 'original playback paused' 3500 {Play-Peer $playLabel}
    $desktop=[WindowsExactPlayerHeader+CaptureDesktop]::new()
    $proof=@()
    try{
        [void][WindowsReleaseDesktop]::ShowWindow($Window,9)
        [void][WindowsReleaseDesktop]::SetForegroundWindow($Window)
        $null=Wait-For 'owned foreground fixture after hosted display mode setup' 4000 {
            [WindowsReleaseDesktop]::GetForegroundWindow() -eq $Window
        }
        foreach($v in @(@{w=1600;h=900},@{w=960;h=540})){
            $w=$v.w;$h=$v.h;$exact=$false
            for($i=0;$i -lt 3;$i++){
                [WindowsExactPlayerHeader]::Resize($Window,$ExpectedPid,$w,$h)
                Start-Sleep -Milliseconds 300
                if([WindowsExactPlayerHeader]::HasClientSize($Window,$ExpectedPid,$w,$h)){$exact=$true;break}
            }
            if(-not $exact){throw 'The clip did not reach the exact full-client viewport.'}
            $client=[WindowsExactPlayerHeader]::ClientOnScreen($Window,$ExpectedPid,$w,$h)
            $root=[Windows.Automation.AutomationElement]::FromHandle($Window)
            $paused=Wait-For 'paused native Play peer' 3500 {Play-Peer $playLabel}
            Focus-Control 'same Play hit target before Space' $Window $paused
            $id=$paused.GetRuntimeId() -join ','
            $scale=[Math]::Max(0.6,$w/2240.0)
            $hit=Owned-Hit $paused $client (76*$scale) $id
            $at=Read-Position
            $playInk=Capture-Glyph 'paused-play' $hit $w $h $false $scale
            if([Math]::Abs((Read-Position)-$at) -gt 100){throw 'Capture not paused.'}

            [WindowsReleaseDesktop]::ActivateFocusedButton($Window,$ExpectedPid,[IntPtr]::Zero)
            $playing=Wait-For 'Space switches real peer to Pause' 3500 {Play-Peer $pauseLabel}
            if((Owned-Hit $playing $client (76*$scale) $id) -ne $hit){throw 'Space changed hit bounds or focus.'}
            $null=Wait-For 'Space actually advances the owned timeline' 3500 { (Read-Position) -ge ($at+120) }
            $pauseInk=Capture-Glyph 'playing-pause' $hit $w $h $true $scale
            if(-not (Has-ExactFocus $Window $playing $id)){throw 'Focus changed during playing capture.'}
            [WindowsReleaseDesktop]::Key($Window,$ExpectedPid,0x4b)
            $stopped=Wait-For 'K returns real peer to Play' 3500 {Play-Peer $playLabel}
            if((Owned-Hit $stopped $client (76*$scale) $id) -ne $hit){throw 'K changed hit bounds or focus.'}
            $settled=Read-Position
            Start-Sleep -Milliseconds 350
            if($settled -le $at -or [Math]::Abs((Read-Position)-$settled) -gt 100){throw 'K did not pause actual playback.'}
            $proof += [ordered]@{width=$w;height=$h;dpi=96;runtime_sha=$env:VIORA_EXACT_PLAYER_RUNTIME_SHA;
                fixture_sha256=$digest;paused_play=$playInk;playing_pause=$pauseInk;hit=@{x=$hit.X;y=$hit.Y;w=$hit.Width;h=$hit.Height};
                space_resumed_ms=$settled-$at;k_paused=$true;retained_focus=$true}
            Write-Host ('VIORA_ROUND_PLAY_GLYPH: {0}x{1} Play={2}x{3} filled; Pause={4}x{5} two filled bars; hit={6}x{7}; Space+K focus and timing verified' -f
                $w,$h,$playInk.w,$playInk.h,$pauseInk.w,$pauseInk.h,$hit.Width,$hit.Height)
        }
        if($proof.Count -ne 2){throw 'Both exact sizes must pass.'}
        ConvertTo-Json -InputObject $proof -Depth 8 | Set-Content -LiteralPath (Join-Path $out 'play-glyph.json') -Encoding ASCII
    } finally {$desktop.Dispose()}
    Write-Output 'viora_round_play_glyph_overlay=passed'
}
