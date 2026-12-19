[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{64}\z')][string]$ExpectedStageTree)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_JOB -cne 'owned-ordinary-more' -or $env:GITHUB_REF -cne 'refs/heads/native/review-more-audio-leaf-0ed671') {
    throw 'Proof is limited to the exact isolated hosted Windows runner.'
}
$checkout=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'ordinary-candidate')).Path
if ((git -C $checkout rev-parse HEAD).Trim() -cne 'c04ef72c37e408698f00c81f63143b4b3e0f7f59' -or @(git -C $checkout diff --name-only).Count -ne 0) {
    throw 'The exact ordinary product checkout changed.'
}
$native=Join-Path $checkout 'scripts\native'
$strict=Join-Path $native 'VerifyWindowsReleaseUi.ps1'
$desktop=Join-Path $native 'WindowsReleaseDesktop.cs'
$target=Join-Path $native 'VerifyOwnedOrdinaryMoreProof.ps1'
$targetDesktop=Join-Path $native 'WindowsOwnedOrdinaryMoreDesktop.cs'
$viewport=Join-Path $native 'WindowsOwnedOrdinaryMoreViewport.cs'
$originalStrict=(Get-FileHash -Algorithm SHA256 -LiteralPath $strict).Hash
$originalDesktop=(Get-FileHash -Algorithm SHA256 -LiteralPath $desktop).Hash
foreach ($path in @($target,$targetDesktop,$viewport)) {
    if(Test-Path -LiteralPath $path){throw 'Refusing a preexisting proof script.'}
}
function Replace-Once([string]$text,[string]$from,[string]$to) {
    if([Regex]::Matches($text,[Regex]::Escape($from)).Count -ne 1) { throw "Unexpected scratch anchor: $from" }
    return $text.Replace($from,$to)
}
$src=[IO.File]::ReadAllText($strict).Replace("`r`n","`n")
$cs=[IO.File]::ReadAllText($desktop).Replace("`r`n","`n")
$chapterStart=$src.IndexOf('        $null = [WindowsReleaseDesktop]::ShowWindow($player, 3)', $src.IndexOf("Expected the separate native player from Library."),[StringComparison]::Ordinal)
$chapterEnd=$src.IndexOf("        "+'$close = Wait-For '+ "'Close Video control enabled'", $chapterStart,[StringComparison]::Ordinal)
if($chapterStart -lt 0 -or $chapterEnd -le $chapterStart){throw 'Expected the standard Library clip-check block.'}
$proofBody=@'

        function Find-StockPeer([string]$Name, [string]$TypePrefix='MenuItem') {
            $condition=[Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$Name),
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsOffscreenProperty,$false),
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$appPid)
            ))
            $nodes=@($playerUi.FindAll([Windows.Automation.TreeScope]::Descendants,$condition) | Where-Object {
                $_.Current.ControlType.ProgrammaticName -ceq "ControlType.$TypePrefix"
            })
            if($nodes.Count -eq 0 -and [WindowsReleaseDesktop]::OwnsLibraryKeyboard($player,$appPid)){
                # A stock WinUI flyout can project as a separate subtree within this owner's input.
                $active=[Windows.Automation.AutomationElement]::FocusedElement
                if($null -ne $active -and $active.Current.ProcessId -eq $appPid -and
                   $active.Current.ControlType -eq [Windows.Automation.ControlType]::MenuItem){
                    $walk=[Windows.Automation.TreeWalker]::RawViewWalker
                    $depth=0
                    for($p=$walk.GetParent($active); $null -ne $p -and $p.Current.ProcessId -eq $appPid; $p=$walk.GetParent($p)){
                        if(++$depth -gt 10){break}
                        if($p.Current.ControlType -ne [Windows.Automation.ControlType]::Menu){continue}
                        $nodes=@($p.FindAll([Windows.Automation.TreeScope]::Descendants,$condition) | Where-Object {
                            $_.Current.ControlType.ProgrammaticName -ceq "ControlType.$TypePrefix"
                        })
                        if($nodes.Count -gt 0){break}
                    }
                }
            }
            if ($nodes.Count -gt 1){throw "Ambiguous owned stock peer: $Name."}
            if ($nodes.Count -eq 1){return $nodes[0]}
        }
        function Same-MoreFocus($Control) {
            $focus=[Windows.Automation.AutomationElement]::FocusedElement
            return $null -ne $focus -and $focus.Current.ProcessId -eq $appPid -and $Control.Current.HasKeyboardFocus -and
                ($focus.GetRuntimeId() -join ',') -ceq ($Control.GetRuntimeId() -join ',') -and
                [WindowsReleaseDesktop]::OwnsLibraryKeyboard($player,$appPid)
        }
        function More-Key([string]$key) {
            [WindowsReleaseDesktop]::PinnedMoreProofKey($player,$appPid,$key)
        }
        function Select-MoreRow($Control) {
            if($null -eq $Control -or $Control.Current.ProcessId -ne $appPid -or -not $Control.Current.IsEnabled){
                throw 'The exact enabled owned menu item was not identified; no key sent.'
            }
            for($j=0;$j -lt 9;$j++){
                if(Same-MoreFocus $Control){return}
                $active=[Windows.Automation.AutomationElement]::FocusedElement
                if($null -eq $active -or $active.Current.ProcessId -ne $appPid -or
                   $active.Current.ControlType -ne [Windows.Automation.ControlType]::MenuItem){
                    throw 'Stock flyout does not own the actual focused menu navigation; no Down sent.'
                }
                More-Key Down
                Start-Sleep -Milliseconds 100
            }
            throw 'Actual Down-key traversal could not reach the exact menu item.'
        }
        function More-Header($target) {
            $null=Wait-For 'exact stock More menu root ready' 3000 {
                $open=Find-StockPeer '音轨'
                if($null -ne $open){$open}
            }
            $targetPeer=Find-StockPeer $target
            Select-MoreRow $targetPeer
        }
        function Stock-More([bool]$viaPointer) {
            if($viaPointer){
                $rect=$more.Current.BoundingRectangle
                if ($more.Current.ProcessId -ne $appPid -or $more.Current.AutomationId -cne 'VioraLocalMore' -or
                    -not $more.Current.IsEnabled -or $more.Current.IsOffscreen -or
                    $rect.IsEmpty -or $rect.Width -lt 8 -or $rect.Height -lt 8) {
                    throw 'No exact visible owned More Button rectangle.'
                }
                $hint=[Windows.Point]::new(0,0)
                $provider=$more.TryGetClickablePoint([ref]$hint)
                if ($provider -and $rect.Contains($hint)) {
                    $x=[int][Math]::Floor($hint.X)
                    $y=[int][Math]::Floor($hint.Y)
                } else {
                    $provider=$false
                    $x=[int][Math]::Floor(($rect.Right+$rect.Left)/2)
                    $y=[int][Math]::Floor(($rect.Bottom+$rect.Top)/2)
                }
                if (($x -lt $desktopClient.Left) -or ($x -ge $desktopClient.Right) -or
                    ($y -lt $desktopClient.Top) -or ($y -ge $desktopClient.Bottom) -or
                    -not [WindowsReleaseDesktop]::OwnsLibraryPoint($player,$appPid,$x,$y)) {
                    throw 'The represented click point does not belong to the exact owned visible player.'
                }
                $point=[Windows.Automation.AutomationElement]::FromPoint([Windows.Point]::new($x,$y))
                $id=$more.GetRuntimeId() -join ','
                $projection='none'
                if ($null -ne $point -and $point.Current.ProcessId -eq $appPid) {
                    $projection=$point.Current.ControlType.ProgrammaticName
                    $pointId=$point.GetRuntimeId() -join ','
                    if($pointId -ceq $id -or (Is-UiaDescendant $point $id) -or
                       ($point.Current.AutomationId -ceq 'VioraLocalMore' -and $point.Current.Name -ceq '更多播放选项')){$projection='exact-more'}
                    elseif($point.Current.ControlType -in @([Windows.Automation.ControlType]::Button,
                            [Windows.Automation.ControlType]::MenuItem,[Windows.Automation.ControlType]::Edit,
                            [Windows.Automation.ControlType]::Slider,[Windows.Automation.ControlType]::Hyperlink)) {
                        throw "Exact More click coordinates resolve to a different interactive peer ($projection); no click sent."
                    }
                }
                Write-Host "VIORA_STOCK_MORE_POINTER_TARGET: size=$width point-x=$x point-y=$y exact-owned-hwnd=$player provider-clickable=$provider hit-projection=$projection"
                [WindowsReleaseDesktop]::PointAtLibraryRow($player,$appPid,$x,$y)
                [WindowsReleaseDesktop]::ClickLibraryRow($player,$appPid,$x,$y)
            } else {
                $capAnchor=Get-Control $playerUi $button '字幕' 'VioraLocalCaptions'
                if($null -eq $capAnchor){throw 'The real predecessor to the More keyboard anchor is not visible.'}
                Focus-Control 'existing Captions button before real Tab to More' $player $capAnchor
                More-Key Tab
                $null=Wait-For 'native Tab moved to the actual More button' 3000 { Same-MoreFocus $more }
                More-Key Enter
            }
            $null=Wait-For 'actual More opens and contains source track choices' 3000 {
                $p=Find-StockPeer '音轨'
                $null -ne $p -and $p.Current.IsEnabled
            }
            $route=if($viaPointer){'pointer'}else{'Tab/Enter'}
            Write-Host "VIORA_STOCK_MORE_OPEN: size=$width route=$route native-audio-root=true"
        }
        function Dismiss-More {
            More-Key Esc
            $null=Wait-For 'ordinary Escape closed More and restored keyboard focus without closing playback' 3500 {
                $null -eq (Find-StockPeer '音轨') -and (Same-MoreFocus $more) -and
                (Get-ExactWindow 'Viora · 本地播放预览') -eq $player
            }
        }
        function Enter-Named-MoreCommand([string]$Label){
            More-Header $Label
            More-Key Enter
            $null=Wait-For 'actual menu command closes and returns focus to More' 3500 {
                $null -eq (Find-StockPeer '音轨') -and (Same-MoreFocus $more)
            }
        }
        function More-Timeline {
            $slide=Get-Control $playerUi ([Windows.Automation.ControlType]::Slider) '播放进度' 'VioraLocalTimeline'
            if($null -eq $slide -or $slide.Current.ProcessId -ne $appPid){return}
            return $slide.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
        }
        function Audio-TrackOn($Peer) {
            if($null -eq $Peer -or $Peer.Current.ProcessId -ne $appPid -or $Peer.Current.IsOffscreen){
                throw 'Track Toggle state requested without a visible owned row.'
            }
            $toggle=$Peer.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
            return $toggle.Current.ToggleState -eq [Windows.Automation.ToggleState]::On
        }
        function Stock-PlayButton([string]$Name){
            $b=Get-Control $playerUi $button $Name 'VioraLocalPlay'
            if($null -ne $b -and $b.Current.ProcessId -eq $appPid){return $b}
        }

        try {
        # Audio-switch is a different owned fixture, not the stock color-chapter asset.
        # Require actual native transport duration/advancement; make no claim about its color.
        $null=[WindowsReleaseDesktop]::ShowWindow($player,3)
        $null=[WindowsReleaseDesktop]::SetForegroundWindow($player)
        $playerUi=[Windows.Automation.AutomationElement]::FromHandle($player)
        $firstRange=Wait-For 'actual ordinary audio fixture has an active seekable duration and play state' 6500 {
            $r=More-Timeline
            if($null -ne $r -and $r.Current.Maximum -ge 9500 -and $r.Current.Maximum -le 10500 -and
               $null -ne (Stock-PlayButton '暂停')){$r}
        }
        $firstPos=$firstRange.Current.Value
        $nextPos=Wait-For 'real stock native audio fixture advances its timeline' 1500 {
            $current=$firstRange.Current.Value
            if($current -gt ($firstPos+180)){$current}
        }
        $pauseButton=Stock-PlayButton '暂停'
        Activate-Button 'actual pause on the opened stock audio asset' $player $pauseButton
        $null=Wait-For 'ordinary audio fixture remains loaded, paused and seekable' 3000 {
            $null -ne (Stock-PlayButton '播放') -and $null -ne (More-Timeline)
        }
        Write-Host "VIORA_STOCK_MORE_ASSET: exact owned picker fixture, active native duration=$($firstRange.Current.Maximum)ms, advanced=$($nextPos-$firstPos)ms before pause; no color assumption"
        $null=[WindowsReleaseDesktop]::ShowWindow($player,9)
        $null=[WindowsReleaseDesktop]::SetForegroundWindow($player)
        foreach($width in @(960,1600)){
            $height=if($width -eq 960){540}else{900}
            for($attempt=0;$attempt -lt 3;$attempt++){
                [WindowsExactPlayerHeader]::Resize($player,$appPid,$width,$height)
                Start-Sleep -Milliseconds 350
                if([WindowsExactPlayerHeader]::HasClientSize($player,$appPid,$width,$height)){break}
            }
            if(-not [WindowsExactPlayerHeader]::HasClientSize($player,$appPid,$width,$height)){
                throw 'Exact ordinary client size at 96 DPI was not accepted.'
            }
            $desktopClient=[WindowsExactPlayerHeader]::ClientOnScreen($player,$appPid,$width,$height)
            [WindowsReleaseDesktop]::NudgeOverOwnedPlayer($player,$appPid)
            $more=Wait-For 'normal visible native More button' 3000 { Get-Control $playerUi $button '更多播放选项' 'VioraLocalMore' }
            $stablePosition=(More-Timeline).Current.Value
            Stock-More $true
            $unavailable=Find-StockPeer '字幕 · 当前没有字幕轨道'
            if($null -eq $unavailable -or $unavailable.Current.IsEnabled){
                throw 'No-caption fixture did not show a truthful disabled subtitle row.'
            }
            More-Header '音轨'
            More-Key Right
            $firstRow=Wait-For 'nested audio reaches a real owned menu row' 3000 {
                $f=[Windows.Automation.AutomationElement]::FocusedElement
                if($null -ne $f -and $f.Current.ProcessId -eq $appPid -and $f.Current.ControlType -eq [Windows.Automation.ControlType]::MenuItem -and
                   $f.Current.IsEnabled -and -not $f.Current.IsOffscreen -and $f.Current.Name -cne '音轨'){$f}
            }
            $firstId=$firstRow.GetRuntimeId() -join ','
            More-Key Down
            $secondRow=Wait-For 'second actual enabled audio row in the same nested stock menu' 3000 {
                $f=[Windows.Automation.AutomationElement]::FocusedElement
                if($null -ne $f -and $f.Current.ProcessId -eq $appPid -and $f.Current.ControlType -eq [Windows.Automation.ControlType]::MenuItem -and
                   $f.Current.IsEnabled -and -not $f.Current.IsOffscreen -and $f.Current.Name -cnotin @('音轨','倍速','切换到 Windows 系统播放控件') -and
                   ($f.GetRuntimeId() -join ',') -cne $firstId){$f}
            }
            $labels=@($firstRow.Current.Name,$secondRow.Current.Name)
            if($labels | Where-Object { [string]::IsNullOrWhiteSpace($_) -or $_.Length -gt 101 }){
                throw 'Synthetic stock audio rows did not expose usable source names.'
            }
            Write-Host "VIORA_STOCK_MORE_TRACKS: size=$width two-source-rows=[$($labels -join '|')] subtitle-absent-disabled=true"
            More-Key Left
            $null=Wait-For 'actual Left returns to the audio group' 3000 {
                $audio=Find-StockPeer '音轨'
                $null -ne $audio -and (Same-MoreFocus $audio)
            }
            $audioRoot=Find-StockPeer '音轨'
            $audioRootId=$audioRoot.GetRuntimeId() -join ','
            if([string]::IsNullOrWhiteSpace($audioRootId)){throw 'Missing owned parent group identity.'}
            More-Key Right
            $first=Wait-For 'first exact fixture audio track is present before choosing' 3000 { Find-StockPeer $labels[0] }
            $second=Wait-For 'second exact fixture audio track is present before choosing' 3000 { Find-StockPeer $labels[1] }
            $firstOn=Audio-TrackOn $first
            $secondOn=Audio-TrackOn $second
            if($firstOn -eq $secondOn){throw 'Expected exactly one active audio track before switching.'}
            $chosen=if($firstOn){$second}else{$first}
            $other=if($firstOn){$first}else{$second}
            $chosenLabel=$chosen.Current.Name
            $otherLabel=$other.Current.Name
            Select-MoreRow $chosen
            More-Key Enter
            $null=Wait-For 'audio acceptance closes only the children and returns to the same root group, not More' 3500 {
                $root=Find-StockPeer '音轨'
                $null -ne $root -and ($root.GetRuntimeId() -join ',') -ceq $audioRootId -and (Same-MoreFocus $root) -and
                    $null -eq (Find-StockPeer $chosenLabel) -and $null -ne (Find-StockPeer '倍速') -and
                    $null -ne (Stock-PlayButton '播放')
            }
            More-Key Right
            $updated=Wait-For 'same popup renders the chosen audio state after reentering its child' 3000 { Find-StockPeer $chosenLabel }
            $old=Find-StockPeer $otherLabel
            if(-not (Audio-TrackOn $updated) -or (Audio-TrackOn $old)){throw 'Retained More rows did not reflect exclusive actual audio readback.'}
            More-Key Esc
            $null=Wait-For 'first Escape leaves the actual outer settings UI and exact audio focus intact' 3000 {
                $root=Find-StockPeer '音轨'
                $null -ne $root -and ($root.GetRuntimeId() -join ',') -ceq $audioRootId -and (Same-MoreFocus $root) -and
                    $null -eq (Find-StockPeer $chosenLabel)
            }
            Dismiss-More
            $null=Wait-For 'escaped More retains the real paused media' 2500 {Stock-PlayButton '播放'}
            $directAudio=Get-Control $playerUi $button '音轨' 'VioraLocalAudio'
            if($null -eq $directAudio){throw 'No independent direct audio selector.'}
            Activate-Button 'direct audio selector reads the same media session, not retained More item checks' $player $directAudio
            $directChosen=Wait-For 'independently generated direct audio selector contains the chosen track' 3000 { Find-StockPeer $chosenLabel }
            $directOther=Find-StockPeer $otherLabel
            if($null -ne (Find-StockPeer '倍速') -or -not (Audio-TrackOn $directChosen) -or (Audio-TrackOn $directOther)){
                throw 'Actual session did not preserve the exclusive selected audio track in the independent selector.'
            }
            More-Key Esc
            $null=Wait-For 'unchanged direct audio exits to its own anchor without touching the player' 3000 {
                $null -eq (Find-StockPeer $chosenLabel) -and (Same-MoreFocus $directAudio) -and
                    (Get-ExactWindow 'Viora · 本地播放预览') -eq $player
            }
            Write-Host "VIORA_MORE_AUDIO_LEAF: size=$width same-parent-focus=true second-Escape-returns-More=true direct-session-track=$chosenLabel"
            $still=More-Timeline
            if($null -eq $still -or [Math]::Abs($still.Current.Value-$stablePosition) -gt 150){
                throw 'Esc closing More moved the paused owned media or replaced its source.'
            }

            Stock-More $false
            More-Header '倍速'
            More-Key Right
            $doubled=Wait-For 'real 2x choice in the stock speed submenu' 3500 {Find-StockPeer '2x'}
            Select-MoreRow $doubled
            More-Key Enter
            $null=Wait-For 'speed selection closes and native More retains focus' 3000 {
                $null -eq (Find-StockPeer '音轨') -and (Same-MoreFocus $more)
            }
            $range=More-Timeline
            if($null -eq $range -or $range.Current.Maximum -le 5000){throw 'No ordinary native timeline for actual rate measurement.'}
            $pause=Stock-PlayButton '播放'
            if($null -eq $pause){throw 'Speed selection changed the paused state.'}
            Activate-Button 'normal play after exact 2x selection' $player $pause
            $null=Wait-For 'real native active play button readback' 2800 {Stock-PlayButton '暂停'}
            $start=$range.Current.Value
            $clock=[Diagnostics.Stopwatch]::StartNew()
            Start-Sleep -Milliseconds 1100
            $stop=$range.Current.Value
            $spent=$clock.Elapsed.TotalMilliseconds
            $pause=Stock-PlayButton '暂停'
            if($null -eq $pause){throw 'The owned fixture stopped before measuring selected speed.'}
            Activate-Button 'normal pause after actual 2x observation' $player $pause
            $rate=($stop-$start)/$spent
            if($rate -lt 1.52 -or $rate -gt 2.42){throw ('Measured owned timeline did not show the selected 2x: ratio={0:0.00} start={1} end={2} wall={3}' -f $rate,$start,$stop,$spent)}

            Write-Host "VIORA_STOCK_MORE_RATE: size=$width actual-selected-2x-measured=$rate"
            Stock-More $true
            Enter-Named-MoreCommand '切换到 Windows 系统播放控件'
            $null=Wait-For 'native timeline suppressed and More retained in explicit Windows fallback' 3000 {
                $null -eq (More-Timeline) -and (Same-MoreFocus $more)
            }
            Stock-More $false
            $null=Wait-For 'Windows mode shows named Viora return' 3000 { Find-StockPeer '返回 Viora 播放控件' }
            Dismiss-More
            if($null -ne (More-Timeline)){throw 'Escape mistakenly toggled the Windows fallback.'}
            Stock-More $true
            Enter-Named-MoreCommand '返回 Viora 播放控件'
            $null=Wait-For 'native timeline and paused playback reappear on explicit Viora return' 3000 {
                $null -ne (More-Timeline) -and $null -ne (Stock-PlayButton '播放') -and (Same-MoreFocus $more)
            }
            if($null -eq (More-Timeline) -or $null -eq (Stock-PlayButton '播放')) {
                throw 'Windows fallback did not return to the same loaded paused fixture.'
            }
            if(-not [WindowsExactPlayerHeader]::HasClientSize($player,$appPid,$width,$height)){
                throw 'Actual client moved away from the verified viewport.'
            }
            Write-Host ('VIORA_STOCK_MORE: {0}x{1} DPI=96 same-owned-hwnd={2}; pointer+Tab/Enter; audio-rows=[{3} | {4}]; no-caption disabled; actual 2x ratio={5:0.00}; Windows Esc stays, explicit Viora return, paused-media/focus retained' -f
                $width,$height,$player,$labels[0],$labels[1],$rate)
        }
        Write-Host 'viora_stock_release_more_both_sizes=passed'
        } catch {
            try {
                $diag=[Windows.Automation.AutomationElement]::FromHandle($player)
                $active=[Windows.Automation.AutomationElement]::FocusedElement
                $focusClass='no-owned-focus';$focusName='n/a'
                if($null -ne $active -and $active.Current.ProcessId -eq $appPid) {
                    $focusClass=$active.Current.ControlType.ProgrammaticName
                    $focusName=$active.Current.Name -replace '[\r\n]',' '
                    if($focusName.Length -gt 100){$focusName=$focusName.Substring(0,100)}
                }
                $selector=[Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
                    [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::MenuItem),
                    [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsOffscreenProperty,$false),
                    [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$appPid)))
                $visible=@($diag.FindAll([Windows.Automation.TreeScope]::Descendants,$selector) | Select-Object -First 14 | ForEach-Object {
                    $_.Current.Name -replace '[\r\n]',' '
                })
                $v=More-Timeline
                $timeline='not-visible'
                if($null -ne $v){$timeline='{0:0.0}/{1:0.0}' -f $v.Current.Value,$v.Current.Maximum}
                Write-Host "VIORA_STOCK_MORE_FAILURE_OWNED: foreground=$([WindowsReleaseDesktop]::GetForegroundWindow() -eq $player) focus=$focusClass $focusName; timeline=$timeline; visible-menu-items=[$($visible -join '|')]"
                $refs=@([Windows.Automation.AutomationElement].Assembly.Location,[Windows.Automation.ControlType].Assembly.Location) | Select-Object -Unique
                Add-Type -Path (Join-Path $PSScriptRoot 'WindowsHomeFailureState.cs') -ReferencedAssemblies $refs -WarningAction SilentlyContinue
                Write-Host "VIORA_STOCK_MORE_FAILURE_STATUS: $([WindowsHomeFailureState]::Snapshot($player,$appPid))"
            } catch { Write-Host 'VIORA_STOCK_MORE_FAILURE_STATUS: observation unavailable' }
            throw
        }

'@
$keys=@'
    public static void PinnedMoreProofKey(IntPtr player, int pid, string key)
    {
        if (!OwnsLibraryKeyboard(player, pid) || Title(player) != "Viora · 本地播放预览")
            throw new InvalidOperationException("Expected exact owned foreground More player; no key sent.");
        ushort v;
        bool extended = false;
        switch (key)
        {
            case "Tab": v = 0x09; break;
            case "Enter": v = 0x0d; break;
            case "Esc": v = 0x1b; break;
            case "Down": v = 0x28; extended = true; break;
            case "Left": v = 0x25; extended = true; break;
            case "Right": v = 0x27; extended = true; break;
            default: throw new ArgumentOutOfRangeException("key");
        }
        SendKey(player, pid, IntPtr.Zero, v, 0, extended);
    }


'@
$src=$src.Substring(0,$chapterStart)+$proofBody+[Environment]::NewLine+$src.Substring($chapterEnd)
$src=Replace-Once $src 'native\fixtures\windows-release-ui.mp4.b64' 'native\fixtures\media\audio-switch.mp4.b64'
$src=Replace-Once $src ".Length -gt 24576)" ".Length -gt 80000)"
$src=Replace-Once $src '16029 -or $hash -cne ''BCEE013714D5084FC8BCF41A654E66E982D1C25259C563D651D8C7E8CE1C6C87''' '54477 -or $hash -cne ''93FF293A2EAF059A96B4A1A8B620440165BA764EF898469360244476E5186A42'''
$src=Replace-Once $src '$sample = Join-Path $scratch ''Viora offline synthetic chapters.mp4''' '$sample = Join-Path $scratch ''Viora owned audio switch.mp4'''
$src=Replace-Once $src "'WindowsReleaseDesktop.cs'" "'WindowsOwnedOrdinaryMoreDesktop.cs'"
$src=Replace-Once $src 'Add-Type -Path $desktopSource' 'Add-Type -AssemblyName System.Drawing; Add-Type -Path @($desktopSource,(Join-Path $PSScriptRoot ''WindowsOwnedOrdinaryMoreViewport.cs'')) -ReferencedAssemblies @(''System.dll'',''System.Core.dll'',''System.Drawing.dll'')'
$src=Replace-Once $src 'if ($LASTEXITCODE -ne 0) { throw ''Independent Windows stage preflight failed.'' }' 'if ($LASTEXITCODE -ne 0) { $report | Write-Host; throw ''Independent Windows stage preflight failed.'' }'
$src=Replace-Once $src '$traceRecorded = $false' '$traceRecorded = $false; $ownedDisplay = $null'
$launchBlock="        [IO.File]::WriteAllBytes("+'$sample, $clip)'
$src=Replace-Once $src $launchBlock ('        $ownedDisplay=[WindowsExactPlayerHeader+CaptureDesktop]::new()'+[Environment]::NewLine+$launchBlock)
$cleanupBlock='    Remove-Item -LiteralPath $scratch -Recurse -Force'
$src=Replace-Once $src $cleanupBlock ('    if ($null -ne $ownedDisplay) { $ownedDisplay.Dispose() }'+[Environment]::NewLine+$cleanupBlock)
$select='        Select-OwnedFile $shell $initial $sample'
$src=Replace-Once $src $select ('        $fixtureLock = [WindowsReleaseDesktop]::LockMoreProofFixture($sample)'+[Environment]::NewLine+
    '        try { Select-OwnedFile $shell $initial $sample } finally { $fixtureLock.Dispose() }')
$src=Replace-Once $src "else { Write-Output 'viora_winui_release_library_offline=passed' }" "else { Write-Output 'viora_stock_more_owned_player_closed=passed' }"

# Independent third exact fixture only in the disposable helper. Original picker ownership, path and lock checks retained.
$cs=Replace-Once $cs 'return (leaf == "Viora offline synthetic chapters.mp4"' ('return (leaf == "Viora owned audio switch.mp4" && size == 54477 && hash == "93FF293A2EAF059A96B4A1A8B620440165BA764EF898469360244476E5186A42") || '+[Environment]::NewLine+
    '               (leaf == "Viora offline synthetic chapters.mp4"')
$cs=Replace-Once $cs 'length != 209 && length != 16029' 'length != 209 && length != 16029 && length != 54477'
$cs=Replace-Once $cs 'private static Input KeyboardInput(ushort key, bool up)' 'private static Input KeyboardInput(ushort key, bool up, bool extended = false)'
$cs=Replace-Once $cs 'Flags = up ? 2u : 0u' 'Flags = (up ? 2u : 0u) | (extended ? 1u : 0u)'
$cs=Replace-Once $cs 'ushort key, ushort modifier = 0)' 'ushort key, ushort modifier = 0, bool extended = false)'
$cs=$cs.Replace('KeyboardInput(key, false)','KeyboardInput(key, false, extended)').Replace('KeyboardInput(key, true)','KeyboardInput(key, true, extended)')
$helper='    public static void ActivateFocusedLibraryItem(IntPtr shell, int pid)'
$cs=Replace-Once $cs $helper ($keys+[Environment]::NewLine+
    '    public static FileStream LockMoreProofFixture(string path) { return LockKnownPickerFixture(path); }'+[Environment]::NewLine+$helper)
$utf8=[Text.UTF8Encoding]::new($true)
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'WindowsExactPlayerHeader.cs') -Destination $viewport
[IO.File]::WriteAllText($target,$src,$utf8)
[IO.File]::WriteAllText($targetDesktop,$cs,$utf8)
$rc=1
try {
    Push-Location -LiteralPath $checkout
    try {
        $output=@(& powershell.exe -NoProfile -NonInteractive -Sta -File $target -ExpectedStageTree $ExpectedStageTree 2>&1)
        $rc=$LASTEXITCODE
    } finally { Pop-Location }
    $output | Write-Output
    if($rc -eq 0) {
        if(@($output | Where-Object { $_ -match '^VIORA_STOCK_MORE: (960x540|1600x900) DPI=96 ' }).Count -ne 2){
            throw 'Expected two actual exact-size stock results.'
        }
        if(@($output | Where-Object { $_ -match '^VIORA_MORE_AUDIO_LEAF: size=(960|1600) ' }).Count -ne 2){
            throw 'Expected two owned audio leaf + direct session readbacks.'
        }
        foreach($signal in @('viora_stock_release_more_both_sizes=passed','viora_stock_more_owned_player_closed=passed')){
            if(@($output | Where-Object { $_ -ceq $signal }).Count -ne 1){throw "Missing proof marker: $signal"}
        }
    }
} finally {
    if((Get-FileHash -Algorithm SHA256 -LiteralPath $strict).Hash -cne $originalStrict -or
       (Get-FileHash -Algorithm SHA256 -LiteralPath $desktop).Hash -cne $originalDesktop){
        throw 'Unchanged ordinary source smoke or desktop support changed.'
    }
}
if($rc -ne 0){exit $rc}
