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
    $env:CLOCK_SHA -cne (@{baseline='a066e2c7eff932a668524974fe0588aeecb94ae2';candidate='040060627b2bf99f89d7beabd0cb9334ce814829'}[$env:CLOCK_ROLE]) -or (git -C $checkout rev-parse HEAD).Trim() -cne $env:CLOCK_SHA -or @(git -C $checkout diff --name-only).Count -ne 0){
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
        $null=[WindowsReleaseDesktop]::ClickRedPicture($player,$appPid,1)
        Start-Sleep -Milliseconds ([WindowsReleaseDesktop]::SettleDouble())
        if(![WindowsReleaseDesktop]::SamePicture($original,[WindowsReleaseDesktop]::PictureGeometry($player,$appPid)) -or !(Get-Control $playerUi $button '全屏' $id)){throw 'Single picture click incorrectly changed window mode.'}
        $single=if(Get-Control $playerUi $button '暂停' 'VioraLocalPlay'){'playing'}elseif(Get-Control $playerUi $button '播放' 'VioraLocalPlay'){'paused'}else{throw 'No observable transport state after single click.'}
        if($single -ceq 'playing'){[WindowsReleaseDesktop]::Key($player,$appPid,0x4b)}
        $null=Wait-For 'paused again prior to picture double click' 3000 {Get-Control $playerUi $button '播放' 'VioraLocalPlay'}
        [WindowsReleaseDesktop]::Key($player,$appPid,0x38)
        Wait-Color 'R' 3000
        Start-Sleep -Milliseconds 300
        $xy=[WindowsReleaseDesktop]::ClickRedPicture($player,$appPid,2)
        Start-Sleep -Milliseconds ([WindowsReleaseDesktop]::SettleDouble())
        $now=[WindowsReleaseDesktop]::PictureGeometry($player,$appPid)
        $inFull=!!(Get-Control $playerUi $button '退出全屏' $id)
        Write-Host "PICTURE_DOUBLE_MEASURE role=$role matrix=${w}x$h SHA=$env:CLOCK_SHA point=$xy before=$original after=$now single_play_state=$single full=$inFull"
        if($role -ceq 'baseline'){
            if($inFull -or ![WindowsReleaseDesktop]::SamePicture($now,$original)){throw 'Stock already responds by changing window geometry; reject this finding.'}
        } else {
            if(!$inFull -or ![WindowsReleaseDesktop]::ExactPrimaryClient($now)){throw 'Double click did not enter true display-filling fullscreen.'}
            if(!(Get-Control $playerUi $button '播放' 'VioraLocalPlay') -or ![WindowsReleaseDesktop]::Color($player,$appPid,'R')){throw 'Double click changed playback instead of only toggling fullscreen.'}
            $null=[WindowsReleaseDesktop]::ClickRedPicture($player,$appPid,2)
            $null=Wait-For 'same paused restored picture after second double click' 4000 {
                (Get-Control $playerUi $button '全屏' $id) -and (Get-Control $playerUi $button '播放' 'VioraLocalPlay') -and [WindowsReleaseDesktop]::SamePicture([WindowsReleaseDesktop]::PictureGeometry($player,$appPid),$original)
            }
            Start-Sleep -Milliseconds ([WindowsReleaseDesktop]::SettleDouble())
            $null=[WindowsReleaseDesktop]::ClickRedPicture($player,$appPid,2)
            $null=Wait-For 'fullscreen in the same HWND prior to real Escape' 3000 {Get-Control $playerUi $button '退出全屏' $id}
            [WindowsReleaseDesktop]::EscapeFullscreen($player,$appPid)
            $null=Wait-For 'same restored foreground local paused red picture after Escape' 4000 {
                (Get-Control $playerUi $button '全屏' $id) -and [WindowsReleaseDesktop]::SamePicture([WindowsReleaseDesktop]::PictureGeometry($player,$appPid),$original) -and
                [WindowsReleaseDesktop]::OwnsLibraryKeyboard($player,$appPid) -and [WindowsReleaseDesktop]::Color($player,$appPid,'R')
            }
        }
        $slider=Get-Control $playerUi ([Windows.Automation.ControlType]::Slider) '播放进度' 'VioraLocalTimeline'
        if(!$slider -or $slider.Current.ProcessId -ne $appPid){throw 'Missing owned timeline control.'}
        $s=$slider.Current.BoundingRectangle
        $x=[int][Math]::Round($s.Left+$s.Width*.5);$y=[int][Math]::Round($s.Top+$s.Height*.5)
        $hit=[Windows.Automation.AutomationElement]::FromPoint([Windows.Point]::new($x,$y))
        $own=$false
        for($i=0;$i -lt 10 -and $hit -and $hit.Current.ProcessId -eq $appPid;$i++){
            if(($hit.GetRuntimeId() -join ',') -ceq ($slider.GetRuntimeId() -join ',')){$own=$true;break}
            $hit=[Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($hit)
        }
        if(!$own) {
            # Some hosted XAML panes provide no point-specific UIA peer. Require an owned
            # point inside only this visible slider, the native HWND and an actual seek.
            $raw=[Windows.Automation.AutomationElement]::FromPoint([Windows.Point]::new($x,$y))
            if(!$raw -or $raw.Current.ProcessId -ne $appPid -or $raw.Current.ControlType.ProgrammaticName -notin @('ControlType.Pane','ControlType.Window','ControlType.Custom') -or
                $s.Width -lt 150 -or $s.Height -lt 8 -or ![WindowsReleaseDesktop]::OwnsLibraryPoint($player,$appPid,$x,$y)){throw 'Unowned or conflicting slider point; no clicks sent.'}
            $ranges=@($playerUi.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Slider)) | Where-Object {
                !$_.Current.IsOffscreen -and $_.Current.IsEnabled -and $_.Current.BoundingRectangle.Contains([Windows.Point]::new($x,$y))
            })
            if($ranges.Count -ne 1 -or ($ranges[0].GetRuntimeId() -join ',') -cne ($slider.GetRuntimeId() -join ',')){throw 'Exact owned timeline is not unique.'}
        }
        $rv=$slider.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
        $v0=$rv.Current.Value
        [WindowsReleaseDesktop]::PointAtLibraryRow($player,$appPid,$x,$y)
        Start-Sleep -Milliseconds 100
        [WindowsReleaseDesktop]::ClickLibraryRow($player,$appPid,$x,$y)
        Start-Sleep -Milliseconds 45
        [WindowsReleaseDesktop]::ClickLibraryRow($player,$appPid,$x,$y)
        Start-Sleep -Milliseconds ([WindowsReleaseDesktop]::SettleDouble())
        $v1=$rv.Current.Value
        if([Math]::Abs($v0-$v1) -lt 100 -or [Math]::Abs($v1 / $rv.Current.Maximum - .5) -gt .12 -or !(Get-Control $playerUi $button '全屏' $id) -or ![WindowsReleaseDesktop]::SamePicture([WindowsReleaseDesktop]::PictureGeometry($player,$appPid),$original)){throw "Owned timeline control double-click was not independent: $v0 -> $v1."}
        Write-Host "PICTURE_CONTROL role=$role timeline_ms=$v0->$v1 window_restored=yes"
        # Open only the caption menu through the normal control. This owned silent fixture
        # has no subtitle track; its disabled row distinguishes a real popup from a tooltip.
        $cap=Get-Control $playerUi $button '字幕' 'VioraLocalCaptions'
        if(!$cap){throw 'Missing native captions button.'}
        [WindowsReleaseDesktop]::Key($player,$appPid,0x38)
        Wait-Color 'R' 3500
        Activate-Button 'owned captions menu' $player $cap
        function Get-OwnedNoCaptions {
            $nameCond=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'当前没有字幕轨道')
            $pidCond=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$appPid)
            $roots=[Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,$pidCond)
            $byRuntimeId=@{}
            foreach($root in $roots){
                foreach($el in $root.FindAll([Windows.Automation.TreeScope]::Descendants,$nameCond)){
                    $p=$el.Current
                    if($p.IsOffscreen -or $p.ProcessId -ne $appPid -or $p.IsEnabled -or $p.ControlType.ProgrammaticName -cne 'ControlType.MenuItem'){continue}
                    $box=$p.BoundingRectangle;$origin=$cap.Current.BoundingRectangle
                    if($box.IsEmpty -or $box.Width -lt 10 -or $box.Height -lt 8 -or
                        $box.Top -lt $origin.Top-100 -or $box.Top -gt $origin.Bottom+140 -or
                        $box.Left -gt $origin.Right+160 -or $box.Right -lt $origin.Left-160){throw 'Matching menu item outside the owned caption anchor.'}
                    $byRuntimeId[$el.GetRuntimeId() -join ',']=$el
                }
            }
            if($byRuntimeId.Count -gt 1){throw 'Multiple distinct disabled caption MenuItem identities.'}
            if($byRuntimeId.Count -eq 1){return @($byRuntimeId.Values)[0]}
        }
        $menu=Wait-For 'actual disabled owned caption menu item' 3500 {Get-OwnedNoCaptions}
        if(!$menu){throw 'Missing caption menu negative control.'}
        $null=[WindowsReleaseDesktop]::ClickRedPicture($player,$appPid,2)
        Start-Sleep -Milliseconds ([WindowsReleaseDesktop]::SettleDouble())
        if((Get-OwnedNoCaptions) -or !(Get-Control $playerUi $button '全屏' $id) -or !(Get-Control $playerUi $button '播放' 'VioraLocalPlay') -or ![WindowsReleaseDesktop]::SamePicture([WindowsReleaseDesktop]::PictureGeometry($player,$appPid),$original)){
            throw 'Menu light-dismiss leaked picture fullscreen or failed to dismiss.'
        }
        Write-Host "PICTURE_MENU role=$role owned_disabled_caption_row=yes dismissed=yes underlying_fullscreen=no"
        Write-Output 'viora_picture_double_observed=passed'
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
    public static string ClickRedPicture(IntPtr window,int pid,int count)
    {
        if(count!=1&&count!=2)throw new ArgumentOutOfRangeException("count");
        var g=PictureGeometry(window,pid);
        int x=0,y=0; bool found=false;
        IntPtr dc=GetDC(IntPtr.Zero);
        if(dc==IntPtr.Zero)throw new InvalidOperationException("Cannot sample target.");
        try{
          foreach (var xp in new[]{38,62,50}) { foreach (var yp in new[]{38,62,50}) {
            var tx=g[0]+g[2]*xp/100;var ty=g[1]+g[3]*yp/100;
            if(!OwnsLibraryPoint(window,pid,tx,ty))continue;
            uint c=GetPixel(dc,tx,ty);
            if(c!=uint.MaxValue&&MatchesFixturePixel('R',c&255,(c>>8)&255,(c>>16)&255)){ x=tx;y=ty;found=true;break; }
          } if(found)break; }
        }finally{ReleaseDC(IntPtr.Zero,dc);}
        if(!found)throw new InvalidOperationException("No verified red target among known frame locations.");
        if(!OwnsLibraryPoint(window,pid,x,y)||!Color(window,pid,'R'))throw new InvalidOperationException("Expected owned red playing surface.");
        PointAtLibraryRow(window,pid,x,y);
        System.Threading.Thread.Sleep(100);
        dc=GetDC(IntPtr.Zero); uint px;
        if(dc==IntPtr.Zero)throw new InvalidOperationException("Cannot sample owned point.");
        try{px=GetPixel(dc,x,y);}finally{ReleaseDC(IntPtr.Zero,dc);}
        if(!MatchesFixturePixel('R',px&255,(px>>8)&255,(px>>16)&255))throw new InvalidOperationException("Click point was not unobstructed decoded red picture.");
        ClickLibraryRow(window,pid,x,y);
        if(count==2){System.Threading.Thread.Sleep(Math.Min(50,SettleDouble()/8));ClickLibraryRow(window,pid,x,y);}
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
        foreach($key in @('viora_winui_release_library_offline=passed','viora_picture_double_observed=passed')) {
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
