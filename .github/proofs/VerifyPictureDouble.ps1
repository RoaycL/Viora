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
        $i=0
        function PrintCase([string]$case,[int]$index){
            [WindowsReleaseDesktop]::ReadPictureChronology($player,$appPid)
            $path=Join-Path (Join-Path $scratch 'Temp') "viora-gesture-chronology-$index.txt"
            $null=Wait-For 'fresh completed timestamp snapshot' 2500 {Test-Path -LiteralPath $path}
            $trace=@(Get-Content -LiteralPath $path)
            if($trace.Count -lt 6 -or $trace[0] -notmatch '^frequency=(\d+)$'){throw 'Missing frequency.'}
            $freq=[long]$Matches[1];$from=1
            for($k=1;$k -lt $trace.Count;$k++){if($trace[$k].Contains(' key Number0 ')){$from=$k}}
            $tail=@($trace[$from..($trace.Count-1)]);$first=[long]($tail[0].Split(' ')[0])
            foreach($line in $tail){$st=[long]($line.Split(' ')[0]);$ms=[Math]::Round(1000.0*($st-$first)/$freq,2);Write-Host "INPUT_STAMP $case +${ms}ms $line"}
            foreach($needle in @('PointerPressed','PointerReleased','Tapped kind=Mouse','end snapshot')){if(-not ($tail -match [regex]::Escape($needle))){throw "Missing event $needle for $case"}}
            if($case -cne 'double' -and -not ($tail -match 'key K msgMs=')){throw "No key timestamp $case"}
            Write-Host "INPUT_STATE $case name=$(PlayLabel) pos=$(Val) diagnostic_only=yes"
        }
        $original=[WindowsReleaseDesktop]::PictureGeometry($player,$appPid)
        foreach($case in @('plainMouseKey','plainKeyMouse','spacedMouseKey','spacedKeyMouse','markedMouseKey','markedKeyMouse','tieMouseKey','tieKeyMouse','double')){
            if((PlayLabel) -ceq 'playing'){[WindowsReleaseDesktop]::Key($player,$appPid,0x4b);$null=Wait-For 'paused for new timestamp group' 2000 {(PlayLabel) -ceq 'paused'}}
            [WindowsReleaseDesktop]::SeekOwnedStart($player,$appPid);Wait-Color 'B' 3500
            $null=Wait-For 'blue stationary origin' 2000 {(PlayLabel) -ceq 'paused' -and (Val) -lt 80}
            Start-Sleep -Milliseconds ([WindowsReleaseDesktop]::SettleDouble())
            if($case -ceq 'double'){
                $null=[WindowsReleaseDesktop]::ClickPicture($player,$appPid,2,'B',360)
                $null=Wait-For 'double-click fullscreen plus unchanged pause' 3000 {(Get-Control $playerUi $button '退出全屏' $id) -and (PlayLabel) -ceq 'paused'}
                Start-Sleep -Milliseconds ([WindowsReleaseDesktop]::SettleDouble())
            }else{
                $ticket=[WindowsReleaseDesktop]::PairStamp($player,$appPid,$case)
                Write-Host "INPUT_SENT $case $ticket"
                Start-Sleep -Milliseconds ([WindowsReleaseDesktop]::SettleDouble()+160)
            }
            $i++; PrintCase $case $i
            if($case -ceq 'double'){[WindowsReleaseDesktop]::EscapeFullscreen($player,$appPid);$null=Wait-For 'restored before close' 3000 { (Get-Control $playerUi $button '全屏' $id) -and [WindowsReleaseDesktop]::SamePicture([WindowsReleaseDesktop]::PictureGeometry($player,$appPid),$original) }}
        }
        if(![WindowsReleaseDesktop]::WrapExamples()){throw '32-bit modular timestamp arithmetic failed.'}
        Write-Host 'INPUT_WRAP deterministic math tests across unsigned/signed boundaries passed; not a real machine rollover'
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
        var pt=PreparePicture(window,pid,expected);int x=pt[0],y=pt[1];
        ClickLibraryRow(window,pid,x,y);
        if(count==2){System.Threading.Thread.Sleep(gap);ClickLibraryRow(window,pid,x,y);}
        return x+","+y;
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
    [DllImport("kernel32")] private static extern ulong GetTickCount64();
    public static bool WrapExamples(){
        return unchecked((int)(2u-0xfffffffdu))==5 && unchecked((int)(0xfffffffdu-2u))==-5 &&
            unchecked((int)(0x80000001u-0x7ffffffeu))==3 && unchecked((int)(17u-17u))==0;
    }
    public static string PairStamp(IntPtr w,int pid,string name){
        if(name!="plainMouseKey"&&name!="plainKeyMouse"&&name!="spacedMouseKey"&&name!="spacedKeyMouse"&&name!="markedMouseKey"&&name!="markedKeyMouse"&&name!="tieMouseKey"&&name!="tieKeyMouse")throw new ArgumentException("Unknown fixed pair.");
        var pt=PreparePicture(w,pid,'B');var x=pt[0];var y=pt[1];
        bool keyFirst=name.EndsWith("KeyMouse",StringComparison.Ordinal), marked=name.StartsWith("marked",StringComparison.Ordinal), spaced=name.StartsWith("spaced",StringComparison.Ordinal);
        var ticket=""; uint first=unchecked((uint)(GetTickCount64()-173)),second=unchecked(first+47u);
        for(int i=0;i<2;i++){
            bool key=i==0?keyFirst:!keyFirst;
            if(i==1&&spaced)System.Threading.Thread.Sleep(45);
            Point cursor;if(!GetCursorPos(out cursor)||cursor.X!=x||cursor.Y!=y||!OwnsLibraryPoint(w,pid,x,y)||!OwnsLibraryKeyboard(w,pid)||Title(w)!="Viora · 本地播放预览"||!InputDesktopReady())throw new InvalidOperationException("Input not owned.");
            foreach(int k in new[]{1,0x4b,0x10,0x11,0x12,0x5b,0x5c})if(GetAsyncKeyState(k)<0)throw new InvalidOperationException("Held key or button.");
            uint stamp=name.StartsWith("tie",StringComparison.Ordinal)?first:(marked?(i==0?first:second):0);
            var pair=key?new[]{KeyboardInput(0x4b,false),KeyboardInput(0x4b,true)}:new[]{new Input{Data=new InputData{Mouse=new MouseData{Flags=2}}},new Input{Data=new InputData{Mouse=new MouseData{Flags=4}}}};
            for(int n=0;n<2;n++){if(key)pair[n].Data.Key.Time=stamp;else pair[n].Data.Mouse.Time=stamp;}
            int bytes=System.Runtime.InteropServices.Marshal.SizeOf(typeof(Input));if(IntPtr.Size!=8||bytes!=40)throw new InvalidOperationException("Unexpected pointer ABI.");
            var before=GetTickCount64();var q0=System.Diagnostics.Stopwatch.GetTimestamp();
            var sent=SendInput(2,pair,bytes);var q1=System.Diagnostics.Stopwatch.GetTimestamp();var after=GetTickCount64();
            if(sent!=2){if(sent==1&&OwnsLibraryPoint(w,pid,x,y)&&OwnsLibraryKeyboard(w,pid))SendInput(1,new[]{pair[1]},bytes);throw new InvalidOperationException("Input incomplete; no retry.");}
            ticket+=(i==0?"":" ")+(key?"K":"M")+":tag="+stamp+",bootLo="+before+",bootHi="+after+",qLo="+q0+",qHi="+q1;
        }
        return ticket;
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
