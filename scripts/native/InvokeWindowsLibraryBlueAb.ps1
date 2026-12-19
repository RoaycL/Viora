[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SourceRoot,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{64}\z')][string]$ExpectedStageTree
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
   [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0 -or
   $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
   $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
   $env:GITHUB_REF -cne 'refs/heads/native/review-release-library-first-blue-ab-f4e90f2' -or
   $env:GITHUB_JOB -cne 'windows-library-ab'){
    throw 'Normal owned Release Library proof requires the exact isolated GitHub job.'
}
$root=(Resolve-Path -LiteralPath $SourceRoot).Path
$want=$env:VIORA_LIBRARY_AB_SOURCE
if($want -cnotin @('4313f569a6a5390b1e2db6ce520745eead97b974','f4e90f26f761d01d55ef11141c86d235a188b2ac') -or
   (git -C $root rev-parse HEAD).Trim() -cne $want){throw 'Wrong exact Release source.'}
$path=Join-Path $root 'scripts\native\VerifyWindowsReleaseUi.ps1'
git -C $root diff --quiet HEAD -- scripts/native/VerifyWindowsReleaseUi.ps1
if($LASTEXITCODE -ne 0 -or (git -C $root rev-parse 'HEAD:scripts/native/VerifyWindowsReleaseUi.ps1').Trim() -cne 'd3359c5dc8edcaa40a40a020299944fb34f4307f'){
    throw 'Original strict owned UI test differs.'
}
$script=[IO.File]::ReadAllText($path)
$anchor='        Wait-LibraryFirstBlue'
if([Regex]::Matches($script,('(?m)^'+[Regex]::Escape($anchor)+'\r?$')).Count -ne 1){
    throw 'Expected exactly one original first-blue proof invocation.'
}
$replace=@'
        try { Wait-LibraryFirstBlue }
        catch {
            try {
                $uia=@([Windows.Automation.AutomationElement].Assembly.Location,
                    [Windows.Automation.ControlType].Assembly.Location) | Select-Object -Unique
                $references=@('System.dll','System.Core.dll') + @($uia)
                Add-Type -Path @($env:VIORA_LIBRARY_AB_OBSERVER,(Join-Path $PSScriptRoot 'WindowsHomeFailureState.cs')) -ReferencedAssemblies $references
                $snapshot=[WindowsLibraryBlueFailure]::Snapshot($player,$appPid)
                Write-Host "VIORA_LIBRARY_BLUE_FAILURE_OBSERVER: $snapshot"
            } catch {
                Write-Host 'VIORA_LIBRARY_BLUE_FAILURE_OBSERVER: uia=unavailable'
            }
            throw
        }
'@
$temp=Join-Path $root 'scripts\native\VerifyWindowsReleaseUi.AB.ci.ps1'
if(Test-Path -LiteralPath $temp){throw 'Temporary proof copy already exists.'}
$env:VIORA_LIBRARY_AB_OBSERVER=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'WindowsLibraryBlueFailure.cs')).Path
try {
    [IO.File]::WriteAllText($temp,$script.Replace($anchor,$replace),[Text.UTF8Encoding]::new($true))
    & $temp -ExpectedStageTree $ExpectedStageTree -Scenario LocalFile
} finally {
    if(Test-Path -LiteralPath $temp -PathType Leaf){Remove-Item -LiteralPath $temp -Force}
}
