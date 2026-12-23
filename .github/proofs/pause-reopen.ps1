        $null=Wait-For 'original exact row ready without refocus' 5000 { Test-ExactLibraryKeyTarget $sampleName $rowId $listId }
        [WindowsReleaseDesktop]::ActivateFocusedLibraryItem($shell,$appPid)
        $replay=Wait-For 'reopened distinct owned player' 10000 { Get-ExactWindow 'Viora · 本地播放预览' }
        if($replay -eq $shell -or ![WindowsReleaseDesktop]::OwnsLibraryKeyboard($replay,$appPid)){throw 'missing replay owner'}
        $rUi=[Windows.Automation.AutomationElement]::FromHandle($replay)
        $choice=Wait-For 'two real resume choices' 5000 {if((Get-Control $rUi $button '从头播放')){Get-Control $rUi $button '继续播放'}}
        Activate-Button 'resume exact reopened fixture' $replay $choice
        $null=Wait-For 'reopened real playback and visible timeline' 5000 {
            $e=Get-Control $rUi ([Windows.Automation.ControlType]::Slider) '播放进度' 'VioraLocalTimeline'
            if($e -and (Get-Control $rUi $button '暂停' 'VioraLocalPlay')){ $n=$e.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern).Current.Value; $n -gt 1000 -and $n -lt 14000 }
        }
        if(![WindowsReleaseDesktop]::Close($replay,$appPid)){throw 'reopen close failed'}
        $null=Wait-For 'reopen restored original exact row again' 6000 {$replay -notin [WindowsReleaseDesktop]::Windows() -and (Test-ExactLibraryKeyTarget $sampleName $rowId $listId)}
        Write-Output 'viora_pause_reopen=passed'