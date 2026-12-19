param([Parameter(Mandatory=$true)][ValidateSet('700','900')][string]$Weight)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
    (Get-Process -Id $PID).SessionId -le 0 -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
    $env:GITHUB_REF -cne 'refs/heads/native/review-winui-home-weight-ab' -or
    $env:GITHUB_JOB -cne 'pixels') { throw 'This private proof uses only its exact disposable Windows runner.' }
if (Get-Process -Name 'Viora','Viora.Native.Windows' -ErrorAction SilentlyContinue) { throw 'Unexpected Viora process.' }
$proof = Join-Path $env:RUNNER_TEMP "viora-owned-hero-weight-$Weight"
$images = Join-Path $env:RUNNER_TEMP "viora-hero-weight-images-$Weight"
foreach ($d in $proof,$images) { [void](New-Item -ItemType Directory -Path $d -ErrorAction Stop) }
$env:VIORA_DEBUG_HOME_HERO_TYPOGRAPHY = $proof
$env:VIORA_DEBUG_HERO_WEIGHT = $Weight
if ((git -C helpers rev-parse HEAD).Trim() -cne 'bf114aa9836b68212616c4cb32fb432e6a1d0bc9') { throw 'Unexpected immutable helper checkout.' }
Add-Type -Path @((Resolve-Path 'helpers/scripts/native/WindowsReleaseDesktop.cs').Path,
  (Resolve-Path 'helpers/scripts/native/WindowsExactEmptyHome.cs').Path) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
Add-Type -AssemblyName System.Drawing
$app = (Resolve-Path 'native/windows/bin/x64/Debug/net10.0-windows10.0.26100.0/win-x64/Viora.Native.Windows.exe').Path
$outFile = Join-Path $proof 'winui.out'
$errFile = Join-Path $proof 'winui.err'
$view = $null
$desktop = [WindowsExactEmptyHome+CaptureDesktop]::new()
function Wait-Owned([scriptblock]$Ready, [int]$Seconds, [string]$Message) {
    $age = [Diagnostics.Stopwatch]::StartNew()
    while ($age.Elapsed.TotalSeconds -lt $Seconds) {
        $view.Refresh()
        if ($view.HasExited) { throw "App exited before $Message." }
        if (. $Ready) { return }
        Start-Sleep -Milliseconds 40
    }
    throw "Timed out awaiting $Message."
}
try {
    $view = Start-Process -FilePath $app -WorkingDirectory (Split-Path $app) -PassThru -RedirectStandardOutput $outFile -RedirectStandardError $errFile
    [void]$view.Handle
    $title = 'Viora owned Home headline'
    $find = { @([WindowsReleaseDesktop]::Windows() | Where-Object {
       [WindowsReleaseDesktop]::Owns($_, $view.Id) -and [WindowsReleaseDesktop]::Title($_) -ceq $title
    }) }
    Wait-Owned { @(. $find).Count -eq 1 } 20 'owned unique Home headline'
    $window = @(. $find)[0]
    [void][WindowsReleaseDesktop]::ShowWindow($window, 9)
    [void][WindowsReleaseDesktop]::SetForegroundWindow($window)
    foreach ($size in @(@{w=960;h=540}, @{w=1600;h=900})) {
        $dimensions = "$($size.w)x$($size.h)"
        [WindowsExactEmptyHome]::Resize($window, $view.Id, $size.w, $size.h)
        Wait-Owned { [WindowsExactEmptyHome]::HasClientSize($window, $view.Id, $size.w, $size.h) } 12 "exact $dimensions client"
        foreach ($case in 'short','exact8','long','extreme') {
            $name = "$case-$dimensions"
            $prefix = Join-Path $proof $name
            [IO.File]::WriteAllText("$prefix.start", 'start')
            Wait-Owned { Test-Path -LiteralPath "$prefix.ready" } 20 "$name exact focus and art"
            $detail = Get-Content -LiteralPath "$prefix.json" -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($detail.weightRequest -ne [int]$Weight -or $detail.pid -ne $view.Id -or $detail.width -ne $size.w -or $detail.height -ne $size.h -or
                $detail.tag -cne $case -or $detail.selected -ne 2 -or [Math]::Abs($detail.offset) -gt .3) {
                throw 'App evidence does not match the owned Home state.'
            }
            Start-Sleep -Milliseconds 200
            $image = [WindowsExactEmptyHome]::Capture($window, $view.Id, $size.w, $size.h)
            try {
                $teal = 0
                foreach ($x in 65,72,80,86,92) {
                    foreach ($y in 12,16,20,25,30,35) {
                        $p = $image.GetPixel([int]($size.w * $x / 100),[int]($size.h * $y / 100))
                        if ($p.G -ge 40 -and $p.G -ge $p.B + 9 -and $p.B -ge $p.R + 8) { $teal++ }
                    }
                }
                if ($teal -lt 5) { throw 'Wide owned background was not composed.' }
                $image.Save((Join-Path $images "$name.png"),[Drawing.Imaging.ImageFormat]::Png)
                Copy-Item -LiteralPath "$prefix.json" -Destination (Join-Path $images "$name.json")
            } finally { $image.Dispose() }
            [IO.File]::WriteAllText("$prefix.done", 'done')
            Wait-Owned { (Test-Path -LiteralPath "$prefix.key-ready") -and
                [WindowsReleaseDesktop]::OwnsLibraryKeyboard($window, $view.Id) } 12 "native focus on the exact $name Detail button"
            [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($window, $view.Id)
        }
    }
    if (-not $view.WaitForExit(15000)) { throw 'Home typography failed to finish.' }
    $view.WaitForExit()
    $exit = $view.ExitCode
    $proofLines = @(Get-Content -LiteralPath $outFile)
    $errors = @(Get-Content -LiteralPath $errFile)
    $proofLines
    $focusMarkers = @($proofLines | Where-Object { $_ -ceq 'VIORA_HOME_HERO_TYPE_FOCUS=passed' }).Count
    $cases = @($proofLines | Where-Object { $_ -cmatch '^VIORA_HOME_HERO_TYPE ' }).Count
    Write-Host "HOME_HERO_WEIGHT_PROCESS weight=$Weight exit=$exit stderr=$($errors.Count) focus=$focusMarkers cases=$cases"
    if ($null -eq $exit -or $exit -ne 0 -or $errors.Count -gt 0 -or $focusMarkers -ne 1 -or $cases -ne 8) {
          throw 'Missing exact focus, same owned artwork, or stable CTA proof.'
    }
} finally {
    if ($null -ne $view -and -not $view.HasExited) { Stop-Process -Id $view.Id -Force }
    if (Test-Path -LiteralPath $errFile) { Get-Content -LiteralPath $errFile }
    $desktop.Dispose()
}
