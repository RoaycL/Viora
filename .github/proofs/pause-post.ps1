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
        Add-Type -AssemblyName System.Drawing
        function VisibleRate([string]$label) {
            $b=Get-Control $playerUi $button '倍速'
            if(!$b -or $b.Current.ProcessId -ne $appPid -or $b.Current.IsOffscreen){throw 'Missing visible native rate button'}
            $r=$b.Current.BoundingRectangle;$l=[int][Math]::Ceiling($r.Left);$top=[int][Math]::Ceiling($r.Top);$w=[int][Math]::Floor($r.Right)-$l;$h=[int][Math]::Floor($r.Bottom)-$top
            if($w -lt 15 -or $w -gt 240 -or $h -lt 12 -or $h -gt 100){throw 'Unexpected rate bounds'}
            foreach($xy in @(@(($l+2),($top+2)),@(($l+$w-3),($top+2)),@(($l+2),($top+$h-3)),@(($l+$w-3),($top+$h-3)))){
                if(![WindowsReleaseDesktop]::OwnsLibraryPoint($player,$appPid,$xy[0],$xy[1])){throw 'Rate crop occluded'}
            }
            $bmp=[Drawing.Bitmap]::new($w,$h)
            try{
              $g=[Drawing.Graphics]::FromImage($bmp)
              try{$g.CopyFromScreen($l,$top,0,0,[Drawing.Size]::new($w,$h),[Drawing.CopyPixelOperation]::SourceCopy)}finally{$g.Dispose()}
              $bitmap=[Collections.Generic.List[string]]::new();$bright=0
              for($y=[int]($h*.18);$y -lt [int]($h*.82);$y++){
                $line=[Text.StringBuilder]::new()
                for($x=3;$x -lt $w-3;$x++){
                  $v=$bmp.GetPixel($x,$y); $white=($v.R -gt 180 -and $v.G -gt 180 -and $v.B -gt 180)
                  if($white){$null=$line.Append('#');$bright++}else{$null=$line.Append('.')}
                }
                $bitmap.Add($line.ToString())
              }
              if($bright -lt 8){throw 'No visible text ink in real rate crop'}
              $m=[IO.MemoryStream]::new()
              try{$bmp.Save($m,[Drawing.Imaging.ImageFormat]::Png);$png=[Convert]::ToBase64String($m.ToArray())}finally{$m.Dispose()}
              if($png.Length -gt 40000){throw 'Refuse unexpected crop size'}
              Write-Host "RATE_CROP_PNG role=$env:PAUSE_KIND label=$label w=$w h=$h png=$png"
              return ($bitmap -join '/') 
            }finally{$bmp.Dispose()}
        }
        $defaultInk=VisibleRate 'original'
        [WindowsReleaseDesktop]::OwnedOverlayKey($player,$appPid,0xdd)
        $null=Wait-For 'real engine accepted 1.25x via keyboard' 3000 { Get-Control $playerUi ([Windows.Automation.ControlType]::Text) '倍速 1.25x' }
        Start-Sleep -Milliseconds 510
        $speedInk=VisibleRate 'actual-after-faster'
        if($speedInk -ceq $defaultInk){throw 'Visible rate button did not change when the engine accepted 1.25x'}
        [WindowsReleaseDesktop]::OwnedOverlayKey($player,$appPid,0xdc)
        $null=Wait-For 'keyboard restored real playback rate' 3000 { Get-Control $playerUi ([Windows.Automation.ControlType]::Text) '倍速 1x' }
        Start-Sleep -Milliseconds 510
        $resetInk=VisibleRate 'actual-after-reset'
        if($resetInk -cne $defaultInk){throw 'Visible default rate content not exactly restored'}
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
