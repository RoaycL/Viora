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
        if($env:PAUSE_KIND -cne 'plain'){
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
                $wall=[Diagnostics.Stopwatch]::StartNew(); $a=@(Counter)
                Start-Sleep -Seconds 66
                $lag=[DateTime]::Now.Second
                if($lag -lt 7){Start-Sleep -Seconds (7-$lag)}
                $b=@(Counter);$elapsed=$wall.Elapsed.TotalSeconds
                $d=@(for($i=0;$i -lt 6;$i++){$b[$i]-$a[$i]})
                $endTime=[DateTime]::Now;$endClock=$clocks[0].Current.Name
                if($elapsed -lt 65 -or $elapsed -gt 95 -or $a.Count -ne 6 -or $b.Count -ne 6 -or
                    $d[4] -lt 8 -or $d[4] -gt 24 -or ($d|Where-Object {$_ -lt 0}) -or
                    [Math]::Abs((TimelineValue)-$pos) -gt 25 -or $endClock -cne $endTime.ToString('HH:mm') -or
                    $startClock -ceq $endClock -or !(Get-Control $playerUi $button '播放' 'VioraLocalPlay') -or
                    ![WindowsReleaseDesktop]::Color($player,$appPid,'R')){throw "Paused observation invalid: $elapsed $startClock/$endClock wall=$endTime deltas=$d"}
                Write-Host "PAUSED_ACTUAL role=$env:PAUSE_KIND client=$env:VIORA_PROOF_W seconds=$elapsed tick=$($d[0]) refresh=$($d[1]) events=$($d[2]) observerUi=$($d[3]) osd=$($d[4]) mediaUi=$($d[5]) before=$startClock after=$endClock"
                if($env:PAUSE_KIND -ceq 'baseline'){
                    if($d[0] -lt $elapsed*2.8 -or $d[0] -gt $elapsed*4.5 -or $d[1] -lt $d[0]){throw 'Configured rate not actually observed.'}
                } elseif($d[0] -ne 0 -or $d[1] -ne 0 -or $d[2] -gt 4 -or $d[3] -gt 4){throw 'Paused callback savings not established.'}
            }finally{$lock.Dispose()}
        }
