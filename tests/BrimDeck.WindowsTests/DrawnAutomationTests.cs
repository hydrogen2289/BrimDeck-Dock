using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using BrimDeck;

// UI Automation peers for custom-drawn parts (DrawnPeer) and titled windows (TitledWindowPeer).
internal static class DrawnAutomationTests
{
    private sealed class PartsHost : FrameworkElement
    {
        public List<DrawnPart> Rows { get; set; } = [];
        protected override AutomationPeer OnCreateAutomationPeer() => new DrawnPeer(this, AutomationControlType.List, () => "list", parts: () => Rows);
    }

    private sealed class ShareHost(double? share) : FrameworkElement
    {
        public double? Share { get; set; } = share;
        protected override AutomationPeer OnCreateAutomationPeer() => new DrawnPeer(this, AutomationControlType.ProgressBar, () => "gauge", share: () => Share);
    }

    private static DrawnPart Row(string key, string name) => new(key, name, new Rect(0, 0, 10, 10));

    internal static void Run(Action<string, bool> check)
    {
        var gauge = new ShareHost(null);
        var peer = (AutomationPeer)UIElementAutomationPeer.CreatePeerForElement(gauge);
        bool noneFirst = peer.GetPattern(PatternInterface.RangeValue) is null;
        gauge.Share = 0;
        bool zeroOk = peer.GetPattern(PatternInterface.RangeValue) is IRangeValueProvider zero && zero.Value == 0;
        gauge.Share = .473;
        bool partOk = peer.GetPattern(PatternInterface.RangeValue) is IRangeValueProvider part && part.Value == 47 && part.IsReadOnly;
        gauge.Share = null;
        check("DrawnPeer gauge omits RangeValue when unavailable and reports 0 and percentage read-only when available",
            noneFirst && zeroOk && partOk && peer.GetPattern(PatternInterface.RangeValue) is null);

        var host = new PartsHost { Rows = [Row("a", "first"), Row("b", "second")] };
        bool uncreated = UIElementAutomationPeer.FromElement(host) is null && Refreshes(host);
        var list = (AutomationPeer)UIElementAutomationPeer.CreatePeerForElement(host);
        var first = list.GetChildren();
        bool listed = first.Count == 2 && first[0].GetName() == "first" && first[1].GetName() == "second";
        host.Rows = [Row("a", "first, changed"), Row("c", "third")];
        DrawnPeer.Refresh(host);
        var again = list.GetChildren();
        bool refreshed = first[0].GetName() == "first, changed" && again.Count == 2 && again[0].GetName() == "first, changed" && again[1].GetName() == "third";
        host.Rows = [];
        DrawnPeer.Refresh(host);
        check("DrawnPeer list stays lazy until requested, updates existing/added/removed parts on Refresh, and empties cleanly",
            uncreated && listed && refreshed && list.GetChildren().Count == 0);

        var window = new Window { Title = "BrimDeck name test", Width = 80, Height = 60, Left = -20000, Top = -20000,
            WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            var titled = new TitledWindowPeer(window);
            bool hiddenBlank = titled.GetName() == "" && new WindowAutomationPeer(window).GetName() == "";
            window.Show();
            var own = new WindowAutomationPeer(window);
            bool shownTitle = titled.GetName() == "BrimDeck name test" && own.GetName() == titled.GetName();
            window.Title = "renamed";
            bool renamedTitle = titled.GetName() == "renamed" && own.GetName() == "renamed";
            AutomationProperties.SetName(window, "set name");
            check("TitledWindowPeer matches WindowAutomationPeer across hidden, shown, renamed and AutomationProperties.Name",
                hiddenBlank && shownTitle && renamedTitle && titled.GetName() == "set name" && own.GetName() == "set name");
        }
        finally { window.Close(); }
    }

    private static bool Refreshes(UIElement element) { DrawnPeer.Refresh(element); return UIElementAutomationPeer.FromElement(element) is null; }
}
