[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
  $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
  $env:GITHUB_REF -cne 'refs/heads/parity/proof-library-full-draft-keyboard-final-62' -or $env:GITHUB_EVENT_NAME -cne 'push' -or
  $env:GITHUB_JOB -cne 'windows-library-proof' -or $env:VIORA_DRAFT_FOCUS_PROOF -cnotin @('base','candidate') -or
  $PSVersionTable.PSEdition -cne 'Desktop' -or -not [Environment]::UserInteractive -or
  [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0){throw 'Disposable hosted desktop only.'}
$nativeSha=if($env:VIORA_DRAFT_FOCUS_PROOF -ceq 'base'){'0b1f819c56815be38d939309da216f9818fba2c7'}else{'f1b2736e3e84553a38e77c992fa285fbf065e76a'}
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
        for($i=1;$i -le 32;$i++){
            $label='Owned focus fixture {0:D2}' -f $i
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
        $constFull='服务器草稿已达上限。仍可编辑已保存的草稿。'
        $firstName='编辑服务器草稿：Owned focus fixture 01  ·  Emby  ·  未连接'
        foreach($s in @(@{w=960;h=540},@{w=1600;h=900})){
            Set-ExactViewport $win $owner.Id $s.w $s.h
            $settings=Native-Peer $uia $button '设置' $owner.Id
            $settings.SetFocus();Wait-ExactFocus $settings 'owned Settings rail'
            [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
            $null=Wait-Proof $owner 'owned Settings' 8 {Native-Peer $uia $button '播放' $owner.Id}
            $nav=Native-Peer $uia $button '资源库' $owner.Id
            $nav.SetFocus();Wait-ExactFocus $nav 'owned Library rail'
            [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
            $null=Wait-Proof $owner 'genuine full status from normal release store' 8 {Native-Peer $uia $text $constFull $owner.Id}
            $first=Wait-Proof $owner 'real actionable first disconnected row' 8 {Native-Peer $uia $button $firstName $owner.Id}
            $add=Native-Peer $uia $button '添加服务器' $owner.Id
            if(-not $add -or $add.Current.IsEnabled -or -not $first.Current.IsEnabled){throw 'Capacity or actionable draft precondition failed.'}
            if($env:VIORA_DRAFT_FOCUS_PROOF -ceq 'base'){
                $null=Wait-Proof $owner 'old default actually focuses the disabled Add CTA' 5 {
                  $z=[Windows.Automation.AutomationElement]::FocusedElement
                  $z -and ($z.GetRuntimeId()-join ',') -ceq ($add.GetRuntimeId()-join ',') -and -not $z.Current.IsEnabled -and [WindowsReleaseDesktop]::OwnsLibraryKeyboard($win,$owner.Id)
                }
                Write-Host "OLD $($s.w)x$($s.h): exactly disabled Add Server after normal keyboard Library entry."
            }else{
                Wait-ExactFocus $first 'new default is exact first actionable row without UIA or pointer focus intervention'
                [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
                $field=Wait-Proof $owner 'Enter opens the first actual draft editor' 7 {Native-Peer $uia $editType '显示名称' $owner.Id}
                $v=$null
                if(-not $field.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern,[ref]$v) -or ([Windows.Automation.ValuePattern]$v).Current.Value -cne 'Owned focus fixture 01'){throw 'Wrong existing draft opened.'}
                $cancel=Native-Peer $uia $button '取消' $owner.Id
                $cancel.SetFocus();Wait-ExactFocus $cancel 'owned Cancel'
                [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($win,$owner.Id)
                Wait-ExactFocus $first 'Cancel restores same origin row'
                Write-Host "NEW $($s.w)x$($s.h): first offline row owns keyboard focus; Enter opens its editor; Cancel restores same row."
            }
        }
        if(-not [WindowsReleaseDesktop]::Close($win,$owner.Id) -or -not $owner.WaitForExit(6000)){throw 'Owned shell did not close normally.'}
    }finally{$native.Dispose()}
}finally{$desktop.Dispose()}
Write-Output 'viora_ordinary_library_capacity_keyboard=passed'