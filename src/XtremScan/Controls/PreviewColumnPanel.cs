using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace XtremScan.Controls;

/// <summary>
/// Colonne de droite de la page Scanner, posée dans un <see cref="ScrollViewer"/> vertical (tests n° 10, D-3 ; tests n° 11, D-1).
/// Le premier enfant (l'aperçu) reçoit la hauteur visible moins celle des autres enfants, jamais moins de
/// <see cref="MinFirstHeight"/> ; les autres enfants sont empilés dessous, à leur hauteur naturelle. S'il n'y a pas la place,
/// le contenu dépasse la hauteur visible et le ScrollViewer défile.
/// </summary>
/// <remarks>
/// L'aperçu est toujours mesuré avec une hauteur <b>finie</b>, tirée de <see cref="ViewportHeight"/> (hauteur du ScrollViewer,
/// posée par la page) et jamais de ce qu'il contient. Une ligne <c>*</c> d'une Grid dans un ScrollViewer vertical est mesurée
/// en hauteur infinie : elle prenait la hauteur demandée par l'aperçu zoomé (<c>PageHost.Height</c> = hauteur de l'aperçu × zoom),
/// l'aperçu grandissait, son <c>SizeChanged</c> agrandissait <c>PageHost</c>, et ainsi de suite : <c>LayoutCycleException</c>
/// dès le premier cran de Ctrl + molette (tests n° 11, D-1).
/// </remarks>
public sealed partial class PreviewColumnPanel : Panel
{
    public static readonly DependencyProperty ViewportHeightProperty = DependencyProperty.Register(
        nameof(ViewportHeight), typeof(double), typeof(PreviewColumnPanel), new PropertyMetadata(0d, OnLayoutPropertyChanged));

    public static readonly DependencyProperty MinFirstHeightProperty = DependencyProperty.Register(
        nameof(MinFirstHeight), typeof(double), typeof(PreviewColumnPanel), new PropertyMetadata(240d, OnLayoutPropertyChanged));

    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing), typeof(double), typeof(PreviewColumnPanel), new PropertyMetadata(8d, OnLayoutPropertyChanged));

    /// <summary>Hauteur visible du ScrollViewer parent (0 tant qu'elle n'est pas connue : l'aperçu prend alors son minimum).</summary>
    public double ViewportHeight
    {
        get => (double)GetValue(ViewportHeightProperty);
        set => SetValue(ViewportHeightProperty, value);
    }

    /// <summary>Hauteur minimale du premier enfant (l'aperçu).</summary>
    public double MinFirstHeight
    {
        get => (double)GetValue(MinFirstHeightProperty);
        set => SetValue(MinFirstHeightProperty, value);
    }

    /// <summary>Espace entre deux enfants visibles.</summary>
    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((PreviewColumnPanel)d).InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = availableSize.Width;
        var rest = 0d;
        var desiredWidth = 0d;
        for (var i = 1; i < Children.Count; i++)
        {
            var child = Children[i];
            child.Measure(new Size(width, double.PositiveInfinity));
            rest += HeightWithSpacing(child);
            desiredWidth = Math.Max(desiredWidth, child.DesiredSize.Width);
        }

        var first = FirstHeight(rest);
        if (Children.Count > 0)
        {
            // Hauteur finie, indépendante du contenu de l'aperçu : pas de rétroaction possible.
            Children[0].Measure(new Size(width, first));
            desiredWidth = Math.Max(desiredWidth, Children[0].DesiredSize.Width);
        }

        return new Size(double.IsInfinity(width) ? desiredWidth : width, first + rest);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var rest = 0d;
        for (var i = 1; i < Children.Count; i++)
        {
            rest += HeightWithSpacing(Children[i]);
        }

        // Le ScrollViewer peut donner plus que la hauteur demandée : le surplus va à l'aperçu.
        var first = Math.Max(FirstHeight(rest), finalSize.Height - rest);
        var y = 0d;
        for (var i = 0; i < Children.Count; i++)
        {
            var child = Children[i];
            if (i == 0)
            {
                child.Arrange(new Rect(0, 0, finalSize.Width, first));
                y = first;
                continue;
            }

            if (child.Visibility != Visibility.Visible)
            {
                child.Arrange(new Rect(0, y, 0, 0));
                continue;
            }

            y += Spacing;
            child.Arrange(new Rect(0, y, finalSize.Width, child.DesiredSize.Height));
            y += child.DesiredSize.Height;
        }

        return finalSize;
    }

    private double FirstHeight(double rest)
    {
        var viewport = ViewportHeight > 0 && !double.IsInfinity(ViewportHeight) ? ViewportHeight : 0;
        return Math.Max(MinFirstHeight, viewport - rest);
    }

    private double HeightWithSpacing(UIElement child)
    {
        return child.Visibility == Visibility.Visible ? Spacing + child.DesiredSize.Height : 0;
    }
}
