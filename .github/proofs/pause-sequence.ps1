        if($env:PAUSE_KIND -cnotin @('baseline','candidate','plain')){throw 'Unsupported role'}
        function Counter {
            if($env:PAUSE_KIND -ceq 'plain'){throw 'No counters in ordinary Release'}
            $m=[IO.MemoryMappedFiles.MemoryMappedFile]::OpenExisting("Local\VioraPauseOverlay-$appPid",[IO.MemoryMappedFiles.MemoryMappedFileRights]::Read)
            try{$v=$m.CreateViewAccessor(0,64,[IO.MemoryMappedFiles.MemoryMappedFileAccess]::Read)
                try {foreach($n in 0..5){$v.ReadInt64($n*8)}}finally{$v.Dispose()}
            }finally{$m.Dispose()}
        }
        function TimelineValue {
            $e=Get-Control $playerUi $t '播放进度' 'VioraLocalTimeline'
            if(!$e -or !$e.Current.IsEnabled -or $e.Current.IsOffscreen){throw 'No active local timeline'}
            $v=$e.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
            if($v.Current.Maximum -lt 13500 -or $v.Current.Maximum -gt 14500){throw 'Not the owned 14s synthetic fixture'}
            return [double]$v.Current.Value
        }
        & {
            $meter=($env:PAUSE_KIND -cne 'plain')
            $rootBounds=$playerUi.Current.BoundingRectangle
            $textC=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Text)
            $clocks=@($playerUi.FindAll([Windows.Automation.TreeScope]::Descendants,$textC)|Where-Object {
                $box=$_.Current.BoundingRectangle
                $_.Current.ProcessId -eq $appPid -and !$_.Current.IsOffscreen -and $_.Current.Name -cmatch '^\d\d:\d\d$' -and
                $box.Left -gt ($rootBounds.Left+$rootBounds.Width/2) -and $box.Top -lt ($rootBounds.Top+$rootBounds.Height/3)
            })
            if($clocks.Count -ne 1){throw 'ambiguous clock'}
            # Hold the already-selected synthetic fixture read-only, with no write/delete sharing, for this observation.
            $lock=[IO.File]::Open($sample,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
            try{
                if($lock.Length -ne 16029){throw 'fixture changed'}
                Start-Sleep -Milliseconds 1200
                $pos=TimelineValue; $startClock=$clocks[0].Current.Name;$startTime=[DateTime]::Now
                $wall=[Diagnostics.Stopwatch]::StartNew(); $a=@()
                if($meter){$a=@(Counter)}
                Write-Host "PAUSE_WINDOW_BEGIN role=$env:PAUSE_KIND width=$env:VIORA_PROOF_W pos=$pos clock=$startClock"
                Start-Sleep -Seconds 66
                $lag=[DateTime]::Now.Second
                if($lag -lt 7){Start-Sleep -Seconds (7-$lag)}
                $elapsed=$wall.Elapsed.TotalSeconds;$b=@();$d=@()
                if($meter){$b=@(Counter);$d=@(for($i=0;$i -lt 6;$i++){$b[$i]-$a[$i]})}
                Write-Host "PAUSE_RAW role=$env:PAUSE_KIND secs=$elapsed totalsBegin=$($a -join ',') totalsEnd=$($b -join ',') delta=$($d -join ',')"
                $endTime=[DateTime]::Now;$endClock=$clocks[0].Current.Name
                if($elapsed -lt 65 -or $elapsed -gt 95 -or ($meter -and ($a.Count -ne 6 -or $b.Count -ne 6 -or $d[4] -lt 8 -or $d[4] -gt 24 -or ($d|Where-Object {$_ -lt 0}))) -or
                    [Math]::Abs((TimelineValue)-$pos) -gt 25 -or $endClock -cne $endTime.ToString('HH:mm') -or
                    $startClock -ceq $endClock -or !(Get-Control $playerUi $button '播放' 'VioraLocalPlay') -or
                    ![WindowsReleaseDesktop]::Color($player,$appPid,'R')){throw "Paused observation invalid: $elapsed $startClock/$endClock wall=$endTime deltas=$d"}
                if($meter){Write-Host "PAUSED_ACTUAL role=$env:PAUSE_KIND client=$env:VIORA_PROOF_W seconds=$elapsed tick=$($d[0]) refresh=$($d[1]) events=$($d[2]) observerUi=$($d[3]) osd=$($d[4]) mediaUi=$($d[5]) before=$startClock after=$endClock"}
                else{Write-Host "PAUSED_ORDINARY role=plain elapsed=$elapsed before=$startClock after=$endClock frozenMs=$pos"}
                if($env:PAUSE_KIND -ceq 'baseline'){
                    if($d[0] -lt $elapsed*2.8 -or $d[0] -gt $elapsed*4.5 -or $d[1] -lt $d[0]){throw 'Configured rate not actually observed.'}
                } elseif($meter -and ($d[0] -ne 0 -or $d[1] -ne 0 -or $d[2] -gt 4 -or $d[3] -gt 4)){throw 'Paused callback savings not established.'}
            }finally{$lock.Dispose()}
        }

        [WindowsReleaseDesktop]::OwnedOverlayKey($player,$appPid,0x31)
        $null=Wait-For 'owned paused 10 percent before resume' 4500 {(Get-Control $playerUi $button '播放' 'VioraLocalPlay') -and (TimelineValue) -gt 600 -and (TimelineValue) -lt 2500}
        $b0=TimelineValue; $ct0=@()
        if($env:PAUSE_KIND -cne 'plain'){$ct0=@(Counter)}
        [WindowsReleaseDesktop]::OwnedOverlayKey($player,$appPid,0x4b)
        $null=Wait-For 'owned playing overlay after no-input window' 2500 { Get-Control $playerUi $button '暂停' 'VioraLocalPlay' }
        Start-Sleep -Milliseconds 1700
        $b1=TimelineValue; $ct1=@()
        if($env:PAUSE_KIND -cne 'plain'){$ct1=@(Counter)}
        if($b1-$b0 -lt 900 -or ($env:PAUSE_KIND -cne 'plain' -and $ct1[0]-$ct0[0] -lt 4)){throw "Playing control did not progress: $b0/$b1 $ct0/$ct1"}
        Write-Host "PLAY_CONTROL role=$env:PAUSE_KIND fromMs=$b0 toMs=$b1 startCounts=$($ct0 -join ',') endCounts=$($ct1 -join ',')"
        [WindowsReleaseDesktop]::OwnedOverlayKey($player,$appPid,0x4b)
        $null=Wait-For 're-paused after 1.7s playback comparison' 3000 {Get-Control $playerUi $button '播放' 'VioraLocalPlay'}
        [WindowsReleaseDesktop]::Key($player,$appPid,0x38);Wait-Color 'R' 4000
