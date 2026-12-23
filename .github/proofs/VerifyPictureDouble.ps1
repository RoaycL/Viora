[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{64}\z')][string]$ExpectedStageTree)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_JOB -cne 'ordinary-clock' -or $env:GITHUB_REF -cne 'refs/heads/native/proof-player-picture-double-a066e2c') {
    throw 'This proof runs only on the exact disposable hosted Windows worker.'
}
$checkout=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'ordinary-candidate')).Path
if ($env:CLOCK_ROLE -cnotin @('baseline','candidate') -or
    $env:CLOCK_SHA -cne (@{baseline='1677769e46920091b5f6d299b09ccd89f2696fbc';candidate='f262b1bcb9b08cca10db3b053fdcf455dceb4116'}[$env:CLOCK_ROLE]) -or (git -C $checkout rev-parse HEAD).Trim() -cne $env:CLOCK_SHA -or @(git -C $checkout diff --name-only).Count -ne 0){
    throw 'The original factory checkout was not exact.'
}
$directory=Join-Path $checkout 'scripts\native'
$strict=Join-Path $directory 'VerifyWindowsReleaseUi.ps1'
$desktop=Join-Path $directory 'WindowsReleaseDesktop.cs'
$target=Join-Path $directory 'VerifyOwnedOrdinaryFullscreenFocus.ps1'
$targetDesktop=Join-Path $directory 'WindowsOwnedOrdinaryFullscreenFocus.cs'
$originalStart=(Get-FileHash -Algorithm SHA256 -LiteralPath $strict).Hash
$originalDesktopStart=(Get-FileHash -Algorithm SHA256 -LiteralPath $desktop).Hash
foreach ($path in @($target,$targetDesktop)) { if(Test-Path -LiteralPath $path){throw 'Expected disposable verification scratch source.'} }
function Replace-Once([string]$text,[string]$from,[string]$to) {
    if([Regex]::Matches($text,[Regex]::Escape($from)).Count -ne 1) { throw "Ordinary proof anchor changed: $from" }
    return $text.Replace($from,$to)
}
$src=[IO.File]::ReadAllText($strict).Replace("`r`n","`n")
$cs=[IO.File]::ReadAllText($desktop)
$before=@'
        $role=$env:CLOCK_ROLE
        $t=[Windows.Automation.ControlType]::Slider
        function Level {
            $el=Get-Control $playerUi $t '音量'
            if(!$el -or $el.Current.ProcessId -ne $appPid){throw 'Visible local volume slider not found.'}
            $r=$el.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
            if($r.Current.Minimum -ne 0 -or $r.Current.Maximum -ne 100){throw 'Unexpected native volume range.'}
            return [double]$r.Current.Value
        }
        function ExpectLevel([double]$number,[string]$step) {
            Start-Sleep -Milliseconds 370
            $actual=Level
            if([Math]::Abs($actual-$number) -gt .15){throw "$step expected vs actual native refresh: $number vs $actual"}
            Write-Host "WHEEL_STATE role=$role step=$step native_volume=$actual"
        }
        function SetLevel([double]$n){
            $el=Get-Control $playerUi $t '音量'
            $el.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern).SetValue($n)
            ExpectLevel $n 'setup'
        }
        function DecodedWheel([int]$delta,[bool]$horizontal=$false){[WindowsReleaseDesktop]::PictureWheel($player,$appPid,$delta,$horizontal)}
        function Expected([double]$base,[double]$next){if($role -ceq 'candidate'){return $next};return $base}
        function MenuRow([string]$label,[bool]$enabled) {
            $pidCond=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$appPid)
            $nameCond=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$label)
            $rows=@{}
            foreach($rt in [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,$pidCond)){
                foreach($el in $rt.FindAll([Windows.Automation.TreeScope]::Descendants,$nameCond)){
                    $v=$el.Current;$b=$v.BoundingRectangle
                    if($v.ProcessId -eq $appPid -and $v.ControlType.ProgrammaticName -ceq 'ControlType.MenuItem' -and !$v.IsOffscreen -and $v.IsEnabled -eq $enabled -and !$b.IsEmpty -and $b.Width -gt 8 -and $b.Height -gt 5){$rows[$el.GetRuntimeId() -join ',']=$el}
                }
            }
            if($rows.Count -gt 1){throw "Ambiguous menu row: $label"}
            if($rows.Count -eq 1){return @($rows.Values)[0]}
        }
        function SystemTransport([bool]$on){
            $more=Get-Control $playerUi $button '更多播放选项' 'VioraLocalMore';if(!$more){throw 'Missing ordinary transport selector.'}
            Activate-Button 'open ordinary transport selector' $player $more
            $label=if($on){'切换到 Windows 系统播放控件'}else{'返回 Viora 播放控件'}
            $row=Wait-For "owned transport row $label" 3000 {MenuRow $label $true}
            $row.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
            $null=Wait-For 'transport mode visibly changed' 3000 {!(MenuRow $label $true) -and ([bool](Get-Control $playerUi $button '播放' 'VioraLocalPlay') -ne $on)}
        }

        if(!(Get-Control $playerUi $button '播放' 'VioraLocalPlay') -or ![WindowsReleaseDesktop]::Color($player,$appPid,'R')){throw 'Ordinary paused red decoder required.'}
        SetLevel 50
        DecodedWheel 120;ExpectLevel (Expected 50 55) 'up_one'
        DecodedWheel -120;ExpectLevel 50 'down_one'
        DecodedWheel 30;ExpectLevel (Expected 50 55) 'fine_positive_event'
        DecodedWheel -30;ExpectLevel 50 'fine_negative_event'
        DecodedWheel 120 $true;ExpectLevel 50 'horizontal_untouched'
        SetLevel 98;DecodedWheel 120;ExpectLevel (Expected 98 100) 'clamp_max'
        SetLevel 2;DecodedWheel -120;ExpectLevel (Expected 2 0) 'clamp_min'
        SetLevel 50
        $mute=Get-Control $playerUi $button '静音';if(!$mute){throw 'Missing native mute button.'}
        Activate-Button 'mute real local media' $player $mute
        $null=Wait-For 'native muted rather than gain zero' 2000 {Get-Control $playerUi $button '取消静音'}
        DecodedWheel -120;ExpectLevel 0 'muted_down_stays_muted'
        if(!(Get-Control $playerUi $button '取消静音')){throw 'Wheel down unmuted.'}
        DecodedWheel 120
        if($role -ceq 'candidate'){
            ExpectLevel 50 'muted_up_restores_adjusted_gain'
            if(!(Get-Control $playerUi $button '静音')){throw 'Wheel up failed to unmute.'}
        }else{
            ExpectLevel 0 'stock_muted_up'
            Activate-Button 'restore stock media mute state' $player (Get-Control $playerUi $button '取消静音')
            ExpectLevel 50 'stock_restore'
        }
        $time=Get-Control $playerUi $t '播放进度' 'VioraLocalTimeline'
        $box=$time.Current.BoundingRectangle;$x=[int]($box.Left+$box.Width*.5);$y=[int]($box.Top+$box.Height*.5)
        $atPoint=@($playerUi.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$t)) | Where-Object {
             !$_.Current.IsOffscreen -and $_.Current.IsEnabled -and $_.Current.BoundingRectangle.Contains([Windows.Point]::new($x,$y))
        })
        if($atPoint.Count -ne 1 -or ($atPoint[0].GetRuntimeId() -join ',') -cne ($time.GetRuntimeId() -join ',') -or $box.Width -lt 140){throw 'Timeline wheel point ambiguous.'}
        [WindowsReleaseDesktop]::OwnedWheelAt($player,$appPid,$x,$y,120,$false);ExpectLevel 50 'timeline_keeps_own_wheel'
        [WindowsReleaseDesktop]::Key($player,$appPid,0x38);Wait-Color 'R' 3500
        $cap=Get-Control $playerUi $button '字幕' 'VioraLocalCaptions'
        Activate-Button 'owned caption menu' $player $cap
        $null=Wait-For 'genuine owned caption popup' 3500 {MenuRow '当前没有字幕轨道' $false}
        DecodedWheel 120;ExpectLevel 50 'menu_blocks_picture_wheel'
        if(MenuRow '当前没有字幕轨道' $false){[WindowsReleaseDesktop]::EscapeOwnedMenu($player,$appPid)}
        $null=Wait-For 'caption popup closed' 2500 {!(MenuRow '当前没有字幕轨道' $false)}
        SystemTransport $true
        DecodedWheel 120
        SystemTransport $false
        ExpectLevel 50 'system_transport_does_not_run_viora_wheel'
        if(!(Get-Control $playerUi $button '播放' 'VioraLocalPlay') -or !(Get-Control $playerUi $button '全屏' 'VioraLocalFullscreen')){throw 'Wheel changed play or fullscreen state.'}
        Write-Output 'viora_owned_wheel_observed=passed'
'@
$methods=@'
    public static int[] PictureGeometry(IntPtr w,int pid)
    {
        Rect c; var p=new Point();
        if(!OwnsLibraryKeyboard(w,pid)||Title(w)!="Viora · 本地播放预览"||!GetClientRect(w,out c)||!ClientToScreen(w,ref p))throw new InvalidOperationException("Foreground player not verified.");
        return new[]{p.X,p.Y,c.Right-c.Left,c.Bottom-c.Top};
    }
    private static int[] PreparePicture(IntPtr window,int pid,char expected){
        var g=PictureGeometry(window,pid);
        int x=0,y=0; bool found=false;
        IntPtr dc=GetDC(IntPtr.Zero);
        if(dc==IntPtr.Zero)throw new InvalidOperationException("Cannot sample target.");
        try{
          foreach (var xp in new[]{38,62,50}) { foreach (var yp in new[]{38,62,50}) {
            var tx=g[0]+g[2]*xp/100;var ty=g[1]+g[3]*yp/100;
            if(!OwnsLibraryPoint(window,pid,tx,ty))continue;
            uint c=GetPixel(dc,tx,ty);
            if(c!=uint.MaxValue&&MatchesFixturePixel(expected,c&255,(c>>8)&255,(c>>16)&255)){ x=tx;y=ty;found=true;break; }
          } if(found)break; }
        }finally{ReleaseDC(IntPtr.Zero,dc);}
        if(!found)throw new InvalidOperationException("No verified red target among known frame locations.");
        if(!OwnsLibraryPoint(window,pid,x,y)||!Color(window,pid,expected))throw new InvalidOperationException("Expected owned red playing surface.");
        PointAtLibraryRow(window,pid,x,y);
        System.Threading.Thread.Sleep(100);
        dc=GetDC(IntPtr.Zero); uint px;
        if(dc==IntPtr.Zero)throw new InvalidOperationException("Cannot sample owned point.");
        try{px=GetPixel(dc,x,y);}finally{ReleaseDC(IntPtr.Zero,dc);}
        if(!MatchesFixturePixel(expected,px&255,(px>>8)&255,(px>>16)&255))throw new InvalidOperationException("Click point was not unobstructed decoded red picture.");

        return new[]{x,y};
    }
    public static void PictureWheel(IntPtr w,int pid,int delta,bool horizontal){
        var xy=PreparePicture(w,pid,'R');OwnedWheelAt(w,pid,xy[0],xy[1],delta,horizontal);
    }
    public static void EscapeOwnedMenu(IntPtr w,int pid){PictureGeometry(w,pid);SendKey(w,pid,IntPtr.Zero,0x1b);}
    public static void OwnedWheelAt(IntPtr w,int pid,int x,int y,int delta,bool horizontal){
        if(delta!=120&&delta!=-120&&delta!=30&&delta!=-30)throw new ArgumentOutOfRangeException("wheel delta");
        if(!OwnsLibraryKeyboard(w,pid)||Title(w)!="Viora · 本地播放预览"||!OwnsLibraryPoint(w,pid,x,y))throw new InvalidOperationException("Wheel owner unavailable.");
        PointAtLibraryRow(w,pid,x,y);
        Point pos;if(!GetCursorPos(out pos)||pos.X!=x||pos.Y!=y||!OwnsLibraryPoint(w,pid,x,y)||!OwnsLibraryKeyboard(w,pid))throw new InvalidOperationException("Wheel target moved.");
        foreach(int key in new[]{1,2,4,0x10,0x11,0x12,0x5b,0x5c})if(GetAsyncKeyState(key)<0)throw new InvalidOperationException("Unexpected chord in wheel proof.");
        var ev=new Input{Data=new InputData{Mouse=new MouseData{Flags=horizontal?0x1000u:0x800u,Data=unchecked((uint)delta)}}};
        int bytes=Marshal.SizeOf(typeof(Input));if(IntPtr.Size!=8||bytes!=40||SendInput(1,new[]{ev},bytes)!=1)throw new InvalidOperationException("Single wheel event not accepted.");
    }
    [DllImport("user32")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32", SetLastError=true)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    public static void SizeContinueClient(IntPtr hwnd, int pid, int w, int h)
    {
        var title = Title(hwnd);
        if (!Owns(hwnd,pid) || (title != "Viora · 原生预览" && title != "Viora · 本地播放预览") ||
            !((w==960 && h==540) || (w==1600 && h==900))) throw new InvalidOperationException("Invalid owned HWND or matrix case.");
        ShowWindow(hwnd, 9); // restore; resize this disposable owned window only
        for(int n=0;n<4;n++) {
            Rect c, outer;
            if (!GetClientRect(hwnd,out c) || !GetWindowRect(hwnd,out outer)) throw new InvalidOperationException("Cannot measure exact client.");
            int width=w+(outer.Right-outer.Left)-(c.Right-c.Left), height=h+(outer.Bottom-outer.Top)-(c.Bottom-c.Top);
            if(!SetWindowPos(hwnd,IntPtr.Zero,16,22,width,height,0x14)) throw new InvalidOperationException("Could not size owned HWND.");
            System.Threading.Thread.Sleep(70);
            if(GetClientRect(hwnd,out c) && c.Right-c.Left==w && c.Bottom-c.Top==h) {
                var a=new Point{X=2,Y=2}; var z=new Point{X=w-3,Y=h-3};
                if(ClientToScreen(hwnd,ref a) && ClientToScreen(hwnd,ref z) && a.X>=0 && a.Y>=0 && 
                   z.X<GetSystemMetrics(0) && z.Y<GetSystemMetrics(1)) return;
                throw new InvalidOperationException("Matrix client is outside the disposable primary display.");
            }
        }
        throw new InvalidOperationException("Actual HWND client size does not match matrix.");
    }
'@
$shellMoment="        Write-Host 'Release UI: Library offline playback; Home Open Video/Ctrl+O is outside this gate'"
$shellNew='        [WindowsReleaseDesktop]::SizeContinueClient($shell,$appPid,[int]$env:VIORA_PROOF_W,[int]$env:VIORA_PROOF_H)'
$src=Replace-Once $src $shellMoment ($shellNew+[Environment]::NewLine+$shellMoment)
# The harness also contains a Home scenario; target exactly the local Library paused red checkpoint.
$videoMoment="        Assert-Stationary 'R' 2250 # Red is only 2 seconds, seek must remain paused."
$videoNew='        [WindowsReleaseDesktop]::SizeContinueClient($player,$appPid,[int]$env:VIORA_PROOF_W,[int]$env:VIORA_PROOF_H)'
$src=Replace-Once $src $videoMoment ($videoMoment+[Environment]::NewLine+$videoNew+[Environment]::NewLine+"        Assert-Stationary 'R' 400 # exact frame still paused after sizing the isolated HWND")
$sourceMarker='    public static void ActivateFocusedLibraryItem(IntPtr shell, int pid)'
$cs=Replace-Once $cs $sourceMarker ($methods+[Environment]::NewLine+$sourceMarker)
$src=Replace-Once $src "'WindowsReleaseDesktop.cs'" "'WindowsOwnedOrdinaryFullscreenFocus.cs'"
$preflightFailure='if ($LASTEXITCODE -ne 0) { throw ''Independent Windows stage preflight failed.'' }'
$src=Replace-Once $src $preflightFailure 'if ($LASTEXITCODE -ne 0) { $report | Write-Host; throw ''Independent Windows stage preflight failed.'' }'
$closeMarker='        $close = Wait-For ''Close Video control enabled'' 3000 { Get-Control $playerUi $button ''关闭视频'' }'
$src=Replace-Once $src $closeMarker ($before+[Environment]::NewLine+$closeMarker)
$utf8Bom=[Text.UTF8Encoding]::new($true)
[IO.File]::WriteAllText($target,$src,$utf8Bom)
[IO.File]::WriteAllText($targetDesktop,$cs,$utf8Bom)
$proofExit=1
try {

    Push-Location -LiteralPath $checkout
    try {
        $smoke=@(& powershell.exe -NoProfile -NonInteractive -Sta -File $target -ExpectedStageTree $ExpectedStageTree 2>&1)
        $proofExit=$LASTEXITCODE
    } finally { Pop-Location }
    $smoke | Write-Output
    if($proofExit -eq 0) {
        foreach($key in @('viora_winui_release_library_offline=passed','viora_owned_wheel_observed=passed')) {
            if(@($smoke | Where-Object { $_ -ceq $key }).Count -ne 1) {throw "Missing unchanged or targeted strict marker: $key"}
        }
    }
} finally {
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $strict).Hash -cne $originalStart -or
        (Get-FileHash -Algorithm SHA256 -LiteralPath $desktop).Hash -cne $originalDesktopStart) {
        throw 'Original ordinary Release verification inputs changed.'
    }
}
if($proofExit -ne 0) { exit $proofExit }
