using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BrimDeck.Core;

namespace BrimDeck;

// The city menu under the place: the current location (when it is used) and the saved cities, each with its icon and temperature
// from what is cached already (the menu fetches nothing), and "管理城市…", which opens the weather settings.
internal sealed partial class WeatherView
{
    private ContextMenu? _menu;

    private void OpenMenu(Button anchor, WeatherSnapshot shown)
    {
        var menu = _menu = BuildMenu(shown);
        // The place shows as pressed while its menu is open.
        if (anchor.Content is Border face)
        {
            menu.Opened += (_, _) => face.Background = UI.Brush(Look.FillSelected);
            menu.Closed += (_, _) => face.Background = Brushes.Transparent;
        }
        _deck.ShowWeatherMenu(anchor, menu);
    }

    // The menu's rows; the README renderer draws it without opening it.
    internal ContextMenu BuildMenu(WeatherSnapshot shown)
    {
        // As wide as its rows, 232 at least (the shared style's 280 is the music sources'); past 360 a parent's name is cut.
        var menu = new ContextMenu { Style = (Style)_deck.FindResource("MediaSourceMenu"), Tag = "weather", Width = double.NaN, MinWidth = 232, MaxWidth = 360 };
        menu.SetValue(MainWindow.SuppressToolTipsProperty, true);
        if (Prefs.UseLocation)
        {
            string key = state.DisplayAutoKey;
            string name = AutoSelected ? shown.Name : state.LocatedCity?.Name ?? (state.TrySnapshot(key, out var located) ? located.Name : "");
            menu.Items.Add(MenuRow(name, true, AutoSelected, key, -1));
        }
        for (int i = 0; i < state.Cities.Count; i++)
            menu.Items.Add(MenuRow(state.Cities[i].Name, false, !AutoSelected && state.Selected == i, state.KeyFor(state.Cities[i]), i));
        menu.Items.Add(new Separator { Style = (Style)_deck.FindResource("MediaSourceMenuSeparator") });
        var manage = new MenuItem
        {
            Style = (Style)_deck.FindResource("MediaSourceMenuItem"), Tag = "action", Height = 30,
            Header = new Grid { Height = 30, Children = { Text(Loc.T("管理城市…", "Manage cities…"), 12.5, Look.Primary) } }
        };
        manage.Click += (_, _) => { CloseMenu(); _deck.OpenWeatherSettings(); };
        menu.Items.Add(manage);
        return menu;
    }

    private MenuItem MenuRow(string full, bool location, bool chosen, string key, int index)
    {
        var (name, parent) = PlaceNames(full);
        if (name.Length == 0 || name == "当前位置") name = Loc.T("当前位置", "Current location");
        var row = new Grid { MinWidth = 196, Height = 30 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // The pin, the name and, on the name's baseline, the parent's name, which is the one cut where the menu is at its widest.
        var words = new Grid();
        words.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        words.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        words.ColumnDefinitions.Add(new ColumnDefinition());
        if (location)
        {
            var pin = Line(PinIcon, 11, Look.Secondary);
            pin.Margin = new Thickness(0, 0, 5, 0);
            words.Children.Add(pin);
        }
        var named = Text(name, 12.5, Look.Primary);
        Grid.SetColumn(named, 1); words.Children.Add(named);
        if (parent.Length > 0)
        {
            var above = Text(parent, 12, Look.Secondary);
            above.BaselineWith = named;
            above.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(above, 2); words.Children.Add(above);
        }
        row.Children.Add(words);
        if (key.Length > 0 && state.TrySnapshot(key, out var cached) && cached.Temperature is { } temperature && DateTimeOffset.Now - cached.FetchedAt < TimeSpan.FromHours(2))
        {
            if (cached.WeatherCode is { } code)
            {
                var icon = new WeatherIcon(WeatherIcons.For(code, cached.IsDay), Inks, 16) { Margin = new Thickness(20, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(icon, 2); row.Children.Add(icon);
            }
            var figure = Text(Degree(temperature), 12.5, Look.Primary);
            figure.MinWidth = 28; figure.Text.TextAlignment = TextAlignment.Right; figure.Margin = new Thickness(6, 0, 0, 0);
            Grid.SetColumn(figure, 3); row.Children.Add(figure);
        }
        var item = new MenuItem { Style = (Style)_deck.FindResource("MediaSourceMenuItem"), Header = row, Tag = "single", IsCheckable = true, IsChecked = chosen, Height = 30 };
        System.Windows.Automation.AutomationProperties.SetName(item, location ? Loc.T("当前位置 ", "Current location ") + name : name);
        item.Click += (_, _) => _ = ChooseCityAsync(index);
        return item;
    }

    private void CloseMenu()
    {
        if (_menu is { IsOpen: true }) _deck.CloseWeatherMenu();
        _menu = null;
    }
}
