using BrimDeck.Core;

// DeviceUseBook and DeviceUses (src/BrimDeck.Core/DeviceUse.cs): a device due on its timer is asked only once it has itself been
// used since it was last asked; anything whose use is not told apart is asked as before.
static class DeviceUseTests
{
    // Physical devices as DeviceUse names them: the USB device a receiver is, or a Bluetooth device by its address.
    private const string Mouse = @"USB\VID_248A&PID_5B2F\5&1", SameModel = @"USB\VID_248A&PID_5B2F\5&2", Keyboard = @"USB\VID_320F&PID_5088\6&3",
        Logitech = @"USB\VID_046D&PID_C547\5&6", Pad = @"USB\VID_054C&PID_0CE6\5&7", Headset = @"USB\VID_1532&PID_0527\5&8", Unknown = @"USB\VID_1234&PID_5678\5&9";

    private static DeviceUseBook Book()
    {
        var book = new DeviceUseBook();
        foreach (var kind in new[] { InputFrom.Pointer, InputFrom.Keys, InputFrom.Pad, InputFrom.Sound }) book.Hears(kind, true);
        // A 2.4 GHz mouse receiver lists a mouse and a keyboard collection; so does a Logitech receiver.
        book.List(InputFrom.Pointer, [Mouse, SameModel, Logitech]);
        book.List(InputFrom.Keys, [Mouse, SameModel, Keyboard, Logitech]);
        book.List(InputFrom.Pad, [Pad]);
        book.List(InputFrom.Sound, [Headset]);
        return book;
    }

    public static void Run(Action<string, bool> check)
    {
        // #470: typing on another keyboard does not count as the mouse's use.
        {
            var book = Book();
            check("Device use: a device never asked is asked", book.Due(Mouse, InputFrom.Any, "hid", 1000));
            book.Use(Keyboard, InputFrom.Keys, 2000);
            check("Device use: another keyboard's typing leaves an unused mouse alone", !book.Due(Mouse, InputFrom.Any, "hid", 16000));
            check("Device use: the unused mouse is still waited for", book.Wants(InputFrom.Pointer));
            book.Use(Mouse, InputFrom.Pointer, 17000);
            check("Device use: nothing more is wanted from the pointer once the mouse is used", !book.Wants(InputFrom.Pointer));
            check("Device use: the mouse used since its last asking is asked", book.Due(Mouse, InputFrom.Any, "hid", 31000));
            check("Device use: asked again, the mouse is waited for again", book.Wants(InputFrom.Pointer));
            check("Device use: use before the last asking does not count", !book.Due(Mouse, InputFrom.Any, "hid", 46000));
        }
        // Two receivers of one model are two devices.
        {
            var book = Book();
            book.Due(Mouse, InputFrom.Any, "hid", 1000); book.Due(SameModel, InputFrom.Any, "hid", 1000);
            book.Use(SameModel, InputFrom.Pointer, 2000);
            check("Device use: a second receiver of the model is told apart", book.Due(SameModel, InputFrom.Any, "hid", 16000) && !book.Due(Mouse, InputFrom.Any, "hid", 16000));
        }
        // Each reader keeps its own asking.
        {
            var book = Book();
            book.Due(Logitech, InputFrom.Pointer, "logitech:a|1", 1000);
            book.Due(Logitech, InputFrom.Pointer, "logitech:a|2", 5000);
            book.Use(Logitech, InputFrom.Pointer, 3000);
            check("Device use: one reader's asking does not move another's", book.Due(Logitech, InputFrom.Pointer, "logitech:a|1", 16000) && !book.Due(Logitech, InputFrom.Pointer, "logitech:a|2", 16000));
        }
        // A receiver taken as either counts its key input too.
        {
            var book = Book();
            book.Due(Mouse, InputFrom.Any, "hid", 1000);
            book.Use(Mouse, InputFrom.Keys, 2000);
            check("Device use: a receiver's key input counts as its use", book.Due(Mouse, InputFrom.Any, "hid", 16000));
        }
        // A Logitech receiver's mouse and keyboard are told apart by the kind of use; a keyboard alone counts its touchpad.
        {
            var book = Book();
            var mouse = DeviceUses.Among(DeviceKind.Mouse, [DeviceKind.Mouse, DeviceKind.Keyboard]);
            var keyboard = DeviceUses.Among(DeviceKind.Keyboard, [DeviceKind.Mouse, DeviceKind.Keyboard]);
            check("Device use: beside a keyboard, a mouse counts its pointer input", mouse == InputFrom.Pointer && keyboard == InputFrom.Keys);
            book.Due(Logitech, mouse!.Value, "m", 1000); book.Due(Logitech, keyboard!.Value, "k", 1000);
            book.Use(Logitech, InputFrom.Keys, 2000);
            check("Device use: a receiver's keys leave its mouse alone", !book.Due(Logitech, InputFrom.Pointer, "m", 16000));
            check("Device use: a receiver's keys have its keyboard asked", book.Due(Logitech, InputFrom.Keys, "k", 16000));
            var alone = DeviceUses.Among(DeviceKind.Keyboard, [DeviceKind.Keyboard]);
            check("Device use: a keyboard alone on its receiver counts any use", alone == InputFrom.Any);
            book.Due(Logitech, InputFrom.Any, "k400", 1000);
            book.Use(Logitech, InputFrom.Pointer, 20000);
            check("Device use: a keyboard alone is asked after its touchpad was used", book.Due(Logitech, InputFrom.Any, "k400", 31000));
            check("Device use: two keyboards on one receiver count any use", DeviceUses.Among(DeviceKind.Keyboard, [DeviceKind.Keyboard, DeviceKind.Keyboard]) == InputFrom.Any);
            check("Device use: a kind with no use is asked as before", DeviceUses.Of(DeviceKind.Pen) is null && DeviceUses.Among(DeviceKind.Other, [DeviceKind.Mouse]) is null);
        }
        // Game controllers and headsets.
        {
            var book = Book();
            book.Due(Pad, InputFrom.Any, "hid", 1000);
            book.Use(Keyboard, InputFrom.Keys, 2000); book.Use(Mouse, InputFrom.Pointer, 2000);
            check("Device use: a controller left alone while the keyboard and mouse are used is not asked", !book.Due(Pad, InputFrom.Any, "hid", 16000));
            book.Use(Pad, InputFrom.Pad, 17000);
            check("Device use: a controller played is asked", book.Due(Pad, InputFrom.Any, "hid", 31000));
            check("Device use: a controller played lately counts as presence", book.UsedSince(InputFrom.Pad, 10000) && !book.UsedSince(InputFrom.Pad, 20000));
            book.Due(Headset, InputFrom.Any, "hid", 1000);
            check("Device use: a silent headset is not asked", !book.Due(Headset, InputFrom.Any, "hid", 16000));
            book.Use(Headset, InputFrom.Sound, 20000);
            check("Device use: a headset that sounded is asked", book.Due(Headset, InputFrom.Any, "hid", 31000));
        }
        // A controller's state: buttons and sticks, not the drift of a stick at rest.
        {
            var axes = new Dictionary<int, (long, int)> { [0x30] = (128, 8), [0x31] = (128, 8), [0x39] = (8, 4) };
            check("Device use: a controller untouched has not moved", !DeviceUses.Moved([], [], axes, new Dictionary<int, (long, int)> { [0x30] = (131, 8), [0x31] = (126, 8), [0x39] = (8, 4) }));
            check("Device use: a stick pushed has moved", DeviceUses.Moved([], [], axes, new Dictionary<int, (long, int)> { [0x30] = (250, 8), [0x31] = (128, 8), [0x39] = (8, 4) }));
            check("Device use: a button pressed has moved", DeviceUses.Moved([], [1], axes, axes));
            check("Device use: the hat switch turned has moved", DeviceUses.Moved([], [], axes, new Dictionary<int, (long, int)> { [0x30] = (128, 8), [0x31] = (128, 8), [0x39] = (2, 4) }));
        }
        // What is not told apart is asked as before.
        {
            var book = Book();
            book.Due(Unknown, InputFrom.Any, "hid", 1000);
            check("Device use: a device not listed for any use is asked", book.Due(Unknown, InputFrom.Any, "hid", 16000));
            book.Hears(InputFrom.Keys, false);
            book.Due(Mouse, InputFrom.Any, "hid", 1000);
            check("Device use: a receiver listed as a keyboard too is asked while keys are not heard", book.Due(Mouse, InputFrom.Any, "hid", 16000));
            check("Device use: a device not told apart is not waited for", !book.Wants(InputFrom.Pointer) || book.Tells(Logitech, InputFrom.Pointer));
            book.Due(Mouse, InputFrom.Pointer, "p", 1000);
            check("Device use: a mouse is still told apart by its pointer input while keys are not heard", !book.Due(Mouse, InputFrom.Pointer, "p", 16000));
            book.Hears(InputFrom.Pointer, false);
            check("Device use: nothing heard, every device is asked", book.Due(Mouse, InputFrom.Pointer, "p", 31000));
        }
        // A read at once counts as the asking; a device unplugged is no longer waited for.
        {
            var book = Book();
            book.Due(Mouse, InputFrom.Any, "hid", 1000);
            book.Use(Mouse, InputFrom.Pointer, 2000);
            book.Asked(Mouse, InputFrom.Any, "hid", 3000);
            check("Device use: a read at once moves the asking on", !book.Due(Mouse, InputFrom.Any, "hid", 18000));
            bool before = book.Wants(InputFrom.Pointer);
            book.List(InputFrom.Pointer, [Logitech]);
            book.List(InputFrom.Keys, [Keyboard, Logitech]);
            check("Device use: a mouse unplugged is no longer waited for", before && !book.Wants(InputFrom.Pointer));
        }
        // #539: the controllers' sampling stops once it is what moves Windows' idle timer.
        {
            // Samples every 2000 ms from 10000, each 250 ms long; the last input as each next one is due.
            static bool Stops(params uint?[] lastInputs)
            {
                var guard = new PadSampleCheck();
                for (int i = 0; i < lastInputs.Length; i++)
                {
                    if (guard.Judge(lastInputs[i])) return true;
                    uint start = 10000 + (uint)i * 2000;
                    guard.Sampled(start, start + 250);
                }
                return false;
            }
            check("Device use: input within three samples in a row, none between, stops the sampling",
                Stops(null, 10120, 12240, 14310) && !Stops(null, 10120, 12240));
            check("Device use: the user's input between the samples starts the count again", !Stops(null, 10120, 13000, 14310, 16200));
            check("Device use: no input since before the sampling does not stop it", !Stops(null, 9000, 9000, 9000, 9000));
            check("Device use: the last input not read does not count", !Stops(null, 10120, null, 14310, 16200));
            var wrapped = new PadSampleCheck();
            wrapped.Judge(null);
            wrapped.Sampled(uint.MaxValue - 100, 150); wrapped.Judge(20);
            wrapped.Sampled(1900, 2150); wrapped.Judge(2000);
            wrapped.Sampled(3900, 4150);
            check("Device use: the idle timer's wrap is followed", wrapped.Judge(4300) && wrapped.Stopped && wrapped.Judge(99999));
        }
    }
}
