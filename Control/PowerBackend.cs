namespace G14Pilot.Control;

/// <summary>Picks how to reach the CPU limits: the ASUS firmware if it reports them, otherwise the Ryzen SMU (like G-Helper does).</summary>
public static class PowerBackend
{
    public static IPowerHardware Choose(string dataDir, bool fake)
    {
        if (fake) return new SimulatedPower(dataDir);

        // While Valorant/Vanguard is running, don't touch any driver at all: decide later.
        if (KernelGuard.ActiveReason() is not null) return new RyzenSmuPower(probeNow: false);

        var acpi = new AsusAcpiControl();
        if (acpi.Connected)
        {
            var r = acpi.Read();
            if (Safety.PlausibleW(r.SplW) && Safety.PlausibleW(r.SlowW)) return acpi;
        }
        acpi.Dispose();
        return new RyzenSmuPower();
    }
}
