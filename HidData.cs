namespace MuseDivePc;

/// <summary>
/// UUIDs and the HID report descriptor.
///
/// The AdvLink service/characteristic UUIDs and the report descriptor (mouse = report 1,
/// keyboard = report 2, consumer = report 3) match the MuseDive ESP32 firmware
/// (Firmware/musedive-hid, Apache License 2.0) so the iPhone app and iOS see the same
/// board they would see from a real ESP32. See docs/BOARD-PROTOCOL.md in that repository.
/// </summary>
internal static class HidData
{
    private static Guid Uuid16(ushort id) => new($"0000{id:x4}-0000-1000-8000-00805f9b34fb");

    // AdvLink (app <-> board) service: 6E400001-A9E8-4B1B-9C39-6D6F8A3Cxxxx
    public static readonly Guid AdvLinkService = new("6e400001-a9e8-4b1b-9c39-6d6f8a3c0000");
    public static readonly Guid AdvLinkCommand = new("6e400001-a9e8-4b1b-9c39-6d6f8a3c0001");
    public static readonly Guid AdvLinkReply = new("6e400001-a9e8-4b1b-9c39-6d6f8a3c0002");
    public static readonly Guid AdvLinkStatus = new("6e400001-a9e8-4b1b-9c39-6d6f8a3c0003");
    public static readonly Guid AdvLinkNet = new("6e400001-a9e8-4b1b-9c39-6d6f8a3c0005");

    // HID over GATT profile (HOGP)
    public static readonly Guid HidService = Uuid16(0x1812);
    public static readonly Guid HidInformation = Uuid16(0x2A4A);
    public static readonly Guid ReportMap = Uuid16(0x2A4B);
    public static readonly Guid HidControlPoint = Uuid16(0x2A4C);
    public static readonly Guid Report = Uuid16(0x2A4D);
    public static readonly Guid ProtocolMode = Uuid16(0x2A4E);
    public static readonly Guid ReportReference = Uuid16(0x2908);

    // Battery service (iOS HID hosts like to see one)
    public static readonly Guid BatteryService = Uuid16(0x180F);
    public static readonly Guid BatteryLevel = Uuid16(0x2A19);

    public const byte MouseReportId = 1;
    public const byte KeyboardReportId = 2;
    public const byte ConsumerReportId = 3;
    public const byte ReportTypeInput = 1;
    public const byte ReportTypeOutput = 2;

    /// <summary>bcdHID 1.11, country code 0, flags = RemoteWake | NormallyConnectable.</summary>
    public static readonly byte[] HidInformationValue = { 0x11, 0x01, 0x00, 0x03 };

    /// <summary>
    /// Composite descriptor, byte-for-byte the MuseDive firmware's: 5-button mouse with
    /// wheel + pan (5-byte report), boot-style keyboard with LED output (8-byte report),
    /// consumer control (2-byte report).
    /// </summary>
    public static readonly byte[] ReportMapValue =
    {
        // Mouse, report 1
        0x05, 0x01, 0x09, 0x02, 0xA1, 0x01, 0x85, MouseReportId, 0x09, 0x01, 0xA1, 0x00,
        0x05, 0x09, 0x19, 0x01, 0x29, 0x05, 0x15, 0x00, 0x25, 0x01, 0x95, 0x05, 0x75, 0x01, 0x81, 0x02,
        0x95, 0x01, 0x75, 0x03, 0x81, 0x01,
        0x05, 0x01, 0x09, 0x30, 0x09, 0x31, 0x15, 0x81, 0x25, 0x7F, 0x95, 0x02, 0x75, 0x08, 0x81, 0x06,
        0x09, 0x38, 0x15, 0x81, 0x25, 0x7F, 0x95, 0x01, 0x75, 0x08, 0x81, 0x06,
        0x05, 0x0C, 0x0A, 0x38, 0x02, 0x15, 0x81, 0x25, 0x7F, 0x95, 0x01, 0x75, 0x08, 0x81, 0x06,
        0xC0, 0xC0,
        // Keyboard, report 2
        0x05, 0x01, 0x09, 0x06, 0xA1, 0x01, 0x85, KeyboardReportId,
        0x05, 0x07, 0x19, 0xE0, 0x29, 0xE7, 0x15, 0x00, 0x25, 0x01, 0x95, 0x08, 0x75, 0x01, 0x81, 0x02,
        0x95, 0x01, 0x75, 0x08, 0x81, 0x01,
        0x05, 0x08, 0x19, 0x01, 0x29, 0x05, 0x95, 0x05, 0x75, 0x01, 0x91, 0x02, 0x95, 0x01, 0x75, 0x03, 0x91, 0x01,
        0x05, 0x07, 0x19, 0x00, 0x2A, 0xFF, 0x00, 0x15, 0x00, 0x26, 0xFF, 0x00, 0x95, 0x06, 0x75, 0x08, 0x81, 0x00,
        0xC0,
        // Consumer control, report 3
        0x05, 0x0C, 0x09, 0x01, 0xA1, 0x01, 0x85, ConsumerReportId,
        0x15, 0x00, 0x26, 0xFF, 0x03, 0x19, 0x00, 0x2A, 0xFF, 0x03, 0x95, 0x01, 0x75, 0x10, 0x81, 0x00,
        0xC0,
    };

    /// <summary>US layout: HID usage for an ASCII character, and whether it needs Shift.</summary>
    public static bool AsciiKey(char c, out byte usage, out bool shift)
    {
        // Usages 0x1E..0x38 in order; '\0' where the key has no ASCII character.
        const string plain = "1234567890\n\0\b\t -=[]\\\0;'`,./";
        const string shifted = "!@#$%^&*()\0\0\0\0\0_+{}|\0:\"~<>?";
        usage = 0;
        shift = false;
        if (c is >= 'a' and <= 'z') { usage = (byte)(0x04 + c - 'a'); return true; }
        if (c is >= 'A' and <= 'Z') { usage = (byte)(0x04 + c - 'A'); shift = true; return true; }
        if (c == ' ') { usage = 0x2C; return true; }
        for (var i = 0; c != '\0' && i < plain.Length; i++)
        {
            if (plain[i] == c || shifted[i] == c)
            {
                usage = (byte)(0x1E + i);
                shift = shifted[i] == c;
                return true;
            }
        }
        return false;
    }
}
