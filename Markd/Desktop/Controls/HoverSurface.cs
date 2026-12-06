using System.Windows.Input;
using Markd.Controls;
using Microsoft.Maui.Controls.Shapes;

namespace Markd.Desktop.Controls;

/// <summary>What assistive technology announces a surface as.</summary>
public enum HoverSurfaceRole
{
    /// <summary>A button: Invoke.</summary>
    Button,

    /// <summary>One choice among several (a surface with selection styling): selectable, announced with its state.</summary>
    Choice,

    /// <summary>An on/off switch.</summary>
    Toggle
}

/// <summary>
/// A clickable desktop surface. Hover is a first-class state: the fill swaps to <see cref="HoverKey"/>
/// under the pointer, and a selected surface takes <see cref="SelectedKey"/> / <see cref="SelectedStrokeKey"/>.
/// Keys are colour tokens from Colors.xaml ("SurfaceCard" → SurfaceCardLight / SurfaceCardDark); null means transparent.
/// A surface with a Command or a Clicked handler is a control: on Windows <see cref="HoverSurfaceHandler"/> makes it a
/// tab stop that Enter and Space click, and announces it by <see cref="Role"/>.
/// </summary>
public class HoverSurface : Border
{
    public static readonly BindableProperty NormalKeyProperty = Create(nameof(NormalKey), null);
    public static readonly BindableProperty HoverKeyProperty = Create(nameof(HoverKey), "SurfaceCardPressed");
    public static readonly BindableProperty SelectedKeyProperty = Create(nameof(SelectedKey), null);
    public static readonly BindableProperty StrokeKeyProperty = Create(nameof(StrokeKey), null);
    public static readonly BindableProperty SelectedStrokeKeyProperty = Create(nameof(SelectedStrokeKey), null);

    public static readonly BindableProperty CornerRadiusProperty =
        BindableProperty.Create(nameof(CornerRadius), typeof(double), typeof(HoverSurface), 6d,
            propertyChanged: (b, _, n) => ((HoverSurface)b).StrokeShape = new RoundRectangle { CornerRadius = (double)n });

    public static readonly BindableProperty StrokeWidthProperty =
        BindableProperty.Create(nameof(StrokeWidth), typeof(double), typeof(HoverSurface), 1d, propertyChanged: (b, _, _) => ((HoverSurface)b).Apply());

    public static readonly BindableProperty IsSelectedProperty =
        BindableProperty.Create(nameof(IsSelected), typeof(bool), typeof(HoverSurface), false, propertyChanged: (b, _, _) => ((HoverSurface)b).Apply());

    public static readonly BindableProperty IsHoveredProperty =
        BindableProperty.Create(nameof(IsHovered), typeof(bool), typeof(HoverSurface), false, propertyChanged: (b, _, _) => ((HoverSurface)b).Apply());

    public static readonly BindableProperty IsFocusWithinProperty =
        BindableProperty.Create(nameof(IsFocusWithin), typeof(bool), typeof(HoverSurface), false, propertyChanged: (b, _, _) => ((HoverSurface)b).UpdateRevealed());

    public static readonly BindableProperty IsRevealedProperty =
        BindableProperty.Create(nameof(IsRevealed), typeof(bool), typeof(HoverSurface), false);

    public static readonly BindableProperty CommandProperty =
        BindableProperty.Create(nameof(Command), typeof(ICommand), typeof(HoverSurface));

    public static readonly BindableProperty CommandParameterProperty =
        BindableProperty.Create(nameof(CommandParameter), typeof(object), typeof(HoverSurface));

    public HoverSurface()
    {
        StrokeShape = new RoundRectangle { CornerRadius = CornerRadius };
        Apply();

        var pointer = new PointerGestureRecognizer();
        pointer.PointerEntered += (_, _) => { IsHovered = true; UpdateRevealed(); };
        pointer.PointerExited += (_, _) => { IsHovered = false; UpdateRevealed(); };
        GestureRecognizers.Add(pointer);

        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) => OnClicked();
        GestureRecognizers.Add(tap);
    }

    private EventHandler? _clicked;

    public event EventHandler? Clicked
    {
        add
        {
            _clicked += value;
            Handler?.UpdateValue(nameof(IsInteractive));
        }
        remove
        {
            _clicked -= value;
            Handler?.UpdateValue(nameof(IsInteractive));
        }
    }

    public string? NormalKey { get => (string?)GetValue(NormalKeyProperty); set => SetValue(NormalKeyProperty, value); }
    public string? HoverKey { get => (string?)GetValue(HoverKeyProperty); set => SetValue(HoverKeyProperty, value); }
    public string? SelectedKey { get => (string?)GetValue(SelectedKeyProperty); set => SetValue(SelectedKeyProperty, value); }
    public string? StrokeKey { get => (string?)GetValue(StrokeKeyProperty); set => SetValue(StrokeKeyProperty, value); }
    public string? SelectedStrokeKey { get => (string?)GetValue(SelectedStrokeKeyProperty); set => SetValue(SelectedStrokeKeyProperty, value); }
    public double CornerRadius { get => (double)GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }
    public double StrokeWidth { get => (double)GetValue(StrokeWidthProperty); set => SetValue(StrokeWidthProperty, value); }
    public bool IsSelected { get => (bool)GetValue(IsSelectedProperty); set => SetValue(IsSelectedProperty, value); }

    /// <summary>True while the pointer is over the surface; bind hover-revealed children to it.</summary>
    public bool IsHovered { get => (bool)GetValue(IsHoveredProperty); private set => SetValue(IsHoveredProperty, value); }

    /// <summary>True while keyboard focus is on the surface or inside it (set by the platform handler).</summary>
    public bool IsFocusWithin { get => (bool)GetValue(IsFocusWithinProperty); internal set => SetValue(IsFocusWithinProperty, value); }

    /// <summary>
    /// Hovered or focused within: bind hover-revealed children to it, through their Opacity rather than IsVisible, so
    /// the keyboard can still reach them (a hidden child is never a tab stop).
    /// </summary>
    public bool IsRevealed { get => (bool)GetValue(IsRevealedProperty); private set => SetValue(IsRevealedProperty, value); }

    /// <summary>Whether clicking does anything. Only such surfaces take keyboard focus and count as controls.</summary>
    public virtual bool IsInteractive => Command is not null || _clicked is not null;

    /// <summary>A surface with selection styling is one choice among several; anything else is a button.</summary>
    public virtual HoverSurfaceRole Role =>
        SelectedKey is not null || SelectedStrokeKey is not null ? HoverSurfaceRole.Choice : HoverSurfaceRole.Button;

    /// <summary>The name to announce when no SemanticProperties.Description is set: the text it shows.</summary>
    public virtual string? AccessibleText
    {
        get
        {
            var texts = new List<string>();
            Collect(this, texts);
            return texts.Count == 0 ? null : string.Join(", ", texts);

            static void Collect(IVisualTreeElement element, List<string> texts)
            {
                foreach (var child in element.GetVisualChildren())
                {
                    if (child is VisualElement { IsVisible: false })
                        continue;
                    if (child is Label { Text: { Length: > 0 } text })
                        texts.Add(text);
                    else
                        Collect(child, texts);
                }
            }
        }
    }

    public ICommand? Command { get => (ICommand?)GetValue(CommandProperty); set => SetValue(CommandProperty, value); }
    public object? CommandParameter { get => GetValue(CommandParameterProperty); set => SetValue(CommandParameterProperty, value); }

    /// <summary>A click from the keyboard or a screen reader.</summary>
    internal void Activate() => OnClicked();

    protected virtual void OnClicked()
    {
        if (!IsEnabled)
            return;

        if (Command?.CanExecute(CommandParameter) == true)
            Command.Execute(CommandParameter);
        _clicked?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnPropertyChanged(string? propertyName = null)
    {
        base.OnPropertyChanged(propertyName);
        if (propertyName == nameof(Command))
            Handler?.UpdateValue(nameof(IsInteractive));
    }

    private void UpdateRevealed() => IsRevealed = IsHovered || IsFocusWithin;

    private void Apply()
    {
        var fill = IsHovered && HoverKey is not null ? HoverKey
            : IsSelected && SelectedKey is not null ? SelectedKey
            : NormalKey;
        SetToken(BackgroundColorProperty, fill);

        var stroke = IsSelected && SelectedStrokeKey is not null ? SelectedStrokeKey : StrokeKey;
        StrokeThickness = stroke is null ? 0 : StrokeWidth;
        if (stroke is not null)
            SetToken(StrokeProperty, stroke);
    }

    private void SetToken(BindableProperty property, string? key)
    {
        if (key is null)
            this.SetAppThemeColor(property, Colors.Transparent, Colors.Transparent);
        else
            ThemeColors.Bind(this, property, key);
    }

    private static BindableProperty Create(string name, string? defaultKey) =>
        BindableProperty.Create(name, typeof(string), typeof(HoverSurface), defaultKey, propertyChanged: (b, _, _) => ((HoverSurface)b).Apply());
}
