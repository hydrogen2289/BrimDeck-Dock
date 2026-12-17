namespace BrimDeck.Core;

// Apple's rechargeable Magic Trackpad, Magic Mouse and Magic Keyboard, over Bluetooth (vendor 0x004C, Apple's Bluetooth
// company id) and on their cable (0x05AC). They keep their battery in input report 0x90, which they send by themselves only
// now and then (at connect, while charging); the host fetches it (GET_REPORT of that input report), as Linux does every 60
// seconds over USB and, with the 2026 patches, over Bluetooth too. The report is the id, a status byte, then the charge in
// percent: "90 03 64" from a Magic Trackpad USB-C at 100 % on its cable. Status bit 0x02 is set while external power is
// connected (two observers agree on it); the other bits are read differently by each and are not used. Facts from Linux's
// hid-ids.h, hid-magicmouse.c and hid-apple.c, and the linux-input patches of 2021 (José Expósito) and 2026 (Andrei Fed, Alec
// Hall, Jose Villaseñor Montfort); no code is taken. The Magic Keyboard was observed to answer report 0x90 over Bluetooth "as
// it does over USB" (Alec Hall, on a 2021 model); its status byte is taken to read as the trackpad's. Not checked on hardware
// here. The first Magic Mouse and Magic Trackpad (AA cells, 0x030D and 0x030E) have no such report and are not listed.
public static class AppleMagic
{
    public const int BluetoothVendor = 0x004C, UsbVendor = 0x05AC;
    public const byte BatteryReport = 0x90;
    private const byte ExternalPower = 0x02;

    public sealed record Model(int Product, string Name, DeviceKind Kind);

    // hid-ids.h's product ids; the same over Bluetooth and on the cable.
    private static readonly Model[] Models =
    [
        new(0x0265, "Magic Trackpad", DeviceKind.Mouse),
        new(0x0324, "Magic Trackpad", DeviceKind.Mouse),
        new(0x0269, "Magic Mouse", DeviceKind.Mouse),
        new(0x0323, "Magic Mouse", DeviceKind.Mouse),
        new(0x0267, "Magic Keyboard", DeviceKind.Keyboard),
        new(0x026C, "Magic Keyboard", DeviceKind.Keyboard),
        new(0x029C, "Magic Keyboard", DeviceKind.Keyboard),
        new(0x029A, "Magic Keyboard", DeviceKind.Keyboard),
        new(0x029F, "Magic Keyboard", DeviceKind.Keyboard),
        new(0x0320, "Magic Keyboard", DeviceKind.Keyboard),
        new(0x0321, "Magic Keyboard", DeviceKind.Keyboard),
        new(0x0322, "Magic Keyboard", DeviceKind.Keyboard),
    ];

    public static Model? Find(int vendor, int product)
        => vendor is BluetoothVendor or UsbVendor ? Array.Find(Models, model => model.Product == product) : null;

    // The collection that declares input report 0x90, long enough for the charge: the only one the request goes to (Windows
    // refuses an input report a collection does not declare).
    public static bool Collection(int vendor, int product, IReadOnlySet<byte> inputIds, int inputLength)
        => Find(vendor, product) is not null && inputIds.Contains(BatteryReport) && inputLength >= 3;

    // The reading in input report 0x90; null for any other report or a charge above 100.
    public static BatteryRead? Battery(byte[] report)
    {
        if (report.Length < 3 || report[0] != BatteryReport || report[2] > 100) return null;
        return new(report[2], Charging: (report[1] & ExternalPower) != 0);
    }
}
