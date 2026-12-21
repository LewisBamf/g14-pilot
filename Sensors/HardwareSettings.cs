namespace G14Pilot.Sensors;

/// <summary>One firmware setting as reported by the ASUS driver. Raw is -1 when the model doesn't support it.</summary>
public readonly record struct SettingValue(string Name, string Id, int Raw, bool Supported);

/// <summary>Firmware settings worth knowing about. All of them are READ (DSTS); nothing here can write.</summary>
public static class HardwareSettings
{
    public static readonly (string Name, uint Id)[] All =
    {
        ("Performance mode (0 balanced, 1 turbo, 2 silent)", 0x00120075),
        ("CPU sustained power limit, SPL (W)", 0x001200A3),
        ("CPU slow boost limit, sPPT (W)", 0x001200A0),
        ("CPU fast boost limit, fPPT (W)", 0x001200C1),
        ("CPU power limit on all-AMD models (W)", 0x001200B0),
        ("CPU temperature limit (C)", 0x0012009E),
        ("GPU dynamic boost (W)", 0x001200C0),
        ("GPU temperature target (C)", 0x001200C2),
        ("GPU extra power (W)", 0x00120098),
        ("GPU base power (W)", 0x00120099),
    };
}
