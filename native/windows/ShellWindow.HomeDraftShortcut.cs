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

    private void WireHomeDraftKeyboard(Button button)
    {
        VirtualKey? armed = null;
        void Disarm()
        {
            if (armed is null) return;
            armed = null;
            Activated -= OnActivation;
        }
        void OnActivation(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) Disarm();
        }

        // Leave the native Click path for mouse, touch, and UIA Invoke. A
        // keyboard press, however, must stay on Home until its matching release.
        button.PreviewKeyDown += (_, e) =>
        {
            if (!OwnsHomeDraftOrigin(button) || button.XamlRoot is not { } keyRoot ||
                !ReferenceEquals(FocusManager.GetFocusedElement(keyRoot), button) ||
                e.Key is not (VirtualKey.Enter or VirtualKey.Space) || e.KeyStatus.IsMenuKeyDown ||
                KeyDownNow(VirtualKey.Control) || KeyDownNow(VirtualKey.Shift))
            {
                Disarm();
                return;
            }

            e.Handled = true;
            if (e.KeyStatus.WasKeyDown || armed == e.Key) return;
            Disarm();
            armed = e.Key;
            Activated += OnActivation;
        };
        button.PreviewKeyUp += (_, e) =>
        {
            if (armed != e.Key) return;
            Disarm();
            e.Handled = true;
            if (button.XamlRoot is { } root && ReferenceEquals(FocusManager.GetFocusedElement(root), button))
                OpenHomeServerDraft(button);
        };
        button.LostFocus += (_, _) => Disarm();
        button.PointerPressed += (_, _) => Disarm();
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
