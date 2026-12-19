[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$oldSha='bff4dbf6e10d79bee4f220e919477af76dce3feb'
$beforeSha='d5cecae8d0f81067f70c5e3ee867fb8725f57fae'
$nativeSha='4cb20c8639308f6b0d4d50fdfb3d9535c2bad171'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
   $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
   $env:GITHUB_REF -cne 'refs/heads/native/review-library-header-plus-proof-288247c' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
   $env:GITHUB_JOB -cne 'windows-library-proof' -or $env:VIORA_LIBRARY_PROOF_LANE -cne 'geometry' -or
   $PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
   [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0) {
   throw 'Proof is bound to its owned disposable hosted Windows desktop.'
}
$base=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$nativeCheckout=(Resolve-Path -LiteralPath (Join-Path $base 'winui-candidate')).Path
if((git -C $nativeCheckout rev-parse HEAD).Trim() -cne $nativeSha -or @(git -C $nativeCheckout diff --name-only).Count -ne 0) {
   throw 'Expected the unmodified exact candidate renderer.'
}
foreach($kind in @([Environment+SpecialFolder]::ApplicationData,[Environment+SpecialFolder]::LocalApplicationData)){
    $known=[Environment]::GetFolderPath($kind)
    $ownerRoot=[IO.Path]::GetFullPath($env:USERPROFILE).TrimEnd('\')+'\'
    if(-not $known.StartsWith($ownerRoot,[StringComparison]::OrdinalIgnoreCase)) { throw 'Runner known folder is not isolated.' }
    foreach($folder in @('Viora','Viora.NativePreview','Viora.Native.Windows')){
        if(Test-Path -LiteralPath (Join-Path $known $folder)) { throw 'A pre-existing runner Viora profile was found.' }
    }
}
if(Get-Process -Name 'Viora','Viora.Native.Windows' -ErrorAction SilentlyContinue){throw 'Expected no other Viora process.'}
$archive=(Resolve-Path -LiteralPath (Join-Path $env:RUNNER_TEMP 'viora-archived-empty-library')).Path
$archiveManifest=Join-Path $archive 'empty-library.json'
if((Get-Item -LiteralPath $archiveManifest).Length -gt 32768){throw 'Unexpected evidence manifest size.'}
$parsed=ConvertFrom-Json ([IO.File]::ReadAllText($archiveManifest))
$reference=@($parsed)
if($reference.Count -eq 1 -and $reference[0] -is [Array]) { $reference=$reference[0] }
if($reference.Count -ne 4){throw "Expected four archived evidence records, received $($reference.Count). Raw type $($parsed.GetType().Name)."}
foreach($m in $reference) {
    if($m.dpi -ne 96 -or ($m.width -notin @(1600,960)) -or
       ($m.width -eq 1600 -and $m.height -ne 900) -or ($m.width -eq 960 -and $m.height -ne 540) -or
       ($m.app -ceq 'flutter' -and $m.sha -cne $oldSha) -or ($m.app -ceq 'winui' -and $m.sha -cne $beforeSha) -or
       $m.app -cnotin @('flutter','winui') -or $m.png -cne ('{0}-library-{1}x{2}.png' -f $m.app,$m.width,$m.height) -or
       $m.sha256 -cnotmatch '^[0-9a-f]{64}$'){throw 'Wrong archived screenshot identity.'}
    $image=Join-Path $archive $m.png
    if((Get-Item -LiteralPath $image).Length -gt 8388608 -or
       (Get-FileHash -Algorithm SHA256 -LiteralPath $image).Hash.ToLowerInvariant() -cne $m.sha256){
        throw 'Wrong archived PNG hash.'
    }
}
$control=Join-Path $env:RUNNER_TEMP 'viora-library-header-plus-control'
$out=Join-Path $env:RUNNER_TEMP 'viora-library-header-plus'
foreach($folder in @($control,$out)){
    if(Test-Path -LiteralPath $folder){throw 'Proof root must be new.'}
    [void](New-Item -ItemType Directory -Path $folder)
}
$nativeBuild=Join-Path $env:RUNNER_TEMP 'viora-native'
Add-Type -AssemblyName System.Drawing,UIAutomationClient,UIAutomationTypes
Add-Type -Path @((Join-Path $PSScriptRoot 'WindowsLibraryProofDesktop.cs'),(Join-Path $PSScriptRoot 'WindowsExactPlayerHeader.cs')) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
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


function Wait-ExactFocus($Peer,[string]$Step){
    $identity=$Peer.GetRuntimeId()-join ','
    $null=Wait-Proof $owner $Step 4 {
        $focus=[Windows.Automation.AutomationElement]::FocusedElement
        ($null -ne $focus -and ($focus.GetRuntimeId()-join ',') -ceq $identity -and
            $focus.Current.IsEnabled -and -not $focus.Current.IsOffscreen -and
            [WindowsReleaseDesktop]::OwnsLibraryKeyboard($win,$owner.Id))
    }
}
function Check-Bounds($actual,$oldBox,$beforeBox,$localBefore){
    $add=$actual.add_server
    $right=$add.left+$add.width
    $baselineRight=$beforeBox.left+$beforeBox.width
    $oldRight=$oldBox.left+$oldBox.width
    $dx=$add.left-$oldBox.left
    if([Math]::Abs($dx) -gt 3.5 -or [Math]::Abs($add.width-$oldBox.width) -gt 3.5 -or
       [Math]::Abs($right-$oldRight) -gt 2.5 -or [Math]::Abs($right-$baselineRight) -gt 1 -or
       [Math]::Abs($add.height-$beforeBox.height) -gt 1){
        throw "CTA did not align while preserving its right edge and height: dx=$dx width=$($add.width-$oldBox.width) R=$($right-$oldRight) Rb=$($right-$baselineRight) Hb=$($add.height-$beforeBox.height)"
    }
    foreach($axis in @('left','top','width','height')){
        if([Math]::Abs($actual.local_picker[$axis]-$localBefore.$axis) -gt 1){
            throw "The independent local picker bounds moved on $axis."
        }
    }
    return [ordered]@{left=$dx;width=$add.width-$oldBox.width;right=$right-$oldRight;
        right_vs_winui_before=$right-$baselineRight;height_vs_winui_before=$add.height-$beforeBox.height}
}

$sizes=@(@{w=1600;h=900},@{w=960;h=540})
$results=@()
$desktop=[WindowsExactPlayerHeader+CaptureDesktop]::new()
try {
    $native=[WindowsReleaseDesktop+Launch]::new((Join-Path $nativeBuild 'Viora.Native.Windows.exe'),$nativeBuild,(Join-Path $control 'winui-profile'))
    try {
        $owner=$native.Process
        $win=Find-Window $owner 'Viora · 原生预览'
        [void][WindowsReleaseDesktop]::ShowWindow($win,9)
        [void][WindowsReleaseDesktop]::SetForegroundWindow($win)
        $uia=[Windows.Automation.AutomationElement]::FromHandle($win)
        $button=[Windows.Automation.ControlType]::Button
        $text=[Windows.Automation.ControlType]::Text
        $nav=Wait-Proof $owner 'actual WinUI Library navigation' 7 { Native-Peer $uia $button '资源库' $owner.Id }
        $nav.SetFocus()
        Wait-ExactFocus $nav 'exact Library nav keyboard focus'
        [WindowsReleaseDesktop]::ActivateFocusedButton($win,$owner.Id,[IntPtr]::Zero)
        $null=Wait-Proof $owner 'actual zero drafts and truthful status' 8 {
            Native-Peer $uia $text '仅保存服务器类型与显示名称，不连接服务器。' $owner.Id
        }
        foreach($size in $sizes){
            $sizeLabel='{0}x{1}' -f $size.w,$size.h
            Set-ExactViewport $win $owner.Id $size.w $size.h
            $client=[WindowsExactPlayerHeader]::ClientOnScreen($win,$owner.Id,$size.w,$size.h)
            $uia=[Windows.Automation.AutomationElement]::FromHandle($win)
            $title=Native-Peer $uia $text '资源库' $owner.Id ($client.Left+90) 24
            $empty=Native-Peer $uia $text '还没有媒体服务器' $owner.Id
            $add=Native-Peer $uia $button '添加服务器' $owner.Id
            $local=Native-Peer $uia $button '添加本地视频' $owner.Id
            $hint=Native-Peer $uia $text '本次预览会话有效。不会更改稳定版资源库；服务器资源库尚未接入。' $owner.Id
            if($null -eq $title -or $null -eq $empty -or $null -eq $add -or $null -eq $local -or $null -eq $hint -or
               -not $add.Current.IsEnabled -or -not $local.Current.IsEnabled){throw 'Native zero-state truth or buttons missing.'}
            $old=@($reference | Where-Object { $_.app -ceq 'flutter' -and $_.width -eq $size.w })
            $before=@($reference | Where-Object { $_.app -ceq 'winui' -and $_.width -eq $size.w })
            if($old.Count -ne 1 -or $before.Count -ne 1 -or
               $old[0].metrics.local_picker_present -or -not $before[0].metrics.local_picker_present){
                throw 'Unexpected matched-pair identity or control state.'
            }
            if($old[0].metrics.add_focused) {
                $add.SetFocus()
                Wait-ExactFocus $add 'matched reference Add Server focus'
            } elseif ($add.Current.HasKeyboardFocus) {
                $nav.SetFocus()
                Wait-ExactFocus $nav 'reference Add Server is not focused'
            }
            $metrics=[ordered]@{title=(Bounds $title $client);add_server=(Bounds $add $client);empty_heading=(Bounds $empty $client);
                local_picker=(Bounds $local $client);add_focused=$add.Current.HasKeyboardFocus;automation_name=$add.Current.Name;
                automation_id=$add.Current.AutomationId;configured_drafts=0;local_files=0}
            Write-Host ('VIORA_LIBRARY_CTA_RAW: {0} legacy {1}; prior {2}; new {3}; picker {4}' -f
                $sizeLabel,(ConvertTo-Json $old[0].metrics.add_server -Compress),(ConvertTo-Json $before[0].metrics.add_server -Compress),
                (ConvertTo-Json $metrics.add_server -Compress),(ConvertTo-Json $metrics.local_picker -Compress))
            $deltas=Check-Bounds $metrics $old[0].metrics.add_server $before[0].metrics.add_server $before[0].metrics.local_picker
            $leaf='winui-library-plus-'+$sizeLabel+'.png'
            $digest=Save-Exact $win $owner.Id $size.w $size.h $leaf
            Copy-Item -LiteralPath (Join-Path $archive $old[0].png) -Destination $out

            $add.SetFocus()
            Wait-ExactFocus $add 'exact Add Server before Enter'
            [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
            $null=Wait-Proof $owner 'truthful local draft only' 6 {
                Native-Peer $uia $text '这是服务器草稿。请勿填写地址、账号、密码或令牌。' $owner.Id
            }
            if($null -eq (Native-Peer $uia $button '保存草稿' $owner.Id)) { throw 'Enter did not open the real draft dialog.' }
            $cancel=Native-Peer $uia $button '取消' $owner.Id
            if($null -eq $cancel){throw 'Draft dialog cancel missing.'}
            $cancel.SetFocus()
            Wait-ExactFocus $cancel 'exact draft Cancel focus'
            [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
            $null=Wait-Proof $owner 'draft dialog dismissed without saving' 6 {
                $null -eq (Native-Peer $uia $button '保存草稿' $owner.Id)
            }
            Wait-ExactFocus $add 'draft cancel returned to untouched Add Server button'
            [WindowsReleaseDesktop]::ExactProofTabAfterServerButton($win,$owner.Id)
            Wait-ExactFocus $local 'single normal Tab from Add Server to existing Add Local Video'
            $priorWindows=@([WindowsReleaseDesktop]::Windows())
            [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
            $picker=Wait-Proof $owner 'actual owned File Open Picker from Enter' 7 {
                $hits=@([WindowsReleaseDesktop]::Windows() | Where-Object {
                    $_ -notin $priorWindows -and [WindowsReleaseDesktop]::PickerTarget($_,$owner.Id,$win) -and
                    [WindowsReleaseDesktop]::Title($_) -cin @('Open','Open a file','Select a file')
                })
                if($hits.Count -gt 1) { throw 'Ambiguous owned Library picker.' }
                if($hits.Count -eq 1) { $hits[0] }
            }
            [WindowsReleaseDesktop]::CancelExactProofLibraryPicker($picker,$owner.Id,$win)
            $null=Wait-Proof $owner 'picker dismissed without opening any file' 6 {
                ($picker -notin [WindowsReleaseDesktop]::Windows()) -and [WindowsReleaseDesktop]::OwnsLibraryKeyboard($win,$owner.Id)
            }
            $restored=Wait-Proof $owner 'normal Library picker focus restored' 6 {
                $focused=[Windows.Automation.AutomationElement]::FocusedElement
                if($null -ne $focused -and $focused.Current.ProcessId -eq $owner.Id -and
                   $focused.Current.Name -ceq '添加本地视频' -and $focused.Current.ControlType -eq $button){$focused}
            }
            Wait-ExactFocus $restored 'exact restored focus'
            $results+=[ordered]@{sha=$nativeSha;dpi=96;width=$size.w;height=$size.h;candidate_png=$leaf;candidate_sha256=$digest;
                old=$old[0];prior_winui=$before[0];candidate=$metrics;candidate_minus_legacy=$deltas;
                normal_keyboard='Enter opens draft; Cancel without save restores Add Server; single Tab reaches Add Local Video; Enter opens owned picker; Escape restores picker focus without opening a file.'}
            Write-Host ('VIORA_LIBRARY_CTA: {0} same matched state, legacy left={1} width={2} right={3}; prior left={4} width={5} right={6}; candidate left={7} width={8} right={9}; heightDelta={10}; Tab and both Enter routes passed' -f
                $sizeLabel,$old[0].metrics.add_server.left,$old[0].metrics.add_server.width,($old[0].metrics.add_server.left+$old[0].metrics.add_server.width),
                $before[0].metrics.add_server.left,$before[0].metrics.add_server.width,($before[0].metrics.add_server.left+$before[0].metrics.add_server.width),
                $metrics.add_server.left,$metrics.add_server.width,($metrics.add_server.left+$metrics.add_server.width),$deltas.height_vs_winui_before)
        }
        if(-not [WindowsReleaseDesktop]::Close($win,$owner.Id) -or -not $owner.WaitForExit(6000)){
            throw 'Owned WinUI shell did not close normally.'
        }
    } finally {$native.Dispose()}
    if($results.Count -ne 2 -or @($results.candidate_sha256 | Sort-Object -Unique).Count -ne 2){
        throw 'Expected both exact candidate images.'
    }
    ConvertTo-Json -InputObject $results -Depth 10 | Set-Content -LiteralPath (Join-Path $out 'library-header-plus.json') -Encoding UTF8
} finally {$desktop.Dispose()}
Write-Output 'viora_exact_library_header_plus=passed'
