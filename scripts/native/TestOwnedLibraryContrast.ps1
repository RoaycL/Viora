[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Prepare','Verify')][string]$Phase)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
   $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
   $env:GITHUB_REF -cne 'refs/heads/native/windows-empty-library-ambient-contrast-proof' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
   $env:GITHUB_JOB -cne 'windows-library-proof' -or $env:VIORA_LIBRARY_PROOF_LANE -cne 'contrast' -or
   $PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
   [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0) { throw 'Requires the exact disposable contrast job.' }
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$app=(Resolve-Path -LiteralPath (Join-Path $root 'winui-candidate')).Path
$tools=(Resolve-Path -LiteralPath (Join-Path $root 'library-tools')).Path
if((git -C $app rev-parse HEAD).Trim() -cne '65468afc682c979b91fa03b4a9f44523298034fe' -or
   (git -C $tools rev-parse HEAD).Trim() -cne '89a1c444da4b35748e3f425773a04c6bb934c3f2') { throw 'Wrong exact candidate or proof tools.' }
$enc=[Text.UTF8Encoding]::new($false)
if($Phase -ceq 'Prepare'){
    if(@(git -C $app status --porcelain).Count -ne 0) { throw 'Expected unmodified disposable checkout.' }
    function Replace-Source([string]$Relative,[string]$Old,[string]$New){
        $file=Join-Path $app $Relative
        $src=[IO.File]::ReadAllText($file,$enc)
        if([regex]::Matches($src,[regex]::Escape($Old)).Count -ne 1){throw "Exact fixture boundary moved: $Relative."}
        [IO.File]::WriteAllText($file,$src.Replace($Old,$New),$enc)
    }
    Replace-Source 'native\windows\ShellWindow.LibraryChrome.cs' 'using ThemeSettings = Microsoft.UI.System.ThemeSettings;' 'using ThemeSettings = Viora.WinUI.OwnedSyntheticThemeSettings;'
    Replace-Source 'native\windows\App.xaml.cs' '        var arguments = System.Environment.GetCommandLineArgs();' @'
        if (LibraryContrastProofProfile() is { } contrastProofProfile)
        {
            RunLibraryContrastProof(contrastProofProfile);
            return;
        }
        var arguments = System.Environment.GetCommandLineArgs();
'@
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'WindowsLibraryContrastProof.cs') -Destination (Join-Path $app 'native\windows\LibraryContrastProof.cs')
    return
}
if(Get-Process -Name 'Viora.Native.Windows' -ErrorAction SilentlyContinue){throw 'Expected no existing Viora windows.'}
$profile=Join-Path $env:RUNNER_TEMP 'viora-library-contrast-control\owned-profile'
if(Test-Path -LiteralPath $profile){throw 'Expected fresh owned contrast proof profile.'}
$temp=Join-Path $profile 'Temp'
$null=New-Item -ItemType Directory -Path $temp -Force
[IO.File]::WriteAllText((Join-Path $temp 'fixture-only'),'simulated contrast only',$enc)
Add-Type -Path @((Join-Path $tools 'scripts\native\WindowsLibraryProofDesktop.cs'),(Join-Path $tools 'scripts\native\WindowsExactPlayerHeader.cs')) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
$dir=Join-Path $app 'native\windows\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64'
$instance=[WindowsReleaseDesktop+Launch]::new((Join-Path $dir 'Viora.Native.Windows.exe'),$dir,$profile)
try {
    $owner=$instance.Process
    $watch=[Diagnostics.Stopwatch]::StartNew()
    $pass=Join-Path $temp 'passed'
    $fail=Join-Path $temp 'failure'
    while(-not (Test-Path -LiteralPath $pass)){
        if(Test-Path -LiteralPath $fail){throw ([IO.File]::ReadAllText($fail))}
        $owner.Refresh()
        if($owner.HasExited -or $watch.Elapsed.TotalSeconds -gt 55){throw 'Owned contrast simulation did not finish.'}
        Start-Sleep -Milliseconds 100
    }
    if([IO.File]::ReadAllText($pass) -cne [string]$owner.Id){throw 'Incorrect simulated focus proof owner.'}
    $observed=[IO.File]::ReadAllText((Join-Path $temp 'result'))
    if(-not $observed.StartsWith('VIORA_LIBRARY_HC_SIMULATED:',[StringComparison]::Ordinal)){throw 'Missing contrast simulation report.'}
    Write-Output $observed
    Write-Output 'viora_empty_library_hc_simulated=passed'
    [void]$owner.CloseMainWindow()
    [void]$owner.WaitForExit(3000)
} finally { $instance.Dispose() }
