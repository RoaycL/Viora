        # Keys target the real player; wheel setup above leaves the real media at gain=50/paused.
        $play=Get-Control $playerUi $button '播放' 'VioraLocalPlay'
        if(!$play){throw 'Local overlay not restored'}
        [WindowsReleaseDesktop]::OwnedOverlayKey($player,$appPid,0x4d)
        $null=Wait-For 'M observes media mute while paused' 3000 { Get-Control $playerUi $button '取消静音' }
        [WindowsReleaseDesktop]::OwnedOverlayKey($player,$appPid,0x4d)
        $null=Wait-For 'M restores media volume' 3000 { Get-Control $playerUi $button '静音' }
        Focus-Control 'play button for arrow volume' $player $play
        [WindowsReleaseDesktop]::OwnedOverlayKey($player,$appPid,0x26); ExpectLevel 55 'paused_arrow_volume'
        [WindowsReleaseDesktop]::OwnedOverlayKey($player,$appPid,0x28); ExpectLevel 50 'paused_arrow_restore'
        $pidC=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$appPid)
        $videoControls=@($playerUi.FindAll([Windows.Automation.TreeScope]::Descendants,$pidC)|Where-Object {$_.Current.Name -ceq '本地视频' -and !$_.Current.IsOffscreen -and $_.Current.IsKeyboardFocusable})
        if($videoControls.Count -ne 1){throw 'Cannot prove one keyboard-focusable local video'}
        Focus-Control 'real local video for rate key' $player $videoControls[0]
        [WindowsReleaseDesktop]::OwnedOverlayKey($player,$appPid,0xdd)
        $null=Wait-For 'real engine accepted 1.25x via keyboard' 3000 { Get-Control $playerUi ([Windows.Automation.ControlType]::Text) '倍速 1.25x' }
        [WindowsReleaseDesktop]::OwnedOverlayKey($player,$appPid,0xdc)
        $null=Wait-For 'keyboard restored real playback rate' 3000 { Get-Control $playerUi ([Windows.Automation.ControlType]::Text) '倍速 1x' }
        $timeline=Get-Control $playerUi $t '播放进度' 'VioraLocalTimeline';$box=$timeline.Current.BoundingRectangle
        $x=[int]($box.Left+$box.Width*.78);$endx=[int]($box.Left+$box.Width*.23);$y=[int]($box.Top+$box.Height*.5)
        if(!$box.Contains([Windows.Point]::new($x,$y)) -or !$box.Contains([Windows.Point]::new($endx,$y))){throw 'native timeline bounds changed'}
        [WindowsReleaseDesktop]::DragLocalTimeline($player,$appPid,$x,$y,$endx)
        $null=Wait-For 'pointer seek published real timeline' 4000 { $n=TimelineValue;$n -ge 1400 -and $n -lt 5000 }
        $null=Wait-For 'paused after pointer seek' 2000 { Get-Control $playerUi $button '播放' 'VioraLocalPlay' }
        $p=TimelineValue;Start-Sleep -Milliseconds 650;if([Math]::Abs((TimelineValue)-$p) -gt 25){throw 'Position moved while paused'}
        $a=if($env:PAUSE_KIND -ne 'plain'){@(Counter)}else{@()}
        [WindowsReleaseDesktop]::OwnedOverlayKey($player,$appPid,0x4b)
        $null=Wait-For 'real playback resumes' 2500 { Get-Control $playerUi $button '暂停' 'VioraLocalPlay' }
        Start-Sleep -Milliseconds 1800
        $v=TimelineValue;$n=if($env:PAUSE_KIND -ne 'plain'){@(Counter)}else{@()}
        if($v-$p -lt 950){throw 'Playback resumed but the timeline did not.'}
        if($env:PAUSE_KIND -ne 'plain' -and $n[0]-$a[0] -lt 4){throw 'Playback did not rearm the live bottom timer.'}
        Write-Host "PLAYING_ACTUAL role=$env:PAUSE_KIND start=$p end=$v"
        [WindowsReleaseDesktop]::OwnedOverlayKey($player,$appPid,0x4b)
        $null=Wait-For 'real playback repaused' 2500 { Get-Control $playerUi $button '播放' 'VioraLocalPlay' }
        Write-Output 'viora_pause_gate=passed'
