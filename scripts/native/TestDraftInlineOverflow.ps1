[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
  $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
  $env:GITHUB_REF -cne 'refs/heads/parity/proof-windows-draft-inline-overflow-62' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
  $env:GITHUB_JOB -cne 'windows-library-proof' -or $env:VIORA_DRAFT_FOCUS_PROOF -notin @('candidate','baseline') -or
  $PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
  [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0){throw 'Disposable hosted desktop only.'}
$nativeSha=if($env:VIORA_DRAFT_FOCUS_PROOF -ceq 'candidate'){'e8a67be1b3eb8449c6ef47a52b8909ef618907cc'}else{'093b96afa1985cc4ee95fb125e117ae713334e88'}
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
$control=Join-Path $env:RUNNER_TEMP 'viora-library-ambient-render-control'
$out=Join-Path $env:RUNNER_TEMP 'viora-library-ambient-render'
foreach($folder in @($control,$out)){
    if(Test-Path -LiteralPath $folder){throw 'Proof root must be new.'}
    [void](New-Item -ItemType Directory -Path $folder)
}
$nativeBuild=Join-Path $env:RUNNER_TEMP 'viora-native'
Add-Type -AssemblyName System.Drawing,UIAutomationClient,UIAutomationTypes
$tools=(Resolve-Path -LiteralPath (Join-Path $base 'library-tools')).Path
if((git -C $tools rev-parse HEAD).Trim() -cne '89a1c444da4b35748e3f425773a04c6bb934c3f2'){throw 'Wrong inherited exact desktop helpers.'}
Add-Type -Path @((Join-Path $tools 'scripts\native\WindowsLibraryProofDesktop.cs'),(Join-Path $tools 'scripts\native\WindowsExactPlayerHeader.cs')) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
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
function Set-ExactViewport([IntPtr]$Window,[int]$OwnerPid,[int]$Width,[int]$Height){
    for($i=0;$i -lt 3;$i++){
        [WindowsExactPlayerHeader]::Resize($Window,$OwnerPid,$Width,$Height)
        Start-Sleep -Milliseconds 350
        if([WindowsExactPlayerHeader]::HasClientSize($Window,$OwnerPid,$Width,$Height)){return}
    }
    throw 'Exact 96-DPI client size was not accepted.'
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
function Read-OwnedStore([string]$Path){
    $f=Get-Item -LiteralPath $Path
    if(($f.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or $f.Length -lt 5 -or $f.Length -gt 8805){
        throw 'Unsafe owned draft fixture.'
    }
    for($dir=$f.Directory;$null -ne $dir;$dir=$dir.Parent){
        if(($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){throw 'Refuse alternate fixture path.'}
    }
    [Convert]::ToBase64String([IO.File]::ReadAllBytes($Path))
}
function OwnedStore([int]$Count){
    $roots=@((Join-Path $control 'winui-profile\Local'),([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)))
    $paths=@($roots|ForEach-Object {Join-Path $_ 'Viora.Native.Windows\ServerDrafts\drafts-v1.bin'}|
        Where-Object {Test-Path -LiteralPath $_ -PathType Leaf}|Sort-Object -Unique)
    if($paths.Count -ne 1){throw 'Need exactly one owned generated draft file.'}
    $bits=Read-OwnedStore $paths[0]
    $buf=[Convert]::FromBase64String($bits)
    if([BitConverter]::ToString($buf,0,4) -cne '56-50-44-31' -or $buf[4] -ne $Count){throw "Wrong exact generated store identity/count: $Count."}
    [pscustomobject]@{Path=$paths[0];Bits=$bits}
}
function SettingsNow {
    $settings=Native-Peer $uia $button '设置' $owner.Id
    $settings.SetFocus();Wait-ExactFocus $settings 'actual Settings rail'
    [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
    $null=Wait-Proof $owner 'actual settings content' 8 {Native-Peer $uia $button '播放' $owner.Id}
}
function LibraryNow {
    $nav=Native-Peer $uia $button '资源库' $owner.Id
    $nav.SetFocus();Wait-ExactFocus $nav 'actual Library rail'
    [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
}
function FindRow([string]$Label,[string]$Kind) {
    $name='编辑服务器草稿：'+$Label+'  ·  '+$Kind+'  ·  未连接'
    Wait-Proof $owner 'exact existing disconnected row' 8 {Native-Peer $uia $button $name $owner.Id}
}
function CaptureRows([string]$Kind,[int]$W,[int]$H) {
    $rows=@((FindRow $longLabel $Kind),(FindRow $shortLabel $Kind))
    $add=Native-Peer $uia $button '添加服务器' $owner.Id
    $add.SetFocus();Wait-ExactFocus $add 'both rows capture in same neutral state'
    Start-Sleep -Milliseconds 500
    $client=[WindowsExactPlayerHeader]::ClientOnScreen($win,$owner.Id,$W,$H)
    $bitmap=[WindowsExactPlayerHeader]::Capture($win,$owner.Id,$W,$H)
    try {
        $rects=@()
        foreach($row in $rows) {
            $r=$row.Current.BoundingRectangle
            # Exclude focus outlines/borders; compare like-for-like client coordinates.
            $rx=[int][math]::Ceiling($r.Left-$client.Left+4)
            $ry=[int][math]::Ceiling($r.Top-$client.Top+4)
            $rw=[int][math]::Floor($r.Right-$client.Left-4)-$rx
            $rh=[int][math]::Floor($r.Bottom-$client.Top-4)-$ry
            if($rx -lt 0 -or $ry -lt 0 -or $rx+$rw -gt $W -or $ry+$rh -gt $H -or $rw -lt 360 -or $rh -lt 12){throw "Invalid visible row geometry $rx,$ry $rw x $rh"}
            $rects+=[Drawing.Rectangle]::new($rx,$ry,$rw,$rh)
        }
        # Rects only cover the two truthful, owned rows; no desktop or accounts.
        $a=$bitmap.Clone($rects[0],$bitmap.PixelFormat)
        $b=$bitmap.Clone($rects[1],$bitmap.PixelFormat)
        [pscustomobject]@{long=$a;short=$b;rl=$rects[0];rs=$rects[1]}
    }finally{$bitmap.Dispose()}
}
function Delta($A,$B,[int]$LastN) {
    if($A.Width -ne $B.Width -or $A.Height -ne $B.Height){throw 'Unmatched image sizes'}
    $from=[math]::Max(0,$A.Width-$LastN)
    $count=0;$onA=0;$onB=0;$min=$A.Width;$max=-1;$la=$A.Width;$ra=-1;$lb=$A.Width;$rb=-1
    for($x=$from;$x -lt $A.Width;$x++){for($y=0;$y -lt $A.Height;$y++){
        $ca=$A.GetPixel($x,$y);$cb=$B.GetPixel($x,$y);$aa=$ca.R -ge 135 -and $ca.G -ge 135 -and $ca.B -ge 135;$bb=$cb.R -ge 135 -and $cb.G -ge 135 -and $cb.B -ge 135
        if($aa -ne $bb){$count++;$min=[Math]::Min($min,$x);$max=$x};if($aa){$onA++;$la=[Math]::Min($la,$x);$ra=$x};if($bb){$onB++;$lb=[Math]::Min($lb,$x);$rb=$x}
    }}
    [pscustomobject]@{changed=$count;a=$onA;b=$onB;diffMin=$min;diffMax=$max;la=$la;ra=$ra;lb=$lb;rb=$rb}
}
function RightEdgeMatch($Expected,$Actual,[int]$ExpectedRight,[int]$ActualRight) {
    # The short row visibly contains the known literal three-character disconnected state.
    # Compare the rightmost 36px of ink in that real row to the candidate long row.
    $best=0.0;$ink=0
    foreach($dx in -1..1){foreach($dy in -1..1){
        $intersection=0;$union=0;$ink=0
        for($i=0;$i -lt 36;$i++){for($y=1;$y -lt $Expected.Height-1;$y++){
            $p=$Expected.GetPixel($ExpectedRight-$i,$y)
            $q=$Actual.GetPixel($ActualRight-$i+$dx,$y+$dy)
            $e=$p.R -ge 135 -and $p.G -ge 135 -and $p.B -ge 135
            $a=$q.R -ge 135 -and $q.G -ge 135 -and $q.B -ge 135
            if($e){$ink++};if($e -or $a){$union++};if($e -and $a){$intersection++}
        }}
        if($union -gt 0){$best=[Math]::Max($best,$intersection/[double]$union)}
    }}
    [pscustomobject]@{score=$best;ink=$ink}
}
function SetOwnedType($proof,[int]$From,[int]$To) {
    # Synthetic persisted fixture model: provider is immutable in the real editor.
    # Perform this isolated A/B only after leaving Library; never alter a live user's store.
    if($env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
        (Read-OwnedStore $proof.Path) -cne $proof.Bits) {throw 'Unowned or changed draft file'}
    $buf=[Convert]::FromBase64String($proof.Bits)
    if($buf[4] -ne 2){throw 'Need two process-created fixtures'}
    $pos=5;$offsets=@()
    foreach($label in @($longLabel,$shortLabel)){
        $pos+=16
        $n=[BitConverter]::ToUInt16($buf,$pos+1)
        if($buf[$pos] -ne $From -or $pos+3+$n -gt $buf.Length -or
            [Text.Encoding]::UTF8.GetString($buf,$pos+3,$n) -cne $label){throw 'Not exact original fixture record'}
        $offsets+=$pos;$buf[$pos]=[byte]$To;$pos+=3+$n
    }
    if($pos -ne $buf.Length){throw 'Unexpected trailing bytes'}
    $s=[IO.File]::Open($proof.Path,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    try{foreach($p in $offsets){$s.Position=$p;$s.WriteByte([byte]$To)};$s.Flush()}finally{$s.Dispose()}
    $verified=OwnedStore 2
    if($verified.Bits -cne [Convert]::ToBase64String($buf)){throw 'Unexpected fixture mutation'}
    return $verified
}
$desktop=[WindowsExactPlayerHeader+CaptureDesktop]::new()
try {
    $native=[WindowsReleaseDesktop+Launch]::new((Join-Path $nativeBuild 'Viora.Native.Windows.exe'),$nativeBuild,(Join-Path $control 'winui-profile'))
    try {
        $owner=$native.Process
        $script:activeProofProcess=$native.Process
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
        $zero=Wait-Proof $owner 'verified empty ordinary Library' 8 {Native-Peer $uia $text '还没有媒体服务器' $owner.Id}
        $add=Wait-Proof $owner 'initial enabled Add button' 8 {$a=Native-Peer $uia $button '添加服务器' $owner.Id;if($a -and $a.Current.IsEnabled){$a}}
        Wait-ExactFocus $add 'empty Library still starts on Add'
        # Use the real offline editor for every row, not a mock provider or an open network connection.
        $editType=[Windows.Automation.ControlType]::Edit
        $longLabel='W'*240;$shortLabel='Owned short'
        for($i=1;$i -le 2;$i++){
            $label=if($i -eq 1){$longLabel}else{$shortLabel}
            $add=Native-Peer $uia $button '添加服务器' $owner.Id
            $add.SetFocus();Wait-ExactFocus $add 'owned Add before draft save'
            [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
            $inputEdit=Wait-Proof $owner 'owned draft editor' 6 {Native-Peer $uia $editType '显示名称' $owner.Id}
            $value=$null
            if(-not $inputEdit.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern,[ref]$value)){throw 'Missing exact display-name ValuePattern.'}
            ([Windows.Automation.ValuePattern]$value).SetValue($label)
            if(([Windows.Automation.ValuePattern]$value).Current.Value -cne $label){throw 'Wrong draft name in editor.'}
            $save=Native-Peer $uia $button '保存草稿' $owner.Id
            $save.SetFocus();Wait-ExactFocus $save 'exact Save'
            [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
            $rowName='编辑服务器草稿：'+$label+'  ·  Emby  ·  未连接'
            $newRow=Wait-Proof $owner 'saved row received genuine focus' 7 {
                $z=[Windows.Automation.AutomationElement]::FocusedElement
                if($z -and $z.Current.ProcessId -eq $owner.Id -and $z.Current.Name -ceq $rowName -and $z.Current.HasKeyboardFocus){$z}
            }
        }
        $proof=OwnedStore 2
        $fixture0=$proof.Bits
        foreach($s in @(@{w=960;h=540},@{w=1600;h=900})){
            Set-ExactViewport $win $owner.Id $s.w $s.h
            SettingsNow;LibraryNow
            $a=CaptureRows 'Emby' $s.w $s.h
            try {
                SettingsNow;$proof=SetOwnedType $proof 1 2;LibraryNow
                $b=CaptureRows 'Jellyfin' $s.w $s.h
                try {
                    if(-not $a.rl.Equals($b.rl) -or -not $a.rs.Equals($b.rs)){throw 'Row rectangles moved across paired provider capture'}
                    $all=Delta $a.long $b.long $a.long.Width
                    $tail=Delta $a.long $b.long 160
                    $short=Delta $a.short $b.short $a.short.Width
                    Write-Host ("DRAFT_DETAIL_INK {0} {1}x{2}: owned rect={3} longDiff={4} tailDiff={5} shortDiff={6} longInk={7}/{8}" -f $env:VIORA_DRAFT_FOCUS_PROOF,$s.w,$s.h,$a.rl,$all.changed,$tail.changed,$short.changed,$all.a,$all.b)
                    Write-Host ("DRAFT_DETAIL_SHORT {0} {1}x{2}: rect={3} aSpan={4}..{5} bSpan={6}..{7} diffSpan={8}..{9}" -f $env:VIORA_DRAFT_FOCUS_PROOF,$s.w,$s.h,$a.rs,$short.la,$short.ra,$short.lb,$short.rb,$short.diffMin,$short.diffMax)
                    $matchA=RightEdgeMatch $a.short $a.long $short.ra $all.ra
                    $matchB=RightEdgeMatch $b.short $b.long $short.rb $all.rb
                    Write-Host ("DRAFT_DETAIL_STATE {0} {1}x{2}: expectedInk={3}/{4} candidateRight={5}/{6} overlap={7:F3}/{8:F3}" -f $env:VIORA_DRAFT_FOCUS_PROOF,$s.w,$s.h,$matchA.ink,$matchB.ink,$all.ra,$all.rb,$matchA.score,$matchB.score)
                    if($env:VIORA_DRAFT_FOCUS_PROOF -ceq 'candidate' -and ($matchA.ink -lt 80 -or $matchB.ink -lt 80 -or $matchA.score -lt 0.70 -or $matchB.score -lt 0.70)){throw 'Disconnected right-edge ink does not match the owned short-row state'}
                    if($short.changed -lt 20 -or $all.a -lt 150 -or $all.b -lt 150){throw 'No real foreground/positive control evidence'}
                    if($env:VIORA_DRAFT_FOCUS_PROOF -ceq 'baseline'){
                        if($all.changed -ne 0){throw 'Original type was not pixel-invisible; re-evaluate finding'}
                    }elseif($tail.changed -lt 20){throw 'Provider change not painted in reserved trailing row area'}
                }finally{$b.long.Dispose();$b.short.Dispose()}
            }finally{$a.long.Dispose();$a.short.Dispose()}
            $row=FindRow $longLabel 'Jellyfin'
            $row.SetFocus();Wait-ExactFocus $row 'exact long draft before Enter'
            [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
            $field=Wait-Proof $owner 'real edit of long draft' 7 {Native-Peer $uia $editType '显示名称' $owner.Id}
            $v=$null
            if(-not $field.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern,[ref]$v) -or ([Windows.Automation.ValuePattern]$v).Current.Value -cne $longLabel){throw 'Lost full ordinary editable label'}
            $cancel=Native-Peer $uia $button '取消' $owner.Id
            $cancel.SetFocus();Wait-ExactFocus $cancel 'owned Cancel'
            [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
            Wait-ExactFocus $row 'Cancel restored exact long row'
            if((Read-OwnedStore $proof.Path) -cne $proof.Bits){throw 'Unexpected writes from Cancel or rendering'}
            SettingsNow;$proof=SetOwnedType $proof 2 1;LibraryNow
            if($proof.Bits -cne $fixture0){throw 'Fixture A/B not reversible'}
            Write-Host ("DRAFT_DETAIL_PASS {0} {1}x{2}" -f $env:VIORA_DRAFT_FOCUS_PROOF,$s.w,$s.h)
        }
        if(-not [WindowsReleaseDesktop]::Close($win,$owner.Id) -or -not $owner.WaitForExit(6000)){throw 'Owned shell did not close normally.'}
    }finally{$native.Dispose()}
}finally{$desktop.Dispose()}
Write-Output 'viora_ordinary_draft_detail_proof=passed'