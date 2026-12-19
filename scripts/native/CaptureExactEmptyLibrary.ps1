[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('PrepareLegacy','Capture')][string]$Phase)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$oldSha='bff4dbf6e10d79bee4f220e919477af76dce3feb'
$nativeSha='d5cecae8d0f81067f70c5e3ee867fb8725f57fae'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
   $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
   $env:GITHUB_REF -cne 'refs/heads/native/review-empty-server-library-d5cecae' -or
   $env:GITHUB_EVENT_NAME -cne 'push' -or $env:GITHUB_JOB -cne 'paired-empty-library'){
   throw 'The zero-server Library proof only runs on the isolated disposable hosted worker.'
}
$base=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$old=(Resolve-Path -LiteralPath (Join-Path $base 'legacy-reference')).Path
if((git -C $old rev-parse HEAD).Trim() -cne $oldSha){throw 'Wrong published legacy source.'}
$utf8=[Text.UTF8Encoding]::new($false)
if($Phase -eq 'PrepareLegacy'){
    if(@(git -C $old status --porcelain).Count -ne 0){throw 'Legacy scratch checkout initially dirty.'}
    $path=Join-Path $old 'lib\app\router.dart'
    $code=[IO.File]::ReadAllText($path)
    $from='return GoRouter('
    if([Regex]::Matches($code,[Regex]::Escape($from)).Count -ne 1){throw 'Legacy bootstrap route anchor drifted.'}
    [IO.File]::WriteAllText($path,$code.Replace($from,($from+[char]10+"    initialLocation: '/library',")),$utf8)
    $helper=Join-Path $PSScriptRoot 'windows_legacy_empty_library.dart'
    [IO.File]::WriteAllText((Join-Path $old 'lib\ci_owned_empty_library.dart'),[IO.File]::ReadAllText($helper),$utf8)
    exit 0
}
if($PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
   [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0){throw 'Exact evidence needs hosted STA desktop.'}
$changed=@(git -C $old diff --name-only)
if($changed.Count -ne 1 -or $changed[0] -cne 'lib/app/router.dart'){throw 'Legacy renderer changed outside scratch location seed.'}
$nativeCheckout=(Resolve-Path -LiteralPath (Join-Path $base 'winui-reference')).Path
if((git -C $nativeCheckout rev-parse HEAD).Trim() -cne $nativeSha -or @(git -C $nativeCheckout diff --name-only).Count -ne 0){
   throw 'WinUI proof must use the unmodified exact ordinary Release.'
}
foreach($kind in @([Environment+SpecialFolder]::ApplicationData,[Environment+SpecialFolder]::LocalApplicationData)){
    $known=[Environment]::GetFolderPath($kind)
    $ownerRoot=[IO.Path]::GetFullPath($env:USERPROFILE).TrimEnd('\')+'\'
    if(-not $known.StartsWith($ownerRoot,[StringComparison]::OrdinalIgnoreCase)){throw 'Runner known folder is not isolated.'}
    foreach($folder in @('Viora','Viora.NativePreview','Viora.Native.Windows')){
       if(Test-Path -LiteralPath (Join-Path $known $folder)){throw 'A pre-existing Viora profile was found.'}
    }
}
if(Get-Process -Name 'Viora','Viora.Native.Windows' -ErrorAction SilentlyContinue){throw 'Expected no other Viora process.'}
$control=Join-Path $env:RUNNER_TEMP 'viora-exact-empty-library-control'
$out=Join-Path $env:RUNNER_TEMP 'viora-matched-empty-library'
foreach($folder in @($control,$out)){
    if(Test-Path -LiteralPath $folder){throw 'Proof root is not new.'}
    [void](New-Item -ItemType Directory -Path $folder)
}
$flutterProfile=Join-Path $control 'flutter-profile'
$flutterTemp=Join-Path $flutterProfile 'Temp'
[void](New-Item -ItemType Directory -Path $flutterTemp -Force)
[IO.File]::WriteAllText((Join-Path $flutterTemp 'owned-empty-library'),'isolated-hosted-empty-library-v1',$utf8)
$flutterBuild=Join-Path $old 'build\windows\x64\runner\Release'
$nativeBuild=Join-Path $env:RUNNER_TEMP 'empty-library-winui'
Add-Type -AssemblyName System.Drawing,UIAutomationClient,UIAutomationTypes
Add-Type -Path @((Join-Path $PSScriptRoot 'WindowsReleaseDesktop.cs'),(Join-Path $PSScriptRoot 'WindowsExactPlayerHeader.cs')) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
function Wait-Proof([Diagnostics.Process]$Owner,[string]$Label,[int]$Seconds,[scriptblock]$Read){
    $limit=[Diagnostics.Stopwatch]::StartNew()
    while($limit.Elapsed.TotalSeconds -lt $Seconds){
        $Owner.Refresh()
        if($Owner.HasExited){throw "Owned process exited before $Label."}
        $v=& $Read
        if($v){return $v}
        Start-Sleep -Milliseconds 100
    }
    throw "Timed out: $Label."
}
function Read-Flutter([Diagnostics.Process]$Owner,[string]$Leaf){
    Wait-Proof $Owner $Leaf 20 {
        $err=Join-Path $flutterTemp 'flutter-library-error.json'
        if(Test-Path -LiteralPath $err){
           $failure=ConvertFrom-Json ([IO.File]::ReadAllText($err))
           throw ('Legacy UI proof: '+$failure.message)
        }
        $file=Join-Path $flutterTemp $Leaf
        if(Test-Path -LiteralPath $file){
            $v=ConvertFrom-Json ([IO.File]::ReadAllText($file))
            if($v.pid -ne $Owner.Id -or $v.route -cne '/library' -or $v.configured_servers -ne 0 -or
                $v.local_picker_present){throw 'Legacy proof identity or zero-server route changed.'}
            return $v
        }
    }
}
function Find-Window([Diagnostics.Process]$Owner,[string]$Title){
    Wait-Proof $Owner 'exact foregroundable Viora HWND' 20 {
        $items=@([WindowsReleaseDesktop]::Windows() | Where-Object {
            [WindowsReleaseDesktop]::Owns($_,$Owner.Id) -and [WindowsReleaseDesktop]::Title($_) -ceq $Title
        })
        if($items.Count -gt 1){throw 'Ambiguous owned HWND.'}
        if($items.Count -eq 1){return $items[0]}
    }
}
function Native-Peer($Root,$ControlType,[string]$Name,[int]$OwnerPid,[double]$MinimumX=0,[double]$MinimumHeight=0){
    $when=[Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$ControlType),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$Name),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$OwnerPid),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsOffscreenProperty,$false)
    ))
    $matches=@($Root.FindAll([Windows.Automation.TreeScope]::Descendants,$when) | Where-Object {
        $_.Current.BoundingRectangle.Left -ge $MinimumX -and $_.Current.BoundingRectangle.Height -ge $MinimumHeight
    })
    if($matches.Count -gt 1){throw "Ambiguous exact native evidence peer $Name."}
    if($matches.Count -eq 1){return $matches[0]}
}
function Bounds($Element,[Drawing.Rectangle]$Client){
    $r=$Element.Current.BoundingRectangle
    if($r.IsEmpty -or $r.Left -lt $Client.Left -or $r.Top -lt $Client.Top -or $r.Right -gt $Client.Right -or
       $r.Bottom -gt $Client.Bottom){throw 'Native peer outside the exact client.'}
    return [ordered]@{left=$r.Left-$Client.Left;top=$r.Top-$Client.Top;width=$r.Width;height=$r.Height}
}
function Set-ExactViewport([IntPtr]$Window,[int]$OwnerPid,[int]$Width,[int]$Height){
    for($i=0;$i -lt 3;$i++){
        [WindowsExactPlayerHeader]::Resize($Window,$OwnerPid,$Width,$Height)
        Start-Sleep -Milliseconds 350
        if([WindowsExactPlayerHeader]::HasClientSize($Window,$OwnerPid,$Width,$Height)){return}
    }
    throw 'Exact 96-DPI client size was not accepted.'
}
function Save-Exact([IntPtr]$Window,[int]$OwnerPid,[int]$Width,[int]$Height,[string]$Name){
    $path=Join-Path $out $Name
    $bitmap=[WindowsExactPlayerHeader]::Capture($Window,$OwnerPid,$Width,$Height)
    try{$bitmap.Save($path,[Drawing.Imaging.ImageFormat]::Png)}finally{$bitmap.Dispose()}
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant()
}

$sizes=@(@{w=1600;h=900},@{w=960;h=540})
$proof=@()
$desktop=[WindowsExactPlayerHeader+CaptureDesktop]::new()
try {
    $flutter=[WindowsReleaseDesktop+Launch]::new((Join-Path $flutterBuild 'Viora.exe'),$flutterBuild,$flutterProfile)
    try{
        $owner=$flutter.Process
        $legacyReady=Read-Flutter $owner 'flutter-library-ready.json'
        $win=Find-Window $owner 'Viora'
        [void][WindowsReleaseDesktop]::ShowWindow($win,9)
        [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
        Start-Sleep -Milliseconds 350
        foreach($size in $sizes){
            $label='{0}x{1}' -f $size.w,$size.h
            Set-ExactViewport $win $owner.Id $size.w $size.h
            [IO.File]::WriteAllText((Join-Path $flutterTemp ('measure-'+$label)),'1',$utf8)
            $metrics=Read-Flutter $owner ('flutter-library-'+$label+'.json')
            if($metrics.width -ne $size.w -or $metrics.height -ne $size.h -or $metrics.dpi -ne 96){throw 'Legacy viewport mismatch.'}
            $name='flutter-library-'+$label+'.png'
            $digest=Save-Exact $win $owner.Id $size.w $size.h $name
            $proof+=[ordered]@{app='flutter';sha=$oldSha;dpi=96;width=$size.w;height=$size.h;png=$name;sha256=$digest;metrics=$metrics;
                action='Real provider configuration route; not activated.'}
            Write-Host "VIORA_EMPTY_LIBRARY_FLUTTER: $label exact 96 DPI, original empty Library, zero servers, no local picker"
        }
        if(-not [WindowsReleaseDesktop]::Close($win,$owner.Id) -or -not $owner.WaitForExit(6000)){
            throw 'Owned legacy program did not close normally.'
        }
    } finally {$flutter.Dispose()}
    $nativeProfile=Join-Path $control 'winui-profile'
    $native=[WindowsReleaseDesktop+Launch]::new((Join-Path $nativeBuild 'Viora.Native.Windows.exe'),$nativeBuild,$nativeProfile)
    try{
        $owner=$native.Process
        $win=Find-Window $owner 'Viora · 原生预览'
        [void][WindowsReleaseDesktop]::ShowWindow($win,9)
        [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
        $uia=[Windows.Automation.AutomationElement]::FromHandle($win)
        $button=[Windows.Automation.ControlType]::Button
        $text=[Windows.Automation.ControlType]::Text
        $nav=Wait-Proof $owner 'actual WinUI Library navigation' 7 {Native-Peer $uia $button '资源库' $owner.Id}
        $nav.SetFocus()
        $navIdentity=$nav.GetRuntimeId()-join ','
        $null=Wait-Proof $owner 'exact Library nav keyboard owner' 4 {
            $focus=[Windows.Automation.AutomationElement]::FocusedElement
            ($null -ne $focus -and ($focus.GetRuntimeId()-join ',') -ceq $navIdentity -and
                [WindowsReleaseDesktop]::OwnsLibraryKeyboard($win,$owner.Id))
        }
        # Only the stock Library nav is activated; Add Server and Add Local Video are never activated.
        [WindowsReleaseDesktop]::ActivateFocusedButton($win,$owner.Id,[IntPtr]::Zero)
        $serverNote=Wait-Proof $owner 'actual zero-draft empty body' 8 {
            Native-Peer $uia $text '仅保存服务器类型与显示名称，不连接服务器。' $owner.Id
        }
        foreach($size in $sizes){
            $label='{0}x{1}' -f $size.w,$size.h
            Set-ExactViewport $win $owner.Id $size.w $size.h
            $client=[WindowsExactPlayerHeader]::ClientOnScreen($win,$owner.Id,$size.w,$size.h)
            $uia=[Windows.Automation.AutomationElement]::FromHandle($win)
            $title=Native-Peer $uia $text '资源库' $owner.Id ($client.Left+90) 24
            $empty=Native-Peer $uia $text '还没有媒体服务器' $owner.Id
            $add=Native-Peer $uia $button '添加服务器' $owner.Id
            $local=Native-Peer $uia $button '添加本地视频' $owner.Id
            $hint=Native-Peer $uia $text '本次预览会话有效。不会更改稳定版资源库；服务器资源库尚未接入。' $owner.Id
            if($null -eq $title -or $null -eq $empty -or $null -eq $add -or $null -eq $local -or $null -eq $hint -or
                -not $add.Current.IsEnabled -or -not $local.Current.IsEnabled){throw 'Native zero-state content or truth labels missing.'}
            $matchingOld=@($proof | Where-Object {$_.app -ceq 'flutter' -and $_.width -eq $size.w -and $_.height -eq $size.h})
            if($matchingOld.Count -ne 1){throw 'Missing legacy capture partner.'}
            if($matchingOld[0].metrics.add_focused){
                $add.SetFocus()
                $null=Wait-Proof $owner 'same control type focused; no Add activation' 4 { $add.Current.HasKeyboardFocus }
            }
            $metrics=[ordered]@{title=(Bounds $title $client);add_server=(Bounds $add $client);empty_heading=(Bounds $empty $client);
                local_picker=(Bounds $local $client);local_picker_present=$true;add_focused=$add.Current.HasKeyboardFocus;
                configured_drafts=0;local_files=0}
            $name='winui-library-'+$label+'.png'
            $digest=Save-Exact $win $owner.Id $size.w $size.h $name
            $proof+=[ordered]@{app='winui';sha=$nativeSha;dpi=96;width=$size.w;height=$size.h;png=$name;sha256=$digest;
                metrics=$metrics;action='Save local provider draft only; not activated. Extra local picker preserved.'}
            $oldMetrics=$matchingOld[0].metrics
            Write-Host ('VIORA_EMPTY_LIBRARY_WINUI: {0} exact 96 DPI; zero drafts; extra local picker visible; dx title={1}, add={2}, empty-heading={3} DIP' -f
                $label,($metrics.title.left-$oldMetrics.title.left),($metrics.add_server.left-$oldMetrics.add_server.left),
                ($metrics.empty_heading.left-$oldMetrics.empty_heading.left))
        }
        if(-not [WindowsReleaseDesktop]::Close($win,$owner.Id) -or -not $owner.WaitForExit(6000)){
            throw 'Owned WinUI shell did not close normally.'
        }
    } finally {$native.Dispose()}
    if($proof.Count -ne 4 -or @($proof.sha256 | Sort-Object -Unique).Count -ne 4){throw 'Expected four distinct exact client images.'}
    ConvertTo-Json -InputObject $proof -Depth 9 | Set-Content -LiteralPath (Join-Path $out 'empty-library.json') -Encoding UTF8
} finally {$desktop.Dispose()}
Write-Output 'viora_exact_empty_library_layouts=passed'
