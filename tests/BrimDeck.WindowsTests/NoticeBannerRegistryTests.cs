using System.IO;
using BrimDeck.Core.Notices;
using BrimDeck.Native;
using Microsoft.Win32;

// Real registry round-trip for turning off other apps' notification banners on synthetic test AppIds (cleaned up in finally).
internal static class NoticeBannerRegistryTests
{
    public static void Run(string root, Action<string, bool> check)
    {
        string appId = "BrimDeck.Tests.Banner." + Guid.NewGuid().ToString("N");
        string nested = @"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\BrimDeck.Tests." + Guid.NewGuid().ToString("N") + @"\tool.exe";
        string keyPath = NoticeBanners.SettingsKey + "\\" + appId;
        string nestedRoot = NoticeBanners.SettingsKey + "\\" + nested[..nested.IndexOf('\\', nested.IndexOf('\\') + 1)];
        string data = Path.Combine(root, "banner-data");
        try
        {
            var registry = new NoticeBannerRegistry();
            bool missingRead = registry.Read(appId) == new BannerReading(false, null, null);
            var ledger = new BannerLedger();
            string ledgerPath = NoticeBannerRegistry.LedgerPath(data);
            var states = NoticeBanners.Reconcile(new HashSet<string>([appId, nested]), true, ledger, registry, () => ledger.Save(ledgerPath));
            bool wrote;
            using (var key = Registry.CurrentUser.OpenSubKey(keyPath))
                wrote = states[appId] == BannerState.TurnedOff && key?.GetValueKind("ShowBanner") == RegistryValueKind.DWord
                    && (int?)key.GetValue("ShowBanner") == 0 && key.ValueCount == 1;
            bool nestedAndLedger = states[nested] == BannerState.TurnedOff && registry.Read(nested).BannerOff
                && File.Exists(ledgerPath) && BannerLedger.Load(ledgerPath)?.Find(appId) is { Previous: null, CreatedKey: true };
            bool restored = NoticeBannerRegistry.RestoreAll(data) && Registry.CurrentUser.OpenSubKey(keyPath) is null
                && registry.Read(nested) is { KeyExists: false } && !File.Exists(ledgerPath);
            check("banners: missing read, DWORD & nested-key write, ledger save, and RestoreAll cleanup",
                missingRead && wrote && nestedAndLedger && restored);

            // Non-DWORD ShowBanner reads as null; Enabled = 0 leaves the key untouched.
            using (var key = Registry.CurrentUser.CreateSubKey(keyPath)) { key.SetValue("ShowBanner", "0", RegistryValueKind.String); key.SetValue("Enabled", 0, RegistryValueKind.DWord); }
            bool readNonDword = registry.Read(appId) is { KeyExists: true, ShowBanner: null, Enabled: 0, NotificationsOff: true };
            states = NoticeBanners.Reconcile(new HashSet<string>([appId]), true, new BannerLedger(), registry, () => true);
            using (var key = Registry.CurrentUser.OpenSubKey(keyPath))
                check("banners: non-DWORD values are ignored and Enabled=0 apps are left untouched",
                    readNonDword && states[appId] == BannerState.NotificationsOff && key?.GetValueKind("ShowBanner") == RegistryValueKind.String);

            check("banners: Start menu lists usable application ids", NoticeBannerRegistry.StartMenu() is { Count: > 0 } apps && apps.Any(NoticeBanners.Usable));

            // A ShowBanner of another registry value kind is turned off and restored with its original kind and raw data.
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
            using (var key = Registry.CurrentUser.CreateSubKey(keyPath)) key.SetValue("ShowBanner", "yes", RegistryValueKind.ExpandString);
            var other = new BannerLedger();
            NoticeBanners.Reconcile(new HashSet<string>([appId]), true, other, registry, () => true);
            bool off = registry.Read(appId).BannerOff;
            NoticeBanners.Reconcile(new HashSet<string>(), false, other, registry, () => true);
            using (var key = Registry.CurrentUser.OpenSubKey(keyPath))
                check("banners: non-DWORD ShowBanner (ExpandString) is turned off and restored with kind and value",
                    off && key?.GetValueKind("ShowBanner") == RegistryValueKind.ExpandString
                    && key.GetValue("ShowBanner", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string == "yes");
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(nestedRoot, throwOnMissingSubKey: false);
        }
    }
}
