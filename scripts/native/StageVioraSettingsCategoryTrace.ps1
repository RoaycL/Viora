param([Parameter(Mandatory)][string]$Scratch)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:GITHUB_REPOSITORY -cne 'RoaycL/Viora' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    -not [IO.Path]::GetFullPath($Scratch).StartsWith([IO.Path]::GetFullPath($env:RUNNER_TEMP).TrimEnd('\') + '\',
        [StringComparison]::OrdinalIgnoreCase)) { throw 'Expected the disposable hosted diagnostic scratch.' }
$file = Join-Path $Scratch 'native/windows/ShellWindow.Settings.cs'
$script:source = [IO.File]::ReadAllText($file).Replace([string][char]13 + [char]10,[string][char]10)
function Swap([string]$From,[string]$To) {
    $From = $From.Replace([string][char]13 + [char]10,[string][char]10)
    $To = $To.Replace([string][char]13 + [char]10,[string][char]10)
    if ([regex]::Matches($script:source,[regex]::Escape($From)).Count -ne 1) {
        throw "Exact rejected source anchor not found exactly once: $($From.Split([char]10)[0])"
    }
    $script:source = $script:source.Replace($From,$To)
}
Swap @'
        // Record a one-use, routed Settings key, not the shell's last input mode.
'@ @'
        CategoryProbe.Hook(this);
        // Record a one-use, routed Settings key, not the shell's last input mode.
'@
Swap @'
            pendingTraversal = (origin, args.Key);
'@ @'
            pendingTraversal = (origin, args.Key);
            CategoryProbe.Note("KeyReceipt", _settings, _settings?.ActiveCategory ?? -1, revision, origin, root,
                detail: (int)args.Key);
'@
Swap @'
                if (inputRevision == revision) pendingTraversal = null;
'@ @'
                if (inputRevision == revision)
                {
                    CategoryProbe.Note("ReceiptExpires", _settings, _settings?.ActiveCategory ?? -1, revision,
                        pendingTraversal?.Origin, root);
                    pendingTraversal = null;
                }
'@
Swap @'
                button.LosingFocus += (_, _) => focusRevision++;
'@ @'
                button.LosingFocus += (_, args) =>
                {
                    focusRevision++;
                    CategoryProbe.Note("CategoryLosingFocus", _settings, _settings?.ActiveCategory ?? -1, focusRevision,
                        args.OldFocusedElement, args.NewFocusedElement, index, (int)args.Direction);
                };
'@
Swap @'
                    int revision = ++focusRevision;
                    if (pendingTraversal is not { } traversal ||
'@ @'
                    int revision = ++focusRevision;
                    CategoryProbe.Note("CategoryGettingFocus", _settings, _settings?.ActiveCategory ?? -1, revision,
                        args.OldFocusedElement, args.NewFocusedElement, index, (int)args.Direction, pendingTraversal?.Origin);
                    if (pendingTraversal is not { } traversal ||
'@
Swap @'
                    pendingTraversal = null;

                    if (_settings is not { } owner
'@ @'
                    pendingTraversal = null;
                    CategoryProbe.Note("ReceiptMatches", _settings, _settings?.ActiveCategory ?? -1, revision,
                        traversal.Origin, button, index, (int)traversal.Key);

                    if (_settings is not { } owner
'@
Swap @'
                        if (owner.CompleteCategoryTraversal != Complete) return;
'@ @'
                        CategoryProbe.Note("ReceiptCompletes", owner, owner.ActiveCategory, revision, button, _pageFocus,
                            CategoryProbe.Flags(_pageFocus, owner.CompleteCategoryTraversal == Complete), focusRevision);
                        if (owner.CompleteCategoryTraversal != Complete) return;
'@
Swap @'
    private bool FocusPlaybackChoices() =>
        _settings is not null && _pageFocus?.Focus(_keyboard ? FocusState.Keyboard : FocusState.Programmatic) == true;
'@ @'
    private bool FocusPlaybackChoices()
    {
        var target = _pageFocus;
        var owner = _settings;
        CategoryProbe.Note("FocusStart", owner, owner?.ActiveCategory ?? -1, 0, target, flags: CategoryProbe.Flags(target));
        bool result = _settings is not null && _pageFocus?.Focus(_keyboard ? FocusState.Keyboard : FocusState.Programmatic) == true;
        CategoryProbe.Note("FocusReturn", owner, owner?.ActiveCategory ?? -1, 0, target,
            flags: CategoryProbe.Flags(target), detail: result ? 1 : 0);
        return result;
    }
'@
Swap @'
        settings.CompleteCategoryTraversal?.Invoke();
        return ReferenceEquals(focused, settings.Categories[settings.ActiveCategory].Button) && FocusPlaybackChoices();
'@ @'
        CategoryProbe.Note("RightBefore", settings, settings.ActiveCategory, 0, focused, _pageFocus,
            CategoryProbe.Flags(_pageFocus, settings.CompleteCategoryTraversal is not null));
        settings.CompleteCategoryTraversal?.Invoke();
        CategoryProbe.Note("RightAfterReceipt", settings, settings.ActiveCategory, 0, focused, _pageFocus,
            CategoryProbe.Flags(_pageFocus));
        bool handled = ReferenceEquals(focused, settings.Categories[settings.ActiveCategory].Button) && FocusPlaybackChoices();
        CategoryProbe.Note("RightResult", settings, settings.ActiveCategory, 0, focused, _pageFocus,
            CategoryProbe.Flags(_pageFocus), handled ? 1 : 0);
        return handled;
'@
Swap @'
        else PopulateAppearanceSettings(settings);
        Layout();
'@ @'
        else PopulateAppearanceSettings(settings);
        var target = _pageFocus;
        CategoryProbe.Note("PanelMount", settings, index, 0, target, settings.Categories[index].Button,
            CategoryProbe.Flags(target));
        if (target is { IsLoaded: false })
        {
            target.Loaded += OnProbeTargetLoaded;
            void OnProbeTargetLoaded(object sender, RoutedEventArgs args)
            {
                target.Loaded -= OnProbeTargetLoaded;
                CategoryProbe.Note("TargetLoaded", settings, index, 0, target, settings.Categories[index].Button,
                    CategoryProbe.Flags(target));
            }
        }
        Layout();
'@
[IO.File]::WriteAllText($file,$script:source,[System.Text.UTF8Encoding]::new($false))
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'VioraSettingsCategoryTraceProbe.cs') -Destination (Join-Path $Scratch 'native/windows')
