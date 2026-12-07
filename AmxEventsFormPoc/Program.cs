using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AmxEventsFormPoc;

internal static class Program
{
    // Where crashes are written: %LOCALAPPDATA%\AmxEventsFormPoc\crash.log.
    public static readonly string CrashLog = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AmxEventsFormPoc", "crash.log");

    [STAThread]
    private static void Main(string[] args)
    {
        // Started by an import's restart: wait for the old copy to close completely,
        // so the database it had open can be swapped.
        if (args.Length == 2 && args[0] == "--after" && int.TryParse(args[1], out var oldPid))
        {
            try { using var old = Process.GetProcessById(oldPid); old.WaitForExit(15000); }
            catch (ArgumentException) { }   // already gone
        }

        // One copy per PC user: a second would sound a second siren, write every event
        // twice and push the first off the MQTT broker (both use the same client ID).
        // Starting it again brings the running one to the front instead.
        var single = new Mutex(true, @"Local\AmxEventsFormPoc", out bool first);
        if (!first)
        {
            single.Dispose();
            BringRunningCopyToFront();
            return;
        }
        try { Run(); }
        finally { single.ReleaseMutex(); single.Dispose(); }

        // Plan > Import site: the new copy starts once this one has let go of the
        // database and the one-copy lock, and swaps the site in as it opens.
        if (RestartRequested)
        {
            try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--after {Environment.ProcessId}") { UseShellExecute = true }); }
            catch (Exception ex) { Log(ex, "restarting after an import"); }
        }
    }

    public static bool RestartRequested { get; set; }

    private static void Run()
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
        Theme.Apply();
        Application.Run(new MainForm());
    }

    private static bool _reporting;

    private static void Report(Exception? ex, bool fatal)
    {
        Log(ex, fatal ? "fatal" : "UI");
        // One box at a time: a fault that repeats on every event only logs while a box
        // is already up, rather than stacking them.
        if (fatal || _reporting) return;
        _reporting = true;
        try
        {
            // An owner even when no window is active (the app is TopMost): an unowned
            // box can sit behind it and look like a lock-up.
            var owner = Form.ActiveForm ?? Application.OpenForms.Cast<Form>().LastOrDefault(f => f.Visible);
            MessageBox.Show(owner, $"Something went wrong, but events are still being shown.\n\n{ex?.Message}\n\nDetails are in {CrashLog}",
                "AMX events", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch { }
        finally { _reporting = false; }
    }

    // For errors that are handled where they happen but still worth a record.
    public static void LogError(Exception ex, string what) => Log(ex, what);

    private static void BringRunningCopyToFront()
    {
        try
        {
            var me = Process.GetCurrentProcess();
            foreach (var p in Process.GetProcessesByName(me.ProcessName))
            {
                if (p.Id == me.Id || p.MainWindowHandle == IntPtr.Zero) continue;
                ShowWindow(p.MainWindowHandle, 9 /* SW_RESTORE */);
                SetForegroundWindow(p.MainWindowHandle);
                return;
            }
        }
        catch { }
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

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
