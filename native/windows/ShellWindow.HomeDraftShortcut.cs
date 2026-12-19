using System;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using CoreVirtualKeyStates = Windows.UI.Core.CoreVirtualKeyStates;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private Action? _cancelHomeDraftHandoff;

    private bool OwnsHomeDraftOrigin(Button button) =>
        !_exiting && !_draftDialogOpen && !_choosingLibraryFile && _selected == ShellPage.Home &&
        ReferenceEquals(_welcome?.Add.Button, button) && button.IsLoaded &&
        button.XamlRoot is { } root && ReferenceEquals(_root.XamlRoot, root);

    private static bool KeyDownNow(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void OpenHomeServerDraft(Button button)
    {
        if (!OwnsHomeDraftOrigin(button) || KeyDownNow(VirtualKey.Enter) || KeyDownNow(VirtualKey.Space)) return;
        SelectPage(ShellPage.Library, openHomeDraft: true);
    }

    private static bool IsModifiedHomeDraftKey(KeyRoutedEventArgs e) =>
        e.KeyStatus.IsMenuKeyDown || KeyDownNow(VirtualKey.Menu) ||
        KeyDownNow(VirtualKey.Control) || KeyDownNow(VirtualKey.Shift) ||
        KeyDownNow(VirtualKey.LeftWindows) || KeyDownNow(VirtualKey.RightWindows);

    private void WireHomeDraftKeyboard(Button button)
    {
        VirtualKey? armed = null;
        bool systemSpace = false, suppressSystemSpaceClick = false;
        KeyEventHandler? observeKey = null;
        PointerEventHandler? observePointer = null;

        void Disarm()
        {
            if (armed is null) return;
            armed = null;
            if (observeKey is not null) _root.RemoveHandler(UIElement.PreviewKeyDownEvent, observeKey);
            if (observePointer is not null) _root.RemoveHandler(UIElement.PointerPressedEvent, observePointer);
            Activated -= OnActivation;
        }
        void OnActivation(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) Disarm();
        }
        bool OwnsFocus() => OwnsHomeDraftOrigin(button) && button.XamlRoot is { } root &&
            ReferenceEquals(FocusManager.GetFocusedElement(root), button);

        observeKey = (_, e) =>
        {
            if (e.Key != armed || e.Handled || IsModifiedHomeDraftKey(e)) Disarm();
        };
        observePointer = (_, _) => Disarm();

        // Keep real pointer/touch and UIA Invoke on Button.Click. Handle
        // keyboard activation on this one focused control, not in Shell's
        // shortcut router or on its other buttons.
        button.Click += (_, _) =>
        {
            if (!suppressSystemSpaceClick) OpenHomeServerDraft(button);
        };
        button.PreviewKeyDown += (_, e) =>
        {
            if (!OwnsFocus() || e.Key is not (VirtualKey.Enter or VirtualKey.Space))
            {
                Disarm();
                return;
            }

            bool menuSpace = e.Key == VirtualKey.Space &&
                (e.KeyStatus.IsMenuKeyDown || KeyDownNow(VirtualKey.Menu));
            if (menuSpace)
            {
                Disarm();
                systemSpace = true;
                return; // Leave Alt+Space to Windows' system menu.
            }
            if (e.Key == VirtualKey.Space && !e.KeyStatus.WasKeyDown) systemSpace = false;
            e.Handled = true; // Do not let native ButtonBase arm modified Enter/Space.
            if (IsModifiedHomeDraftKey(e))
            {
                Disarm();
                return;
            }
            if (e.KeyStatus.WasKeyDown || armed == e.Key) return;
            Disarm();
            armed = e.Key;
            // Escape or Back may already be handled by the shell, and a
            // ButtonBase handles real press. Observe them without stealing either.
            _root.AddHandler(UIElement.PreviewKeyDownEvent, observeKey, handledEventsToo: true);
            _root.AddHandler(UIElement.PointerPressedEvent, observePointer, handledEventsToo: true);
            Activated += OnActivation;
        };

        button.PreviewKeyUp += (_, e) =>
        {
            if (e.Key is not (VirtualKey.Enter or VirtualKey.Space)) return;
            if (e.Key == VirtualKey.Space && systemSpace)
            {
                systemSpace = false;
                suppressSystemSpaceClick = true;
                DispatcherQueue.TryEnqueue(() => suppressSystemSpaceClick = false);
                return; // Ignore only any native Click from this system-chord release.
            }

            bool activate = armed == e.Key && !IsModifiedHomeDraftKey(e) && OwnsFocus();
            Disarm();
            e.Handled = true;
            if (activate) OpenHomeServerDraft(button);
        };
        button.LostFocus += (_, _) => Disarm();
        button.PointerCaptureLost += (_, _) => Disarm();
        button.Unloaded += (_, _) => Disarm();
    }

    private sealed record HomeDraftMount(Action<bool> ReadFinished, Action Retire);

    private HomeDraftMount WatchHomeDraftMount(Button add, FrameworkElement section, Func<bool> isCurrent,
        Func<Task> open)
    {
        bool waiting = true, readSucceeded = false;
        KeyEventHandler? key = null;
        PointerEventHandler? pointer = null;

        void Retire()
        {
            if (!waiting) return;
            waiting = false;
            if (_cancelHomeDraftHandoff == (Action)Retire) _cancelHomeDraftHandoff = null;
            if (key is not null) _root.RemoveHandler(UIElement.KeyDownEvent, key);
            if (pointer is not null) _root.RemoveHandler(UIElement.PointerPressedEvent, pointer);
            add.Loaded -= OnLoaded;
            add.GotFocus -= OnLoaded;
            add.LostFocus -= OnRetirement;
            section.Unloaded -= OnRetirement;
            Activated -= OnActivation;
        }
        void OnRetirement(object sender, RoutedEventArgs args) => Retire();
        void OnActivation(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) Retire();
        }
        void OnLoaded(object sender, RoutedEventArgs args) => TryOpen();

        void TryOpen()
        {
            if (!waiting || !readSucceeded || !add.IsLoaded || !add.IsEnabled || !isCurrent() ||
                _selected != ShellPage.Library || !ReferenceEquals(_pageFocus, add) ||
                _draftDialogOpen || _choosingLibraryFile || add.XamlRoot is not { } root ||
                !ReferenceEquals(_root.XamlRoot, root) ||
                !ReferenceEquals(FocusManager.GetFocusedElement(root), add)) return;

            // Retire before showing the dialog: focus events, a late read or
            // navigation can never open the same handoff a second time.
            Retire();
            _ = open();
        }

        key = (_, _) => Retire();
        pointer = (_, _) => Retire();
        _cancelHomeDraftHandoff = Retire;
        _root.AddHandler(UIElement.KeyDownEvent, key, handledEventsToo: true);
        _root.AddHandler(UIElement.PointerPressedEvent, pointer, handledEventsToo: true);
        add.Loaded += OnLoaded;
        add.GotFocus += OnLoaded;
        add.LostFocus += OnRetirement;
        section.Unloaded += OnRetirement;
        Activated += OnActivation;
        return new(ready =>
        {
            if (!ready) { Retire(); return; }
            readSucceeded = true;
            TryOpen();
        }, Retire);
    }
}
