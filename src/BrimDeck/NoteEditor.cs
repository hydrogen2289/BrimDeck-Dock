using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrimDeck.Core;
using BrimDeck.Core.Agenda;
using BrimDeck.Core.ClipboardSync;

namespace BrimDeck;

// The day's note: its words, with pictures in the lines as letters are (AgendaPicture.Line and Column), each as wide as it was made
// (Width, a part of the note's width). A line is as high as what is in it; pictures and words in a line sit on its bottom, and what
// does not fit goes on to the next line. The caret beside a picture is as high as the line. Words are plain: pasted or dropped
// words lose their formatting, and the formatting keys do nothing.
//
// Pasted (Ctrl+V): copied HTML with pictures in it (a part of a web page) comes in as its words and pictures in order, the pictures
// fetched from their addresses; a picture copied by itself, or picture files, come in at the caret; anything else as words. Dropped:
// pictures or picture files go where the upright blue line shows. Over a picture its delete button and its handle show: the handle
// is dragged to make it wider or narrower, the picture is dragged to another place in the words, and a click shows it over the note
// (Opened). Load fills it; Read gives what it holds.
//
// Undo is the editor's own: WPF's keeps a deleted element as XAML and makes it again from that (TextTreeDeleteContentUndoUnit), which
// a picture of the note cannot be, so deleting one threw and undoing it would have put back an empty frame. Each change keeps the
// note as it was before (its lines, its pictures with their widths, the caret); typing within a second of the last change is one
// step with it. Ctrl+Z and Ctrl+Y go back and forth through them.
internal sealed class NoteEditor : Grid
{
    // A line of words, as high as the hint's; Gap: the room right of a picture and above it, between pictures side by side and
    // between lines of pictures.
    public const double LineHeight = 21, Gap = 4, Least = 48;
    // How far the pointer moves with the button down before a press on a picture is a drag rather than a click.
    internal const double DragDistance = 4;
    private readonly PanelLook _look;
    private readonly Canvas _marks = new() { IsHitTestVisible = false, ClipToBounds = true };
    private readonly Border _line;
    private ScrollViewer? _scroll;
    private bool _loading, _restoring, _apart, _stacking;
    // Counts the times the note was filled: a paste whose pictures come in after it was filled again is left out.
    private int _filled;
    // The note as it is (_now) and as it was before each change (_undo), and the changes undone (_redo). A line's items: its words
    // (string) and its pictures (Placed); the caret: its line and how far into it (a letter, or a picture, each one).
    private sealed record Placed(NotePictureView View, double? Part);
    private sealed record Snapshot(IReadOnlyList<IReadOnlyList<object>> Lines, int Line, int Offset);
    private readonly List<Snapshot> _undo = [], _redo = [];
    private Snapshot? _now;
    private long _lastChange;
    private const int UndoKept = 200;

    public RichTextBox Box { get; }
    // The words or pictures were changed by the person: typed, pasted, deleted, moved, made wider. Not raised by Load.
    public event Action? Changed;
    // A picture was clicked.
    public event Action<NotePictureView>? Opened;

    public sealed record Content(string Text, IReadOnlyList<AgendaPicture> Pictures, IReadOnlyDictionary<string, byte[]> Bytes);

    public NoteEditor(PanelLook look, double size)
    {
        _look = look;
        var document = new FlowDocument
        {
            PagePadding = new Thickness(0), FontFamily = UI.PanelFont, FontSize = size, Foreground = UI.Brush(look.Primary),
            LineHeight = LineHeight, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, TextAlignment = TextAlignment.Left
        };
        document.Resources[typeof(Paragraph)] = new Style(typeof(Paragraph)) { Setters = { new Setter(Block.MarginProperty, new Thickness(0)) } };
        var host = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
        host.SetValue(ScrollViewer.FocusableProperty, false);
        Box = new RichTextBox
        {
            Document = document, Template = new ControlTemplate(typeof(RichTextBox)) { VisualTree = host }, Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Padding = new Thickness(0), FontFamily = UI.PanelFont, FontSize = size, Foreground = UI.Brush(look.Primary),
            CaretBrush = UI.Brush(look.Primary), SelectionBrush = UI.Brush(look.Accent), FocusVisualStyle = null, IsDocumentEnabled = true, IsUndoEnabled = false,
            AcceptsReturn = true, AcceptsTab = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            AllowDrop = true
        };
        // The box gives its document a page padding of its own; the words start at its left edge, as the hint does.
        document.PagePadding = new Thickness(0);
        InputMethod.SetIsInputMethodEnabled(Box, true);
        AutomationProperties.SetName(Box, Loc.T("便签", "Note"));
        _line = new Border { Width = 2, CornerRadius = new CornerRadius(1), Background = UI.Brush(look.Accent), Visibility = Visibility.Collapsed };
        _marks.Children.Add(_line);
        Children.Add(Box); Children.Add(_marks);

        Box.TextChanged += (_, _) => Record();
        Box.SelectionChanged += (_, _) => MarkSelected();
        Box.SizeChanged += (_, _) => Fit();
        Box.Loaded += (_, _) =>
        {
            Box.Document.PagePadding = new Thickness(0);
            if (_scroll is not null) return;
            _scroll = Box.Template.FindName("PART_ContentHost", Box) as ScrollViewer;
            _scroll?.ApplyTemplate();
            Fit();
        };
        DataObject.AddPastingHandler(Box, Pasting);
        DataObject.AddCopyingHandler(Box, Copying);
        CommandManager.AddPreviewCanExecuteHandler(Box, PreviewCanExecute);
        CommandManager.AddPreviewExecutedHandler(Box, PreviewExecuted);
        Box.PreviewDragEnter += PictureOver;
        Box.PreviewDragOver += PictureOver;
        Box.PreviewDragLeave += (_, _) => _line.Visibility = Visibility.Collapsed;
        Box.PreviewDrop += PictureDrop;
        // A note that scrolls keeps the wheel, at its top and bottom too, as the panel's other scrolling parts do; the box itself
        // keeps it only while it can still move that way, and past its ends the wheel went on to the panel and switched the page.
        // A note with nothing to scroll leaves it to the panel (MainWindow.PanelWheel).
        Box.AddHandler(MouseWheelEvent, new MouseWheelEventHandler((_, e) => { if (_scroll is { ScrollableHeight: >= 1 }) e.Handled = true; }), true);
    }

    public void Undo() => Back(_undo, _redo);
    public void Redo() => Back(_redo, _undo);

    public bool Empty => Views().Count == 0 && Lines().All(line => Flat(line.Inlines).All(inline => inline is not Run { Text.Length: > 0 }));

    // ---- The lines ----

    private IEnumerable<Paragraph> Lines() => Box.Document.Blocks.OfType<Paragraph>();

    // A line's runs of words, pictures and breaks, in order (inside any span).
    private static IEnumerable<Inline> Flat(InlineCollection inlines)
    {
        foreach (var inline in inlines)
        {
            if (inline is Span span) { foreach (var inner in Flat(span.Inlines)) yield return inner; }
            else yield return inline;
        }
    }

    private List<InlineUIContainer> Containers() => [.. Lines().SelectMany(line => Flat(line.Inlines)).OfType<InlineUIContainer>().Where(each => each.Child is NotePictureView)];

    private List<NotePictureView> Views() => [.. Containers().Select(each => (NotePictureView)each.Child)];

    private static InlineUIContainer Container(NotePictureView view, TextPointer? at = null)
    {
        if (view.Parent is InlineUIContainer old) old.Child = null;
        return at is null ? new InlineUIContainer(view) { BaselineAlignment = BaselineAlignment.Bottom }
            : new InlineUIContainer(view, at) { BaselineAlignment = BaselineAlignment.Bottom };
    }

    // A line with a picture is as high as what is in it (the tallest picture, or the words); a line of words only is LineHeight high,
    // its words where the hint's are.
    private void Stack()
    {
        foreach (var line in Lines())
        {
            var want = Flat(line.Inlines).Any(inline => inline is InlineUIContainer) ? LineStackingStrategy.MaxHeight : LineStackingStrategy.BlockLineHeight;
            if (line.LineStackingStrategy != want) line.LineStackingStrategy = want;
        }
    }

    // ---- In and out ----

    // Fills the note: the words, and the pictures in their lines (one kept with a line and no place in it on a line of its own
    // before that line, one with neither after the words); bytes gives each picture's (one not found shows as an empty frame and
    // stays in the note). The caret goes to the end; nothing to undo.
    public void Load(string text, IReadOnlyList<AgendaPicture> pictures, IReadOnlyDictionary<string, byte[]> bytes)
    {
        _loading = true;
        _filled++;
        try
        {
            var lines = text.Length == 0 ? new List<string>() : [.. text.Replace("\r\n", "\n").Split('\n')];
            var inLines = pictures.Select((picture, index) => (Picture: picture, Index: index)).Where(each => each.Picture is { Line: not null, Column: not null }).ToList();
            while (inLines.Count > 0 && lines.Count <= inLines.Max(each => each.Picture.Line!.Value)) lines.Add("");
            var apart = pictures.Select((picture, index) => (Picture: picture, Index: index, At: Math.Min(picture.Line ?? int.MaxValue, lines.Count)))
                .Where(each => each.Picture.Column is null || each.Picture.Line is null).OrderBy(each => each.At).ThenBy(each => each.Index).ToList();
            var blocks = Box.Document.Blocks;
            blocks.Clear();
            NotePictureView View(AgendaPicture picture) => new(this, picture, bytes.GetValueOrDefault(picture.Key), _look);
            int next = 0;
            for (int line = 0; line <= lines.Count; line++)
            {
                while (next < apart.Count && apart[next].At == line) blocks.Add(new Paragraph(Container(View(apart[next++].Picture))));
                if (line == lines.Count) break;
                var paragraph = new Paragraph();
                string words = lines[line];
                int from = 0;
                foreach (var (picture, _) in inLines.Where(each => each.Picture.Line == line).OrderBy(each => each.Picture.Column).ThenBy(each => each.Index))
                {
                    int at = Math.Clamp(picture.Column!.Value, from, words.Length);
                    if (at > from) paragraph.Inlines.Add(new Run(words[from..at]));
                    paragraph.Inlines.Add(Container(View(picture)));
                    from = at;
                }
                if (from < words.Length) paragraph.Inlines.Add(new Run(words[from..]));
                blocks.Add(paragraph);
            }
            if (blocks.Count == 0) blocks.Add(new Paragraph());
            Stack();
            Box.CaretPosition = Box.Document.ContentEnd;
            Box.ScrollToHome();
        }
        finally { _loading = false; }
        _undo.Clear(); _redo.Clear();
        _now = Take();
        Fit();
    }

    // The words (lines joined by line breaks, empty lines at the end left out) and the pictures, each with its line, the number of
    // letters before it in that line, and its width.
    public Content Read()
    {
        var lines = new List<string>();
        var pictures = new List<AgendaPicture>();
        var bytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var words = new System.Text.StringBuilder();
        foreach (var line in Lines())
        {
            foreach (var inline in Flat(line.Inlines))
            {
                switch (inline)
                {
                    case Run run: words.Append(run.Text.Replace("\r", "")); break;
                    case LineBreak: lines.Add(words.ToString()); words.Clear(); break;
                    case InlineUIContainer { Child: NotePictureView view }:
                        pictures.Add(view.Picture with { Line = lines.Count, Column = words.Length, Width = view.Part });
                        if (view.Bytes is { } found) bytes[view.Picture.Key] = found;
                        break;
                }
            }
            lines.Add(words.ToString());
            words.Clear();
        }
        // A run may hold a line break of its own (pasted words): the lines and places are counted again from the joined words.
        if (lines.Any(each => each.Contains('\n'))) return Recount(lines, pictures, bytes);
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return new Content(string.Join("\n", lines), pictures, bytes);
    }

    private static Content Recount(List<string> lines, List<AgendaPicture> pictures, Dictionary<string, byte[]> bytes)
    {
        var real = new List<string>();
        var placed = new List<AgendaPicture>(pictures);
        int start = 0;
        for (int line = 0; line < lines.Count; line++)
        {
            var parts = lines[line].Split('\n');
            var ends = new List<int>();
            int length = 0;
            foreach (var part in parts) { length += part.Length; ends.Add(length); length++; }
            for (int index = 0; index < pictures.Count; index++)
            {
                if (pictures[index].Line != line) continue;
                int column = pictures[index].Column ?? 0, part = 0, before = 0;
                while (part < parts.Length - 1 && column > ends[part]) { before = ends[part] + 1; part++; }
                placed[index] = pictures[index] with { Line = start + part, Column = column - before };
            }
            real.AddRange(parts);
            start += parts.Length;
        }
        while (real.Count > 0 && real[^1].Length == 0) real.RemoveAt(real.Count - 1);
        return new Content(string.Join("\n", real), placed, bytes);
    }

    // ---- Undo ----

    private Snapshot Take()
    {
        var lines = new List<IReadOnlyList<object>>();
        int caretLine = 0, caretOffset = 0;
        var caret = Box.CaretPosition;
        foreach (var line in Lines())
        {
            var items = new List<object>();
            var words = new System.Text.StringBuilder();
            int offset = 0;
            bool here = caret.CompareTo(line.ContentStart) >= 0 && caret.CompareTo(line.ContentEnd) <= 0, found = false;
            foreach (var inline in Flat(line.Inlines))
            {
                if (here && !found && caret.CompareTo(inline.ElementStart) <= 0) { caretLine = lines.Count; caretOffset = offset; found = true; }
                if (inline is Run run)
                {
                    if (here && !found && caret.CompareTo(run.ContentEnd) < 0)
                    {
                        caretLine = lines.Count; caretOffset = offset + Math.Max(0, run.ContentStart.GetOffsetToPosition(caret)); found = true;
                    }
                    words.Append(run.Text); offset += run.Text.Length;
                }
                else if (inline is InlineUIContainer { Child: NotePictureView view })
                {
                    if (words.Length > 0) { items.Add(words.ToString()); words.Clear(); }
                    items.Add(new Placed(view, view.Part));
                    offset++;
                }
            }
            if (here && !found) { caretLine = lines.Count; caretOffset = offset; }
            if (words.Length > 0) items.Add(words.ToString());
            lines.Add(items);
        }
        return new Snapshot(lines, caretLine, caretOffset);
    }

    // After a change: the note as it was goes on the undo list, unless the change is typing soon after typing (the same step).
    private void Record()
    {
        if (_loading || _restoring || _stacking) return;
        _stacking = true;
        try { Stack(); }
        finally { _stacking = false; }
        var now = Take();
        long tick = Environment.TickCount64;
        bool typing = !_apart && _now is not null && Pictures(_now) == Pictures(now) && tick - _lastChange < 1000 && _undo.Count > 0;
        if (_now is not null && !typing) Keep(_now);
        _apart = false;
        _redo.Clear();
        _now = now; _lastChange = tick;
        Changed?.Invoke();
    }

    private void Keep(Snapshot snapshot)
    {
        _undo.Add(snapshot);
        if (_undo.Count > UndoKept) _undo.RemoveAt(0);
    }

    private static int Pictures(Snapshot snapshot) => snapshot.Lines.Sum(line => line.Count(item => item is Placed));

    // The next change is a step of its own (a picture put in, taken out, moved or made wider).
    private void Apart() => _apart = true;

    private void Back(List<Snapshot> from, List<Snapshot> to)
    {
        if (from.Count == 0 || _now is null) return;
        var snapshot = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(_now);
        Restore(snapshot);
    }

    private void Restore(Snapshot snapshot)
    {
        _restoring = true;
        try
        {
            var blocks = Box.Document.Blocks;
            Box.BeginChange();
            try
            {
                blocks.Clear();
                foreach (var items in snapshot.Lines)
                {
                    var paragraph = new Paragraph();
                    foreach (var item in items)
                    {
                        if (item is Placed placed)
                        {
                            placed.View.Part = placed.Part;
                            paragraph.Inlines.Add(Container(placed.View));
                        }
                        else paragraph.Inlines.Add(new Run((string)item));
                    }
                    blocks.Add(paragraph);
                }
                if (blocks.Count == 0) blocks.Add(new Paragraph());
            Stack();
            }
            finally { Box.EndChange(); }
            Box.CaretPosition = Position(snapshot.Line, snapshot.Offset);
        }
        finally { _restoring = false; }
        _now = Take();
        _lastChange = 0;
        Fit();
        Changed?.Invoke();
    }

    // The place offset letters or pictures into the line (from 0).
    private TextPointer Position(int line, int offset)
    {
        if (Lines().ElementAtOrDefault(line) is not { } paragraph) return Box.Document.ContentEnd;
        foreach (var inline in Flat(paragraph.Inlines))
        {
            if (offset <= 0) return inline.ElementStart;
            if (inline is Run run)
            {
                if (offset <= run.Text.Length) return run.ContentStart.GetPositionAtOffset(offset) ?? run.ContentEnd;
                offset -= run.Text.Length;
            }
            else if (inline is InlineUIContainer) offset--;
        }
        return paragraph.ContentEnd;
    }

    // ---- Sizes ----

    // The width pictures are sized by: the note's, less the room of its scroll bar whether the bar shows or not. Were it the lines'
    // width now, a picture would narrow when the bar came, the words might then fit without it, the bar would go, the picture
    // widen, and the bar come again, without end: typing a line that took the note just past its height hung the panel.
    public double NoteWidth => Math.Max(0, Box.ActualWidth - BarRoom);
    // The widest a picture may be: the note's width less the room right of it.
    public double PictureRoom => Math.Max(0, NoteWidth - Gap);
    // The most a picture may be high: what shows of the note at once, less its gaps.
    public double MostHeight => Math.Max(Least, Box.ActualHeight - 2 * Gap);

    private double BarRoom => _scroll?.Template?.FindName("PART_VerticalScrollBar", _scroll) is FrameworkElement bar
        ? (double.IsNaN(bar.Width) ? 0 : bar.Width) + bar.Margin.Left + bar.Margin.Right
        : 0;

    private void Fit()
    {
        if (PictureRoom <= 0) return;
        foreach (var view in Views()) view.Fit();
    }

    // The picture made width wide (in DIPs): kept as a part of the room for pictures, from Least to all of it.
    internal void Resize(NotePictureView view, double width)
    {
        double whole = PictureRoom;
        if (whole <= 0) return;
        view.Part = Math.Clamp(width, Math.Min(Least, whole), whole) / whole;
        view.Fit();
    }

    // A picture is about to be made wider or narrower: the note as it is now is what undo goes back to.
    internal void Resizing()
    {
        if (_now is not null) Keep(_now);
        _redo.Clear();
    }

    internal void Resized()
    {
        _now = Take();
        _lastChange = 0;
        Changed?.Invoke();
    }

    internal void Open(NotePictureView view) => Opened?.Invoke(view);

    // ---- Pictures in and out ----

    // Words (lines joined by '\n') and pictures put in at a place, in order; a picture the note has already comes in as one more,
    // apart from it. The caret goes after them.
    private void Place(IEnumerable<object> items, TextPointer at)
    {
        Apart();
        Box.BeginChange();
        try
        {
            var position = Forward(at.GetInsertionPosition(LogicalDirection.Forward));
            foreach (var item in items)
            {
                if (item is AgendaPictures.Picture picture)
                {
                    var agenda = AgendaPicture.Of(picture.Type, picture.Bytes);
                    var container = Container(new NotePictureView(this, agenda, picture.Bytes, _look), position);
                    position = Forward(container.ElementEnd);
                }
                else if (item is string words)
                {
                    var parts = words.Split('\n');
                    for (int i = 0; i < parts.Length; i++)
                    {
                        if (i > 0) position = Forward(position.InsertParagraphBreak());
                        if (parts[i].Length > 0) position.InsertTextInRun(parts[i]);
                    }
                }
            }
            Box.CaretPosition = position;
        }
        finally { Box.EndChange(); }
        Fit();
        Box.Focus();
    }

    // The same place, kept after what is put in there.
    private static TextPointer Forward(TextPointer at) => at.GetPositionAtOffset(0, LogicalDirection.Forward) ?? at;

    internal void Remove(NotePictureView view)
    {
        if (view.Parent is not InlineUIContainer container) return;
        Apart();
        Box.BeginChange();
        try { container.SiblingInlines.Remove(container); }
        finally { Box.EndChange(); }
    }

    // ---- Moving a picture, and dropping one ----

    // The place in the words nearest a point over the note (in this element).
    private TextPointer Target(Point point)
    {
        var inBox = TranslatePoint(point, Box);
        return Box.GetPositionFromPoint(inBox, snapToText: true) ?? Box.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
    }

    // The upright blue line where something would go: as high as the caret there.
    private void ShowLine(TextPointer at)
    {
        var rect = at.GetCharacterRect(LogicalDirection.Backward);
        if (rect.IsEmpty || rect.Height <= 0) rect = at.GetCharacterRect(LogicalDirection.Forward);
        if (rect.IsEmpty) { _line.Visibility = Visibility.Collapsed; return; }
        var top = Box.TranslatePoint(rect.TopLeft, this);
        _line.Height = Math.Max(rect.Height, 4);
        Canvas.SetLeft(_line, Math.Round(top.X - 1));
        Canvas.SetTop(_line, Math.Round(top.Y));
        _line.Visibility = Visibility.Visible;
    }

    internal void Moving(NotePictureView view, Point point) => ShowLine(Target(point));

    internal void Moved(NotePictureView view, Point point)
    {
        _line.Visibility = Visibility.Collapsed;
        if (view.Parent is not InlineUIContainer container) return;
        var target = Target(point);
        // Dropped where it is: nothing moves.
        if (target.CompareTo(container.ElementStart) >= 0 && target.CompareTo(container.ElementEnd) <= 0) return;
        var keep = Forward(target);
        Apart();
        Box.BeginChange();
        try
        {
            container.Child = null;
            container.SiblingInlines.Remove(container);
            Container(view, keep.GetInsertionPosition(LogicalDirection.Forward));
        }
        finally { Box.EndChange(); }
        Fit();
    }

    private void PictureOver(object sender, DragEventArgs e)
    {
        if (!AgendaPictures.Offered(e.Data)) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        ShowLine(Target(e.GetPosition(this)));
    }

    private void PictureDrop(object sender, DragEventArgs e)
    {
        _line.Visibility = Visibility.Collapsed;
        if (!AgendaPictures.Offered(e.Data)) return;
        e.Handled = true;
        Place(AgendaPictures.From(e.Data), Target(e.GetPosition(this)));
    }

    // ---- Clipboard and keys ----

    // What Ctrl+V does with what is on the clipboard.
    private enum PasteKind { Words, Pictures, Page }

    // A picture by itself (or picture files) when there are no words beside it, or the words are only those of copied HTML that is
    // that picture alone (a browser's "copy image"); copied HTML with pictures in it, as its words and pictures; else words. Words
    // copied from Office come with a picture of them too, and with HTML without pictures: they stay words.
    private static (PasteKind Kind, IReadOnlyList<NoteHtml.Piece> Pieces) Paste(IDataObject data)
    {
        IReadOnlyList<NoteHtml.Piece> pieces = [];
        if (data.GetDataPresent(DataFormats.Html, false) && data.GetData(DataFormats.Html, false) switch
            {
                string text => text,
                System.IO.MemoryStream stream => System.Text.Encoding.UTF8.GetString(stream.ToArray()).TrimEnd('\0'),
                _ => null
            } is { Length: > 0 } html)
            pieces = NoteHtml.Pieces(ClipboardHtml.Fragment(html));
        bool pagePictures = pieces.Any(each => each.Picture is not null), pageWords = pieces.Any(each => each.Words is { } words && words.Trim().Length > 0);
        bool words = data.GetDataPresent(DataFormats.UnicodeText, true) && (data.GetData(DataFormats.UnicodeText, true) as string)?.Trim().Length > 0;
        if (AgendaPictures.Offered(data) && (!words || pagePictures && !pageWords)) return (PasteKind.Pictures, pieces);
        if (pagePictures) return (PasteKind.Page, pieces);
        return (PasteKind.Words, pieces);
    }

    private static IDataObject? Clipped()
    {
        try { return Clipboard.GetDataObject(); }
        catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException) { return null; }
    }

    // A plain text box takes pasting only when the clipboard has words; this one would paste a picture as rich content. So the
    // command is answered first: pictures, or copied HTML, are pasted as the note's own.
    private void PreviewCanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        if (e.Command == ApplicationCommands.Undo || e.Command == ApplicationCommands.Redo)
        {
            e.CanExecute = !Box.IsReadOnly && (e.Command == ApplicationCommands.Undo ? _undo : _redo).Count > 0;
            e.Handled = true;
        }
        else if (e.Command == ApplicationCommands.Paste && !Box.IsReadOnly && Clipped() is { } data
                 && (AgendaPictures.Offered(data) || data.GetDataPresent(DataFormats.Html, false))) { e.CanExecute = true; e.Handled = true; }
        else if (Formatting(e.Command)) { e.CanExecute = false; e.Handled = true; }
    }

    private void PreviewExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (Formatting(e.Command)) { e.Handled = true; return; }
        if (e.Command == ApplicationCommands.Undo) { e.Handled = true; Undo(); return; }
        if (e.Command == ApplicationCommands.Redo) { e.Handled = true; Redo(); return; }
        // Shift+Enter starts a new line, as Enter does: each line of the note is a line of its words.
        if (e.Command == EditingCommands.EnterLineBreak) { e.Handled = true; EditingCommands.EnterParagraphBreak.Execute(null, Box); return; }
        // Copied or cut with a picture in it: the note puts it on the clipboard itself (the box would put the words alone).
        if ((e.Command == ApplicationCommands.Copy || e.Command == ApplicationCommands.Cut) && Views().Any(Selected))
        {
            e.Handled = true;
            Copy(cut: e.Command == ApplicationCommands.Cut && !Box.IsReadOnly);
            return;
        }
        if (e.Command != ApplicationCommands.Paste || Box.IsReadOnly || Clipped() is not { } data) return;
        if (PasteFrom(data) is not null) { e.Handled = true; return; }
        // Words only, though the clipboard said HTML: pasted as words, the way the box pastes them.
        if (!data.GetDataPresent(DataFormats.UnicodeText, true)) e.Handled = true;
    }

    // Pastes pictures, or copied HTML with pictures, in place of the selection; null when data is words, for the box to paste.
    // The task ends when what was pasted is in (pictures from the web come in when fetched).
    internal Task? PasteFrom(IDataObject data)
    {
        var (kind, pieces) = Paste(data);
        if (kind == PasteKind.Words) return null;
        var at = Cleared();
        if (kind == PasteKind.Page) return PastePage(pieces, at);
        Place(AgendaPictures.From(data), at);
        return Task.CompletedTask;
    }

    // The selection taken away (what is pasted goes in its place), and the place it was.
    private TextPointer Cleared()
    {
        if (!Box.Selection.IsEmpty)
        {
            Box.BeginChange();
            try { Box.Selection.Text = ""; }
            finally { Box.EndChange(); }
        }
        return Forward(Box.CaretPosition);
    }

    // Copied HTML with pictures: its pictures are fetched (all at once, each given up after a while), then its words and the
    // pictures that came are put in, in order. Left out when the note was filled again meanwhile (another day).
    private async Task PastePage(IReadOnlyList<NoteHtml.Piece> pieces, TextPointer at)
    {
        int filled = _filled;
        try
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var fetching = pieces.Select(each => each.Picture is { } address ? AgendaPictures.FromAddress(address, cancel.Token) : Task.FromResult<AgendaPictures.Picture?>(null)).ToList();
            var fetched = await Task.WhenAll(fetching);
            if (filled != _filled) return;
            var items = new List<object>();
            for (int i = 0; i < pieces.Count; i++)
            {
                if (pieces[i].Words is { } words) items.Add(words);
                else if (fetched[i] is { } picture) items.Add(picture);
            }
            if (items.Count > 0) Place(items, at);
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException) { }
    }

    // The note's words are plain: what formats them does nothing.
    private static bool Formatting(ICommand command) =>
        command == EditingCommands.ToggleBold || command == EditingCommands.ToggleItalic || command == EditingCommands.ToggleUnderline
        || command == EditingCommands.ToggleSubscript || command == EditingCommands.ToggleSuperscript || command == EditingCommands.IncreaseFontSize
        || command == EditingCommands.DecreaseFontSize || command == EditingCommands.AlignLeft || command == EditingCommands.AlignCenter
        || command == EditingCommands.AlignRight || command == EditingCommands.AlignJustify || command == EditingCommands.ToggleBullets
        || command == EditingCommands.ToggleNumbering || command == EditingCommands.IncreaseIndentation || command == EditingCommands.DecreaseIndentation;

    // Pasted or dropped words come in as plain words; anything else (a picture as rich content) does not come in this way.
    private static void Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetDataPresent(DataFormats.UnicodeText, true)) e.FormatToApply = DataFormats.UnicodeText;
        else e.CancelCommand();
    }

    // ---- Copying pictures ----

    // The selection, with a picture in it, on the clipboard (SelectionData); cut: then taken out of the note.
    private void Copy(bool cut)
    {
        var data = SelectionData();
        try { Clipboard.SetDataObject(data, true); }
        catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException) { return; }
        if (!cut) return;
        Apart();
        Box.BeginChange();
        try { Box.Selection.Text = ""; }
        finally { Box.EndChange(); }
    }

    // The selection for the clipboard, words and pictures alike: its words (lines joined by line breaks, even when they are only
    // spaces or a line break); the words and pictures in order as HTML, each picture written into it (a data: address), for the
    // programs that take both (this note among them); and its first picture by itself, as PNG and as a bitmap, for the programs
    // that take a picture.
    internal DataObject SelectionData()
    {
        var plain = new System.Text.StringBuilder();
        var html = new System.Text.StringBuilder();
        NotePictureView? first = null;
        var selection = Box.Selection;
        bool started = false;
        foreach (var line in Lines())
        {
            if (line.ContentEnd.CompareTo(selection.Start) < 0) continue;
            if (line.ContentStart.CompareTo(selection.End) > 0) break;
            if (started) { plain.Append('\n'); html.Append("<br>"); }
            started = true;
            foreach (var inline in Flat(line.Inlines))
            {
                if (inline is Run run)
                {
                    var from = run.ContentStart.CompareTo(selection.Start) < 0 ? selection.Start : run.ContentStart;
                    var to = run.ContentEnd.CompareTo(selection.End) > 0 ? selection.End : run.ContentEnd;
                    if (from.CompareTo(to) >= 0) continue;
                    string words = new TextRange(from, to).Text;
                    plain.Append(words);
                    html.Append(System.Net.WebUtility.HtmlEncode(words));
                }
                else if (inline is InlineUIContainer { Child: NotePictureView view } && Selected(view) && view.Bytes is { } bytes)
                {
                    first ??= view;
                    html.Append($"<img src=\"data:{view.Picture.Type};base64,{Convert.ToBase64String(bytes)}\" width=\"{Math.Round(view.ActualWidth)}\" height=\"{Math.Round(view.ActualHeight)}\">");
                }
            }
        }
        var data = first is { Bytes: { } picture } && Png(picture) is { } png ? ShelfService.ImageData(png.Bytes, png.Image) : new DataObject();
        data.SetData(DataFormats.Html, ClipboardHtml.Wrap(html.ToString()));
        if (plain.Length > 0) data.SetText(plain.ToString(), TextDataFormat.UnicodeText);
        return data;
    }

    // A picture of the note as PNG bytes and as an image; null when it cannot be read.
    private static (byte[] Bytes, BitmapSource Image)? Png(byte[] bytes)
    {
        try
        {
            using var input = new System.IO.MemoryStream(bytes, writable: false);
            var frame = BitmapFrame.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            frame.Freeze();
            if (bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50) return (bytes, frame);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(frame);
            using var output = new System.IO.MemoryStream();
            encoder.Save(output);
            return (output.ToArray(), frame);
        }
        catch (Exception error) when (error is System.IO.IOException or NotSupportedException or InvalidOperationException or ArgumentException or System.IO.FileFormatException
                                          or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    // Words with a picture among them are not dragged away: the copy would carry the words alone.
    private void Copying(object sender, DataObjectCopyingEventArgs e)
    {
        if (e.IsDragDrop && Views().Any(Selected)) e.CancelCommand();
    }

    private bool Selected(NotePictureView view)
        => view.Parent is InlineUIContainer container && !Box.Selection.IsEmpty
           && Box.Selection.Start.CompareTo(container.ElementStart) <= 0 && Box.Selection.End.CompareTo(container.ElementEnd) >= 0;

    private void MarkSelected()
    {
        foreach (var view in Views()) view.Marked = Selected(view);
    }
}

// A picture in the note: its frame (the picture, with rounded corners) and, while the pointer is over it, the delete button in the
// top right corner and the handle in the bottom right one. Part: its width as a part of the note's, null for the width it came in
// with (no wider than it is, nor than half the note). The bytes stay with it, so a deletion undone puts the same picture back.
internal sealed class NotePictureView : Grid
{
    private readonly NoteEditor _editor;
    private readonly Border _face, _mark;
    private readonly Button _remove;
    private readonly Grid _handle;
    private readonly int _pixelWidth, _pixelHeight;
    private BitmapSource? _shown;
    private Point _from;
    private double _fromWidth;
    private bool _pressed, _dragging, _sizing;

    public AgendaPicture Picture { get; }
    public byte[]? Bytes { get; }
    public double? Part { get; set; }
    public double Aspect => _pixelWidth > 0 && _pixelHeight > 0 ? (double)_pixelWidth / _pixelHeight : 4 / 3.0;

    public bool Marked { set => _mark.Visibility = value ? Visibility.Visible : Visibility.Collapsed; }

    public NotePictureView(NoteEditor editor, AgendaPicture picture, byte[]? bytes, PanelLook look)
    {
        _editor = editor; Picture = picture; Bytes = bytes; Part = picture.Width;
        if (bytes is not null && AgendaPictures.Size(bytes) is { } size) (_pixelWidth, _pixelHeight) = size;
        HorizontalAlignment = HorizontalAlignment.Left;
        // Room above it and right of it: apart from the line above and from what follows it in its line.
        Margin = new Thickness(0, NoteEditor.Gap, NoteEditor.Gap, 0);
        double corner = look.Corner(8);
        _face = new Border
        {
            CornerRadius = new CornerRadius(corner), Background = UI.Brush(look.Fill), BorderBrush = UI.Brush(look.Hex("hover")), BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand
        };
        _mark = new Border { CornerRadius = new CornerRadius(corner), Background = UI.Brush(AgendaDraw.Tint(look.Accent, .45)), IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        _remove = Round("M7 7l10 10M17 7L7 17", 10, Loc.T("删除图片", "Delete picture"), () => _editor.Remove(this));
        _remove.HorizontalAlignment = HorizontalAlignment.Right; _remove.VerticalAlignment = VerticalAlignment.Top; _remove.Margin = new Thickness(0, 4, 4, 0);
        _handle = Grip(corner);
        AutomationProperties.SetName(_handle, Loc.T("调整大小", "Resize"));
        Children.Add(_face); Children.Add(_mark); Children.Add(_remove); Children.Add(_handle);
        Show(false);
        AutomationProperties.SetName(this, Loc.T("图片", "Picture"));
        MouseEnter += (_, _) => Show(true);
        MouseLeave += (_, _) => { if (!_sizing && !_dragging) Show(false); };

        _face.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _pressed = true; _dragging = false; _from = e.GetPosition(_editor);
            _face.CaptureMouse();
        };
        _face.MouseMove += (_, e) =>
        {
            if (!_pressed) return;
            var at = e.GetPosition(_editor);
            if (!_dragging && (at - _from).Length < NoteEditor.DragDistance) return;
            _dragging = true;
            _editor.Moving(this, at);
        };
        _face.MouseLeftButtonUp += (_, e) =>
        {
            if (!_pressed) return;
            e.Handled = true;
            _pressed = false;
            _face.ReleaseMouseCapture();
            if (_dragging) { _dragging = false; _editor.Moved(this, e.GetPosition(_editor)); }
            else _editor.Open(this);
        };
        _face.LostMouseCapture += (_, _) => { if (_dragging) { _dragging = false; _editor.Moved(this, Mouse.GetPosition(_editor)); } _pressed = false; };

        _handle.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _sizing = true; _from = e.GetPosition(_editor); _fromWidth = _face.Width;
            _editor.Resizing();
            _handle.CaptureMouse();
        };
        _handle.MouseMove += (_, e) =>
        {
            if (!_sizing) return;
            var at = e.GetPosition(_editor);
            // The corner follows the pointer: the width changes by as much as the pointer moved across, or down (times the shape).
            double across = at.X - _from.X, down = (at.Y - _from.Y) * Aspect;
            _editor.Resize(this, _fromWidth + (Math.Abs(across) >= Math.Abs(down) ? across : down));
        };
        _handle.MouseLeftButtonUp += (_, e) =>
        {
            if (!_sizing) return;
            e.Handled = true;
            _handle.ReleaseMouseCapture();
        };
        _handle.LostMouseCapture += (_, _) =>
        {
            if (!_sizing) return;
            _sizing = false;
            if (!IsMouseOver) Show(false);
            _editor.Resized();
        };
    }

    // The handle: a curve along the picture's lower right corner (white over a faint dark edge, seen on light and dark pictures
    // alike), within a square at the corner that takes the pointer.
    private static Grid Grip(double corner)
    {
        const double box = 24, inset = 4, tail = 8;
        double radius = Math.Max(corner - inset, 0), end = box - inset, bend = end - radius;
        var figure = new PathFigure { StartPoint = new Point(end, bend - tail), IsClosed = false, IsFilled = false };
        figure.Segments.Add(new LineSegment(new Point(end, bend), true));
        if (radius > 0) figure.Segments.Add(new ArcSegment(new Point(bend, end), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true));
        figure.Segments.Add(new LineSegment(new Point(bend - tail, end), true));
        var curve = new PathGeometry([figure]);
        curve.Freeze();
        System.Windows.Shapes.Path Stroke(string color, double thickness) => new()
        {
            Data = curve, Stroke = UI.Brush(color), StrokeThickness = thickness, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round, IsHitTestVisible = false
        };
        return new Grid
        {
            Width = box, Height = box, Background = Brushes.Transparent, Cursor = Cursors.SizeNWSE,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Children = { Stroke("#59000000", 5), Stroke("#FFFFFFFF", 2.5) }
        };
    }

    private static Button Round(string glyph, double size, string name, Action click)
    {
        var face = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Background = UI.Brush("#99000000"), Child = AgendaDraw.CentredIcon(glyph, size, "#FFFFFFFF") };
        return AgendaDraw.Bare(face, name, click, (over, down) => face.Background = UI.Brush(down ? "#E6000000" : over ? "#CC000000" : "#99000000"));
    }

    private void Show(bool shown)
    {
        var visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        _remove.Visibility = visibility; _handle.Visibility = visibility;
    }

    // Its size for the note's width now: Part of the room for pictures, or as it came in (no wider than it is at this display's
    // scale, nor than half the note); from Least to all the room, and no higher than what shows of the note at once.
    public void Fit()
    {
        double whole = _editor.PictureRoom, most = _editor.MostHeight;
        if (whole <= 0) return;
        double scale = Math.Max(VisualTreeHelper.GetDpi(this).DpiScaleX, 0.5);
        double natural = _pixelWidth > 0 ? _pixelWidth / scale : 160;
        double width = Part is { } part ? part * whole : Math.Min(natural, whole / 2);
        width = Math.Clamp(width, Math.Min(NoteEditor.Least, whole), whole);
        double height = width / Aspect;
        if (height > most) { height = most; width = height * Aspect; }
        _face.Width = Math.Round(width); _face.Height = Math.Round(height);
        _mark.Width = _face.Width; _mark.Height = _face.Height;
        Width = _face.Width; Height = _face.Height;
        // Decoded once, sharp enough for the widest it may be shown in the note, at the device pixels per DIP with the panel's
        // scale (by the display's alone, the room left for a larger display scale fell short at a panel scale of 150 %).
        if (_shown is null && Bytes is not null)
        {
            int pixels = (int)Math.Ceiling(Math.Max(whole, most) * Math.Max(UI.PixelsPerDip(this), 0.5) * 1.25);
            _shown = AgendaPictures.Show(Bytes, pixels);
            if (_shown is not null) _face.Background = new ImageBrush(_shown) { Stretch = Stretch.Fill };
        }
    }
}
