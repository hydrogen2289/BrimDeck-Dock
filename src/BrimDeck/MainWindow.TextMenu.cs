using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using BrimDeck.Core;

namespace BrimDeck;

// A right click in a text box of the panel offers cutting, copying, pasting and selecting all, in the panel's own menu. The
// window's right click opens the settings and marks the click handled, and WPF opens a text box's own menu only for a click
// left unhandled, so without this the box had no menu at all. The commands go to the box, so a box with its own copying and
// pasting (NoteEditor, with pictures) does them its own way.
public partial class MainWindow
{
    private bool OfferTextMenu(MouseButtonEventArgs e)
    {
        if (TextBoxAt(e.OriginalSource) is not { IsEnabled: true } box) return false;
        e.Handled = true;
        var menu = NewMenu();
        void Add(string label, RoutedUICommand command, string icon, string keys)
        {
            menu.Items.Add(Item(label, () => command.Execute(null, box), icon, hint: keys, enabled: command.CanExecute(null, box)));
        }
        if (!box.IsReadOnly) Add(Loc.T("剪切", "Cut"), ApplicationCommands.Cut, TextMenuIcons.Cut, "Ctrl+X");
        Add(Loc.T("复制", "Copy"), ApplicationCommands.Copy, MenuIcons.Copy, "Ctrl+C");
        if (!box.IsReadOnly) Add(Loc.T("粘贴", "Paste"), ApplicationCommands.Paste, MenuIcons.Paste, "Ctrl+V");
        menu.Items.Add(Separator());
        Add(Loc.T("全选", "Select all"), ApplicationCommands.SelectAll, TextMenuIcons.SelectAll, "Ctrl+A");
        OpenMenu(menu, box, atPointer: true);
        return true;
    }

    // The text box holding the element the pointer is on, or null. The words of a rich text box are content elements, which only
    // the logical tree leads up from.
    private static TextBoxBase? TextBoxAt(object? source)
    {
        for (var element = source as DependencyObject; element is not null; element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
            if (element is TextBoxBase box) return box;
        return null;
    }

    // Drawn as the menu's other icons (MenuIcons), after Lucide's scissors and square-dashed.
    private static class TextMenuIcons
    {
        public const string Cut = "M 2,4 A 2,2 0 1 1 6,4 A 2,2 0 1 1 2,4 Z M 2,12 A 2,2 0 1 1 6,12 A 2,2 0 1 1 2,12 Z M 5.4,5.4 L 8,8 M 13.3,2.7 L 5.4,10.6 M 9.9,9.9 L 13.3,13.3";
        public const string SelectAll = "M 3.3,2 A 1.3,1.3 0 0 0 2,3.3 M 12.7,2 A 1.3,1.3 0 0 1 14,3.3 M 14,12.7 A 1.3,1.3 0 0 1 12.7,14 M 3.3,14 A 1.3,1.3 0 0 1 2,12.7 "
            + "M 6,2 H 6.7 M 6,14 H 6.7 M 9.3,2 H 10 M 9.3,14 H 10 M 2,6 V 6.7 M 14,6 V 6.7 M 2,9.3 V 10 M 14,9.3 V 10";
    }
}
