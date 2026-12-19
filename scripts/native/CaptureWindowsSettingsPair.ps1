[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Prepare','Capture')][string]$Phase,
    [Parameter(Mandatory)][string]$Stable, [Parameter(Mandatory)][string]$Native,
    [Parameter(Mandatory)][string]$Tools)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_REF -cne 'refs/heads/native/review-settings-infotip-open-baseline-d400a482' -or
    $env:GITHUB_JOB -cne 'settings-infotip-open-baseline') { throw 'This test only supports the exact isolated hosted Windows job.' }

$legacySha = 'bff4dbf6e10d79bee4f220e919477af76dce3feb'
$nativeSha = 'd400a482f3b6d7baf5629560de6d40187a65d57b'
function Get-ExactCheckout([string]$Path, [string]$Sha) {
    $full = (Resolve-Path -LiteralPath $Path).Path
    $observed = (git -C $full rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $observed -cne $Sha -or
        -not $full.StartsWith(([IO.Path]::GetFullPath($env:GITHUB_WORKSPACE).TrimEnd('\') + '\'),
            [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected disposable fixture checkout.' }
    return $full
}
$Stable = Get-ExactCheckout $Stable $legacySha
$Native = Get-ExactCheckout $Native $nativeSha
$Tools = Get-ExactCheckout $Tools '951044748ffbd590720ce5198d74a5df7437820b'
function Replace-Exact([string]$Before, [string]$Anchor, [string]$Replacement) {
    if ([regex]::Matches($Before, [regex]::Escape($Anchor)).Count -ne 1) { throw 'Fixture hook anchor changed.' }
    return $Before.Replace($Anchor, $Replacement)
}
$utf8 = [Text.UTF8Encoding]::new($false)
if ($Phase -ceq 'Prepare') {
    function Edit-Checkout([string]$Checkout, [string]$File, [string]$Anchor, [string]$Replacement) {
        $path = Join-Path $Checkout $File
        $original = [IO.File]::ReadAllText($path, $utf8)
        $ending = if ($original.Contains("`r`n")) { "`r`n" } else { "`n" }
        $lf = $original.Replace("`r`n", "`n")
        [IO.File]::WriteAllText($path, ((Replace-Exact $lf $Anchor $Replacement).Replace("`n", $ending)), $utf8)
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'windows_legacy_settings_pair.dart') -Destination (Join-Path $Stable 'lib\ci_settings_pair.dart')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'WindowsSettingsPairProof.cs') -Destination (Join-Path $Native 'native\windows\SettingsPairProof.cs')
    Edit-Checkout $Stable 'lib\main.dart' "import 'app/app.dart';" @'
import 'app/app.dart';
import 'ci_settings_pair.dart' as settings_probe;
'@
    Edit-Checkout $Stable 'lib\main.dart' '  final container = ProviderContainer();' '  final container = settings_probe.makeSettingsContainer();'
    Edit-Checkout $Stable 'lib\app\router.dart' "import 'shell.dart';" @'
import 'shell.dart';
import '../ci_settings_pair.dart' as settings_probe;
'@
    Edit-Checkout $Stable 'lib\app\router.dart' '    navigatorKey: rootNavigatorKey,' @'
    navigatorKey: rootNavigatorKey,
    initialLocation: settings_probe.settingsProbeActive ? '/settings' : null,
'@
    Edit-Checkout $Stable 'lib\features\settings\settings_page.dart' "import 'support_actions.dart';" @'
import 'support_actions.dart';
import '../../ci_settings_pair.dart' as settings_probe;
'@
    Edit-Checkout $Stable 'lib\features\settings\settings_page.dart' '  _Category _category = _Category.playback;' @'
  _Category _category = _Category.playback;
  final _pairSubtitle = GlobalKey();
  final _pairPanel = GlobalKey();
'@
    Edit-Checkout $Stable 'lib\features\settings\settings_page.dart' '          VChoice<SubtitlePreference>(' @'
          VChoice<SubtitlePreference>(
            key: _pairSubtitle,
'@
    Edit-Checkout $Stable 'lib\features\settings\settings_page.dart' '    final current = _category.index.clamp(0, sections.length - 1);' @'
    final current = _category.index.clamp(0, sections.length - 1);
    if (settings_probe.settingsProbeActive) {
      settings_probe.observeSettings(context, _pairSubtitle, _pairPanel,
          () => mounted && _category == _Category.playback &&
              ref.read(configProvider).playback.subtitlePreference == SubtitlePreference.auto);
    }
'@
    Edit-Checkout $Stable 'lib\features\settings\settings_page.dart' '              child: Glass(' @'
              child: Glass(
                key: _pairPanel,
'@
    Edit-Checkout $Native 'native\windows\App.xaml.cs' '        var arguments = System.Environment.GetCommandLineArgs();' @'
        if (SettingsPairProfile() is { } settingsProofProfile)
        {
            RunSettingsPair(settingsProofProfile);
            return;
        }
        var arguments = System.Environment.GetCommandLineArgs();
'@
    return
}

foreach ($kind in @([Environment+SpecialFolder]::ApplicationData, [Environment+SpecialFolder]::LocalApplicationData)) {
    $known = [Environment]::GetFolderPath($kind)
    $userRoot = [IO.Path]::GetFullPath($env:USERPROFILE).TrimEnd('\') + '\'
    if ([string]::IsNullOrWhiteSpace($known) -or -not $known.StartsWith($userRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Expected clean known folders on only the hosted runner.'
    }
    foreach ($name in @('Viora', 'Viora.NativePreview', 'Viora.Native.Windows')) {
        if (Test-Path -LiteralPath (Join-Path $known $name)) { throw 'A known-folder fixture profile is not fresh.' }
    }
}
if (Get-Process -Name 'Viora','Viora.Native.Windows' -ErrorAction SilentlyContinue) { throw 'Expected no other Viora windows.' }
$sync = Join-Path $env:RUNNER_TEMP 'viora-settings-pair-control'
$out = Join-Path $env:RUNNER_TEMP 'viora-settings-pair-evidence'
foreach ($folder in @($sync,$out)) {
    if (Test-Path -LiteralPath $folder) { throw 'Fixture folder is not fresh.' }
    [void](New-Item -ItemType Directory -Path $folder)
}
Add-Type -Path @((Join-Path $Tools 'scripts\native\WindowsReleaseDesktop.cs'),
    (Join-Path $PSScriptRoot 'WindowsTipPairCapture.cs')) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
Add-Type -AssemblyName System.Drawing

function Wait-OwnedProof([Diagnostics.Process]$Owner, [string]$File, [int]$Seconds) {
    $age = [Diagnostics.Stopwatch]::StartNew()
    while ($age.Elapsed.TotalSeconds -lt $Seconds) {
        $Owner.Refresh()
        if ($Owner.HasExited) { throw "Owned shape process exited before $([IO.Path]::GetFileName($File)); exit=$($Owner.ExitCode)." }
        if (Test-Path -LiteralPath $File -PathType Leaf) {
            $id = [IO.File]::ReadAllText($File).Trim()
            if ($id -cnotmatch '^[1-9][0-9]{0,8}$' -or [int]$id -ne $Owner.Id) { throw 'Wrong owned window proof identity.' }
            return
        }
        Start-Sleep -Milliseconds 125
    }
    throw "No owned Settings marker: $([IO.Path]::GetFileName($File))."
}
$manifest = [Collections.Generic.List[object]]::new()
function Save-OwnedSettingsPair([Diagnostics.Process]$Owner, [string]$Title, [string]$Renderer, [string]$Sha, [string]$Temp) {
    $windows = @([WindowsReleaseDesktop]::Windows() | Where-Object {
        [WindowsReleaseDesktop]::Owns($_, $Owner.Id) -and [WindowsReleaseDesktop]::Title($_) -ceq $Title
    })
    if ($windows.Count -ne 1) { throw "Expected one owned $Renderer Settings window." }
    $win = $windows[0]
    [void][WindowsReleaseDesktop]::ShowWindow($win, 9)
    [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
    foreach ($size in @(@{w=960;h=540}, @{w=1600;h=900})) {
        $exact = $false
        for ($i = 0; $i -lt 3; $i++) {
            [WindowsTipPairCapture]::Resize($win, $Owner.Id, $size.w, $size.h)
            Start-Sleep -Milliseconds 350
            if ([WindowsTipPairCapture]::HasClientSize($win, $Owner.Id, $size.w, $size.h)) {
                $exact = $true
                break
            }
        }
        if (-not $exact) { throw "Exact viewport unavailable for $Renderer." }
        Start-Sleep -Milliseconds 650
        $sizeTag = "$($size.w)x$($size.h)"
        $req = Join-Path $Temp "$Renderer-settings-request-$sizeTag"
        $done = Join-Path $Temp "$Renderer-settings-state-$sizeTag"
        [IO.File]::WriteAllText($req, '1')
        $wait = [Diagnostics.Stopwatch]::StartNew()
        while (-not (Test-Path -LiteralPath $done -PathType Leaf)) {
            if ($Owner.HasExited -or $wait.Elapsed.TotalSeconds -gt 10) {
                throw "Exact matched neutral Settings state missing: $Renderer $sizeTag."
            }
            Start-Sleep -Milliseconds 100
        }
        $state = [IO.File]::ReadAllText($done) | ConvertFrom-Json
        if ($state.pid -ne $Owner.Id -or $state.width -ne $size.w -or $state.height -ne $size.h -or
            $state.dpi -ne 96 -or $state.route -cne '/settings' -or $state.category -cne 'playback' -or
            $state.choice -cne 'auto' -or -not $state.neutralChoice) { throw "Mismatched Settings proof state." }
        $panel = $state.panel
        $subtitle = $state.subtitle
        $scale = [Math]::Max(.6, $size.w / 2240)
        if ($panel.x -lt 550 * $scale -or $panel.x -gt 585 * $scale -or
            $panel.y -lt 100 * $scale -or $panel.y -gt 170 * $scale -or
            $subtitle.x -lt $panel.x -or $subtitle.y -lt $panel.y -or
            $subtitle.y + $subtitle.height -gt $panel.y + $panel.height -or
            $subtitle.height -le 20 -or $subtitle.width -le 100) { throw "Unexpected captured panel and subtitle geometry." }
        if ($null -eq $state.anchor -or $state.anchor.width -lt 8 -or $state.anchor.height -lt 8) {
            throw 'No actual mounted subtitle InfoTip anchor.'
        }
        $client=[WindowsTipPairCapture]::ClientOnScreen($win,$Owner.Id,$size.w,$size.h,$false)
        $ax = [int][Math]::Floor($state.anchor.x + $state.anchor.width*.5)
        $ay = [int][Math]::Floor($state.anchor.y + $state.anchor.height*.5)
        $parkX=$ax+32
        if (-not $client.Contains($client.Left+$parkX,$client.Top+$ay) -or
            -not $client.Contains($client.Left+$ax,$client.Top+$ay)) { throw 'Unsafe InfoTip pointer targets.' }
        [WindowsReleaseDesktop]::PointAtLibraryRow($win,$Owner.Id,$client.Left+$parkX,$client.Top+$ay)
        $closedReq=Join-Path $Temp "$Renderer-settings-closed-request-$sizeTag"
        $closedDone=Join-Path $Temp "$Renderer-settings-closed-$sizeTag"
        [IO.File]::WriteAllText($closedReq,'owned-pointer-outside-anchor')
        $closedClock=[Diagnostics.Stopwatch]::StartNew()
        while (-not (Test-Path -LiteralPath $closedDone -PathType Leaf)) {
            if ($Owner.HasExited -or $closedClock.Elapsed.TotalSeconds -gt 5) {
                throw "No independent closed presenter state: $Renderer $sizeTag."
            }
            Start-Sleep -Milliseconds 35
        }
        $closedState=([IO.File]::ReadAllText($closedDone)|ConvertFrom-Json)
        if ($closedState.pid -ne $Owner.Id -or $closedState.width -ne $size.w -or $closedState.height -ne $size.h -or
            $closedState.dpi -ne 96 -or $closedState.visibleKnownText) { throw 'Actual closed presenter identity failed.' }
        Start-Sleep -Milliseconds 200
        $closed=[WindowsTipPairCapture]::Capture($win,$Owner.Id,$size.w,$size.h,$false)
        $opened=$null
        try {
            [WindowsReleaseDesktop]::PointAtLibraryRow($win,$Owner.Id,$client.Left+$ax,$client.Top+$ay)
            $hoverReq=Join-Path $Temp "$Renderer-settings-hover-request-$sizeTag"
            $hoverDone=Join-Path $Temp "$Renderer-settings-hover-$sizeTag"
            [IO.File]::WriteAllText($hoverReq,'native-pointer-only')
            $clock=[Diagnostics.Stopwatch]::StartNew()
            while (-not (Test-Path -LiteralPath $hoverDone -PathType Leaf)) {
                if ($Owner.HasExited -or $clock.Elapsed.TotalSeconds -gt 6) {
                    throw "Exact tooltip did not open from real pointer hover: $Renderer $sizeTag."
                }
                Start-Sleep -Milliseconds 40
            }
            $hover=([IO.File]::ReadAllText($hoverDone) | ConvertFrom-Json)
            if ($hover.pid -ne $Owner.Id -or $hover.width -ne $size.w -or $hover.height -ne $size.h -or
                $hover.dpi -ne 96 -or -not $hover.visibleKnownText -or $hover.nativeAlternateOpen -or
                [Math]::Abs($hover.anchor.x-$state.anchor.x) -gt .5 -or [Math]::Abs($hover.anchor.y-$state.anchor.y) -gt .5) {
                throw 'Reproduced hover does not own the same true subtitle anchor/state.'
            }
            Write-Host ("VIORA_SETTINGS_INFOTIP_OBSERVED: " + ([ordered]@{ renderer=$Renderer; size=$sizeTag;
                x=$ax; y=$ay; body=$hover.body; knownOpen=$true }|ConvertTo-Json -Depth 5 -Compress))
            # Read-only settle of the same genuine hover. Retain every pixel threshold,
            # original owner and fixed mouse position; never reopen or send another event.
            $frames=[Diagnostics.Stopwatch]::StartNew()
            $change=$null; $reason='no observed frame'
            do {
                Start-Sleep -Milliseconds 150
                $opened=[WindowsTipPairCapture]::Capture($win,$Owner.Id,$size.w,$size.h,$true)
                try { $change=[WindowsTipPairCapture]::Diff($closed,$opened,$ax,$ay) }
                catch {
                    $reason=$_.Exception.GetBaseException().Message
                    $opened.Dispose(); $opened=$null
                }
            } while ($null -eq $change -and $frames.Elapsed.TotalMilliseconds -lt 1350)
            if ($null -eq $change) { throw "Same hover had no qualifying pixel frame: $Renderer $sizeTag; $reason" }
            $stillReq=Join-Path $Temp "$Renderer-settings-still-open-request-$sizeTag"
            $still=Join-Path $Temp "$Renderer-settings-still-open-$sizeTag"
            [IO.File]::WriteAllText($stillReq,'witness-same-open-after-screen-capture')
            $readback=[Diagnostics.Stopwatch]::StartNew()
            while (-not (Test-Path -LiteralPath $still -PathType Leaf)) {
                if ($Owner.HasExited -or $readback.Elapsed.TotalMilliseconds -gt 2200) {
                    throw "Tooltip could not be independently confirmed open after its pixel capture: $Renderer $sizeTag."
                }
                Start-Sleep -Milliseconds 35
            }
            $observed=([IO.File]::ReadAllText($still)|ConvertFrom-Json)
            if($observed.pid -ne $Owner.Id -or $observed.width -ne $size.w -or
               $observed.height -ne $size.h -or $observed.dpi -ne 96 -or -not $observed.visibleKnownText -or
               $observed.nativeAlternateOpen) { throw 'Exact popup confirmation was lost after capture.' }
            $png="$Renderer-settings-playback-$sizeTag.png"
            $path=Join-Path $out $png
            $opened.Save($path,[Drawing.Imaging.ImageFormat]::Png)
            $closed.Save((Join-Path $out "$Renderer-settings-playback-closed-$sizeTag.png"),[Drawing.Imaging.ImageFormat]::Png)
        } finally {
            if ($null -ne $opened) { $opened.Dispose() }
            $closed.Dispose()
        }
        [WindowsReleaseDesktop]::PointAtLibraryRow($win,$Owner.Id,$client.Left+$parkX,$client.Top+$ay)
        Start-Sleep -Milliseconds 280
        $openedMetrics=$null
        if ($Renderer -ceq 'winui') { $openedMetrics=$hover.shell }
        $manifest.Add([ordered]@{ renderer=$Renderer; source_sha=$Sha; width=$size.w; height=$size.h; dpi=96;
            full_client=$true; route='/settings'; category='playback'; choice='auto'; choice_neutral=$true;
            panel=$panel; subtitle=$subtitle; anchor=$hover.anchor; body=$hover.body; native_shell=$openedMetrics;
            pixel_difference=$change; mode='actual pointer hover'; measured_copy='renderer-specific admitted visible copy';
            file=$png; file_sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() })
        Write-Host ("VIORA_SETTINGS_INFOTIP_OPEN_PAIR: " + (($manifest[$manifest.Count-1]) | ConvertTo-Json -Depth 6 -Compress))
    }
}
$desktop = [WindowsTipPairCapture+CaptureDesktop]::new()
try {
    $legacyBuild = Join-Path $Stable 'build\windows\x64\runner\Release'
    $nativeBuild = Join-Path $Native 'native\windows\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64'
    $cases = @(
        @{ renderer='flutter'; file='Viora.exe'; dir=$legacyBuild; title='Viora'; sha=$legacySha },
        @{ renderer='winui'; file='Viora.Native.Windows.exe'; dir=$nativeBuild; title='Viora owned Settings parity'; sha=$nativeSha }
    )
    $failures=[Collections.Generic.List[string]]::new()
    foreach ($case in $cases) {
        $tag = $case.renderer
        $profile = Join-Path $sync "$tag-profile"
        $temp = Join-Path $profile 'Temp'
        [void](New-Item -ItemType Directory -Path $temp -Force)
        [IO.File]::WriteAllText((Join-Path $temp 'fixture-only'), 'owned settings only')
        $app = Join-Path $case.dir $case.file
        if (-not (Test-Path -LiteralPath $app -PathType Leaf)) { throw 'Expected the exact isolated settings proof executable.' }
        $owned = [WindowsReleaseDesktop+Launch]::new($app,$case.dir,$profile)
        try {
            $process = $owned.Process
            Wait-OwnedProof $process (Join-Path $temp "$tag-settings-ready") 25
            Save-OwnedSettingsPair $process $case.title $tag $case.sha $temp
            [IO.File]::WriteAllText((Join-Path $temp "$tag-settings-done"), 'captured')
            Wait-OwnedProof $process (Join-Path $temp "$tag-settings-confirmed") 6
            [void]$process.CloseMainWindow()
            [void]$process.WaitForExit(3000)
        } catch {
            $failures.Add(($tag + ': ' + $_.Exception.GetBaseException().Message))
            Write-Host "VIORA_SETTINGS_INFOTIP_UNVERIFIED: $tag $($_.Exception.GetBaseException().Message)"
        } finally { $owned.Dispose() }
    }
    if ($manifest.Count -ne 4 -or $failures.Count -ne 0) {
        throw ('Expected both exact opened hovers at both sizes; ' + ($failures -join ' | '))
    }
    $evidence = [ordered]@{ scope='actual opened subtitle InfoTip on Playback Settings; neutral Auto selection';
        production_route=$true; application_hooks='isolated selection and observation only';
        real_media_or_accounts=$false; install_or_release=$false;
        captures=@($manifest.ToArray()) }
    [IO.File]::WriteAllText((Join-Path $out 'settings-playback-capture.json'),($evidence | ConvertTo-Json -Depth 7),$utf8)
} finally { $desktop.Dispose() }
