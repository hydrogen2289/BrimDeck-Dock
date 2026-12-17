using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using BrimDeck;

// Regression (5cbb10d3): HoverOwners.DrawsOwn excludes controls that draw their own hover from theme hover marks.
internal static class HoverOwnerChecks
{
    public static void Run(Action<string, bool> check)
    {
        _ = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var music = (ResourceDictionary)Application.LoadComponent(new Uri("/BrimDeck.WindowsTests;component/MusicResources.xaml", UriKind.Relative));
        static T Applied<T>(T control) where T : Control { control.ApplyTemplate(); return control; }
        static ControlTemplate Bare(Type type)
        {
            var root = new FrameworkElementFactory(typeof(Grid));
            root.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
            return new ControlTemplate(type) { VisualTree = root };
        }
        static Style Hovering(Type type)
        {
            var style = new Style(type);
            style.Triggers.Add(new Trigger { Property = UIElement.IsMouseOverProperty, Value = true, Setters = { new Setter(UIElement.OpacityProperty, .8) } });
            return style;
        }
        static Style Bound(System.Windows.Data.RelativeSource source)
        {
            var style = new Style(typeof(Button));
            style.Triggers.Add(new DataTrigger { Binding = new System.Windows.Data.Binding(nameof(UIElement.IsMouseOver)) { RelativeSource = source }, Value = true,
                Setters = { new Setter(UIElement.OpacityProperty, .8) } });
            return style;
        }

        var pressedOnly = Bare(typeof(Button));
        pressedOnly.Triggers.Add(new Trigger { Property = ButtonBase.IsPressedProperty, Value = true, Setters = { new Setter(UIElement.OpacityProperty, .8) } });
        check("hover owners: bare, pressed-only and ancestor-bound buttons may be marked",
            !HoverOwners.DrawsOwn(Applied(new Button { Template = Bare(typeof(Button)), Content = "x" }))
            && !HoverOwners.DrawsOwn(Applied(new Button { Template = pressedOnly }))
            && !HoverOwners.DrawsOwn(Applied(new Button { Style = Bound(new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor) { AncestorType = typeof(ScrollViewer) }), Template = Bare(typeof(Button)) })));

        var play = Applied(new MusicControlButton { Style = (Style)music["MusicControl"], Content = "play" });
        var based = new Style(typeof(Button), Hovering(typeof(Button)));
        var pill = new Button { Template = Bare(typeof(Button)) }; Feedback.SetOwnHover(pill, true);
        check("hover owners: MusicControl, BasedOn hover trigger, Self-bound IsMouseOver and OwnHover flag draw their own hover",
            HoverOwners.DrawsOwn(play)
            && HoverOwners.DrawsOwn(Applied(new Button { Style = based, Template = Bare(typeof(Button)) }))
            && HoverOwners.DrawsOwn(Applied(new Button { Style = Bound(System.Windows.Data.RelativeSource.Self), Template = Bare(typeof(Button)) }))
            && HoverOwners.DrawsOwn(Applied(pill)));
    }
}
