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
// Alarm, pre-alarm, fault and disabled colours are the same in both, as in AMX, and
// the floor plans stay white: they're drawings, so only the area round them darkens.
public static class Theme
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AmxEventsFormPoc", "theme.txt");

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
}
