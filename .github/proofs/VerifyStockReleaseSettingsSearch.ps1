[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{64}\z')][string]$ExpectedStageTree)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or $PSVersionTable.PSVersion.Major -ne 5 -or
    -not [Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0 -or
    -not [Globalization.CultureInfo]::CurrentUICulture.Name.StartsWith('en-') -or
    $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:GITHUB_EVENT_NAME -cne 'push' -or $env:GITHUB_JOB -cne 'owned-ordinary-settings' -or
    $env:GITHUB_REF -cne 'refs/heads/native/review-ordinary-settings-search-4df30fa' -or
    $env:RUNNER_TEMP -notmatch '^[A-Za-z]:\\') {
    throw 'Only the exact isolated Windows-hosted Settings proof.'
}
if (Get-Process -Name 'Viora.Native.Windows' -ErrorAction SilentlyContinue) { throw 'Expected no other native Viora process.' }
$checkout=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'ordinary-candidate')).Path
if ((git -C $checkout rev-parse HEAD).Trim() -cne '4df30fa686b70852382ba8b73b1c6ab61e2cd094' -or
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
    (Join-Path $PSScriptRoot 'WindowsExactSettingsViewport.cs'),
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
function Count-SearchResults {
    $cond=[Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$appPid),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsOffscreenProperty,$false),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$bt),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::HelpTextProperty,'打开此分类，不修改设置。')
    ))
    return $uia.FindAll([Windows.Automation.TreeScope]::Descendants,$cond).Count
}
function Native-Key([string]$key) {
    [WindowsStockSettingsInput]::Key($hwnd,$appPid,$key)
}
function Safe-Point($elem) {
    $cur=$elem.Current
    if ($cur.ProcessId -ne $appPid -or -not $cur.IsEnabled -or $cur.IsOffscreen) { throw 'Not an enabled visible owned UIA point target.' }
    $bound=$cur.BoundingRectangle
    $client=[WindowsExactPlayerHeader]::ClientOnScreen($hwnd,$appPid,$width,$height)
    $x=[int][Math]::Floor($bound.Left + $bound.Width*.5)
    $y=[int][Math]::Floor($bound.Top + $bound.Height*.5)
    if ($bound.IsEmpty -or $bound.Width -lt 3 -or $bound.Height -lt 3 -or
        -not $client.Contains($x,$y) -or -not [WindowsReleaseDesktop]::OwnsLibraryPoint($hwnd,$appPid,$x,$y)) {
        throw 'Target is not on the exact foreground client.'
    }
    $hit=[Windows.Automation.AutomationElement]::FromPoint([Windows.Point]::new($x,$y))
    if($null -eq $hit -or $hit.Current.ProcessId -ne $appPid){throw 'Pointer target escaped the owned process.'}
    if ($hit.Current.ControlType -in @($bt,$ed,[Windows.Automation.ControlType]::Hyperlink,[Windows.Automation.ControlType]::ListItem) -and
        -not (Same-Element $hit $elem)) { throw 'Another interactive UIA element covers the target.' }
    return @($x,$y)
}
function Pointer-Click($elem) {
    $p=Safe-Point $elem
    [WindowsReleaseDesktop]::PointAtLibraryRow($hwnd,$appPid,$p[0],$p[1])
    Start-Sleep -Milliseconds 65
    $now=Safe-Point $elem
    if($now[0] -ne $p[0] -or $now[1] -ne $p[1]){throw 'Pointer target moved.'}
    [WindowsReleaseDesktop]::ClickLibraryRow($hwnd,$appPid,$p[0],$p[1])
}
function Read-Editor {
    $value=$null
    if (-not $editor.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern,[ref]$value) -or
        $null -eq $value -or $value.Current.IsReadOnly) { throw 'Actual Settings TextBox did not expose the stock readable editable value.' }
    return $value.Current.Value
}
function Query([string]$Word,[string]$Result='') {
    if(-not (Exact-Focus $editor)){Pointer-Click $editor}
    $null=Wait-Proof 'exact owned native Settings editor focus' { Exact-Focus $editor }
    Native-Key SelectAll
    [WindowsStockSettingsInput]::Committed($hwnd,$appPid,$Word)
    return Wait-Proof 'actual committed editor value and visible UIA result set' {
        if ((Read-Editor) -cne $Word){return}
        if ($Result) {
            if ((Count-SearchResults) -eq 1){ Find-Stock $Result $bt }
        } elseif ((Count-SearchResults) -eq 0 -and (Find-Stock '没有找到已接入的设置' $tx)) { $true }
    }
}
function Tab-Exact($target) {
    for($hop=0; $hop -lt 30; $hop++) {
        if(Exact-Focus $target) {
            if($hop -eq 0){throw 'Result was already focused before Tab.'}
            return $hop
        }
        Native-Key Tab
        Start-Sleep -Milliseconds 75
    }
    throw 'Real Tab did not reach the exact Settings result.'
}
function No-Write {
    Start-Sleep -Milliseconds 150
    $watchNative.AssertUnwritten()
    $watchIsolated.AssertUnwritten()
}

$scratch=Join-Path $env:RUNNER_TEMP ("viora-stock-settings-" + [Guid]::NewGuid().ToString('N'))
$null=New-Item -Path $scratch -ItemType Directory
$desktop=$null
$watchNative=$null
try {
    $desktop=[WindowsExactPlayerHeader+CaptureDesktop]::new()
    $watchNative=[SettingsPreferenceRootObserver]::new($known)
    foreach($dims in @('960x540','1600x900')) {
        $size=$dims.Split('x')
        $width=[int]$size[0]; $height=[int]$size[1]
        $sandbox=(New-Item -Path (Join-Path $scratch $dims) -ItemType Directory).FullName
        $childLocal=(New-Item -Path (Join-Path $sandbox 'Local') -ItemType Directory).FullName
        $watchIsolated=[SettingsPreferenceRootObserver]::new($childLocal)
        $job=$null
        try {
            No-Write
            $life=[Diagnostics.Stopwatch]::StartNew()
            $job=[WindowsReleaseDesktop+Launch]::new($exe,$stage,$sandbox)
            $appPid=$job.Process.Id
            $hwnd=Wait-Proof 'exact ordinary native Settings shell' {
                $matches=@([WindowsReleaseDesktop]::Windows() | Where-Object {
                    [WindowsReleaseDesktop]::Owns($_,$appPid) -and [WindowsReleaseDesktop]::Title($_) -ceq 'Viora · 原生预览'
                })
                if($matches.Count -gt 1){throw 'Ambiguous owned shell.'}
                if($matches.Count -eq 1){$matches[0]}
            } 20000
            [void][WindowsReleaseDesktop]::ShowWindow($hwnd,9)
            [void][WindowsReleaseDesktop]::SetForegroundWindow($hwnd)
            $null=Wait-Proof 'real foreground owned native keyboard' { [WindowsReleaseDesktop]::OwnsLibraryKeyboard($hwnd,$appPid) }
            [WindowsExactPlayerHeader]::Resize($hwnd,$appPid,$width,$height)
            $null=Wait-Proof 'verified actual 96-DPI client' { [WindowsExactPlayerHeader]::HasClientSize($hwnd,$appPid,$width,$height) }
            $uia=[Windows.Automation.AutomationElement]::FromHandle($hwnd)
            $settings=Wait-Proof 'native Settings rail button' { Find-Stock '设置' $bt }
            Pointer-Click $settings
            $editor=Wait-Proof 'unique mounted Settings TextBox' { Find-Stock '搜索设置' $ed 'VioraSettingsSearch' }
            $seekDefault='快进 / 快退步长：10 秒'
            $null=Wait-Proof 'initial Playback current 10 seconds' { Find-Stock $seekDefault $bt 'VioraSettingsSeekStep' }
            $ch=Query '导航' '左侧导航栏，界面与窗口'
            Native-Key Enter
            Native-Key Esc
            Start-Sleep -Milliseconds 120
            if(-not (Exact-Focus $editor) -or (Read-Editor) -cne '导航' -or
                -not (Find-Stock $seekDefault $bt 'VioraSettingsSeekStep') -or (Count-SearchResults) -ne 1) {
                throw 'Editor Enter/Escape routed a result, changed query or left Settings.'
            }
            Pointer-Click $ch
            $null=Wait-Proof 'real appearance category and safe re-focus' {
                (Exact-Focus $editor) -and (Read-Editor) -ceq '' -and
                (Find-Stock '左侧导航栏' $tx) -and -not (Find-Stock $seekDefault $bt 'VioraSettingsSeekStep') -and
                (Count-SearchResults) -eq 0
            }
            No-Write
            $en=Query 'SUBTITLE' '默认字幕，播放'
            $tabs=Tab-Exact $en
            Native-Key Enter
            $null=Wait-Proof 'real Playback category restoration and inert empty editor' {
                (Exact-Focus $editor) -and (Read-Editor) -ceq '' -and
                (Find-Stock $seekDefault $bt 'VioraSettingsSeekStep') -and
                (Find-Stock '默认字幕说明' $bt) -and (Count-SearchResults) -eq 0
            }
            Native-Key Enter
            Native-Key Enter
            Start-Sleep -Milliseconds 90
            if(-not (Exact-Focus $editor) -or (Read-Editor) -cne '' -or
                -not (Find-Stock $seekDefault $bt 'VioraSettingsSeekStep')) { throw 'Repeated Enter left the harmless editor.' }
            $null=Query '快进 秒' '快进 / 快退步长，播放'
            foreach($unsupported in @('在线字幕','TMDB','导入')){$null=Query $unsupported}
            Native-Key SelectAll
            Native-Key Backspace
            $null=Wait-Proof 'real clear restores original categories' {
                (Exact-Focus $editor) -and (Read-Editor) -ceq '' -and
                (Count-SearchResults) -eq 0 -and -not (Find-Stock '没有找到已接入的设置' $tx) -and
                (Find-Stock '界面与窗口' $bt)
            }
            No-Write
            Write-Host "VIORA_STOCK_SETTINGS_SEARCH: $dims DPI=96 hwnd=$hwnd; owned text and pointer/Tab($tabs)/Enter routes; exact categories; inert editor+clear; 3 unsupported terms; no preference events"

            $imp=Wait-Proof 'unchanged visible seek import control' { Find-Stock '导入快进 / 快退步长' $bt }
            $prior=@([WindowsReleaseDesktop]::Windows())
            Pointer-Click $imp
            $picker=Wait-Proof 'ordinary owned native import file picker' {
                $wins=@([WindowsReleaseDesktop]::Windows() | Where-Object {
                    $_ -notin $prior -and [WindowsReleaseDesktop]::Owns($_,$appPid) -and
                    [WindowsReleaseDesktop]::OwnedDialog($_,$hwnd) -and
                    [WindowsReleaseDesktop]::Title($_) -cin @('Open','Open a file','Select a file') -and
                    [WindowsReleaseDesktop]::PickerTarget($_,$appPid,$hwnd)
                })
                if($wins.Count -gt 1){throw 'Ambiguous owned system picker.'}
                if($wins.Count -eq 1){$wins[0]}
            } 8000
            [WindowsStockSettingsInput]::CancelPicker($picker,$hwnd,$appPid)
            $null=Wait-Proof 'native picker Cancel returns ordinary Settings and exact unchanged step' {
                $picker -notin [WindowsReleaseDesktop]::Windows() -and (Exact-Focus $imp) -and
                (Find-Stock '已取消，未修改设置。' $tx) -and (Find-Stock $seekDefault $bt 'VioraSettingsSeekStep')
            }
            No-Write
            Write-Host "VIORA_STOCK_SETTINGS_PICKER_CANCEL: $dims DPI=96 exact native import picker Escape, restored focus, unchanged 10 seconds"
            $help=Wait-Proof 'unchanged visible subtitle info button' { Find-Stock '默认字幕说明' $bt }
            $helpText='从下次打开本地视频起生效。“跟随片源”保留片源默认字幕。指定语言时自动匹配，同等匹配优先内嵌；找不到匹配则沿用片源默认。“不显示”关闭起播字幕，但播放时仍可手动选择。'
            Pointer-Click $help
            $null=Wait-Proof 'actual subtitle Help popup full explanatory text' { Find-Stock $helpText $tx }
            Native-Key Esc
            $null=Wait-Proof 'Help Escape hides explanation and retains native Settings' {
                -not (Find-Stock $helpText $tx) -and (Find-Stock $seekDefault $bt 'VioraSettingsSeekStep')
            }
            No-Write
            Write-Host "VIORA_STOCK_SETTINGS_INFO_ESCAPE: $dims DPI=96 real Help text open then Escape"
            if(-not [WindowsExactPlayerHeader]::HasClientSize($hwnd,$appPid,$width,$height) -or $life.ElapsedMilliseconds -ge 110000 -or
               -not [WindowsReleaseDesktop]::Close($hwnd,$appPid) -or $job.NativeExitCode(6000) -ne 0) {
                throw 'Ordinary stock shell did not close normally in exact owned size before its watchdog.'
            }
            No-Write
        } finally {
            if($null -ne $job) { $job.Dispose() }
            $watchIsolated.Dispose()
        }
    }
    Write-Host 'viora_stock_release_settings_search_both_sizes=passed'
} finally {
    if($null -ne $watchNative){$watchNative.Dispose()}
    if($null -ne $desktop){$desktop.Dispose()}
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
