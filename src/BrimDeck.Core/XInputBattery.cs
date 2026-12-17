namespace BrimDeck.Core;

// What GamingBatteries takes from XInput for the controllers on the Xbox 360 wireless receiver (045E:0719), which
// Windows.Gaming.Input gives no battery report for. XInputGetCapabilitiesEx (xinput1_4, ordinal 108) says product 0 with the
// wireless flag for them (SDL_xinputjoystick.c, zlib, names them so); XInputGetBatteryInformation gives a battery type and one
// of four levels (Microsoft's XInput documentation). The level is taken only for the alkaline and NiMH types, as 10, 40, 70 and
// 100 %, coarse, as SDL maps them (SDL_xinputjoystick.c). The wired type has no level (Microsoft: the level is valid only for
// a known battery type); a controller on this receiver reports it on its charge cable, which SDL takes as charging.
// Microsoft's documentation does not say so; not measured by us.
public static class XInputBattery
{
    public const int Microsoft = 0x045E, Receiver360 = 0x0719;
    public const ushort Wireless = 0x0002;
    public const byte Disconnected = 0x00, Wired = 0x01, Alkaline = 0x02, NiMH = 0x03;

    // A slot holding a controller on the Xbox 360 wireless receiver.
    public static bool Receiver360Slot(ushort productId, ushort flags) => productId == 0 && (flags & Wireless) != 0;

    // The reading for a battery type and level: null when the slot holds nothing (no entry); charging without a level when the
    // type is wired; a reading without a level when the type is unknown or the level is out of range.
    public static BatteryRead? Battery(byte type, byte level)
    {
        if (type == Disconnected) return null;
        if (type == Wired) return new(null, Charging: true);
        if (type is not (Alkaline or NiMH) || level > 3) return new(null);
        return new(level switch { 0 => 10, 1 => 40, 2 => 70, _ => 100 }, Accuracy: BatteryAccuracy.Steps);
    }
}
