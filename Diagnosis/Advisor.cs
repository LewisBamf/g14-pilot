namespace G14Pilot.Diagnosis;

public sealed record Suggestion(string Severity, string Title, string Detail);

/// <summary>
/// Turns a session's numbers into concrete things to try. Pure rules, no hardware access.
/// The wattage steps are starting points to test and compare, not predictions.
/// </summary>
public static class Advisor
{
    public static List<Suggestion> From(SessionStats s)
    {
        var list = new List<Suggestion>();
        if (s.Seconds < 60) return list; // too short to say anything useful

        // CPU is the heat source: it sits at its limit most of the session.
        if (s.CpuHotFrac >= 0.6)
        {
            int cut = s.AvgCpuC >= 94 || s.CpuHotFrac >= 0.9 ? 15 : s.AvgCpuC >= 91 ? 10 : 5;
            list.Add(new Suggestion("warning", $"Lower the CPU power limit by about {cut} W",
                $"The CPU was at or near its thermal limit for {s.CpuHotFrac * 100:F0}% of this session (avg {s.AvgCpuC:F0}\u00B0C). " +
                (s.FanCeilingFrac > 0.3 || s.FanMax >= 6500 ? "The fans are already at their maximum, so reducing heat is the only lever left. " : "") +
                $"As a first test, set SPL and sPPT {cut} W lower than they are now (for example 70 W to {70 - cut} W) in G-Helper > Fans + Power, " +
                "make sure \"Apply Power Limits\" is ticked, play a normal session and add a note to it so you can compare."));
        }
        else if (s.CpuHotFrac >= 0.3)
        {
            list.Add(new Suggestion("info", "CPU runs hot some of the time",
                $"The CPU was at its limit for {s.CpuHotFrac * 100:F0}% of the session. A small power-limit cut (about 5 W) or an in-game FPS cap would likely remove those peaks."));
        }

        // GPU slowdown: platform-driven vs genuinely hot GPU.
        if (s.GpuThermalFrac >= 0.15)
        {
            if (s.GpuPlatformThermalFrac >= 0.5 * s.GpuThermalFrac)
                list.Add(new Suggestion("warning", "The GPU slowdown is coming from shared heat, not the GPU",
                    $"NVIDIA flagged thermal slowdown for {s.GpuThermalFrac * 100:F0}% of the session, but the GPU only reached {s.GpuTempWhileFlagged}\u00B0C while flagged. " +
                    "The GPU shares its cooling with the CPU, so fixing the CPU heat (above) is the way to get the GPU clocks back. " +
                    "If it still happens with a cool CPU, a firmware GPU temperature target may be set low (it shows in Hardware settings if your model exposes it)."));
            else
                list.Add(new Suggestion("warning", "The GPU is cooling-limited",
                    $"The GPU hit thermal slowdown for {s.GpuThermalFrac * 100:F0}% of the session (up to {s.GpuTempWhileFlagged}\u00B0C). " +
                    "Try lowering G-Helper's GPU boost / power, or an FPS cap, and compare."));
        }

        if (s.StartedHot)
            list.Add(new Suggestion("info", "The session started already hot",
                "The CPU was at its limit in the first 10 seconds, so this session never had a cool start. Let the laptop idle for a few minutes (and close background apps) before comparing sessions."));

        if (s.FanCeilingFrac > 0.3)
            list.Add(new Suggestion("info", "The fans can't do any more",
                $"They were at their ceiling with a chip still hot for {s.FanCeilingFrac * 100:F0}% of the session. Check the vents and intake for dust and keep the laptop raised; otherwise only less heat helps."));

        if ((s.CpuHotFrac >= 0.3 || s.GpuThermalFrac >= 0.15) && s.GpuBusyFrac >= 0.4)
            list.Add(new Suggestion("info", "Try an in-game FPS cap",
                "With the GPU this busy, an uncapped frame rate keeps both chips working flat out. Capping at about 200-237 FPS usually cuts heat noticeably and gives steadier frame times than bouncing off the limit."));

        if (list.Count == 0)
            list.Add(new Suggestion("ok", "Nothing needs changing", "Temperatures and clocks stayed healthy for this session."));
        return list;
    }
}
