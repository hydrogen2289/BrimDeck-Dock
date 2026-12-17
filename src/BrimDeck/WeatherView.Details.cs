using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using BrimDeck.Core;

namespace BrimDeck;

// The details, in groups with a small heading each and "name on the left, value on the right" rows (22 high): 实况, 日月, 空气质量
// and 生活指数. A reading the source does not give is not listed, and a group it gives nothing of is left out; the others widen.
// The columns: the current conditions (with the sun and moon under them where they fit), the air quality, the indices.
internal sealed partial class WeatherView
{
    private const double DetailRow = 22, ColumnGap = 18;

    private sealed record Group(FrameworkElement Head, List<FrameworkElement> Rows, double Height);

    private FrameworkElement Details(WeatherSnapshot s, double width, double height)
    {
        var now = DetailsNow(s);
        var sun = DetailsSun(s);
        var air = DetailsAir(s);
        var indices = DetailsIndices(s);
        var groups = new[] { now, air, indices }.OfType<Group>().ToList();
        if (groups.Count == 0 && sun is null) return Words(Loc.T("来源没有提供详情。", "The source gives no details."), 12, 18, Look.Tertiary);
        // A group's narrowest width: its widest row, name and value side by side, or its heading.
        static double Need(Group group) => group.Rows.Prepend(group.Head).Max(row => { row.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); return row.DesiredSize.Width; });
        // The most columns (one for each group) in which every name and value fits whole: where they do not, two groups share a
        // column (the pair that leaves the shorter column), then all share one, and the column scrolls.
        List<List<Group>> columns = [];
        for (int count = Math.Max(1, groups.Count); count >= 1; count--)
        {
            columns = count == groups.Count ? [.. groups.Select(group => new List<Group> { group })]
                : count == 1 ? [[.. groups]]
                : new[] { new List<List<Group>> { groups.Take(1).ToList(), groups.Skip(1).ToList() }, [groups.Take(2).ToList(), groups.Skip(2).ToList()] }
                    .MinBy(split => split.Max(column => column.Sum(group => group.Height)))!;
            if (sun is not null)
            {
                // Under the current conditions where both fit, else in the column with the most room left.
                if (columns[0].Count > 0 && columns[0][0] == now && now.Height + 10 + sun.Height <= height) columns[0].Insert(1, sun);
                else columns.OrderBy(column => column.Sum(group => group.Height)).First().Add(sun);
            }
            double each = (width - (columns.Count - 1) * (2 * ColumnGap + 1)) / columns.Count;
            if (count == 1 || columns.All(column => column.Max(Need) <= each)) break;
        }
        var grid = new Grid { ClipToBounds = false };
        for (int i = 0; i < columns.Count; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var stack = new StackPanel();
            for (int g = 0; g < columns[i].Count; g++)
            {
                var group = columns[i][g];
                if (g > 0) group.Head.Margin = new Thickness(0, 10, 0, 0);
                stack.Children.Add(group.Head);
                foreach (var row in group.Rows) stack.Children.Add(row);
            }
            var cell = new Border { Child = stack };
            if (i > 0) { cell.BorderBrush = UI.Brush(Look.Hairline); cell.BorderThickness = new Thickness(1, 0, 0, 0); cell.Padding = new Thickness(ColumnGap, 0, 0, 0); }
            if (i < columns.Count - 1) cell.Margin = new Thickness(0, 0, ColumnGap, 0);
            Grid.SetColumn(cell, i); grid.Children.Add(cell);
        }
        // Where the groups are longer than the room, the column scrolls.
        var scroll = new ScrollViewer { Content = grid, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, Background = Brushes.Transparent };
        NoticeFade.Foot(scroll, 16);
        return scroll;
    }

    private FrameworkElement GroupHead(string title, string? note = null)
    {
        var line = new BrowserLabel { FontFamily = UI.PanelFont, FontSize = 11.5, LineHeight = 20, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Height = 22, TextTrimming = TextTrimming.CharacterEllipsis };
        line.Inlines.Add(new System.Windows.Documents.Run(title) { FontWeight = FontWeights.SemiBold, Foreground = UI.Brush(Look.Secondary) });
        if (note is not null) line.Inlines.Add(new System.Windows.Documents.Run(" " + note) { Foreground = UI.Brush(Look.Tertiary) });
        return line;
    }

    private FrameworkElement Row(string name, string value, string? tip = null)
    {
        var grid = new Grid { Height = DetailRow, Background = Brushes.Transparent };
        // A narrow column cuts the name, never the value.
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var label = Text(name, 12, Look.Secondary);
        grid.Children.Add(label);
        var shown = Text(value, 12, Look.Primary);
        shown.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(shown, 1); grid.Children.Add(shown);
        if (string.IsNullOrWhiteSpace(tip)) label.SizeChanged += (_, _) => label.ToolTip = label.ActualWidth < AgendaDraw.Width(name, 12) - .5 ? name : null;
        else grid.ToolTip = tip;
        return grid;
    }

    private static double GroupHeight(int rows, double extra = 0) => DetailRow + rows * DetailRow + extra;

    private Group? DetailsNow(WeatherSnapshot s)
    {
        var rows = new List<FrameworkElement>();
        var c = s.Current;
        var unit = Unit;
        if (c.FeelsLike is { } feels) rows.Add(Row(Loc.T("体感", "Feels like"), Degree(feels)));
        if (c.Humidity is { } humidity) rows.Add(Row(Loc.T("湿度", "Humidity"), WeatherText.Percent(humidity)));
        if (c.DewPointC is { } dew) rows.Add(Row(Loc.T("露点", "Dew point"), Degree(dew)));
        if (WeatherText.Wind(c.WindKmh, c.WindDir, c.WindDirDeg, c.WindScale, Prefs.Wind, wind: true) is { } wind) rows.Add(Row(Loc.T("风", "Wind"), wind));
        if (WeatherText.WindStrength(c.WindGustKmh, null, Prefs.Wind) is { } gust && c.WindGustKmh is not null) rows.Add(Row(Loc.T("阵风", "Gusts"), gust));
        if (WeatherText.Pressure(c.PressureHpa, unit) is { } pressure) rows.Add(Row(Loc.T("气压", "Pressure"), pressure));
        if (WeatherText.Distance(c.VisibilityKm, unit) is { } visibility) rows.Add(Row(Loc.T("能见度", "Visibility"), visibility));
        if (c.CloudPercent is { } cloud) rows.Add(Row(Loc.T("云量", "Cloud cover"), WeatherText.Percent(cloud)));
        if (WeatherText.Uv(c.Uv) is { } uv) rows.Add(Row(Loc.T("紫外线", "UV index"), uv));
        return rows.Count == 0 ? null : new Group(GroupHead(Loc.T("实况", "Now")), rows, GroupHeight(rows.Count));
    }

    private Group? DetailsSun(WeatherSnapshot s)
    {
        var now = Now(s);
        int today = TodayIndex(s, now);
        var rows = new List<FrameworkElement>();
        var day = today >= 0 ? s.Days[today] : null;
        if (WeatherText.Local(day?.Sunrise) is { } rise && WeatherText.Local(day?.Sunset) is { } set)
            rows.Add(Row(Loc.T("日出日落", "Sunrise and sunset"), WeatherText.Clock(rise) + " – " + WeatherText.Clock(set)));
        string moon = !string.IsNullOrWhiteSpace(day?.MoonPhase) ? day!.MoonPhase!.Trim() : WeatherText.MoonPhase(DateOnly.FromDateTime(now.DateTime));
        rows.Add(Row(Loc.T("月相", "Moon"), moon));
        return new Group(GroupHead(Loc.T("日月", "Sun and moon")), rows, GroupHeight(rows.Count));
    }

    private Group? DetailsAir(WeatherSnapshot s)
    {
        if (s.Air is not { } air || air.Aqi is not { } aqi) return null;
        var rows = new List<FrameworkElement>();
        // The index large with its level in its band's color; the six bands' scale with a dot at the index.
        // The figure and its level on one baseline.
        var figure = Words("", 19, 26, Look.Primary, FontWeights.SemiBold);
        figure.Inlines.Add(new System.Windows.Documents.Run(aqi.ToString(CultureInfo.InvariantCulture)));
        figure.Inlines.Add(new System.Windows.Documents.Run("  " + WeatherText.AirLevel(aqi)) { FontSize = 12, FontWeight = FontWeights.Normal, Foreground = UI.Brush(AirColor(aqi)) });
        rows.Add(figure);
        rows.Add(AirScale(aqi));
        void Add(string name, string code, string? also = null, string format = "0")
        {
            if (!air.Pollutants.TryGetValue(code, out var value) && (also is null || !air.Pollutants.TryGetValue(also, out value))) return;
            rows.Add(Row(name, value.ToString(format, CultureInfo.InvariantCulture)));
        }
        if (air.Pollutants.ContainsKey("pm2p5")) Add("PM2.5", "pm2p5"); else if (air.Pm25 is { } pm25) rows.Add(Row("PM2.5", pm25.ToString(CultureInfo.InvariantCulture)));
        if (air.Pollutants.ContainsKey("pm10")) Add("PM10", "pm10"); else if (air.Pm10 is { } pm10) rows.Add(Row("PM10", pm10.ToString(CultureInfo.InvariantCulture)));
        Add(Loc.T("臭氧", "Ozone"), "o3");
        Add(Loc.T("二氧化氮", "Nitrogen dioxide"), "no2");
        Add(Loc.T("二氧化硫", "Sulfur dioxide"), "so2");
        Add(Loc.T("一氧化碳", "Carbon monoxide"), "co", format: "0.0");
        return new Group(GroupHead(Loc.T("空气质量", "Air quality"), WeatherText.AirStandard(air.Standard)), rows, DetailRow + 26 + 16 + (rows.Count - 2) * DetailRow);
    }

    // The six bands, a sixth of the width each, and a dot at the index: within a band by its share of the band's range.
    private FrameworkElement AirScale(int aqi)
    {
        var grid = new Grid { Height = 4, Margin = new Thickness(0, 4, 0, 8) };
        var bands = new Grid { ClipToBounds = true };
        var clip = new Border { CornerRadius = new CornerRadius(2), Child = bands };
        for (int i = 0; i < 6; i++)
        {
            bands.ColumnDefinitions.Add(new ColumnDefinition());
            var part = new Rectangle { Fill = UI.Brush(Look.Readable(WeatherText.AirColors[i])) };
            Grid.SetColumn(part, i); bands.Children.Add(part);
        }
        grid.Children.Add(clip);
        double[] edges = [0, 50, 100, 150, 200, 300, 500];
        int band = Math.Clamp(WeatherCodes.AqiBand(aqi), 1, 6) - 1;
        double share = (band + Math.Clamp((aqi - edges[band]) / (edges[band + 1] - edges[band]), 0, 1)) / 6;
        var dot = new Ellipse { Width = 10, Height = 10, Fill = UI.Brush(Look.Primary), Stroke = UI.Brush(Look.Hex("surface")), StrokeThickness = 2, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -3, 0, -3) };
        grid.Children.Add(dot);
        // The dot stands clear of the bands by an outline of the surface's color. Over a see-through surface that color would show
        // as a dark ring: there the bands are cut away round the dot instead, and the dot is as large as it shows inside its outline.
        if (Look.Translucent)
        {
            dot.Stroke = null; dot.Width = dot.Height = 6; dot.Margin = new Thickness(0, -1, 0, -1);
            grid.SizeChanged += (_, e) =>
            {
                double x = Math.Clamp(share * e.NewSize.Width, 0, e.NewSize.Width);
                dot.Margin = new Thickness(x - 3, -1, 0, -1);
                var cut = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(-8, -8, e.NewSize.Width + 16, 20)), new EllipseGeometry(new Point(x, 2), 5, 5));
                cut.Freeze();
                clip.Clip = cut;
            };
        }
        else grid.SizeChanged += (_, e) => dot.Margin = new Thickness(Math.Clamp(share * e.NewSize.Width - 5, -5, e.NewSize.Width - 5), -3, 0, -3);
        return grid;
    }

    // The indices of clothing, sport, car wash, drying clothes, colds and allergy: their level, and the advice under the pointer.
    private Group? DetailsIndices(WeatherSnapshot s)
    {
        var rows = new List<FrameworkElement>();
        foreach (var (type, name) in new[] { ("3", Loc.T("穿衣", "Clothing")), ("1", Loc.T("运动", "Sport")), ("2", Loc.T("洗车", "Car wash")), ("14", Loc.T("晾晒", "Drying clothes")), ("9", Loc.T("感冒", "Colds")), ("7", Loc.T("过敏", "Allergy")) })
        {
            if (s.Indices.FirstOrDefault(index => index.Type == type) is not { } index) continue;
            string level = !string.IsNullOrWhiteSpace(index.Category) ? index.Category.Trim() : index.Level.Trim();
            if (level.Length == 0) continue;
            rows.Add(Row(name, level, index.Text));
        }
        return rows.Count == 0 ? null : new Group(GroupHead(Loc.T("生活指数", "Indices")), rows, GroupHeight(rows.Count));
    }
}
