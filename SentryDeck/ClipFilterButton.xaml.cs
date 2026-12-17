using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace SentryDeck;

public partial class ClipFilterButton : UserControl
{
    public ClipFilterButton() => InitializeComponent();

    internal bool IsOpen => Flyout.IsOpen;

    private void OpenFilters(object sender, RoutedEventArgs e)
    {
        Flyout.PlacementTarget = (UIElement)Parent;
        Flyout.IsOpen = true;
    }

    private void OnOpened(object sender, EventArgs e)
    {
        // Let a second click on the funnel dismiss the popup without immediately opening it again.
        OpenButton.IsHitTestVisible = false;
        EventOptions.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void OnClosed(object sender, EventArgs e) => OpenButton.IsHitTestVisible = true;

    // The calendar takes mouse capture in its own popup.
    // Wait for the click that selected a day to finish before resuming outside-click dismissal.
    private void CalendarOpened(object sender, RoutedEventArgs e) => Flyout.StaysOpen = true;

    private void CalendarClosed(object sender, RoutedEventArgs e) =>
        Dispatcher.InvokeAsync(() => Flyout.StaysOpen = FromDate.IsDropDownOpen || ThroughDate.IsDropDownOpen, DispatcherPriority.Background);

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
