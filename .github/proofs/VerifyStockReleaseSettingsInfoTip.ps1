[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{64}\z')][string]$ExpectedStageTree)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or $PSVersionTable.PSVersion.Major -ne 5 -or
    -not [Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0 -or
    -not [Globalization.CultureInfo]::CurrentUICulture.Name.StartsWith('en-') -or
    $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:GITHUB_EVENT_NAME -cne 'push' -or $env:GITHUB_JOB -cne 'ordinary-settings-hover-style' -or
    $env:GITHUB_REF -cne 'refs/heads/native/review-ordinary-settings-hover-style-0b1f819c' -or
    $env:RUNNER_TEMP -notmatch '^[A-Za-z]:\\') {
    throw 'Only the exact isolated Windows-hosted Settings proof.'
}
if (Get-Process -Name 'Viora.Native.Windows' -ErrorAction SilentlyContinue) { throw 'Expected no other native Viora process.' }
$checkout=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'ordinary-candidate')).Path
if ((git -C $checkout rev-parse HEAD).Trim() -cne '0b1f819c56815be38d939309da216f9818fba2c7' -or
    @(git -C $checkout diff --name-only).Count -ne 0) { throw 'The exact ordinary product checkout changed.' }
$stage=Join-Path $env:RUNNER_TEMP 'viora-native'
$exe=Join-Path $stage 'Viora.Native.Windows.exe'
$verify=Join-Path $checkout 'scripts\native\VerifyWindowsStage.cs'
Push-Location -LiteralPath $checkout
try {
    $raw=& dotnet run --no-restore --file $verify -- $stage '1.0.0.0'
    if($LASTEXITCODE -ne 0){throw 'Could not independently rehash ordinary Release stage.'}
} finally { Pop-Location }
$inventory=($raw -join [Environment]::NewLine) | ConvertFrom-Json
if ($inventory.configuration -cne 'Release' -or $inventory.architecture -cne 'win-x64' -or
    $inventory.tree_sha256 -cne $ExpectedStageTree -or $inventory.signature_verification -cne 'not-verified' -or
    $inventory.entry_point -cne 'Viora.Native.Windows.exe') { throw 'Unexpected exact stage inventory.' }
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Drawing
Add-Type -Path @(
    (Join-Path $checkout 'scripts\native\WindowsReleaseDesktop.cs'),
    (Join-Path $PSScriptRoot 'WindowsTipPairCapture.cs'),
    (Join-Path $PSScriptRoot 'WindowsStockSettingsInput.cs')
) -ReferencedAssemblies @('System.dll','System.Core.dll','System.Drawing.dll')
if (-not [WindowsReleaseDesktop]::InputDesktopReady()) { throw 'No isolated active input desktop.' }

$known=[Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
$profile=[IO.Path]::GetFullPath($env:USERPROFILE).TrimEnd('\')
if (-not $known.StartsWith("$profile\",[StringComparison]::OrdinalIgnoreCase) -or
    (Test-Path -LiteralPath (Join-Path $known 'Viora.NativePreview'))) { throw 'Runner preview profile is not fresh and owned.' }

function Wait-Proof([string]$Label,[scriptblock]$Check,[int]$Ms=5000) {
    $t=[Diagnostics.Stopwatch]::StartNew()
    do {
        $result=& $Check
        if($result){return $result}
        Start-Sleep -Milliseconds 60
    } while($t.ElapsedMilliseconds -lt $Ms)
    throw "Timed out observing $Label."
}
$bt=[Windows.Automation.ControlType]::Button
$tx=[Windows.Automation.ControlType]::Text
$ed=[Windows.Automation.ControlType]::Edit
function Same-Element($a,$b) {
    if($null -eq $a -or $null -eq $b){return $false}
    $left=$a.GetRuntimeId() -join ','
    $right=$b.GetRuntimeId() -join ','
    return $left -ne '' -and $left -ceq $right
}
function Exact-Focus($elem) {
    if (-not [WindowsReleaseDesktop]::OwnsLibraryKeyboard($hwnd,$appPid)) { return $false }
    try {
        $active=[Windows.Automation.AutomationElement]::FocusedElement
        return $null -ne $active -and $active.Current.ProcessId -eq $appPid -and (Same-Element $active $elem)
    } catch [Windows.Automation.ElementNotAvailableException] { return $false }
}
function Find-Stock([string]$Name,$Kind,[string]$Id='') {
    $criteria=New-Object 'System.Collections.Generic.List[Windows.Automation.Condition]'
    $criteria.Add([Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$appPid))
    $criteria.Add([Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsOffscreenProperty,$false))
    $criteria.Add([Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$Kind))
    $criteria.Add([Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$Name))
    if($Id){$criteria.Add([Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$Id))}
    $condition=[Windows.Automation.AndCondition]::new($criteria.ToArray())
    $items=@($uia.FindAll([Windows.Automation.TreeScope]::Descendants,$condition))
    if($items.Count -gt 1){throw 'Owned UIA identity was ambiguous.'}
    if($items.Count -eq 1){return $items[0]}
}

function Native-Key([string]$key) { [WindowsStockSettingsInput]::Key($hwnd,$appPid,$key) }
function Control-Center($elem,[bool]$allowTip=$false) {
    $cur=$elem.Current
    if ($cur.ProcessId -ne $appPid -or -not $cur.IsEnabled -or $cur.IsOffscreen) { throw 'Expected visible owned UIA target.' }
    $bound=$cur.BoundingRectangle
    $client=[WindowsTipPairCapture]::ClientOnScreen($hwnd,$appPid,$width,$height,$allowTip)
    $x=[int][Math]::Floor($bound.Left+$bound.Width*.5)
    $y=[int][Math]::Floor($bound.Top+$bound.Height*.5)
    if ($bound.IsEmpty -or $bound.Width -lt 3 -or $bound.Height -lt 3 -or -not $client.Contains($x,$y) -or
        -not [WindowsReleaseDesktop]::OwnsLibraryPoint($hwnd,$appPid,$x,$y)) { throw 'UIA target is outside its input owner.' }
    $hit=[Windows.Automation.AutomationElement]::FromPoint([Windows.Point]::new($x,$y))
    if ($null -eq $hit -or $hit.Current.ProcessId -ne $appPid -or
        ($hit.Current.ControlType -in @($bt,$ed,[Windows.Automation.ControlType]::ListItem) -and -not (Same-Element $hit $elem))) {
        throw 'An unexpected peer covers the UIA target.'
    }
    [PSCustomObject]@{ X=$x; Y=$y; localX=$x-$client.Left; localY=$y-$client.Top; client=$client; bounds=$bound }
}
function Check-SameClickablePoint($elem,$where) {
    $cur=$elem.Current
    if($cur.ProcessId -ne $appPid -or -not $cur.IsEnabled -or $cur.IsOffscreen -or
       -not $cur.BoundingRectangle.Contains([Windows.Point]::new($where.X,$where.Y)) -or
       -not [WindowsReleaseDesktop]::OwnsLibraryPoint($hwnd,$appPid,$where.X,$where.Y)) { return $false }
    $hit=[Windows.Automation.AutomationElement]::FromPoint([Windows.Point]::new($where.X,$where.Y))
    if($null -eq $hit -or $hit.Current.ProcessId -ne $appPid){return $false}
    if ($hit.Current.ControlType -in @($bt,$ed,[Windows.Automation.ControlType]::ListItem) -and
        -not (Same-Element $hit $elem)) {return $false}
    return $true
}
function Pointer-Click($elem,[string]$route) {
    $runtime=$elem.GetRuntimeId() -join ','
    if(-not $runtime){throw 'Expected exact owned click identity.'}
    $where=Control-Center $elem $true
    [WindowsTipPairCapture]::MoveOwnedHover($hwnd,$appPid,$where.X,$where.Y)
    Start-Sleep -Milliseconds 100
    $now=Control-Center $elem $true
    Write-Host ("VIORA_ORDINARY_INFOTIP_CLICK_BOUNDS: " + ([ordered]@{
        size=$dims; route=$route; before=@($where.bounds.Left,$where.bounds.Top,$where.bounds.Width,$where.bounds.Height);
        after=@($now.bounds.Left,$now.bounds.Top,$now.bounds.Width,$now.bounds.Height); expectedSameOwner=$true
    } | ConvertTo-Json -Compress))
    if(-not (Check-SameClickablePoint $elem $where)){
        # Hover may expand the navigation rail. Re-resolve the same exact peer
        # once after layout, never click a different control or a stale point.
        Start-Sleep -Milliseconds 240
        $where=Control-Center $elem $true
        [WindowsTipPairCapture]::MoveOwnedHover($hwnd,$appPid,$where.X,$where.Y)
        Start-Sleep -Milliseconds 65
        $settled=Control-Center $elem $true
        Write-Host ("VIORA_ORDINARY_INFOTIP_CLICK_SETTLED: " + ([ordered]@{size=$dims; route=$route;
            current=@($settled.bounds.Left,$settled.bounds.Top,$settled.bounds.Width,$settled.bounds.Height)} |
            ConvertTo-Json -Compress))
    }
    if(($elem.GetRuntimeId() -join ',') -cne $runtime -or -not (Check-SameClickablePoint $elem $where)){
        throw "Same explicit target could not be proven after the native $route hover layout; no click sent."
    }
    [WindowsReleaseDesktop]::ClickLibraryRow($hwnd,$appPid,$where.X,$where.Y)
    Write-Host "VIORA_ORDINARY_INFOTIP_STEP: $dims actual pointer click $route interface"
}
function Clear-Away {
    [WindowsTipPairCapture]::MoveOwnedHover($hwnd,$appPid,$parkingX,$parkingY)
    Start-Sleep -Milliseconds 400
}
function Pixel-Popup([Drawing.Bitmap]$closed,[string]$phase,[bool]$expectedLegacy) {
    $clock=[Diagnostics.Stopwatch]::StartNew()
    $why='no qualifying frame'
    do {
        Start-Sleep -Milliseconds 140
        $image=[WindowsTipPairCapture]::Capture($hwnd,$appPid,$width,$height,$true)
        try {
            try {
                $measure=[WindowsTipPairCapture]::Diff($closed,$image,$localX,$localY)
                if(-not $expectedLegacy -or ([Math]::Abs($measure.BackgroundR-28) -le 3 -and
                    [Math]::Abs($measure.BackgroundG-30) -le 3 -and [Math]::Abs($measure.BackgroundB-41) -le 3)) {
                    return $measure
                }
                $why="unexpected RGB=$($measure.BackgroundR),$($measure.BackgroundG),$($measure.BackgroundB)"
            } catch { $why=$_.Exception.GetBaseException().Message }
        } finally { $image.Dispose() }
    } while($clock.ElapsedMilliseconds -lt 3200)
    throw "No independently painted $phase popup in the expected owned area: $why"
}
function Assert-PopupPaintCleared([Drawing.Bitmap]$closed,[string]$route) {
    Start-Sleep -Milliseconds 240
    $after=[WindowsTipPairCapture]::Capture($hwnd,$appPid,$width,$height,$false)
    try {
        $still=$null
        try { $still=[WindowsTipPairCapture]::Diff($closed,$after,$localX,$localY) }
        catch {
            if ($_.Exception.GetBaseException().Message -notlike 'A painted hover overlay is not independently corroborated:*'){throw}
        }
        if($null -ne $still){throw "An owned painted overlay still remained after $route."}
    } finally { $after.Dispose() }
}
function Assert-Returned($peer) {
    $null=Wait-Proof 'exact Focus returned to existing Help and Settings occupied same shell' {
        (Exact-Focus $peer) -and ($null -ne (Find-Stock '跟随片源' $bt))
    }
}
function Find-FlyoutBody {
    $condition=[Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$appPid),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsOffscreenProperty,$false),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$tx),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$helpText)
    ))
    foreach($which in @([WindowsReleaseDesktop]::Windows() | Where-Object {
        [WindowsReleaseDesktop]::Owns($_,$appPid)
    })){
        $accessible=[Windows.Automation.AutomationElement]::FromHandle($which)
        if($null -ne $accessible -and $null -ne ($accessible.FindFirst([Windows.Automation.TreeScope]::Descendants,$condition))) {return $true}
    }
    return $false
}

$scratch=Join-Path $env:RUNNER_TEMP ("viora-stock-settings-tooltip-" + [Guid]::NewGuid().ToString('N'))
$null=New-Item -Path $scratch -ItemType Directory
$desktop=$null; $watchNative=$null
$helpText='从下次打开本地视频起生效。“跟随片源”保留片源默认字幕。指定语言时自动匹配，同等匹配优先内嵌；找不到匹配则沿用片源默认。“不显示”关闭起播字幕，但播放时仍可手动选择。'
try {
    $desktop=[WindowsTipPairCapture+CaptureDesktop]::new()
    $watchNative=[SettingsPreferenceRootObserver]::new($known)
    foreach($dims in @('960x540','1600x900')) {
        $s=$dims.Split('x')
        $width=[int]$s[0]; $height=[int]$s[1]
        $sandbox=(New-Item -Path (Join-Path $scratch $dims) -ItemType Directory).FullName
        $childLocal=(New-Item -Path (Join-Path $sandbox 'Local') -ItemType Directory).FullName
        $watchIsolated=[SettingsPreferenceRootObserver]::new($childLocal)
        $job=$null; $none=$null; $keyboardBase=$null; $pointerBase=$null
        try {
            $watchNative.AssertUnwritten(); $watchIsolated.AssertUnwritten()
            $life=[Diagnostics.Stopwatch]::StartNew()
            $job=[WindowsReleaseDesktop+Launch]::new($exe,$stage,$sandbox)
            $appPid=$job.Process.Id
            $hwnd=Wait-Proof 'owned unmodified Release shell' {
                $wins=@([WindowsReleaseDesktop]::Windows() | Where-Object {
                    [WindowsReleaseDesktop]::Owns($_,$appPid) -and [WindowsReleaseDesktop]::Title($_) -ceq 'Viora · 原生预览'
                })
                if($wins.Count -gt 1){throw 'Multiple exact owned shells.'}
                if($wins.Count -eq 1){$wins[0]}
            } 20000
            [void][WindowsReleaseDesktop]::ShowWindow($hwnd,9)
            [void][WindowsReleaseDesktop]::SetForegroundWindow($hwnd)
            $null=Wait-Proof 'real foreground owned native keyboard' { [WindowsReleaseDesktop]::OwnsLibraryKeyboard($hwnd,$appPid) }
            [WindowsTipPairCapture]::Resize($hwnd,$appPid,$width,$height)
            $null=Wait-Proof 'actual 96-DPI settings viewport' { [WindowsTipPairCapture]::HasClientSize($hwnd,$appPid,$width,$height) }
            $uia=[Windows.Automation.AutomationElement]::FromHandle($hwnd)
            $settings=Wait-Proof 'real Settings rail button' { Find-Stock '设置' $bt }
            Pointer-Click $settings 'Settings rail'
            $help=Wait-Proof 'stock accessible subtitle Help trigger' { Find-Stock '默认字幕说明' $bt }
            $auto=Wait-Proof 'stock default subtitle still selected' {
                $p=Find-Stock '跟随片源' $bt
                if($null -ne $p -and $p.Current.ItemStatus -ceq '已选择'){ $p }
            }
            if($help.Current.HelpText -cne $helpText -or -not $help.Current.IsKeyboardFocusable){
                throw 'Help accessibility description or real keyboard target was lost.'
            }
            $location=Control-Center $help $false
            $localX=$location.localX; $localY=$location.localY
            $parkingX=$location.client.Left + [int]($width*.84)
            $parkingY=$location.client.Top + [int]($height*.70)
            Clear-Away
            $none=[WindowsTipPairCapture]::Capture($hwnd,$appPid,$width,$height,$false)
            [WindowsTipPairCapture]::MoveOwnedHover($hwnd,$appPid,$location.X,$location.Y)
            $hover=Pixel-Popup $none 'real pointer hover' $true
            Write-Host "VIORA_ORDINARY_INFOTIP_STEP: $dims painted hovered Help"
            Clear-Away
            Assert-PopupPaintCleared $none 'pointer exit'
            if(Find-FlyoutBody){throw 'Hover left an unexpected real explanation popup.'}
            $target=Find-Stock '默认字幕说明' $bt
            $hops=0
            while (-not (Exact-Focus $target) -and $hops -lt 30) {
                Native-Key Tab
                Start-Sleep -Milliseconds 65
                $hops++
            }
            if ($hops -eq 0 -or -not (Exact-Focus $target)){throw 'Actual Tab did not reach the Help trigger.'}
            $keyboardBase=[WindowsTipPairCapture]::Capture($hwnd,$appPid,$width,$height,$false)
            Native-Key Enter
            $keyboard=Pixel-Popup $keyboardBase 'real keyboard explanation' $false
            $keyboardA11y=Find-FlyoutBody
            Write-Host "VIORA_ORDINARY_INFOTIP_STEP: $dims painted actual keyboard explanation; bodyUIA=$keyboardA11y"
            Native-Key Esc
            Assert-Returned $target
            Assert-PopupPaintCleared $keyboardBase 'keyboard Esc'
            if(Find-FlyoutBody){throw 'Esc left the keyboard explanation visible.'}

            Clear-Away
            $pointerBase=[WindowsTipPairCapture]::Capture($hwnd,$appPid,$width,$height,$false)
            Pointer-Click $target 'subtitle Help'
            $pointer=Pixel-Popup $pointerBase 'real pointer-click explanation' $false
            $pointerA11y=Find-FlyoutBody
            Write-Host "VIORA_ORDINARY_INFOTIP_STEP: $dims painted actual click explanation; bodyUIA=$pointerA11y"
            Clear-Away
            Native-Key Esc
            Assert-Returned $target
            Assert-PopupPaintCleared $keyboardBase 'pointer explanation Esc'
            if(Find-FlyoutBody){throw 'Esc left the pointer explanation visible.'}
            $shellA11y=$target.Current.HelpText -ceq $helpText
            if ($auto.Current.ItemStatus -cne '已选择' -or -not $shellA11y -or
                -not [WindowsTipPairCapture]::HasClientSize($hwnd,$appPid,$width,$height)) {
                throw 'Popup interactions changed selected subtitle, native accessibility or exact viewport.'
            }
            Start-Sleep -Milliseconds 160
            $watchNative.AssertUnwritten(); $watchIsolated.AssertUnwritten()
            Write-Host ("VIORA_ORDINARY_INFOTIP: " + ([ordered]@{
                size=$dims; dpi=96; hover=$hover; keyboardBodyVisibleViaUIA=$keyboardA11y;
                pointerBodyVisibleViaUIA=$pointerA11y; keyboardPainted=($keyboard.Changed -gt 0);
                pointerPainted=($pointer.Changed -gt 0); exactHelpNameAndDescription=$shellA11y;
                tabHops=$hops; escReturnsHelp=$true; autoUnchanged=$true; preferenceEvents=0
            }|ConvertTo-Json -Depth 6 -Compress))
            if ($life.ElapsedMilliseconds -ge 110000 -or
                -not [WindowsReleaseDesktop]::Close($hwnd,$appPid) -or $job.NativeExitCode(6000) -ne 0) {
                throw 'Exact ordinary Settings shell failed normal close.'
            }
            $watchNative.AssertUnwritten(); $watchIsolated.AssertUnwritten()
        } finally {
            if($null -ne $none){$none.Dispose()}
            if($null -ne $keyboardBase){$keyboardBase.Dispose()}
            if($null -ne $pointerBase){$pointerBase.Dispose()}
            if($null -ne $job){$job.Dispose()}
            $watchIsolated.Dispose()
        }
    }
    Write-Host 'viora_ordinary_subtitle_hover_both_sizes=passed'
} finally {
    if($null -ne $watchNative){$watchNative.Dispose()}
    if($null -ne $desktop){$desktop.Dispose()}
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
