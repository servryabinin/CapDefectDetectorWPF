using System.ComponentModel;

namespace Inspection.Wpf.Equipment;

internal enum QualityCode : ushort
{
    [Description("OK")] Good = 1,
    [Description("NG")] Bad = 2,
    [Description("Без проверки")] Unchecked = 3
}

// FC06, register 16465. Ordinary results keep the 13-bit ID. A gap uses
// the previously invalid lower half of the word. The PLC expands the short
// ID only within its current 16-slot window. Neither format is retried.
internal readonly record struct PhotoQuality(long Photo, QualityCode Code, int MissedBefore = 0)
{
    public bool WaitForReset { get; init; }

    public bool FitsActiveWindow(long pulses, long frames)
    {
        long first = Photo - MissedBefore;
        return pulses >= Photo && frames >= Photo && Math.Max(pulses, frames) - first < 16;
    }

    public ushort Encode()
    {
        if (Photo <= 0 || !Enum.IsDefined(Code))
            throw new ArgumentOutOfRangeException(nameof(PhotoQuality));
        if (MissedBefore is < 0 or > 15 || MissedBefore >= Photo)
            throw new ArgumentOutOfRangeException(nameof(MissedBefore));

        return MissedBefore == 0
            ? (ushort)(0x8000 | ((Photo & 0x1fff) << 2) | (ushort)Code)
            : (ushort)((MissedBefore << 11) | (((int)(Photo & 0x1ff)) << 2) | (ushort)Code);
    }
}
