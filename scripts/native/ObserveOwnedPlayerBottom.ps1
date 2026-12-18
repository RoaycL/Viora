[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
   $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
   $env:GITHUB_REF -cne 'refs/heads/native/review-player-bottom-observation-481a1c2' -or
   $env:GITHUB_EVENT_NAME -cne 'push' -or $env:GITHUB_JOB -cne 'old-owned-bottom'){
    throw 'Artifact observation only; exact GitHub hosted branch and job required.'
}
$root=Join-Path $env:RUNNER_TEMP 'paired-player-artifact'
$report=@(foreach($r in (ConvertFrom-Json ([IO.File]::ReadAllText((Join-Path $root 'matched-player-header.json'))))){$r})
if($report.Count -ne 2){throw 'Expected the two archived pairs.'}
$seen=@{}
Add-Type -AssemblyName System.Drawing
foreach($row in $report){
    $w=[int]$row.flutter.width
    $h=[int]$row.flutter.height
    $label='{0}x{1}' -f $w,$h
    if($label -cnotin @('1600x900','960x540') -or $seen.ContainsKey($label) -or
        $row.legacy_sha -cne 'bff4dbf6e10d79bee4f220e919477af76dce3feb' -or
        $row.native.runtime_sha -cne 'd4e89143745a065216f3572b7ca0a76c197c137d' -or
        $row.native_proof_run -ne 50371817002 -or $row.native_artifact -ne 17259964588 -or
        $row.chapter -cne 'G' -or $row.native.chapter -cne 'G' -or
        $row.native.fixture_sha256 -cne 'bcee013714d5084fc8bcf41a654e66e982d1c25259c563d651d8c7e8ce1c6c87' -or
        $row.flutter.fixture_sha256 -cne $row.native.fixture_sha256 -or
        $row.native.position_ms -ne 2718 -or $row.flutter.position_ms -ne 2750 -or
        $row.flutter.dpi -ne 96 -or $row.native.dpi -ne 96 -or -not $row.flutter.paused){
        throw 'The archive identity, dimensions, clip or measurement did not match the known paired run.'
    }
    $seen[$label]=$true
    foreach($app in @('flutter','winui')){
        $expectedName=$app+'-player-header-'+$label+'.png'
        $loggedName=if($app -ceq 'flutter'){$row.legacy_png}else{$row.native.png}
        $digest=if($app -ceq 'flutter'){$row.legacy_png_sha256}else{$row.native.png_sha256}
        if($loggedName -cne $expectedName){throw 'Unexpected screenshot name.'}
        $file=Join-Path $root $expectedName
        if((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() -cne $digest){
            throw 'Archive pixels changed.'
        }
        $png=[Drawing.Bitmap]::new($file)
        try{
            if($png.Width -ne $w -or $png.Height -ne $h){throw 'Wrong image shape.'}
            $top=[int][Math]::Floor($h*0.72)
            $crop=$png.Clone([Drawing.Rectangle]::new(0,$top,$w,($h-$top)),[Drawing.Imaging.PixelFormat]::Format24bppRgb)
            try{
                $bytes=[IO.MemoryStream]::new()
                try{
                    $crop.Save($bytes,[Drawing.Imaging.ImageFormat]::Png)
                    $encoded=[Convert]::ToBase64String($bytes.ToArray())
                    Write-Host "VIORA_BOTTOM_FRAME $app-$label $top $w $($h-$top) $digest"
                    for($i=0; $i -lt $encoded.Length; $i+=3000){
                        Write-Host ('VIORA_BOTTOM_PNG {0}-{1} {2} {3}' -f $app,$label,$i,$encoded.Substring($i,[Math]::Min(3000,$encoded.Length-$i)))
                    }
                } finally {$bytes.Dispose()}
            } finally {$crop.Dispose()}
        } finally {$png.Dispose()}
    }
}
Write-Output 'viora_bottom_archive_crops=passed'
