using System.ComponentModel;

namespace Inspection.Wpf.Equipment;

internal enum QualityCode : ushort
{
    [Description("OK")] Good = 1,
    [Description("NG")] Bad = 2,
    [Description("Без проверки")] Unchecked = 3
}

// Single FC06: protocol marker, low 13 bits of the K7 pulse count, two result bits.
// The PLC matches these bits against its 16 live slots. Never retry a write.
internal readonly record struct PhotoQuality(long Photo, QualityCode Code)
{
    // Local transfer policy only. These flags never enter the Modbus word.
    public bool FirstAfterGap { get; init; }
    public bool WaitForReset { get; init; }

    public ushort Encode()
    {
        if (Photo <= 0 || !Enum.IsDefined(Code))
            throw new ArgumentOutOfRangeException(nameof(PhotoQuality));
        return (ushort)(0x8000 | ((Photo & 0x1fff) << 2) | (ushort)Code);
    }
}
