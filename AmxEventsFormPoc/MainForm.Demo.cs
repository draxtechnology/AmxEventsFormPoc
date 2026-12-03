using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using AmxEventsFormPoc.FloorPlan;
using AmxEventsFormPoc.Models;

namespace AmxEventsFormPoc;

// Demo mode: the desk on its own, for showing it with no panel, service or broker.
// On the File menu, open to anyone (no log on):
//   Demo mode                  a tick, on or off: quiet made-up events on the plan's
//                              devices every 10 to 25 seconds, faults and
//                              disablements that come and go and the odd pre-alarm.
//                              They show but don't sound.  Fires are on cue only.
// While it's on, the toolbar also has Fire on another floor, Reset and Stop demo,
// next to Silence.
//   Demo options >             shown only while demo mode is on:
//     Fire on another floor    a fire on cue, on a device inside its plan and on a
//                              different floor, so the view switches to it.
//     Test box...              any event on any device.
//     Clear all (reset)        clears every made-up event with a reset.  Every made-up event shows panel "Test",
// and the title bar says DEMO MODE.  Demo mode is a setting that sticks until it is
// switched off, and travels with Plan > Export site.
public partial class MainForm
{
    private const string DemoSetting = "DemoMode";
    private bool _demoMode;
    private string _baseTitle = "";
    // File > Demo mode: a tick, on or off.  File > Demo options appears while it's on.
    private readonly ToolStripMenuItem _demoModeItem = new("&Demo mode");
    private readonly ToolStripMenuItem _demoOptions = new("Demo &options");

    // On the toolbar while demo mode is on: the three things a demo needs, big and
    // obvious, next to Silence.
    private FlowLayoutPanel? _demoStrip;
    private readonly Button btDemoFire = DemoButton("Fire on another floor", System.Drawing.Color.Firebrick);
    private readonly Button btDemoReset = DemoButton("Reset", System.Drawing.Color.FromArgb(60, 60, 60));
    private readonly Button btDemoStop = DemoButton("Stop demo", System.Drawing.Color.FromArgb(0, 102, 153));

    private static Button DemoButton(string text, System.Drawing.Color back) => new()
    {
        Text = text, AutoSize = true, Visible = false, BackColor = back, ForeColor = System.Drawing.Color.White,
        FlatStyle = FlatStyle.Flat, Font = new System.Drawing.Font("Segoe UI", 9f, System.Drawing.FontStyle.Bold),
        Margin = new Padding(12, 2, 0, 2),
    };
    private TestBoxForm? _testBox;
    private readonly System.Windows.Forms.Timer _demoTimer = new();
    private readonly Random _rng = new();
    // Each demo event still showing, by point and kind, and when it clears.
    private readonly Dictionary<string, (DraxEventRow Row, DateTime ClearAt)> _demoActive = new();
    private DateTime _lastDemoFire = DateTime.MinValue;

    private void BuildDemo()
    {
        _baseTitle = Text;
        // File: Log off | Demo mode, Demo options > | Exit.
        _demoOptions.DropDownItems.Add("&Fire on another floor", null, async (_, _) => await RandomFireAsync());
        _demoOptions.DropDownItems.Add("&Test box...", null, (_, _) => ShowTestBox());
        _demoOptions.DropDownItems.Add("&Clear all (reset)", null, (_, _) => ClearDemoEvents());
        var file = mainMenuToolStripMenuItem.DropDownItems;
        int at = file.IndexOf(_exitSeparator);
        file.Insert(at, new ToolStripSeparator());
        file.Insert(at + 1, _demoModeItem);
        file.Insert(at + 2, _demoOptions);
        _demoModeItem.Click += (_, _) => SetDemoMode(!_demoMode, save: true);

        // After Silence and the filter box: Fire, Reset, Stop demo, in that order.
        // Their own strip, so they keep this order: Fire, Reset, Stop demo.
        var strip = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0), Padding = new Padding(0) };
        foreach (var b in new[] { btDemoFire, btDemoReset, btDemoStop }) { b.FlatAppearance.BorderSize = 0; b.Visible = true; strip.Controls.Add(b); }
        _demoStrip = strip;
        _demoStrip.Visible = false;
        pnlToolbar.Controls.Add(strip);
        btDemoFire.Click += async (_, _) => await RandomFireAsync();
        btDemoReset.Click += (_, _) => ClearDemoEvents();
        btDemoStop.Click += (_, _) => SetDemoMode(false, save: true);

        // The background events show but don't sound; fires (on cue) and the test
        // box's events sound as normal.
        _sounds.Quiet = r => _demoMode && r.Panel == FloorPlanPage.TestPanel && r.Text2.StartsWith("Demo ", StringComparison.Ordinal)
                             && r.InputType != DemoFire.InputType;
        _demoTimer.Tick += (_, _) => DemoTick();

        bool saved = false;
        try { saved = _planRepo.GetSetting(DemoSetting) == "1"; } catch (Exception ex) { Program.LogError(ex, "reading demo mode"); }
        SetDemoMode(saved, save: false);
    }

    private void SetDemoMode(bool on, bool save)
    {
        _demoMode = on;
        _demoModeItem.Checked = on;
        _planPage.DemoMode = on;
        _demoOptions.Visible = on;
        if (_demoStrip != null) _demoStrip.Visible = on;
        Text = on ? _baseTitle + "  -  DEMO MODE (made-up events, no panel connected)" : _baseTitle;
        if (save)
        {
            try { _planRepo.SetSetting(DemoSetting, on ? "1" : "0"); } catch (Exception ex) { Program.LogError(ex, "saving demo mode"); }
        }
        if (on)
        {
            _demoTimer.Interval = 4000;   // the first event soon after switching on
            _demoTimer.Start();
        }
        else
        {
            _demoTimer.Stop();
            if (_testBox is { IsDisposed: false }) _testBox.Close();
            ClearDemoEvents();
            StartMqtt();   // back to listening for the real panels
        }
    }

    private void ShowTestBox()
    {
        if (!_demoMode) return;
        if (_testBox == null || _testBox.IsDisposed)
        {
            _testBox = new TestBoxForm(_planPage.PlacedPoints, _planPage.SelectedPoint, OnMqttEventReceived, ClearDemoEvents);
            _testBox.Show(this);
        }
        else _testBox.Activate();
    }

    private void ClearDemoEvents()
    {
        _demoActive.Clear();
        ResetTestAlarms();
    }

    // File > Demo options > Fire on another floor: a fire, now, on a device inside its
    // plan and on a different floor from the one showing, so the view switches floor
    // to it.  It stays until Clear all (a reset), as a real fire does.
    private async Task RandomFireAsync()
    {
        if (!_demoMode) return;
        var p = await _planPage.PickDemoFirePointAsync(_rng);
        if (p == null)
        {
            MessageBox.Show(this, "There are no devices on a plan yet.  Import an AMX backup (Plan > Import AMX backup), or place some devices.",
                "Fire on another floor", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!_demoMode) return;
        var fire = DemoRow(p, DemoFire, DateTime.Now);
        _demoActive[p.Key + "|" + DemoFire.InputType] = (fire, DateTime.MaxValue);
        _lastDemoFire = DateTime.Now;
        OnMqttEventReceived(fire);
    }

    private static DraxEventRow DemoRow(TestPoint p, DemoKind kind, DateTime now) => new()
    {
        ReceivedLocal = now,
        Panel = FloorPlanPage.TestPanel,
        Type = kind.Type,
        TypeId = kind.TypeId,
        On = true,
        Node = p.Node, Loop = p.Loop, Input = p.Input,
        InputType = kind.InputType,
        Text = p.Text,
        Text2 = "Demo " + kind.Name.ToLowerInvariant(),
    };

    private sealed record DemoKind(string Name, int InputType, string Type, int TypeId, int MinSeconds, int MaxSeconds);

    private static readonly DemoKind DemoFault = new("Fault", 8, "AlarmToAmx", 1, 40, 120);
    private static readonly DemoKind DemoDisable = new("Disablement", 4, "IsolationToAmx", 2, 60, 180);
    private static readonly DemoKind DemoPreAlarm = new("Pre-alarm", 2, "AlarmToAmx", 1, 15, 30);
    private static readonly DemoKind DemoFire = new("Fire", 0, "AlarmToAmx", 1, 45, 75);

    // One step of the demo: anything due to clear clears, then maybe something new,
    // on a device inside its plan.
    private void DemoTick()
    {
        try { DemoStep(); }
        catch (Exception ex) { Program.LogError(ex, "demo step"); }
    }

    private void DemoStep()
    {
        _demoTimer.Interval = _rng.Next(10000, 25000);
        var now = DateTime.Now;

        foreach (var (key, (row, clearAt)) in _demoActive.Where(a => a.Value.ClearAt <= now).ToList())
        {
            _demoActive.Remove(key);
            if (row.InputType == DemoFire.InputType)
            {
                // A fire doesn't clear by itself: the panel is reset, which clears the lot.
                ClearDemoEvents();
                return;
            }
            OnMqttEventReceived(Copy(row, on: false));
        }

        if (_demoActive.Count >= 5) return;

        // The background is quiet: faults and disablements, sometimes a pre-alarm, and
        // no fires.  A fire is the presenter's, on cue (Fire on another floor).
        int roll = _rng.Next(100);
        var kind = roll < 50 ? DemoFault : roll < 80 ? DemoDisable : DemoPreAlarm;
        var free = _planPage.PlacedPointsInsidePlans()
            .Where(x => !_demoActive.Keys.Any(k => k.StartsWith(x.Key + "|"))).ToList();
        if (free.Count == 0) return;
        var p = free[_rng.Next(free.Count)];
        var demo = DemoRow(p, kind, now);
        _demoActive[p.Key + "|" + kind.InputType] = (demo, now.AddSeconds(_rng.Next(kind.MinSeconds, kind.MaxSeconds + 1)));
        OnMqttEventReceived(demo);
    }

    private static DraxEventRow Copy(DraxEventRow e, bool on) => new()
    {
        ReceivedLocal = DateTime.Now, Panel = e.Panel, Type = e.Type, TypeId = e.TypeId, On = on,
        Node = e.Node, Loop = e.Loop, Input = e.Input, InputType = e.InputType, Text = e.Text, Text2 = e.Text2,
    };
}
