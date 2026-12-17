using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace SentryDeck;

public partial class ClipFilterButton : UserControl
{
    public ClipFilterButton() => InitializeComponent();

    internal bool IsOpen => Flyout.IsOpen;

    private void ToggleFilters(object sender, RoutedEventArgs e)
    {
        Flyout.PlacementTarget = (UIElement)Parent;
        Flyout.IsOpen = !Flyout.IsOpen;
    }

    private void OnOpened(object sender, EventArgs e)
    {
        // StaysOpen lets the sidebar receive wheel and scrollbar input without the popup capturing the mouse.
        var owner = Window.GetWindow(this);
        owner.PreviewMouseDown += OnOwnerMouseDown;
        owner.Deactivated += Dismiss;
        owner.LocationChanged += Dismiss;
        owner.SizeChanged += Dismiss;
        EventOptions.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void OnClosed(object sender, EventArgs e)
    {
        if (Window.GetWindow(this) is not { } owner)
            return;

        owner.PreviewMouseDown -= OnOwnerMouseDown;
        owner.Deactivated -= Dismiss;
        owner.LocationChanged -= Dismiss;
        owner.SizeChanged -= Dismiss;
    }

    private void Dismiss(object sender, EventArgs e) => Flyout.IsOpen = false;

    private void OnOwnerMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (IsMouseOver || Flyout.Child.IsMouseOver || FromDate.IsDropDownOpen || ThroughDate.IsDropDownOpen)
            return;

        for (var target = e.OriginalSource as Visual; target is not null; target = VisualTreeHelper.GetParent(target) as Visual)
        {
            if (target is ScrollBar)
                return;
        }

        Flyout.IsOpen = false;
    }

    private void OnFlyoutKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !FromDate.IsDropDownOpen && !ThroughDate.IsDropDownOpen)
        {
            Close();
            e.Handled = true;
        }
    }

    private void Done(object sender, RoutedEventArgs e) => Close();

    internal void Close()
    {
        Flyout.IsOpen = false;
        OpenButton.Focus();
    }
}
