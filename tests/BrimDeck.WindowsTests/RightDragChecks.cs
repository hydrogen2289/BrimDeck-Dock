using System.Reflection;
using System.Windows.Threading;
using BrimDeck.Native;

internal static class RightDragChecks
{
    public static void Run(Action<string, bool> check)
    {
        // No synthetic mouse input, file operations or visible windows. Install
        // the real hook twice and prove its message pump survives a blocked UI thread.
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(RightFileDrag);
        for (int i = 0; i < 2; i++)
        {
            using var menuObserver = new PointerPressObserver(Dispatcher.CurrentDispatcher, _ => { });
            var menuDispatcher = (Dispatcher)typeof(PointerPressObserver).GetField("_hookDispatcher", fields)!.GetValue(menuObserver)!;
            using var menuAnswered = new ManualResetEventSlim();
            menuDispatcher.BeginInvoke(DispatcherPriority.Send, () => menuAnswered.Set());
            using var drag = (RightFileDrag)Activator.CreateInstance(type, nonPublic: true)!;
            var dispatcher = (Dispatcher)type.GetField("_inputDispatcher", fields)!.GetValue(drag)!;
            var hook = (nint)type.GetField("_hook", fields)!.GetValue(drag)!;
            using var answered = new ManualResetEventSlim();
            dispatcher.BeginInvoke(DispatcherPriority.Send, () => answered.Set());
            check($"right drag {i}: menu and drag hooks run off the UI thread and answer while UI is blocked",
                menuDispatcher.Thread != Thread.CurrentThread && menuAnswered.Wait(TimeSpan.FromSeconds(2))
                && hook != 0 && dispatcher.Thread != Thread.CurrentThread && answered.Wait(TimeSpan.FromSeconds(2)));
            menuObserver.Dispose();
            // There was no physical press in this test: close immediately rather
            // than retaining a hook waiting for a release that will never arrive.
            type.GetField("_released", fields)!.SetValue(drag, true);
            drag.Dispose();
            check($"right drag {i}: disposal shuts down hook threads independently and releases native hook",
                menuDispatcher.Thread.Join(TimeSpan.FromSeconds(2))
                && dispatcher.Thread.Join(TimeSpan.FromSeconds(2))
                && (nint)type.GetField("_hook", fields)!.GetValue(drag)! == 0);
        }
    }
}
