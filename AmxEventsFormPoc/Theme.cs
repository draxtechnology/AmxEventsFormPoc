using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using SkiaSharp;

namespace AmxEventsFormPoc;

public enum ThemeChoice { Light, Dark, FollowWindows }

// Light or dark, chosen per PC (View > Theme) and kept in
// %LOCALAPPDATA%\AmxEventsFormPoc\theme.txt, read before the first window opens.
// The standard controls follow Windows Forms' own dark mode (.NET 10
// Application.SetColorMode); the colours the app sets by hand come from here.
// Alarm, pre-alarm, fault and disabled colours are the same in both, as in AMX.  The
// floor plans stay white unless View > Theme > Dark plans is ticked (darkplans.txt,
// also per PC): then a DWG is drawn in light ink on a dark page, and a PDF or picture
// has its brightness flipped with its colours kept.
public static class Theme
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AmxEventsFormPoc", "theme.txt");
    private static readonly string DarkPlansPath = Path.Combine(Path.GetDirectoryName(FilePath)!, "darkplans.txt");

    public static ThemeChoice Choice { get; private set; } = ThemeChoice.Light;
    public static bool Dark { get; private set; }

    // Called once at start-up, before any window is created.
    public static void Apply()
    {
        try
        {
            if (File.Exists(FilePath) && Enum.TryParse<ThemeChoice>(File.ReadAllText(FilePath).Trim(), out var c)) Choice = c;
        }
        catch { }   // unreadable: light, as before there was a choice
        try { DarkPlansChosen = File.Exists(DarkPlansPath) && File.ReadAllText(DarkPlansPath).Trim() == "1"; }
        catch { }   // unreadable: white plans, as before there was a choice
#pragma warning disable WFO5001 // dark mode is marked experimental in Windows Forms
        Application.SetColorMode(Choice switch
        {
            ThemeChoice.Dark => SystemColorMode.Dark,
            ThemeChoice.FollowWindows => SystemColorMode.System,
            _ => SystemColorMode.Classic,
        });
        Dark = Application.IsDarkModeEnabled;
#pragma warning restore WFO5001
    }

    // Saved for the next start: the colour mode can only be set before windows open.
    public static void Save(ThemeChoice choice)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, choice.ToString());
    }

    // Dark plans: off by default, so a site whose plans don't suit it stays on white
    // while the rest of the app is dark.  Only takes effect in the dark theme.
    public static bool DarkPlansChosen { get; private set; }
    public static bool PlansDark => Dark && DarkPlansChosen;

    public static void SaveDarkPlans(bool on)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DarkPlansPath)!);
        File.WriteAllText(DarkPlansPath, on ? "1" : "0");
        DarkPlansChosen = on;
    }

    private static Color Pick(Color light, Color dark) => Dark ? dark : light;

    public static Color Text => Pick(Color.Black, Color.FromArgb(232, 232, 232));
    public static Color Muted => Pick(Color.DimGray, Color.FromArgb(165, 165, 165));
    public static Color ErrorText => Pick(Color.Firebrick, Color.FromArgb(255, 125, 115));
    public static Color SidePanel => Pick(Color.FromArgb(248, 248, 246), Color.FromArgb(40, 40, 40));
    public static Color Footer => Pick(Color.FromArgb(240, 240, 250), Color.FromArgb(36, 36, 40));
    public static Color Excluded => Pick(Color.Gainsboro, Color.FromArgb(58, 58, 58));
    public static Color Invalid => Pick(Color.MistyRose, Color.FromArgb(95, 40, 40));
    public static Color ButtonHover => Pick(Color.FromArgb(210, 209, 198), Color.FromArgb(70, 70, 70));
    public static Color ButtonDown => Pick(Color.FromArgb(190, 189, 178), Color.FromArgb(90, 90, 90));
    public static Color NormalState => Pick(Color.FromArgb(225, 240, 225), Color.FromArgb(40, 70, 45));

    // Event list text by family: the same meaning in both, lighter on a dark grid.
    public static Color EventText(string family) => family switch
    {
        "alarm" => Pick(Color.Firebrick, Color.FromArgb(255, 110, 100)),
        "fault" => Pick(Color.DarkOrange, Color.FromArgb(255, 170, 60)),
        "isolation" => Pick(Color.DarkGoldenrod, Color.FromArgb(230, 195, 80)),
        "control" => Pick(Color.SteelBlue, Color.FromArgb(120, 175, 230)),
        _ => SystemColors.ControlText,
    };

    // The grid doesn't follow Windows Forms' dark mode by itself (header row stays
    // white, the empty area mid-grey), so in dark mode its colours are set here.
    public static void StyleGrid(DataGridView g)
    {
        if (!Dark) return;
        var back = Color.FromArgb(32, 32, 32);
        var header = Color.FromArgb(45, 45, 48);
        g.EnableHeadersVisualStyles = false;
        g.BackgroundColor = back;
        g.GridColor = Color.FromArgb(60, 60, 60);
        g.DefaultCellStyle.BackColor = back;
        g.DefaultCellStyle.ForeColor = Text;
        g.DefaultCellStyle.SelectionBackColor = Color.FromArgb(0, 84, 153);
        g.DefaultCellStyle.SelectionForeColor = Color.White;
        g.ColumnHeadersDefaultCellStyle.BackColor = header;
        g.ColumnHeadersDefaultCellStyle.ForeColor = Text;
        g.ColumnHeadersDefaultCellStyle.SelectionBackColor = header;
        g.RowHeadersDefaultCellStyle.BackColor = header;
        g.RowHeadersDefaultCellStyle.ForeColor = Text;
        g.RowHeadersDefaultCellStyle.SelectionBackColor = Color.FromArgb(0, 84, 153);
    }

    // Round the floor plan, and the canvas's own captions.
    public static SKColor PlanSurround => Dark ? new SKColor(30, 30, 30) : SKColors.White;
    public static SKColor PlanCaption => Dark ? new SKColor(200, 200, 200) : new SKColor(90, 90, 90);

    // The page the plan is drawn on, and a DWG's line and text colour.
    public static SKColor PlanPaper => PlansDark ? new SKColor(18, 18, 18) : SKColors.White;
    public static SKColor PlanInk => PlansDark ? new SKColor(205, 205, 205) : new SKColor(70, 70, 70);

    // A PDF or picture in dark plans: flip each colour's brightness and keep its hue,
    // c' = c + (1 - 2Y) with Y its luminance, so white paper goes black, black lines go
    // white and a red symbol stays red (lighter) rather than turning cyan.  Then
    // squeezed into PlanPaper..PlanInk so the page matches a DWG's and isn't glaring.
    public static SKColorFilter CreatePlanFlip()
    {
        const float lr = 0.2126f, lg = 0.7152f, lb = 0.0722f;
        const float lo = 18 / 255f, hi = 225 / 255f, k = hi - lo;
        float[] m =
        {
            k * (1 - 2 * lr), k * -2 * lg,      k * -2 * lb,      0, k + lo,
            k * -2 * lr,      k * (1 - 2 * lg), k * -2 * lb,      0, k + lo,
            k * -2 * lr,      k * -2 * lg,      k * (1 - 2 * lb), 0, k + lo,
            0,                0,                0,                1, 0,
        };
        return SKColorFilter.CreateColorMatrix(m);
    }
}
