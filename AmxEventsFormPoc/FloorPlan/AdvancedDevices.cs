using System.Collections.Generic;

namespace AmxEventsFormPoc.FloorPlan;

// Advanced SKF device IDs (tblPoint.DeviceID) to device names, all on Apollo loops,
// decoded by Mike from the Advanced configuration software (his "Advanced
// Devices.xlsx", 2026-12-04).  The symbol is the AMX legend symbol a device of that
// type starts with; picking another symbol for one still sets it for its device code.
// Ion and beam detectors are smoke detectors, so they take the optical symbol; the
// legend has none of their own.  NCF device codes aren't covered.
public static class AdvancedDevices
{
    private static readonly Dictionary<int, (string Name, AmxSymbol Symbol)> Skf = new()
    {
        [5] = ("Sounder with input", AmxSymbol.SounderBase),
        [11] = ("XP95 Call Point", AmxSymbol.CallPoint),
        [12] = ("XP95 Ion", AmxSymbol.OpticalDetector),
        [13] = ("XP95 Optical", AmxSymbol.OpticalDetector),
        [14] = ("XP95 Heat", AmxSymbol.HeatDetector),
        [17] = ("Optical smoke (variant)", AmxSymbol.OpticalDetector),
        [20] = ("Sounder", AmxSymbol.SounderBase),
        [21] = ("Sounder (variant)", AmxSymbol.SounderBase),
        [22] = ("Input Unit", AmxSymbol.Interface),
        [24] = ("Input / switch monitor (variant)", AmxSymbol.Interface),
        [26] = ("IO Unit (3-ch: 2 in + 1 out)", AmxSymbol.Interface),
        [27] = ("Output / relay unit", AmxSymbol.Interface),
        [28] = ("Zone Monitor", AmxSymbol.Interface),
        [36] = ("Beam detector", AmxSymbol.OpticalDetector),
        [37] = ("Call Point", AmxSymbol.CallPoint),
        [38] = ("Ion", AmxSymbol.OpticalDetector),
        [39] = ("Opto", AmxSymbol.OpticalDetector),
        [40] = ("Heat", AmxSymbol.HeatDetector),
        [41] = ("Multi", AmxSymbol.MultiDetector),
        [43] = ("Sounder", AmxSymbol.SounderBase),
        [44] = ("Multi-channel I/O (6-ch)", AmxSymbol.Interface),
        [63] = ("Beacon", AmxSymbol.SounderBase),
        [65] = ("Single-channel I/O (1 in + 1 out)", AmxSymbol.Interface),
        [97] = ("Multi/CO (2-ch: multi + heat)", AmxSymbol.MultiDetector),
        [100] = ("Sounder/Beacon", AmxSymbol.SounderBase),
        [101] = ("XPander radio Heat", AmxSymbol.HeatDetector),
        [102] = ("XPander radio Optical", AmxSymbol.OpticalDetector),
        [106] = ("XPander radio Call Point", AmxSymbol.CallPoint),
        [108] = ("XPander radio Sounder/Beacon", AmxSymbol.SounderBase),
        [109] = ("Output Unit (1 in + 1 relay)", AmxSymbol.Interface),
        [130] = ("XPander radio I/O", AmxSymbol.Interface),
    };

    public static string Name(PanelDevice d) =>
        d.Format == "SKF" && Skf.TryGetValue(d.DeviceId, out var t) ? t.Name : "";

    public static AmxSymbol? Symbol(PanelDevice d) =>
        d.Format == "SKF" && Skf.TryGetValue(d.DeviceId, out var t) ? t.Symbol : null;
}
