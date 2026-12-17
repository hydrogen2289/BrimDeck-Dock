using System.Windows;
using System.Windows.Controls;

namespace BrimDeck;

// A list of the clipboard and file transfer page that builds and lays out only the rows on screen and a few either side
// (VirtualizingStackPanel), and builds the others as they scroll into view. A page with many entries laid out every row again at
// each change of its width, which made resizing the panel stutter; this keeps that work to the rows that show.
// The rows are made by the page (build) and handed back when they leave (release). It scrolls by pixels, as the whole list did.
// across: the entries stand side by side in one row that scrolls sideways (FileView.Row); the page moves it (AcrossList).
internal sealed class ShelfRowList : ItemsControl
{
    private readonly Func<object, int, FrameworkElement> _build;
    private readonly Action<object, FrameworkElement>? _release;
    public ScrollViewer Viewer { get; }

    public ShelfRowList(Func<object, FrameworkElement> build, Action<object, FrameworkElement>? release = null, bool across = false)
        : this((item, _) => build(item), release, across) { }

    public ShelfRowList(Func<object, int, FrameworkElement> build, Action<object, FrameworkElement>? release = null, bool across = false)
    {
        _build = build; _release = release;
        var panel = new FrameworkElementFactory(typeof(VirtualizingStackPanel));
        if (across) panel.SetValue(VirtualizingStackPanel.OrientationProperty, Orientation.Horizontal);
        ItemsPanel = new ItemsPanelTemplate(panel);
        var viewer = new FrameworkElementFactory(typeof(ScrollViewer), "PART_Scroll");
        viewer.SetValue(ScrollViewer.CanContentScrollProperty, true);
        viewer.SetValue(FocusableProperty, false);
        // Sideways the row has no scroll bar of its own: it is moved by the wheel, and the page draws its handle.
        viewer.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, across ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        viewer.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, across ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Disabled);
        if (across) viewer.SetValue(ScrollViewer.PanningModeProperty, PanningMode.HorizontalOnly);
        viewer.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        Template = new ControlTemplate(typeof(ShelfRowList)) { VisualTree = viewer };
        Focusable = false;
        VirtualizingPanel.SetIsVirtualizing(this, true);
        VirtualizingPanel.SetVirtualizationMode(this, VirtualizationMode.Standard);
        VirtualizingPanel.SetScrollUnit(this, ScrollUnit.Pixel);
        // A few rows beyond each end of the view, so a wheel step finds them built.
        VirtualizingPanel.SetCacheLengthUnit(this, VirtualizationCacheLengthUnit.Item);
        VirtualizingPanel.SetCacheLength(this, new VirtualizationCacheLength(4, 4));
        ApplyTemplate();
        Viewer = (ScrollViewer)Template.FindName("PART_Scroll", this);
    }

    protected override bool IsItemItsOwnContainerOverride(object item) => false;
    protected override DependencyObject GetContainerForItemOverride() => new ContentPresenter();
    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        if (element is ContentPresenter presenter)
        {
            int index = ItemContainerGenerator.IndexFromContainer(element);
            presenter.Content = _build(item, index);
        }
    }
    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        if (element is not ContentPresenter presenter) return;
        if (presenter.Content is FrameworkElement row) _release?.Invoke(item, row);
        presenter.Content = null;
    }
}
