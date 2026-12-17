using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace BrimDeck;

// A combo box's list does not scroll when the pointer comes onto an item that is only partly in view. WPF focuses the item under
// the pointer, and focus brings the item into view: a list opened at its end has its top item cut, and moving onto that item
// moved the whole list under the pointer. The arrow keys still scroll the list to the item they move to; the wheel scrolls it too.
internal static class ComboLists
{
    public static readonly DependencyProperty SteadyProperty = DependencyProperty.RegisterAttached(
        "Steady", typeof(bool), typeof(ComboLists), new PropertyMetadata(false, (element, e) =>
        {
            if (element is not ComboBoxItem item) return;
            item.RequestBringIntoView -= Keep;
            if ((bool)e.NewValue) item.RequestBringIntoView += Keep;
        }));
    public static bool GetSteady(DependencyObject element) => (bool)element.GetValue(SteadyProperty);
    public static void SetSteady(DependencyObject element, bool value) => element.SetValue(SteadyProperty, value);

    private static void Keep(object sender, RequestBringIntoViewEventArgs e)
    {
        if (ReferenceEquals(e.TargetObject, sender) && ((ComboBoxItem)sender).IsMouseOver && InputManager.Current.MostRecentInputDevice is MouseDevice)
            e.Handled = true;
    }
}
