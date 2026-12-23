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
    $env:CLOCK_SHA -cne (@{baseline='040060627b2bf99f89d7beabd0cb9334ce814829';candidate='6dc2e620b614bf0c6080ab9f7b83ff44249cb282'}[$env:CLOCK_ROLE]) -or (git -C $checkout rev-parse HEAD).Trim() -cne $env:CLOCK_SHA -or @(git -C $checkout diff --name-only).Count -ne 0){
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
        $w=[int]$env:VIORA_PROOF_W; $h=[int]$env:VIORA_PROOF_H
        $role=$env:CLOCK_ROLE
        $id='VioraLocalFullscreen'
        if(!(Get-Control $playerUi $button '全屏' $id) -or !(Get-Control $playerUi $button '播放' 'VioraLocalPlay')){throw 'Expected windowed paused local player.'}
        $original=[WindowsReleaseDesktop]::PictureGeometry($player,$appPid)
        function Val { $v=Get-Control $playerUi ([Windows.Automation.ControlType]::Slider) '播放进度' 'VioraLocalTimeline'; if(!$v){throw 'Local timeline unavailable.'}; return $v.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern).Current.Value }
        function PlayLabel {if(Get-Control $playerUi $button '暂停' 'VioraLocalPlay'){return 'playing'};if(Get-Control $playerUi $button '播放' 'VioraLocalPlay'){return 'paused'};return 'unknown'}
        [WindowsReleaseDesktop]::SeekOwnedStart($player,$appPid)
        Wait-Color 'B' 4000
        $null=Wait-For 'at first blue paused frame' 2000 {(PlayLabel) -ceq 'paused' -and (Val) -lt 90}
        $null=[WindowsReleaseDesktop]::ClickPicture($player,$appPid,1,'B',45)
        if($role -ceq 'baseline'){
            Start-Sleep -Milliseconds ([WindowsReleaseDesktop]::SettleDouble()+200)
            if((PlayLabel) -cne 'paused' -or (Val) -gt 80){throw 'Stock already plays on single mouse click.'}
            $at=Val
            Write-Host "SINGLE_PICTURE role=baseline single_ignored=yes blue_ms=$at"
        }else{
            $null=Wait-For 'blue picture single resumes actual decoded video' 3500 {(PlayLabel) -ceq 'playing' -and (Val) -ge 240}
            Wait-Color 'G' 4500
            $null=[WindowsReleaseDesktop]::ClickPicture($player,$appPid,1,'G',45)
            $null=Wait-For 'green picture single pauses' 3000 {(PlayLabel) -ceq 'paused'}
            Start-Sleep -Milliseconds 300
            $at=Val
            Assert-Stationary 'G' 900
            $end=Val
            if([Math]::Abs($at-$end) -gt 20 -or $at -lt 1700 -or $at -gt 5500){throw "Paused position did not stop in real green frame: $at -> $end"}
            Write-Host "SINGLE_PICTURE role=candidate blue_start_to_green=yes paused_still_ms=$at->$end"
        }
        if(![WindowsReleaseDesktop]::SamePicture($original,[WindowsReleaseDesktop]::PictureGeometry($player,$appPid)) -or !(Get-Control $playerUi $button '全屏' $id)){throw 'Lone clicks changed window mode.'}
        [WindowsReleaseDesktop]::Key($player,$appPid,0x38)
        Wait-Color 'R' 3500
        Start-Sleep -Milliseconds 350
        $v0=Val
        $interval=[WindowsReleaseDesktop]::MouseThreshold()
        $gap=[Math]::Max(45,[int]($interval*.72))
        $xy=[WindowsReleaseDesktop]::ClickPicture($player,$appPid,2,'R',$gap)
        $null=Wait-For 'paused near-threshold double click enters fullscreen' 3500 {Get-Control $playerUi $button '退出全屏' $id}
        Start-Sleep -Milliseconds ($interval+180)
        $v1=Val
        if(![WindowsReleaseDesktop]::ExactPrimaryClient([WindowsReleaseDesktop]::PictureGeometry($player,$appPid)) -or (PlayLabel) -cne 'paused' -or [Math]::Abs($v1-$v0) -gt 20 -or ![WindowsReleaseDesktop]::Color($player,$appPid,'R')){throw "Double click changed paused state or position $v0 -> $v1"}
        $null=[WindowsReleaseDesktop]::ClickPicture($player,$appPid,2,'R',45)
        $null=Wait-For 'second double click restores same paused owned window' 4000 {(PlayLabel) -ceq 'paused' -and (Get-Control $playerUi $button '全屏' $id) -and [WindowsReleaseDesktop]::SamePicture([WindowsReleaseDesktop]::PictureGeometry($player,$appPid),$original)}
        Write-Host "PAUSED_DOUBLE role=$role os_ms=$interval between_clicks_ms=$gap position_ms=$v0->$v1 window_restored=yes"
        # Now prove a double click on a PLAYING picture cannot pause it. Seek to 0 to leave sufficient media.
        [WindowsReleaseDesktop]::SeekOwnedStart($player,$appPid); Wait-Color 'B' 3000
        [WindowsReleaseDesktop]::Key($player,$appPid,0x4b)
        $null=Wait-For 'real play state before playing double' 2000 {(PlayLabel) -ceq 'playing' -and (Val) -ge 120}
        $v0=Val
        $null=[WindowsReleaseDesktop]::ClickPicture($player,$appPid,2,'B',45)
        $null=Wait-For 'true fullscreen after playing double' 3000 {((PlayLabel) -ceq 'playing') -and (Get-Control $playerUi $button '退出全屏' $id) -and [WindowsReleaseDesktop]::ExactPrimaryClient([WindowsReleaseDesktop]::PictureGeometry($player,$appPid))}
        Wait-Color 'G' 3500
        $v1=Val
        if((PlayLabel) -cne 'playing' -or $v1-$v0 -lt 400){throw "Playing double did not advance to green: $v0 -> $v1."}
        [WindowsReleaseDesktop]::EscapeFullscreen($player,$appPid)
        $null=Wait-For 'real Escape restored original geometry and keyboard' 3000 {(PlayLabel) -ceq 'playing' -and [WindowsReleaseDesktop]::SamePicture([WindowsReleaseDesktop]::PictureGeometry($player,$appPid),$original) -and [WindowsReleaseDesktop]::OwnsLibraryKeyboard($player,$appPid)}
        [WindowsReleaseDesktop]::Key($player,$appPid,0x4b)
        $null=Wait-For 'paused for slider and menu negative' 2000 {(PlayLabel) -ceq 'paused'}
        [WindowsReleaseDesktop]::Key($player,$appPid,0x38)
        Wait-Color 'R' 3000
        Start-Sleep -Milliseconds 350
        Write-Host "PLAYING_DOUBLE role=$role blue_to_green_ms=$v0->$v1 esc_restored=yes"
        # Arm a genuine pending click, then do a different user action before its
        # Windows deadline. Never rely on UIA assigning playback status or focus.
        [WindowsReleaseDesktop]::SeekOwnedStart($player,$appPid);Wait-Color 'B' 3500
        $null=Wait-For 'paused start for input handoffs' 2000 {(PlayLabel) -ceq 'paused' -and (Val) -lt 80}
        $null=[WindowsReleaseDesktop]::ClickPicture($player,$appPid,1,'B',45)
        $kg=[Diagnostics.Stopwatch]::StartNew()
        [WindowsReleaseDesktop]::Key($player,$appPid,0x4b)
        if($kg.ElapsedMilliseconds -ge [WindowsReleaseDesktop]::MouseThreshold()){throw 'Keyboard handoff did not occur inside system gesture deadline.'}
        Start-Sleep -Milliseconds ([WindowsReleaseDesktop]::SettleDouble()+140)
        $label=PlayLabel; $position=Val
        [WindowsReleaseDesktop]::ReadPictureChronology($player,$appPid)
        $traceFile=Join-Path (Join-Path $scratch 'Temp') 'viora-gesture-chronology.txt'
        $null=Wait-For 'captured trace in owned scratch profile' 2500 {Test-Path -LiteralPath $traceFile}
        $trace=@(Get-Content -LiteralPath $traceFile)
        if($trace.Count -lt 6 -or $trace[0] -notmatch '^frequency=(\d+)$'){throw 'Missing gesture chronology.'}
        $freq=[long]$Matches[1]
        $from=1
        for($k=1;$k -lt $trace.Count;$k++){if($trace[$k].Contains(' key Number0 ')){$from=$k}}
        $tail=@($trace[$from..($trace.Count-1)])
        $first=[long]($tail[0].Split(' ')[0])
        foreach($entry in $tail){$n=[long]($entry.Split(' ')[0]);$ms=[Math]::Round(1000.0*($n-$first)/$freq,2);Write-Host "OWNED_K_ORDER +${ms}ms $entry"}
        foreach($needle in @('PointerPressed','PointerReleased','Tapped kind=Mouse','key K','key-command ','media PlaybackStateChanged','end snapshot')){if(-not ($tail -match [regex]::Escape($needle))){throw "Missing scoped observation $needle"}}
        Write-Host "OWNED_K_OUTCOME state=$label position_ms=$position; expected=playing; diagnostic_only=yes"
        Write-Output 'viora_gesture_chronology_observed=passed'
'@
$methods=@'
    [DllImport("user32")] private static extern uint GetDoubleClickTime();
    public static int SettleDouble() { uint d=GetDoubleClickTime(); if(d<80 || d>5000)throw new InvalidOperationException("Unknown hosted double-click timing.");return (int)d+170; }
    public static int[] PictureGeometry(IntPtr w,int pid)
    {
        Rect c; var p=new Point();
        if(!OwnsLibraryKeyboard(w,pid)||Title(w)!="Viora · 本地播放预览"||!GetClientRect(w,out c)||!ClientToScreen(w,ref p))throw new InvalidOperationException("Foreground player not verified.");
        return new[]{p.X,p.Y,c.Right-c.Left,c.Bottom-c.Top};
    }
    public static bool SamePicture(int[] a,int[] b) {return a.Length==4&&b.Length==4&&a[0]==b[0]&&a[1]==b[1]&&a[2]==b[2]&&a[3]==b[3];}
    public static void EscapeFullscreen(IntPtr w,int pid)
    {
        if (!ExactPrimaryClient(PictureGeometry(w,pid)))throw new InvalidOperationException("Only the owned fullscreen player accepts Escape.");
        SendKey(w,pid,IntPtr.Zero,0x1b);
    }
    public static bool ExactPrimaryClient(int[] g) {return g.Length==4&&g[0]==0&&g[1]==0&&g[2]==GetSystemMetrics(0)&&g[3]==GetSystemMetrics(1);}
    public static void ReadPictureChronology(IntPtr w,int pid) { PictureGeometry(w,pid);SendKey(w,pid,IntPtr.Zero,0x76); }
    public static void SeekOwnedStart(IntPtr w,int pid) {PictureGeometry(w,pid);SendKey(w,pid,IntPtr.Zero,0x30);}
    public static int MouseThreshold() { return SettleDouble()-170; }
    public static string ClickPicture(IntPtr window,int pid,int count,char expected,int gap)
    {
        if((count!=1&&count!=2)||(expected!='R'&&expected!='G'&&expected!='B')||gap<1||gap>=MouseThreshold())throw new ArgumentOutOfRangeException("gesture");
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
        ClickLibraryRow(window,pid,x,y);
        if(count==2){System.Threading.Thread.Sleep(gap);ClickLibraryRow(window,pid,x,y);}
        return x+","+y;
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
        foreach($key in @('viora_winui_release_library_offline=passed','viora_gesture_chronology_observed=passed')) {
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
