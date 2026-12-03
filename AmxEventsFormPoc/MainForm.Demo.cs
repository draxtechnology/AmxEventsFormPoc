using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using AmxEventsFormPoc.FloorPlan;
using AmxEventsFormPoc.Models;

namespace AmxEventsFormPoc;

// Demo mode: the desk on its own, for showing it with no panel, service or broker.
//   Demo > Demo mode                  made-up events on the plan's devices every few
//                                     seconds: faults and disablements that come and
//                                     go, the odd pre-alarm, now and then a fire,
//                                     cleared by a reset.
//   Demo > Fire at a random device    a fire on cue, somewhere on the plans.
//   Demo > Test box...                any event on any device.
//   Demo > Clear all ...              clears every made-up event with a reset.
// All of it works only in demo mode, so a live desk can't raise a made-up event.
// Every made-up event shows panel "Test", and the title bar says DEMO MODE.
// Switching demo mode on needs an Engineer (it's a setting that sticks, and travels
// with Plan > Export site); "--demo" on the command line turns it on for that run.
public partial class MainForm
{
    private const string DemoSetting = "DemoMode";
    private bool _demoMode;
    private string _baseTitle = "";
    private readonly ToolStripMenuItem _demoMenu = new("Demo");
    private readonly ToolStripMenuItem _demoModeItem = new("Demo mode: made-up events");
    private readonly List<ToolStripItem> _demoOnlyItems = new();
    private TestBoxForm? _testBox;
    private readonly System.Windows.Forms.Timer _demoTimer = new();
    private readonly Random _rng = new();
    // Each demo event still showing, by point and kind, and when it clears.
    private readonly Dictionary<string, (DraxEventRow Row, DateTime ClearAt)> _demoActive = new();
    private DateTime _lastDemoFire = DateTime.MinValue;

    private void BuildDemo()
    {
        _baseTitle = Text;
        _demoMenu.DropDownItems.Add(_demoModeItem);
        _demoMenu.DropDownItems.Add(new ToolStripSeparator());
        _demoOnlyItems.Add(_demoMenu.DropDownItems.Add("Fire at a random device", null, (_, _) => RandomFire()));
        _demoOnlyItems.Add(_demoMenu.DropDownItems.Add("Test box...", null, (_, _) => ShowTestBox()));
        _demoOnlyItems.Add(_demoMenu.DropDownItems.Add("Clear all (reset)", null, (_, _) => ClearDemoEvents()));
        _demoModeItem.Click += (_, _) =>
        {
            if (!_demoMode && !_planPage.Access.CanEdit)
            {
                MessageBox.Show(this, "Log on as an Engineer to switch demo mode on: Plan page, Log on.", "Demo mode",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            SetDemoMode(!_demoMode, save: true);
        };
        menuStrip1.Items.Insert(menuStrip1.Items.IndexOf(helpToolStripMenuItem), _demoMenu);
        _demoTimer.Tick += (_, _) => DemoTick();

        bool saved = false;
        try { saved = _planRepo.GetSetting(DemoSetting) == "1"; } catch (Exception ex) { Program.LogError(ex, "reading demo mode"); }
        SetDemoMode(Program.DemoArg || saved, save: false);
    }

    private void SetDemoMode(bool on, bool save)
    {
        _demoMode = on;
        _demoModeItem.Checked = on;
        _planPage.DemoMode = on;
        foreach (var item in _demoOnlyItems) item.Enabled = on;
        Text = on ? _baseTitle + "  -  DEMO MODE (made-up events, no panel connected)" : _baseTitle;
        if (save)
        {
            try { _planRepo.SetSetting(DemoSetting, on ? "1" : "0"); } catch (Exception ex) { Program.LogError(ex, "saving demo mode"); }
        }
        if (on)
        {
            _demoTimer.Interval = 3000;   // the first event soon after switching on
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

    // Demo > Fire at a random device: a fire somewhere on the plans, now.  It stays
    // until Clear all (a reset), as a real fire does.
    private void RandomFire()
    {
        if (!_demoMode) return;
        var points = _planPage.PlacedPoints();
        if (points.Count == 0)
        {
            MessageBox.Show(this, "There are no devices on a plan yet.  Import an AMX backup (Plan > Import AMX backup), or place some devices.",
                "Fire at a random device", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var p = points[_rng.Next(points.Count)];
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

    // One step of the demo: anything due to clear clears, then maybe something new.
    private void DemoTick()
    {
        _demoTimer.Interval = _rng.Next(6000, 15000);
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

        if (_demoActive.Count >= 6) return;
        var points = _planPage.PlacedPoints();
        if (points.Count == 0) return;
        var free = points.Where(p => !_demoActive.Keys.Any(k => k.StartsWith(p.Key + "|"))).ToList();
        if (free.Count == 0) return;

        // Mostly faults and disablements, sometimes a pre-alarm, and a fire at most
        // every two minutes and only when none is showing.
        int roll = _rng.Next(100);
        bool fireShowing = _demoActive.Values.Any(a => a.Row.InputType == DemoFire.InputType);
        var kind = roll < 45 ? DemoFault : roll < 70 ? DemoDisable : roll < 88 ? DemoPreAlarm : DemoFire;
        if (kind == DemoFire && (fireShowing || now - _lastDemoFire < TimeSpan.FromMinutes(2))) kind = DemoFault;
        if (kind == DemoFire) _lastDemoFire = now;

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
