using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AmxEventsFormPoc;

internal static class Program
{
    // Where crashes are written: %LOCALAPPDATA%\AmxEventsFormPoc\crash.log.
    public static readonly string CrashLog = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AmxEventsFormPoc", "crash.log");

    [STAThread]
    private static void Main()
    {
        // A fault in one screen shouldn't take the whole desk down: errors on the UI
        // thread are logged and shown, and the app carries on.  Anything else is
        // logged before .NET closes the app.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Report(e.Exception, fatal: false);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception, fatal: true);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log(e.Exception, "background task"); e.SetObserved(); };

        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
    }

    private static void Report(Exception? ex, bool fatal)
    {
        Log(ex, fatal ? "fatal" : "UI");
        if (fatal) return;
        try
        {
            MessageBox.Show($"Something went wrong, but events are still being shown.\n\n{ex?.Message}\n\nDetails are in {CrashLog}",
                "AMX events", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch { }
    }

    // Logging must never throw.
    private static void Log(Exception? ex, string kind)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CrashLog)!);
            File.AppendAllText(CrashLog, $"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} ({kind})\r\n{ex}\r\n\r\n");
        }
        catch { }
    }
}
