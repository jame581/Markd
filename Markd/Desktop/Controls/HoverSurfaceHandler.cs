using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Markd.Desktop.Controls;

/// <summary>
/// Makes a <see cref="HoverSurface"/> a real control on Windows. A Border's panel is not focusable and UI Automation
/// reports it as a pane, so without this the keyboard could not reach any desktop button and Narrator could not
/// press one. An interactive surface becomes a tab stop with the system focus visual, Enter and Space click it, focus
/// inside it reveals hover-only children, and it is announced by its role with the matching action.
/// </summary>
public sealed class HoverSurfaceHandler : BorderHandler
{
    public static readonly IPropertyMapper<HoverSurface, HoverSurfaceHandler> SurfaceMapper =
        new PropertyMapper<HoverSurface, HoverSurfaceHandler>(Mapper)
        {
            [nameof(HoverSurface.IsInteractive)] = MapFocusable,
            [nameof(IView.IsEnabled)] = MapIsEnabled,
            [nameof(HoverSurface.IsSelected)] = MapIsSelected,
            [nameof(DeskToggle.IsToggled)] = MapIsToggled,
        };

    public HoverSurfaceHandler() : base(SurfaceMapper)
    {
    }

    private HoverSurface Surface => (HoverSurface)VirtualView;

    protected override ContentPanel CreatePlatformView() => new HoverPanel(this) { CrossPlatformLayout = VirtualView };

    protected override void ConnectHandler(ContentPanel platformView)
    {
        base.ConnectHandler(platformView);
        platformView.UseSystemFocusVisuals = true;
        platformView.KeyDown += OnKeyDown;
        platformView.GotFocus += OnGotFocus;
        platformView.LostFocus += OnLostFocus;
    }

    protected override void DisconnectHandler(ContentPanel platformView)
    {
        platformView.KeyDown -= OnKeyDown;
        platformView.GotFocus -= OnGotFocus;
        platformView.LostFocus -= OnLostFocus;
        base.DisconnectHandler(platformView);
    }

    private static void MapFocusable(HoverSurfaceHandler handler, HoverSurface surface) =>
        handler.PlatformView.IsTabStop = surface.IsInteractive && surface.IsEnabled;

    private static void MapIsEnabled(HoverSurfaceHandler handler, HoverSurface surface)
    {
        ViewHandler.MapIsEnabled(handler, surface);
        MapFocusable(handler, surface);
    }

    private static void MapIsSelected(HoverSurfaceHandler handler, HoverSurface surface)
    {
        if (surface.Role == HoverSurfaceRole.Choice)
            Peer(handler)?.RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, !surface.IsSelected, surface.IsSelected);
    }

    private static void MapIsToggled(HoverSurfaceHandler handler, HoverSurface surface)
    {
        if (surface is DeskToggle toggle)
            Peer(handler)?.RaisePropertyChangedEvent(TogglePatternIdentifiers.ToggleStateProperty,
                toggle.IsToggled ? ToggleState.Off : ToggleState.On, toggle.IsToggled ? ToggleState.On : ToggleState.Off);
    }

    // Only a peer that already exists (a client is listening) is told; creating one here would be wasted work.
    private static AutomationPeer? Peer(HoverSurfaceHandler handler) =>
        handler.PlatformView is { } view ? FrameworkElementAutomationPeer.FromElement(view) : null;

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // A focused child (a button inside a row) handles its own keys.
        if (!ReferenceEquals(e.OriginalSource, PlatformView) || e.Key is not (VirtualKey.Enter or VirtualKey.Space))
            return;

        e.Handled = true;
        Surface.Activate();
    }

    private void OnGotFocus(object sender, RoutedEventArgs e) => Surface.IsFocusWithin = true;

    // Focus moving between children also passes through here: decide once it has settled.
    private void OnLostFocus(object sender, RoutedEventArgs e) =>
        PlatformView?.DispatcherQueue.TryEnqueue(() =>
        {
            if (PlatformView is { XamlRoot: { } root } panel && VirtualView is HoverSurface surface)
                surface.IsFocusWithin = Contains(panel, FocusManager.GetFocusedElement(root) as DependencyObject);
        });

    private static bool Contains(DependencyObject ancestor, DependencyObject? element)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
                return true;
        }

        return false;
    }

    private sealed class HoverPanel(HoverSurfaceHandler handler) : ContentPanel
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new HoverSurfacePeer(this, handler);
    }

    private sealed class HoverSurfacePeer(FrameworkElement owner, HoverSurfaceHandler handler)
        : FrameworkElementAutomationPeer(owner), IInvokeProvider, ISelectionItemProvider, IToggleProvider
    {
        private HoverSurface? Surface => handler.VirtualView as HoverSurface;

        private bool IsControl => Surface is { IsInteractive: true };

        protected override AutomationControlType GetAutomationControlTypeCore() =>
            !IsControl ? base.GetAutomationControlTypeCore()
            : Surface!.Role == HoverSurfaceRole.Choice ? AutomationControlType.RadioButton
            : AutomationControlType.Button;

        protected override string GetClassNameCore() => nameof(HoverSurface);

        protected override string GetNameCore()
        {
            var name = base.GetNameCore();
            return string.IsNullOrEmpty(name) && IsControl ? Surface!.AccessibleText ?? "" : name;
        }

        protected override bool IsKeyboardFocusableCore() => IsControl && Surface!.IsEnabled;

        protected override object? GetPatternCore(PatternInterface patternInterface)
        {
            if (Surface is { IsInteractive: true } surface)
            {
                switch (patternInterface)
                {
                    case PatternInterface.Invoke when surface.Role == HoverSurfaceRole.Button:
                    case PatternInterface.SelectionItem when surface.Role == HoverSurfaceRole.Choice:
                    case PatternInterface.Toggle when surface.Role == HoverSurfaceRole.Toggle:
                        return this;
                }
            }

            return base.GetPatternCore(patternInterface);
        }

        public void Invoke() => Surface?.Activate();

        public bool IsSelected => Surface?.IsSelected == true;

        public IRawElementProviderSimple? SelectionContainer => null;

        public void Select()
        {
            if (Surface is { IsSelected: false } surface)
                surface.Activate();
        }

        public void AddToSelection() => Select();

        public void RemoveFromSelection()
        {
            // One of several choices: it is deselected by choosing another.
        }

        public ToggleState ToggleState => Surface is DeskToggle { IsToggled: true } ? ToggleState.On : ToggleState.Off;

        public void Toggle() => Surface?.Activate();
    }
}
