[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{64}\z')][string]$ExpectedStageTree)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_JOB -cne 'ordinary-clock' -or $env:GITHUB_REF -cne 'refs/heads/native/proof-paused-clock-1e128ed') {
    throw 'This proof runs only on the exact disposable hosted Windows worker.'
}
$checkout=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'ordinary-candidate')).Path
if ($env:CLOCK_ROLE -cnotin @('baseline','candidate') -or
    $env:CLOCK_SHA -cne (@{baseline='1e128ed621ce06fd4608752d96f1e0fb39a414cd';candidate='107951ec00241bdd4e8f36c85a9f5a1db26d4ef1'}[$env:CLOCK_ROLE]) -or (git -C $checkout rev-parse HEAD).Trim() -cne $env:CLOCK_SHA -or @(git -C $checkout diff --name-only).Count -ne 0){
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
        # Observe the same visible header peer throughout, with no input after the earlier stock K and 8.
        $text=[Windows.Automation.ControlType]::Text
        $playButton=Get-Control $playerUi $button '播放' 'VioraLocalPlay'
        if (!$playButton -or $playButton.Current.ProcessId -ne $appPid) {throw 'Expected real paused control.'}
        $rootBounds=$playerUi.Current.BoundingRectangle
        $cond=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$text)
        $clockPeers=@($playerUi.FindAll([Windows.Automation.TreeScope]::Descendants,$cond) | Where-Object {
          $b=$_.Current.BoundingRectangle
          $_.Current.ProcessId -eq $appPid -and !$_.Current.IsOffscreen -and $_.Current.Name -cmatch '^\d\d:\d\d$' -and
          $b.Left -gt ($rootBounds.Left+$rootBounds.Width/2) -and $b.Top -lt ($rootBounds.Top+$rootBounds.Height/3)
        })
        if($clockPeers.Count -ne 1){throw "Expected just one visible top-right HH:mm clock; got $($clockPeers.Count)"}
        $clock=$clockPeers[0]
        $initial=$clock.Current.Name
        $begin=[DateTime]::Now
        $fmt='HH:mm'
        $inv=[Globalization.CultureInfo]::InvariantCulture
        if($initial -cne $begin.ToString($fmt,$inv) -and $initial -cne $begin.AddSeconds(-15).ToString($fmt,$inv)){throw "Initial player clock unrelated to wall time: $initial"}
        $deadline=$begin.AddSeconds(75)
        $count=0
        do{
          Start-Sleep -Milliseconds 350
          $now=[DateTime]::Now
          if($now -ge $deadline){throw 'Minute did not turn within the bounded observation window.'}
          if($clock.Current.IsOffscreen -or ![WindowsReleaseDesktop]::OwnsLibraryKeyboard($player,$appPid)){throw 'Owned foreground paused clock lost.'}
          $count++
        }while($now.ToString($fmt,$inv) -ceq $initial -or $now.Second -lt 8)
        $wanted=$now.ToString($fmt,$inv)
        $actual=$clock.Current.Name
        if($env:CLOCK_ROLE -ceq 'baseline' -and $actual -cne $initial){throw "Baseline not reproduced: $initial -> $actual, wall=$wanted"}
        if($env:CLOCK_ROLE -ceq 'candidate' -and $actual -cne $wanted){throw "Candidate stayed stale: $initial -> $actual, wall=$wanted"}
        if(![WindowsReleaseDesktop]::Color($player,$appPid,'R') -or !(Get-Control $playerUi $button '播放' 'VioraLocalPlay')){throw 'Paused fixture/state lost across idle window.'}
        Write-Host "VIORA_PAUSED_CLOCK: $env:CLOCK_ROLE $($env:VIORA_PROOF_W)x$($env:VIORA_PROOF_H) sha=$env:CLOCK_SHA initial=$initial wall=$wanted visible=$actual redPaused=yes inputDuringWait=none samples=$count"
        Write-Output 'viora_release_paused_clock_observed=passed'
'@
$methods=@'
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
$videoMoment="        Write-Host 'Release UI: verify visible playback chapters'"
$videoNew='        [WindowsReleaseDesktop]::SizeContinueClient($player,$appPid,[int]$env:VIORA_PROOF_W,[int]$env:VIORA_PROOF_H)'
$src=Replace-Once $src $videoMoment ($videoNew+[Environment]::NewLine+$videoMoment)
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
        foreach($key in @('viora_winui_release_library_offline=passed','viora_release_paused_clock_observed=passed')) {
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
