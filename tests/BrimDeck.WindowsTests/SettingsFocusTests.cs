using System.Windows;
using System.Windows.Controls;
using BrimDeck;

// Settings window WPF keyboard focus rules: RadioGroups single Tab stop, RowFocus.Orphaned rescue, and NumberBox clicks + EmptyClickFocus.
internal static class SettingsFocusTests
{
    public static void Run(Action<string, bool> check)
    {
        var group = new StackPanel();
        var one = new RadioButton { GroupName = "g" }; var two = new RadioButton { GroupName = "g" }; var three = new RadioButton { GroupName = "g" };
        foreach (var radio in new[] { one, two, three }) group.Children.Add(radio);
        RadioGroups.SetEnabled(group, true);
        bool Stops(params bool[] expected) => new[] { one, two, three }.Select(radio => System.Windows.Input.KeyboardNavigation.GetIsTabStop(radio)).SequenceEqual(expected);
        two.IsChecked = true; bool onTwo = Stops(false, true, false);
        two.IsChecked = false; bool backToOne = Stops(true, false, false);
        three.IsChecked = true;
        check("RadioGroups keeps a single Tab stop on the checked radio or first when cleared", onTwo && backToOne && Stops(false, false, true));

        var window = new Window { Width = 200, Height = 100, Left = -20000, Top = -20000, ShowActivated = false, WindowStyle = WindowStyle.None };
        var handle = new Border { Focusable = true }; var field = new TextBox(); var details = new StackPanel(); details.Children.Add(field);
        var line = new Grid(); line.Children.Add(handle);
        var inner = new StackPanel(); inner.Children.Add(line); inner.Children.Add(details);
        var row = new Border { Child = inner };
        var outside = new TextBox(); var host = new StackPanel(); host.Children.Add(row); host.Children.Add(outside);
        window.Content = host;
        try
        {
            window.Show();
            bool visibleNotOrphaned = !RowFocus.Orphaned(row, field);
            details.Visibility = Visibility.Collapsed;
            outside.Visibility = Visibility.Collapsed;
            check("RowFocus.Orphaned detects collapsed focused descendants only, ignoring visible/outside/null controls",
                visibleNotOrphaned && RowFocus.Orphaned(row, field) && !RowFocus.Orphaned(row, handle)
                && !RowFocus.Orphaned(row, outside) && !RowFocus.Orphaned(row, null));
        }
        finally { window.Close(); }

        NumberBoxClicks(check);
    }

    private static void Press(UIElement target, bool leftButtonFirst)
    {
        System.Windows.Input.MouseButtonEventArgs Args(RoutedEvent routed) =>
            new(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left) { RoutedEvent = routed, Source = target };
        if (leftButtonFirst) target.RaiseEvent(Args(UIElement.MouseLeftButtonDownEvent));
        target.RaiseEvent(Args(UIElement.MouseDownEvent));
        if (!leftButtonFirst) target.RaiseEvent(Args(UIElement.MouseLeftButtonDownEvent));
    }

    private static void NumberBoxClicks(Action<string, bool> check)
    {
        var holder = new Border { Focusable = true };
        var field = new TextBox { Text = "260", Width = 40 };
        var unit = new TextBlock { Text = "ms" };
        var plus = new System.Windows.Controls.Primitives.RepeatButton { Width = 21, Height = 26, Content = "+" };
        var minus = new System.Windows.Controls.Primitives.RepeatButton { Width = 21, Height = 26, Content = "-" };
        var brush = System.Windows.Media.Brushes.White;
        var chip = NumberBox.Create(field, unit, minus, plus, brush, brush, brush);
        var other = new TextBox { Text = "other" };
        var empty = new Border { Height = 20, Background = System.Windows.Media.Brushes.Transparent };
        var host = new StackPanel(); host.Children.Add(holder); host.Children.Add(chip); host.Children.Add(other); host.Children.Add(empty);
        var window = new Window { Width = 300, Height = 200, Left = -20000, Top = -20000, ShowActivated = false, WindowStyle = WindowStyle.None, Content = host };
        EmptyClickFocus.Attach(window, () => holder);
        try
        {
            window.Show();
            bool boxClicksOk = true;
            foreach (bool leftFirst in new[] { true, false })
                foreach (var target in new UIElement[] { chip, unit })
                {
                    System.Windows.Input.Keyboard.Focus(other);
                    field.Select(0, 0);
                    Press(target, leftFirst);
                    boxClicksOk &= System.Windows.Input.Keyboard.FocusedElement == field && field.SelectedText == "260";
                }
            System.Windows.Input.Keyboard.Focus(field);
            Press(empty, leftButtonFirst: false);
            check("NumberBox padding/unit clicks focus and select the value in either event order, and empty clicks release focus",
                boxClicksOk && System.Windows.Input.Keyboard.FocusedElement == holder);
        }
        finally { window.Close(); }
    }
}
