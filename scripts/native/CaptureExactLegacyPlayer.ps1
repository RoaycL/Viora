[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Build','Measure')][string]$Phase)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$legacySha='bff4dbf6e10d79bee4f220e919477af76dce3feb'
$nativeSha='d4e89143745a065216f3572b7ca0a76c197c137d'
$fixtureSha='bcee013714d5084fc8bcf41a654e66e982d1c25259c563d651d8c7e8ce1c6c87'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
   $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
   $env:GITHUB_REF -cne 'refs/heads/native/review-legacy-player-render-v0178' -or
   $env:GITHUB_EVENT_NAME -cne 'push' -or $env:GITHUB_JOB -cne 'exact-legacy-player') {
    throw 'Legacy player proof only runs on the exact disposable hosted job.'
}
$repo=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$legacy=(Resolve-Path -LiteralPath (Join-Path $repo 'legacy-reference')).Path
$head=(git -C $legacy rev-parse HEAD).Trim()
if($LASTEXITCODE -ne 0 -or $head -cne $legacySha) { throw 'Legacy checkout not pinned.' }
function Replace-Exact([string]$Text,[string]$Anchor,[string]$With) {
    if([regex]::Matches($Text,[regex]::Escape($Anchor)).Count -ne 1) { throw 'Legacy bootstrap anchor changed.' }
    return $Text.Replace($Anchor,$With)
}
$utf8=[Text.UTF8Encoding]::new($false)
if($Phase -eq 'Build') {
    if(@(git -C $legacy status --porcelain).Count -ne 0) { throw 'Legacy build source is not initially clean.' }
    $helper=Join-Path $PSScriptRoot 'windows_legacy_owned_player.dart'
    [IO.File]::WriteAllText((Join-Path $legacy 'lib\ci_owned_player_fixture.dart'),[IO.File]::ReadAllText($helper),$utf8)
    $main=[IO.File]::ReadAllText((Join-Path $legacy 'lib\main.dart'))
    $main="import 'ci_owned_player_fixture.dart' as owned;" + [char]10 + $main
    $main=Replace-Exact $main 'await DesktopTray.instance.init();' ('await DesktopTray.instance.init();' + [char]10 + '  await DesktopTray.instance.setCloseToTray(false);')
    $main=Replace-Exact $main 'final container = ProviderContainer();' 'final container = await owned.makeContainer();'
    [IO.File]::WriteAllText((Join-Path $legacy 'lib\ci_owned_player_main.dart'),$main,$utf8)
    $routerPath=Join-Path $legacy 'lib\app\router.dart'
    $router=[IO.File]::ReadAllText($routerPath)
    $router=Replace-Exact $router 'return GoRouter(' ("return GoRouter(" + [char]10 +
        "    initialLocation: '/play/fixture-player/fixture-owned-video?source=fixture-offline-mp4&pos=2718',")
    [IO.File]::WriteAllText($routerPath,$router,$utf8)
    Push-Location -LiteralPath $legacy
    try {
        flutter pub get --enforce-lockfile
        if($LASTEXITCODE -ne 0){exit $LASTEXITCODE}
        flutter build windows --release --no-pub --target lib/ci_owned_player_main.dart
        if($LASTEXITCODE -ne 0){exit $LASTEXITCODE}
        $changed=@(git diff --name-only)
        if($changed.Count -ne 1 -or $changed[0] -cne 'lib/app/router.dart'){
            throw 'The copied legacy renderer or another tracked source was changed during the scratch build.'
        }
    } finally { Pop-Location }
    exit 0
}

if($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
   [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0) {throw 'Expected the isolated hosted STA display.'}
foreach($kind in @([Environment+SpecialFolder]::ApplicationData,[Environment+SpecialFolder]::LocalApplicationData)){
    $known=[Environment]::GetFolderPath($kind)
    $user=[IO.Path]::GetFullPath($env:USERPROFILE).TrimEnd('\')+'\'
    if(-not $known.StartsWith($user,[StringComparison]::OrdinalIgnoreCase)){throw 'Runner profile not isolated.'}
    foreach($name in @('Viora','Viora.NativePreview','Viora.Native.Windows')){
        if(Test-Path -LiteralPath (Join-Path $known $name)){throw 'A Viora profile already exists.'}
    }
}
if(Get-Process -Name 'Viora','Viora.Native.Windows' -ErrorAction SilentlyContinue){throw 'Unowned Viora process.'}
$control=Join-Path $env:RUNNER_TEMP 'viora-legacy-player-control'
$out=Join-Path $env:RUNNER_TEMP 'viora-exact-legacy-player'
$nativeDir=Join-Path $env:RUNNER_TEMP 'known-native-player-evidence'
foreach($p in @($control,$out)){if(Test-Path -LiteralPath $p){throw 'Proof paths are not fresh.'};[void](New-Item -ItemType Directory $p)}
$profile=Join-Path $control 'flutter-profile'
$profileTemp=Join-Path $profile 'Temp'
[void](New-Item -ItemType Directory -Path $profileTemp -Force)
[IO.File]::WriteAllText((Join-Path $profileTemp 'proof-sentinel'),'isolated-hosted-player-proof-v1',$utf8)
$asset=Join-Path $repo 'native\fixtures\windows-release-ui.mp4.b64'
if((Get-Item -LiteralPath $asset).Length -gt 24576){throw 'Unexpected fixture length.'}
$file=Join-Path $profileTemp 'Viora offline synthetic chapters.mp4'
[IO.File]::WriteAllBytes($file,[Convert]::FromBase64String([IO.File]::ReadAllText($asset)))
if((Get-Item -LiteralPath $file).Length -ne 16029 -or
   (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() -cne $fixtureSha){throw 'Fixture changed.'}

Add-Type -AssemblyName System.Drawing
Add-Type -Path @((Join-Path $PSScriptRoot 'WindowsReleaseDesktop.cs'),(Join-Path $PSScriptRoot 'WindowsExactPlayerHeader.cs')) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
$native=@(foreach($frame in (ConvertFrom-Json ([IO.File]::ReadAllText((Join-Path $nativeDir 'player-header-render.json'))))){ $frame })
if($native.Count -ne 2){throw 'Missing both exact native proof frames.'}
$build=Join-Path $legacy 'build\windows\x64\runner\Release'
$exe=Join-Path $build 'Viora.exe'
if(-not (Test-Path -LiteralPath $exe -PathType Leaf)){throw 'No exact legacy build executable.'}
function Wait-Proof([string]$Name,[Diagnostics.Process]$Owner,[int]$Seconds){
    $limit=[Diagnostics.Stopwatch]::StartNew()
    while($limit.Elapsed.TotalSeconds -lt $Seconds) {
        $Owner.Refresh()
        if($Owner.HasExited){throw 'Owned Flutter process exited before capture.'}
        $errorPath=Join-Path $profileTemp 'fixture-error.json'
        if(Test-Path -LiteralPath $errorPath){
            $failure=ConvertFrom-Json ([IO.File]::ReadAllText($errorPath))
            throw ('Legacy fixture failed: {0}: {1}' -f $failure.kind,$failure.message)
        }
        $path=Join-Path $profileTemp $Name
        if(Test-Path -LiteralPath $path){
            $result=ConvertFrom-Json ([IO.File]::ReadAllText($path))
            if($result.pid -ne $Owner.Id){throw 'Evidence PID was not the launched child.'}
            return $result
        }
        Start-Sleep -Milliseconds 100
    }
    $phases=@('fixture-bootstrap.json','fixture-engine-open.json','flutter-player-ready.json' | Where-Object {
       Test-Path -LiteralPath (Join-Path $profileTemp $_)
    }) -join ','
    throw ('No exact legacy proof {0}; observed {1}.' -f $Name,$phases)
}
$desktop=[WindowsExactPlayerHeader+CaptureDesktop]::new()
$launch=$null
try {
    $launch=[WindowsReleaseDesktop+Launch]::new($exe,$build,$profile)
    $owner=$launch.Process
    $ready=Wait-Proof 'flutter-player-ready.json' $owner 32
    if(-not $ready.mpv){throw 'No real mpv renderer.'}
    $windows=@([WindowsReleaseDesktop]::Windows() | Where-Object {
        [WindowsReleaseDesktop]::Owns($_,$owner.Id) -and [WindowsReleaseDesktop]::Title($_) -ceq 'Viora'
    })
    if($windows.Count -ne 1){throw 'Expected just the exact legacy Viora HWND.'}
    $hwnd=$windows[0]
    [void][WindowsReleaseDesktop]::ShowWindow($hwnd,9)
    [void][WindowsReleaseDesktop]::SetForegroundWindow($hwnd)
    Start-Sleep -Milliseconds 300
    $manifest=@()
    foreach($size in @(@{w=1600;h=900},@{w=960;h=540})) {
        $label='{0}x{1}' -f $size.w,$size.h
        $peer=@($native | Where-Object {$_.width -eq $size.w -and $_.height -eq $size.h})
        if($peer.Count -ne 1 -or $peer[0].runtime_sha -cne $nativeSha -or $peer[0].fixture_sha256 -cne $fixtureSha -or
           $peer[0].chapter -cne 'G' -or $peer[0].position_ms -ne 2718 -or $peer[0].dpi -ne 96 -or
           $peer[0].panel -cne 'closed' -or -not $peer[0].full_client -or $peer[0].png -cne ('winui-player-header-'+$label+'.png')) {
            throw 'Native partner is not the expected fixture pose.'
        }
        $nativePng=Join-Path $nativeDir $peer[0].png
        if((Get-FileHash -Algorithm SHA256 -LiteralPath $nativePng).Hash.ToLowerInvariant() -cne $peer[0].png_sha256){throw 'Native PNG bytes changed.'}
        $exact=$false
        for($i=0;$i -lt 3;$i++){
            [WindowsExactPlayerHeader]::Resize($hwnd,$owner.Id,$size.w,$size.h)
            Start-Sleep -Milliseconds 350
            if([WindowsExactPlayerHeader]::HasClientSize($hwnd,$owner.Id,$size.w,$size.h)){$exact=$true;break}
        }
        if(-not $exact){throw "Legacy refused exact client $label."}
        [IO.File]::WriteAllText((Join-Path $profileTemp ('measure-'+$label)),'1',$utf8)
        $old=Wait-Proof ('flutter-player-'+$label+'.json') $owner 13
        if($old.width -ne $size.w -or $old.height -ne $size.h -or $old.dpi -ne 96 -or -not $old.paused -or
           $old.fixture_sha256 -cne $fixtureSha -or $old.engine -cne 'real mpv' -or $old.local_opens -ne 1 -or
           $old.denied_streams -ne 0 -or $old.rate -ne 1 -or [Math]::Abs($old.position_ms-2718) -gt 42){
            throw 'Legacy pose/fixture/readback not matched.'
        }
        if(-not [WindowsReleaseDesktop]::Color($hwnd,$owner.Id,'G')){throw 'Legacy composited central video was not green.'}
        $legacyPng=Join-Path $out ('flutter-player-header-'+$label+'.png')
        $bitmap=[WindowsExactPlayerHeader]::Capture($hwnd,$owner.Id,$size.w,$size.h)
        $ink=[ordered]@{}
        try {
            foreach($key in @('close','fullscreen','audio','subtitle','more','pip')){
                $r=$old.geometry.$key
                $ink[$key]=[WindowsExactPlayerHeader]::WhiteInk($bitmap,[int][Math]::Ceiling($r.left),[int][Math]::Ceiling($r.top),
                    [int][Math]::Floor($r.width-2),[int][Math]::Floor($r.height-2))
                if($ink[$key] -lt 4){throw "No observed legacy glyph raster for $key."}
            }
            $bitmap.Save($legacyPng,[Drawing.Imaging.ImageFormat]::Png)
        } finally {$bitmap.Dispose()}
        if(-not [WindowsReleaseDesktop]::Color($hwnd,$owner.Id,'G')){throw 'Legacy video changed during the capture.'}
        Copy-Item -LiteralPath $nativePng -Destination (Join-Path $out $peer[0].png)
        $delta=[ordered]@{}
        foreach($key in @('close','fullscreen','audio','subtitle','more','title','clock')){
           $delta[$key]=[Math]::Round($old.geometry.$key.left-$peer[0].screen_relative_dip.$key.left,3)
        }
        $manifest += [ordered]@{
          legacy_sha=$legacySha;native_proof_run=50371817002;native_artifact=17259964588;native=$peer[0];flutter=$old;
          legacy_png=[IO.Path]::GetFileName($legacyPng);legacy_png_sha256=(Get-FileHash -LiteralPath $legacyPng -Algorithm SHA256).Hash.ToLowerInvariant();
          chapter='G';legacy_raster_ink=$ink;old_minus_native_x_dip=$delta;
          limitations='Same clip, green and pause time within 42 ms; not the same decoder or button set. Scratch initial route and real mpv observer; no stock Ctrl+O claim.'
        }
        Write-Host ('VIORA_LEGACY_OWNED_PLAYER: {0} 96 DPI green; mpv {1} ms versus WinUI 2718 ms; dx close={2}, title={3}, clock={4} DIP' -f
          $label,$old.position_ms,$delta.close,$delta.title,$delta.clock)
    }
    [IO.File]::WriteAllText((Join-Path $profileTemp 'capture-done'),'1',$utf8)
    $verified=Wait-Proof 'flutter-player-confirmed.json' $owner 8
    if(-not $verified.paused -or [Math]::Abs($verified.position_ms-2718) -gt 42){throw 'Legacy final pose not confirmed.'}
    if(-not [WindowsReleaseDesktop]::Close($hwnd,$owner.Id) -or -not $owner.WaitForExit(7000)){throw 'Owned legacy process did not exit normally.'}
    ConvertTo-Json -InputObject $manifest -Depth 12 | Set-Content -LiteralPath (Join-Path $out 'matched-player-header.json') -Encoding UTF8
} finally {
    if($null -ne $launch){$launch.Dispose()}
    $desktop.Dispose()
}
Write-Output 'viora_exact_legacy_and_native_player_headers=passed'
