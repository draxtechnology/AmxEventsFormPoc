using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using AmxEventsFormPoc.Models;
using SkiaSharp;

namespace AmxEventsFormPoc.FloorPlan;

// The floor plan page: device list (from the panel's SKF or NCF file) on the left, the
// plan in the middle, and a slide-out on the right with the selected device's
// details and recent events. Lives inside MainForm like the History page, and can
// be undocked into its own window (UndockRequested) for a second screen.
public sealed class FloorPlanPage : UserControl
{
    public event Action? UndockRequested;
    public event Action? AlarmShown; // the page zoomed to an alarm; the host may want to bring it to the front
    // A test alarm raised from a device's details: the host feeds it in exactly as if
    // it had come from the panel, so the list, sounds and plan all respond.  Lets the
    // desk be shown, or an engineer check a plan, with no panel or service running.
    public event Action<DraxEventRow>? TestEvent;
    // A site has been unpacked for import; the host restarts the app to swap it in.
    public event Action? RestartRequested;

    // Test alarms carry this as their panel, so they are easy to tell apart and to clear.
    public const string TestPanel = "Test";

    private static readonly SKColor Ink = new(70, 70, 70);

    private readonly FloorPlanRepository _repo;
    // Who's logged on: viewing needs nobody, changing the plan needs an Engineer.
    private readonly PlanAccess _access;
    // Every Plan menu item that changes the plan, enabled only for an Engineer.
    private readonly List<ToolStripItem> _editItems = new();
    private ToolStripItem _accountsItem = null!;
    private ToolStripItem _passwordItem = null!;
    private PanelConfig? _config;
    private Dictionary<string, PanelDevice> _devices = new();
    private Dictionary<(int, int, int), PanelDevice> _byAmxPoint = new();
    private Dictionary<string, PlacedDevice> _placed = new();
    private Dictionary<string, AmxSymbol> _symbolMap = new();
    // Each device's shown state: the worst of its active events (below).
    private readonly Dictionary<string, DeviceState> _states = new();
    // Each device's active events, by event (type and input type): a device can be in
    // fire and fault at once, and a fault clearing must leave the fire showing.
    private readonly Dictionary<string, Dictionary<string, DeviceState>> _activeByDevice = new();
    private readonly Dictionary<string, List<DraxEventRow>> _recent = new();
    private List<PlanFloor> _floors = new();
    private PlanFloor? _floor;
    private IPlanSource? _plan;
    // Keyed on file and page: a PDF's pages are separate plans.
    private readonly Dictionary<string, IPlanSource> _planCache = new(StringComparer.OrdinalIgnoreCase);
    // Most recently used first.  A PDF page held in memory is tens of MB, so only the
    // last few are kept (the one on screen is never dropped).
    private readonly List<string> _planCacheOrder = new();
    private const int PlanCacheSize = 2;
    // Plans whose picture is being recorded right now (never disposed mid-record).
    private readonly List<IPlanSource> _recording = new();
    private int _nodeOffset;
    private List<PanelDevice> _listRows = new();
    private string? _slideKey;

    // A batch of events (MainForm gathers them for up to 100 ms): each is applied in
    // turn, then the plan and alarm bar are redrawn once.
    private bool _deferRefresh, _refreshPending;
    public void OnEvents(IReadOnlyList<DraxEventRow> rows)
    {
        _deferRefresh = true;
        try { foreach (var row in rows) OnEvent(row); }
        finally { _deferRefresh = false; }
        if (_refreshPending) { _refreshPending = false; RefreshCanvasItems(); UpdateAlarmBar(); }
    }

    // Several fires at once: the view stays on the first, and the alarm bar steps
    // through the rest.  Devices in fire or pre-alarm, in the order they went in.
    private readonly List<string> _alarmOrder = new();
    private string? _alarmShownKey;   // the alarm the bar (and the view) is on
    private readonly Panel _alarmBar = new() { Dock = DockStyle.Top, Height = 36, BackColor = Color.Firebrick, Visible = false, Padding = new Padding(8, 4, 6, 4) };
    private readonly Label _alarmText = new() { Dock = DockStyle.Fill, ForeColor = Color.White, Font = new Font("Segoe UI", 10.5f, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly Label _alarmCount = new() { Dock = DockStyle.Right, AutoSize = true, ForeColor = Color.White, Font = new Font("Segoe UI", 9.5f), TextAlign = ContentAlignment.MiddleRight, Padding = new Padding(0, 6, 10, 0) };
    private readonly Button _alarmFirst = new() { Text = "First", Dock = DockStyle.Right, Width = 64 };
    private readonly Button _alarmPrev = new() { Text = "◀", Dock = DockStyle.Right, Width = 44 };
    private readonly Button _alarmNext = new() { Text = "▶", Dock = DockStyle.Right, Width = 44 };
    private Font? _floorBold;

    // --- controls ---
    private readonly ToolStrip _tools = new() { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top, Padding = new Padding(4, 2, 4, 2) };
    private readonly ToolStripComboBox _floorBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = 600 };
    private readonly ToolStripButton _editButton = new("Edit") { CheckOnClick = true, Checked = true, ToolTipText = "Drag devices from the list onto the plan, and move them" };
    private readonly ToolStripButton _gridButton = new("Grid on") { CheckOnClick = true, Checked = true, Enabled = false, ToolTipText = "Show or hide the drawing’s grid lines" };
    private readonly ToolStripButton _followButton = new("Follow alarms") { CheckOnClick = true, Checked = true, ToolTipText = "Zoom to a device and open its details when it goes into alarm" };
    private readonly ToolStripButton _logOnButton = new("Log on") { ToolTipText = "Log on to change the floor plans" };
    private readonly ToolStripButton _undockButton = new("Undock") { ToolTipText = "Open the plan in its own window, for a second screen" };
    private readonly ToolStripLabel _status = new() { ForeColor = Theme.Muted };
    private readonly SplitContainer _split = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1, SplitterWidth = 5 };
    private readonly TextBox _search = new() { Dock = DockStyle.Top, PlaceholderText = "Search devices (location, zone, N1 L2 D3)" };
    private readonly CheckBox _unplacedOnly = new() { Dock = DockStyle.Top, Text = "Not yet on a plan", Height = 24, Padding = new Padding(4, 0, 0, 0) };
    private readonly Label _listInfo = new() { Dock = DockStyle.Bottom, Height = 46, ForeColor = Theme.Muted, Padding = new Padding(4) };
    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, VirtualMode = true,
        HeaderStyle = ColumnHeaderStyle.Nonclickable, HideSelection = false,
    };
    private readonly PlanCanvas _canvas = new() { Dock = DockStyle.Fill };
    private readonly Panel _slide = new() { Dock = DockStyle.Right, Width = 0, BackColor = Theme.SidePanel, Padding = new Padding(12) };
    private readonly System.Windows.Forms.Timer _slideTimer = new() { Interval = 15 };
    private int _slideTarget;

    private readonly Label _sTitle = new() { Dock = DockStyle.Top, Height = 48, Font = new Font("Segoe UI", 12f, FontStyle.Bold) };
    private readonly Label _sState = new() { Dock = DockStyle.Top, Height = 30, Font = new Font("Segoe UI", 10f, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(6, 0, 0, 0) };
    private readonly Label _sDetails = new() { Dock = DockStyle.Top, Height = 132, Font = new Font("Consolas", 9f) };
    private readonly Label _sSymbolLabel = new() { Dock = DockStyle.Top, Height = 22, Text = "Symbol" };
    private readonly ComboBox _sSymbol = new() { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label _sSymbolNote = new() { Dock = DockStyle.Top, Height = 38, ForeColor = Theme.Muted, Font = new Font("Segoe UI", 8f) };
    private readonly Label _sEventsLabel = new() { Dock = DockStyle.Top, Height = 26, Text = "Recent events", TextAlign = ContentAlignment.BottomLeft };
    private readonly ListBox _sEvents = new() { Dock = DockStyle.Fill, IntegralHeight = false, BorderStyle = BorderStyle.None };
    private readonly FlowLayoutPanel _sButtons = new() { Dock = DockStyle.Bottom, Height = 40, FlowDirection = FlowDirection.RightToLeft };
    private readonly Button _sClose = new() { Text = "Close", Width = 80 };
    private readonly Button _sRemove = new() { Text = "Remove from plan", Width = 130 };
    // Demo mode only: raise a test alarm on this device (cleared by File > Demo options > Clear all).
    private readonly FlowLayoutPanel _sTests = new() { Dock = DockStyle.Bottom, Height = 40, FlowDirection = FlowDirection.RightToLeft, Visible = false };
    private readonly Button _sTestFire = new() { Text = "Test fire", Width = 100 };
    private readonly Button _sTestFault = new() { Text = "Test fault", Width = 100 };

    // Who's logged on, for the rest of the app: Tools > Alarm sounds needs an Engineer too.
    public PlanAccess Access => _access;

    public FloorPlanPage(FloorPlanRepository repo)
    {
        _repo = repo;
        _access = new PlanAccess(repo);
        _access.Changed += ApplyAccess;
        Dock = DockStyle.Fill;
        BuildToolbar();
        BuildList();
        BuildSlideOut();
        BuildAlarmBar();

        _split.Panel2.Controls.Add(_canvas);
        _split.Panel2.Controls.Add(_slide);
        Controls.Add(_split);
        Controls.Add(_alarmBar);
        Controls.Add(_tools);

        _canvas.DeviceDropped += OnDeviceDropped;
        _canvas.DeviceMoved += OnDeviceMoved;
        _canvas.DeviceClicked += key => ShowSlideOut(key);
        // Opened once the mouse-up has finished, not from inside it.
        _canvas.DeviceRightClicked += key => BeginInvoke(() => ShowIsolationBox(key));
        _canvas.BackgroundClicked += () => HideSlideOut();
        _canvas.ControlClicked += link => { if (link.Control != null) ControlRequested?.Invoke(link.Caption, link.Control); };
        _canvas.LinkClicked += async target =>
        {
            if (_floors.FirstOrDefault(f => f.Id == target) is { } floor) { HideSlideOut(); await ShowFloorAsync(floor); }
        };
        _canvas.AreaDefined += OnAreaDefined;

        // The page starts hidden at a token size, so the list width is set the first
        // time it is shown at a real size (setting it earlier gets clamped).
        _split.Panel1MinSize = 240;
        bool splitSet = false;
        void SetSplit()
        {
            if (splitSet || !Visible || _split.Width < 900) return;
            _split.SplitterDistance = 380;
            _list.Columns[1].Width = 170;
            splitSet = true;
        }
        VisibleChanged += (_, _) => SetSplit();
        _split.SizeChanged += (_, _) => SetSplit();
        ApplyAccess();
    }

    // Loads the saved floors, symbol map and the last panel configuration. Call once
    // the page is on a form.
    public async Task InitialiseAsync()
    {
        _nodeOffset = int.TryParse(_repo.GetSetting("NodeOffset"), out var o) ? o : 0;
        _symbolMap = _repo.GetSymbolMap();
        _placed = _repo.GetPlacedDevices().ToDictionary(p => p.Key);
        RefreshFloorBox();

        // "SkfPath" is the first cut's name for the setting.
        var configPath = _repo.GetSetting("ConfigPath") ?? _repo.GetSetting("SkfPath");
        if (!string.IsNullOrEmpty(configPath) && File.Exists(configPath)) await LoadConfigAsync(configPath);
        else UpdateListInfo();

        long.TryParse(_repo.GetSetting("FloorId"), out var floorId);
        var floor = _floors.FirstOrDefault(f => f.Id == floorId) ?? _floors.FirstOrDefault();
        if (floor != null) await ShowFloorAsync(floor);
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool IsUndocked
    {
        set => _undockButton.Text = value ? "Dock" : "Undock";
    }

    // ------------------------------------------------------------- live events

    // The events still active when the app starts (Current Events, reloaded from the
    // database): their devices show in alarm/fault straight away, without zooming.
    public void LoadActiveEvents(IEnumerable<DraxEventRow> rows)
    {
        foreach (var row in rows.Where(r => r.On).OrderBy(r => r.ReceivedLocal))
            Apply(row);
        RefreshCanvasItems();
        UpdateAlarmBar();
    }

    private string? Apply(DraxEventRow row)
    {
        if (!_byAmxPoint.TryGetValue((row.Node, row.Loop, row.Input), out var device)) return null;
        var key = device.Key;
        if (!_recent.TryGetValue(key, out var list)) _recent[key] = list = new List<DraxEventRow>();
        list.Insert(0, row);
        if (list.Count > 20) list.RemoveAt(list.Count - 1);
        if (!_activeByDevice.TryGetValue(key, out var active)) _activeByDevice[key] = active = new();
        var eventKey = row.Type.ToUpperInvariant() + "|" + row.InputType;
        var eventState = row.On ? StateFor(row) : DeviceState.Normal;
        if (eventState == DeviceState.Normal) active.Remove(eventKey); else active[eventKey] = eventState;
        var state = Worst(active.Values);
        if (state == DeviceState.Normal) { _states.Remove(key); _activeByDevice.Remove(key); }
        else _states[key] = state;
        if (state is DeviceState.Alarm or DeviceState.PreAlarm) { if (!_alarmOrder.Contains(key)) _alarmOrder.Add(key); }
        else _alarmOrder.Remove(key);
        return key;
    }

    // Every event from the MQTT feed comes through here (UI thread), whether or not
    // the page is showing, so device states are current when it is opened.
    public void OnEvent(DraxEventRow row)
    {
        // What this device was before the event, to spot the last alarm clearing.
        var before = _byAmxPoint.TryGetValue((row.Node, row.Loop, row.Input), out var dev)
                     && _states.TryGetValue(dev.Key, out var b) ? b : DeviceState.Normal;

        var key = Apply(row);
        if (key == null)
        {
            if (IsResetMessage(row)) ZoomOutAfterReset();
            return;
        }
        var state = _states.TryGetValue(key, out var st) ? st : DeviceState.Normal;

        RefreshCanvasItems();
        if (_slideKey == key) ShowSlideOut(key, animate: false);

        var alarms = OrderedAlarms();
        if (row.On && state is DeviceState.Alarm or DeviceState.PreAlarm)
        {
            // Only the first alarm (on a plan) moves the view; a later one adds to the
            // count on the alarm bar and the floor list, and turns its device red.
            if (_followButton.Checked && alarms.FirstOrDefault(_placed.ContainsKey) == key) _ = GoToAlarmAsync(key);
            else if (_alarmShownKey == null) _alarmShownKey = alarms.FirstOrDefault();
        }
        else if (IsResetMessage(row) ||
                 (!row.On && before is DeviceState.Alarm or DeviceState.PreAlarm && !AnyAlarmActive()))
        {
            ZoomOutAfterReset();
        }
        else if (!row.On && key == _alarmShownKey && alarms.Count > 0)
        {
            // The alarm on screen cleared and others are still active: show the first of them.
            _alarmShownKey = null;
            if (_followButton.Checked) _ = GoToAlarmAsync(alarms.FirstOrDefault(_placed.ContainsKey) ?? alarms[0]);
        }
        UpdateAlarmBar();
    }

    // Fires first, then pre-alarms, each in the order they went into alarm.
    private List<string> OrderedAlarms() =>
        _alarmOrder.Where(k => _states.TryGetValue(k, out var s) && s is DeviceState.Alarm or DeviceState.PreAlarm)
                   .OrderBy(k => _states[k] == DeviceState.Alarm ? 0 : 1)   // stable: keeps arrival order
                   .ToList();

    private void BuildAlarmBar()
    {
        foreach (var b in new[] { _alarmFirst, _alarmPrev, _alarmNext })
        {
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = Color.White;
            b.ForeColor = Color.White;
            b.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            b.Margin = new Padding(4, 0, 0, 0);
        }
        _alarmFirst.Click += (_, _) => { var a = OrderedAlarms(); if (a.Count > 0) _ = GoToAlarmAsync(a[0]); };
        _alarmPrev.Click += (_, _) => StepAlarm(-1);
        _alarmNext.Click += (_, _) => StepAlarm(+1);
        _alarmText.Cursor = Cursors.Hand;
        _alarmText.Click += (_, _) => { if (_alarmShownKey != null) _ = GoToAlarmAsync(_alarmShownKey); };
        // Docked right-to-left in add order: Next is rightmost.
        _alarmBar.Controls.Add(_alarmText);
        _alarmBar.Controls.Add(_alarmCount);
        _alarmBar.Controls.Add(_alarmFirst);
        _alarmBar.Controls.Add(_alarmPrev);
        _alarmBar.Controls.Add(_alarmNext);

        var box = _floorBox.ComboBox;
        box.DrawMode = DrawMode.OwnerDrawFixed;
        box.DrawItem += DrawFloorItem;
    }

    private void StepAlarm(int step)
    {
        var alarms = OrderedAlarms();
        if (alarms.Count == 0) return;
        int i = _alarmShownKey == null ? -1 : alarms.IndexOf(_alarmShownKey);
        i = i < 0 ? 0 : (i + step + alarms.Count) % alarms.Count;
        _ = GoToAlarmAsync(alarms[i]);
    }

    private async Task GoToAlarmAsync(string key)
    {
        _alarmShownKey = key;
        UpdateAlarmBar();
        if (_placed.TryGetValue(key, out var placed)) await FollowAlarmAsync(key, placed);
        else SetStatus("This device isn’t on a plan yet.");
    }

    private void UpdateAlarmBar()
    {
        if (_deferRefresh) { _refreshPending = true; return; }
        var alarms = OrderedAlarms();
        _floorBox.ComboBox.Invalidate();
        if (alarms.Count == 0)
        {
            _alarmShownKey = null;
            _alarmBar.Visible = false;
            return;
        }
        if (_alarmShownKey == null || !alarms.Contains(_alarmShownKey)) _alarmShownKey = alarms[0];
        var key = _alarmShownKey;
        int i = alarms.IndexOf(key);
        bool fire = _states[key] == DeviceState.Alarm;
        int fires = alarms.Count(k => _states[k] == DeviceState.Alarm), pre = alarms.Count - fires;

        var parts = new List<string> { $"{(fire ? "FIRE" : "PRE-ALARM")}  {i + 1} of {alarms.Count}" };
        if (_placed.TryGetValue(key, out var p)) parts.Add(_floors.FirstOrDefault(f => f.Id == p.FloorId)?.Name ?? "");
        else parts.Add("not on a plan");
        if (_devices.TryGetValue(key, out var d))
        {
            if (d.Zone > 0) parts.Add(string.IsNullOrWhiteSpace(d.ZoneText) ? $"Zone {d.Zone}" : $"Zone {d.Zone} {d.ZoneText}");
            if (!string.IsNullOrWhiteSpace(d.Location)) parts.Add(d.Location);
        }
        _alarmText.Text = string.Join("   ·   ", parts.Where(x => x.Length > 0));
        _alarmCount.Text = Counted(fires, pre);
        _alarmBar.BackColor = fire ? Color.Firebrick : Color.DarkOrange;
        _alarmPrev.Visible = _alarmNext.Visible = _alarmFirst.Visible = alarms.Count > 1;
        _alarmBar.Visible = true;
    }

    private static string Counted(int fires, int pre)
    {
        var parts = new List<string>();
        if (fires > 0) parts.Add(fires == 1 ? "1 fire" : $"{fires} fires");
        if (pre > 0) parts.Add(pre == 1 ? "1 pre-alarm" : $"{pre} pre-alarms");
        return string.Join(", ", parts);
    }

    // The floor list marks floors with fires (red) or pre-alarms (orange), with a count.
    private void DrawFloorItem(object? sender, DrawItemEventArgs e)
    {
        // The list can be redrawn mid-refresh, with an index past the end.
        if (e.Index < 0 || sender is not ComboBox box || e.Index >= box.Items.Count || box.Items[e.Index] is not PlanFloor f) return;
        int fires = 0, pre = 0;
        foreach (var k in _alarmOrder)
        {
            if (!_placed.TryGetValue(k, out var p) || p.FloorId != f.Id || !_states.TryGetValue(k, out var s)) continue;
            if (s == DeviceState.Alarm) fires++; else if (s == DeviceState.PreAlarm) pre++;
        }
        e.DrawBackground();
        bool selected = (e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0;
        var colour = selected ? SystemColors.HighlightText
                   : fires > 0 ? Color.Firebrick : pre > 0 ? Color.DarkOrange : box.ForeColor;
        var text = fires + pre > 0 ? $"{f.Name}   ({Counted(fires, pre)})" : f.Name;
        var font = fires + pre > 0 ? (_floorBold ??= new Font(box.Font, FontStyle.Bold)) : box.Font;
        TextRenderer.DrawText(e.Graphics, text, font, e.Bounds, colour,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        e.DrawFocusRectangle();
    }

    // A panel reset clears its alarms (the last one clearing is the usual sign); some
    // panels also send a momentary "Fire Reset" message.
    private static bool IsResetMessage(DraxEventRow row) =>
        row.On && (row.Type + " " + row.Text + " " + row.Text2 + " " + row.Text3)
            .Contains("RESET", StringComparison.OrdinalIgnoreCase);

    private bool AnyAlarmActive() =>
        _states.Values.Any(s => s is DeviceState.Alarm or DeviceState.PreAlarm);

    // After a reset, back out to the whole floor and close the device's details.
    // The floor that was showing when an alarm moved the view to another one.
    private PlanFloor? _floorBeforeAlarm;

    // After a reset: back to the floor that was showing before the alarms took the
    // view away, if they did, and the whole floor in view.
    private void ZoomOutAfterReset()
    {
        var back = _floorBeforeAlarm;
        _floorBeforeAlarm = null;
        if (!_followButton.Checked || _plan == null) return;
        if (_slideKey != null) HideSlideOut();
        if (back != null && back.Id != _floor?.Id && _floors.FirstOrDefault(f => f.Id == back.Id) is { } floor)
            _ = BackToFloorAsync(floor);
        else
            _canvas.AnimateFit();
    }

    private async Task BackToFloorAsync(PlanFloor floor)
    {
        try { if (await ShowFloorAsync(floor)) _canvas.AnimateFit(); }
        catch (Exception ex) { Program.LogError(ex, "returning to the floor after a reset"); }
    }

    // Fire, then pre-alarm, fault and disabled.
    private static DeviceState Worst(IEnumerable<DeviceState> states)
    {
        var worst = DeviceState.Normal;
        foreach (var s in states)
            if (worst == DeviceState.Normal || Rank(s) < Rank(worst)) worst = s;
        return worst;
        static int Rank(DeviceState s) => s switch
        {
            DeviceState.Alarm => 0, DeviceState.PreAlarm => 1, DeviceState.Fault => 2, DeviceState.Disabled => 3, _ => 4,
        };
    }

    private static DeviceState StateFor(DraxEventRow row)
    {
        // AMX input types (enmNotAlarmType in the service): 0 fire, 2 pre-alarm,
        // 4 isolate, 6 test-mode fire, 8 fault, 11-14 sub-address disables.
        switch (row.InputType)
        {
            case 0:
            case 6: return DeviceState.Alarm;
            case 2: return DeviceState.PreAlarm;
            case 8: return DeviceState.Fault;
            case 4:
            case >= 11 and <= 14: return DeviceState.Disabled;
        }
        return row.Family switch
        {
            "alarm" => DeviceState.Alarm,
            "fault" => DeviceState.Fault,
            "isolation" => DeviceState.Disabled,
            _ => DeviceState.Normal,   // system messages don't change a device
        };
    }

    private async Task FollowAlarmAsync(string key, PlacedDevice placed)
    {
        if (_floor?.Id != placed.FloorId)
        {
            var floor = _floors.FirstOrDefault(f => f.Id == placed.FloorId);
            if (floor == null) return;
            // Where the view was before the alarms took it away: a reset goes back there.
            _floorBeforeAlarm ??= _floor;
            // A newer floor load (or a missing drawing) means this floor isn't the one
            // showing: zooming now would point at the device's spot on the wrong floor.
            if (!await ShowFloorAsync(floor)) return;
        }
        if (_plan == null || _floor?.Id != placed.FloorId) return;
        AlarmShown?.Invoke();
        _canvas.ZoomTo((float)(placed.X - _plan.OriginX), (float)(placed.Y - _plan.OriginY));
        ShowSlideOut(key);
    }

    // ----------------------------------------------------------------- toolbar

    private void BuildToolbar()
    {
        var plan = new ToolStripDropDownButton("Plan");
        // A plan-changing item: disabled unless an Engineer is logged on, and checked
        // again when clicked (the log-off timer can fire with the menu open).
        // One plan change at a time: removing floors while an import is still placing
        // devices would leave devices on floors that no longer exist.
        void Edit(string text, Func<Task> action) =>
            _editItems.Add(plan.DropDownItems.Add(text, null, async (_, _) =>
            {
                if (!RequireEdit()) return;
                if (_changing) { SetStatus("Still finishing the last change to the plan..."); return; }
                _changing = true;
                try { await action(); }
                finally { _changing = false; }
            }));
        void EditSync(string text, Action action) => Edit(text, () => { action(); return Task.CompletedTask; });

        Edit("Open floor plan...", OpenDrawingAsync);
        Edit("Replace drawing for this floor...", ReplaceDrawingAsync);
        Edit("Import panel configuration (SKF or NCF)...", ImportConfigAsync);
        Edit("Import AMX backup...", ImportAmxBackupAsync);
        plan.DropDownItems.Add(new ToolStripSeparator());
        EditSync("New floor from an area of this drawing", StartAreaFloor);
        Edit("Crop floor to view", CropToViewAsync);
        Edit("Show the whole drawing again", UncropAsync);
        Edit("Rotate floor clockwise", () => RotateFloorAsync(clockwise: true));
        Edit("Rotate floor anticlockwise", () => RotateFloorAsync(clockwise: false));
        EditSync("Rename floor...", RenameFloor);
        EditSync("Remove this floor", RemoveFloor);
        EditSync("Remove floors...", () => RemoveFloors());
        EditSync("Remove all floors...", () => RemoveFloors(all: true));
        plan.DropDownItems.Add(new ToolStripSeparator());
        EditSync("Layers...", ChooseLayers);
        EditSync("AMX node offset...", SetNodeOffset);
        plan.DropDownItems.Add(new ToolStripSeparator());
        _accountsItem = plan.DropDownItems.Add("Accounts...", null, (_, _) => ManageAccounts());
        _passwordItem = plan.DropDownItems.Add("Change my password...", null, (_, _) => ChangeOwnPassword());
        plan.DropDownItems.Add(new ToolStripSeparator());
        Edit("Export site to a file...", ExportSiteAsync);
        // Not an Edit item: on a new PC there are no accounts yet, and the import
        // brings the site's own accounts with it.
        plan.DropDownItems.Add("Import site from a file...", null, async (_, _) => await ImportSiteAsync());

        var fit = new ToolStripButton("Fit") { ToolTipText = "Show the whole floor" };
        fit.Click += (_, _) => _canvas.AnimateFit();
        var zoomIn = new ToolStripButton(" + ") { ToolTipText = "Zoom in", Font = new Font("Segoe UI", 10f, FontStyle.Bold) };
        zoomIn.Click += (_, _) => _canvas.ZoomBy(1.5f);
        var zoomOut = new ToolStripButton(" − ") { ToolTipText = "Zoom out", Font = new Font("Segoe UI", 10f, FontStyle.Bold) };
        zoomOut.Click += (_, _) => _canvas.ZoomBy(1 / 1.5f);
        _gridButton.CheckedChanged += async (_, _) => await ToggleGridAsync();
        _floorBox.SelectedIndexChanged += async (_, _) =>
        {
            if (_floorBox.SelectedItem is PlanFloor f && f.Id != _floor?.Id) await ShowFloorAsync(f);
        };
        _editButton.CheckedChanged += (_, _) => _canvas.AllowEdit = _editButton.Checked && _access.CanEdit;
        _undockButton.Click += (_, _) => UndockRequested?.Invoke();
        _undockButton.Alignment = ToolStripItemAlignment.Right;
        _logOnButton.Click += (_, _) => LogOnOrOff();
        _logOnButton.Alignment = ToolStripItemAlignment.Right;

        _tools.Items.AddRange(new ToolStripItem[]
        {
            plan, new ToolStripSeparator(), new ToolStripLabel("Floor"), _floorBox, fit, zoomIn, zoomOut, _gridButton,
            new ToolStripSeparator(), _editButton, _followButton, _undockButton, _logOnButton, new ToolStripSeparator(), _status,
        });
    }

    private async Task OpenDrawingAsync()
    {
        using var dlg = new OpenFileDialog
        {
            Filter = PlanFileFilter,
            Title = "Open floor plan",
            Multiselect = true,   // a site may send one PDF per floor
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        SetStatus("Checking the files...");
        UseWaitCursor = true;
        List<(string Path, string Hash)> picked;
        List<PlanFloor> known;
        try
        {
            picked = await Task.Run(() => dlg.FileNames.Select(f => (f, FileHash(f))).ToList());
            known = await KnownFloorsAsync();
        }
        catch (Exception ex)
        {
            SetStatus("Could not read the file: " + ex.Message);
            return;
        }
        finally
        {
            UseWaitCursor = false;
        }

        // Files are matched on content (SHA-256), wherever they are now saved.  A DWG
        // already set up is skipped whole; a PDF is checked page by page, so a file
        // opened again in a later stage offers just the pages not yet added.  The same
        // content picked twice in one go is skipped after the first.
        var knownDwg = new Dictionary<string, PlanFloor>(StringComparer.OrdinalIgnoreCase);
        var knownPdfPages = new Dictionary<(string Hash, int Page), PlanFloor>();
        foreach (var f in known.Where(f => f.FileHash.Length > 0))
        {
            if (IsPdf(f.DwgPath)) knownPdfPages.TryAdd((f.FileHash.ToUpperInvariant(), f.Page), f);
            else knownDwg.TryAdd(f.FileHash, f);
        }
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // hash -> first file picked
        string? PickedTwice(string path, string hash)
        {
            if (seen.TryGetValue(hash, out var first)) return $"Same file as {Path.GetFileName(first)}.";
            seen[hash] = path;
            return null;
        }
        string? Duplicate(string path, string hash) =>
            knownDwg.TryGetValue(hash, out var floor) ? $"Already set up as \"{floor.Name}\"." : PickedTwice(path, hash);

        var dwgs = picked.Where(p => !IsPdf(p.Path)).ToList();
        var pdfs = picked.Where(p => IsPdf(p.Path)).ToList();
        var skipped = new List<string>();
        PlanFloor? firstNew = null;

        foreach (var (path, hash) in dwgs)
        {
            var dup = Duplicate(path, hash);
            if (dup != null) { skipped.Add($"{Path.GetFileName(path)}: {dup}"); continue; }
            var floors = await AddDwgFloorsAsync(path, hash);
            firstNew ??= floors.FirstOrDefault();
        }

        if (pdfs.Count > 0)
        {
            var choices = new List<PdfChoice>();
            foreach (var (path, hash) in pdfs)
            {
                var dup = PickedTwice(path, hash);
                int pages;
                try { pages = await Task.Run(() => PdfPlan.CountPages(path)); }
                catch (Exception ex) { skipped.Add($"{Path.GetFileName(path)}: could not be read ({ex.Message})"); continue; }
                var done = Enumerable.Range(0, pages)
                    .Where(pg => knownPdfPages.ContainsKey((hash.ToUpperInvariant(), pg)))
                    .ToDictionary(pg => pg, pg => $"Already set up as \"{knownPdfPages[(hash.ToUpperInvariant(), pg)].Name}\".");
                choices.Add(new PdfChoice(path, pages, dup, done));
            }

            // Just one new page (one PDF, one page, not already set up): nothing to tell
            // apart, so skip the naming step.  The floor takes the file's name, made
            // unique if it's taken, and can be renamed later from the Plan menu.
            bool single = picked.Count == 1 && choices.Count == 1 && choices[0].Pages == 1
                          && choices[0].Duplicate == null && (choices[0].PagesDone?.Count ?? 0) == 0;
            if (single)
            {
                var c = choices[0];
                // Read it first: a PDF that won't render isn't added, and the reason
                // stays in the status bar.
                if (await LoadPlanAsync(c.Path, 0) == null) return;
                var name = UniqueFloorName(Path.GetFileNameWithoutExtension(c.Path));
                var floor = new PlanFloor { Name = name, DwgPath = c.Path, Page = 0, FileHash = pdfs[0].Hash };
                _repo.SaveFloor(floor);
                RefreshFloorBox();
                if (await ShowFloorAsync(floor))
                    SetStatus($"Added as \"{name}\": rename it from Plan > Rename floor if that isn’t the floor’s name.");
                return;
            }
            if (picked.Count == 1 && choices.Count == 1 && choices[0].Pages == 1 &&
                (choices[0].Duplicate != null || (choices[0].PagesDone?.Count ?? 0) > 0))
            {
                // A single file that's already set up: say so rather than open a dialog
                // with nothing in it to add.
                var why = choices[0].Duplicate ?? choices[0].PagesDone!.Values.First();
                RefreshFloorBox();
                SetStatus($"{Path.GetFileName(choices[0].Path)} wasn’t added: {why}");
                return;
            }

            if (choices.Count > 0)
            {
                using var naming = new FloorNamingDialog(choices, _floors.Select(f => f.Name));
                if (naming.ShowDialog(this) == DialogResult.OK)
                {
                    var hashes = pdfs.ToDictionary(p => p.Path, p => p.Hash, StringComparer.OrdinalIgnoreCase);
                    foreach (var (path, page, name) in naming.Floors)
                    {
                        var floor = new PlanFloor { Name = name, DwgPath = path, Page = page, FileHash = hashes[path] };
                        _repo.SaveFloor(floor);
                        firstNew ??= floor;
                    }
                }
            }
        }

        RefreshFloorBox();
        if (firstNew != null) await ShowFloorAsync(firstNew);
        SetStatus(skipped.Count == 0 ? "" : "Not added again: " + string.Join("  ", skipped));
    }

    // A DWG becomes one floor per plan found on the sheet (Mike's X-Ref Basement-5th
    // Floors has all seven side by side), each cropped to its plan; a single plan
    // stays one floor showing the whole drawing.
    // A new revision of a floor's drawing ("Level 2 Rev B"): the floor keeps its
    // name, crop, hidden layers and placed devices, and only its drawing changes.
    // Device positions are stored in the drawing's own coordinates, so they carry
    // over when the revision keeps the same sheet layout, as revisions normally do.
    // Guarded so it can't quietly misplace devices:
    //  - PDF for PDF and DWG for DWG only: the two have unrelated coordinates;
    //  - not the file the floor already uses, nor one that is another floor's drawing;
    //  - a PDF page of a different size asks whether to scale the device positions;
    //  - a DWG that doesn't cover the same area asks before replacing;
    //  - a DWG shared by several floors (one sheet, many plans) asks whether to
    //    replace it for all of them.
    private async Task ReplaceDrawingAsync()
    {
        if (_floor == null || _plan == null) { SetStatus("Open a floor plan first."); return; }
        var floor = _floor;
        var oldPlan = _plan;
        if (ImagePlan.Handles(floor.DwgPath))
        {
            SetStatus("This floor came from an AMX backup: import the newer backup to update it.");
            return;
        }
        bool pdf = IsPdf(floor.DwgPath);

        using var dlg = new OpenFileDialog
        {
            Filter = pdf ? "PDF floor plans (*.pdf)|*.pdf" : "AutoCAD floor plans (*.dwg)|*.dwg",
            Title = $"Replace the drawing for {floor.Name}",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var path = dlg.FileName;

        string hash;
        List<PlanFloor> known;
        try
        {
            hash = await Task.Run(() => FileHash(path));
            known = await KnownFloorsAsync();
        }
        catch (Exception ex)
        {
            SetStatus("Could not read the file: " + ex.Message);
            return;
        }

        int page = 0;
        if (pdf)
        {
            int pages;
            try { pages = await Task.Run(() => PdfPlan.CountPages(path)); }
            catch (Exception ex) { SetStatus("Could not read the PDF: " + ex.Message); return; }
            if (pages > 1)
            {
                var answer = AskText(
                    $"{Path.GetFileName(path)} has {pages} pages.  Which page is {floor.Name}?",
                    "Replace drawing", Math.Min(floor.Page + 1, pages).ToString());
                if (answer.Length == 0) return;
                if (!int.TryParse(answer, out var n) || n < 1 || n > pages)
                {
                    MessageBox.Show(this, $"Enter a page number from 1 to {pages}.", "Replace drawing", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                page = n - 1;
            }
        }

        bool Same(PlanFloor f) => f.FileHash.Equals(hash, StringComparison.OrdinalIgnoreCase) && (!pdf || f.Page == page);
        // The stored copy: an older floor's fingerprint is only filled in there.
        var stored = known.FirstOrDefault(f => f.Id == floor.Id) ?? floor;
        if (Same(stored))
        {
            MessageBox.Show(this, $"That’s the drawing {floor.Name} already uses.", "Replace drawing", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // The floors that share this floor's drawing (a DWG sheet split into floors).
        var group = new List<PlanFloor> { stored };
        if (!pdf)
        {
            var sharing = known.Where(f => f.Id != floor.Id && !IsPdf(f.DwgPath) &&
                (string.Equals(f.DwgPath, floor.DwgPath, StringComparison.OrdinalIgnoreCase) ||
                 (f.FileHash.Length > 0 && f.FileHash.Equals(floor.FileHash, StringComparison.OrdinalIgnoreCase)))).ToList();
            if (sharing.Count > 0)
            {
                var all = MessageBox.Show(this,
                    $"This drawing is used by {sharing.Count + 1} floors: {string.Join(", ", new[] { floor }.Concat(sharing).Select(f => f.Name))}.\n\n" +
                    "Yes: replace it for all of them (a new revision of the whole sheet).\n" +
                    $"No: replace it for {floor.Name} only.",
                    "Replace drawing", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (all == DialogResult.Cancel) return;
                if (all == DialogResult.Yes) group.AddRange(sharing);
            }
        }

        var clash = known.FirstOrDefault(f => !group.Any(g => g.Id == f.Id) && Same(f));
        if (clash != null)
        {
            MessageBox.Show(this, $"That drawing is already used by the floor \"{clash.Name}\".", "Replace drawing", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // At the floor's turn, so the size check below compares like with like and a
        // new revision of a sideways sheet comes in turned the same way.
        var newPlan = await LoadPlanAsync(path, page, stored.Rotation);
        if (newPlan == null) return;

        float sx = 1, sy = 1;
        if (pdf)
        {
            var o = oldPlan.Extents;
            var n = newPlan.Extents;
            if (Math.Abs(n.Width - o.Width) > o.Width * 0.01f || Math.Abs(n.Height - o.Height) > o.Height * 0.01f)
            {
                static string Mm(SKRect r) => $"{r.Width * 25.4f / 72:F0} x {r.Height * 25.4f / 72:F0} mm";
                var scale = MessageBox.Show(this,
                    $"The new page is a different size ({Mm(n)}, was {Mm(o)}).\n\n" +
                    "Yes: scale the placed devices to the new page (the same drawing at a different paper size).\n" +
                    "No: keep the devices where they are.\n" +
                    "Cancel: don’t replace the drawing.",
                    "Replace drawing", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
                if (scale == DialogResult.Cancel) return;
                if (scale == DialogResult.Yes) { sx = n.Width / o.Width; sy = n.Height / o.Height; }
            }
        }
        else
        {
            // In true drawing coordinates, how much of each floor's area does the new
            // drawing cover?
            var newWorld = new SKRect((float)(newPlan.Extents.Left + newPlan.OriginX), (float)(newPlan.Extents.Top + newPlan.OriginY),
                                      (float)(newPlan.Extents.Right + newPlan.OriginX), (float)(newPlan.Extents.Bottom + newPlan.OriginY));
            var poor = group.Where(f =>
            {
                var area = f.HasCrop
                    ? new SKRect((float)f.CropLeft!.Value, (float)f.CropBottom!.Value, (float)f.CropRight!.Value, (float)f.CropTop!.Value)
                    : new SKRect((float)(oldPlan.Extents.Left + oldPlan.OriginX), (float)(oldPlan.Extents.Top + oldPlan.OriginY),
                                 (float)(oldPlan.Extents.Right + oldPlan.OriginX), (float)(oldPlan.Extents.Bottom + oldPlan.OriginY));
                var overlap = SKRect.Intersect(area, newWorld);
                return overlap.IsEmpty || overlap.Width * overlap.Height < area.Width * area.Height * 0.5f;
            }).ToList();
            if (poor.Count > 0 && MessageBox.Show(this,
                    $"The new drawing doesn’t cover the same area as {string.Join(", ", poor.Select(f => f.Name))}, " +
                    "so the placed devices may land in the wrong place.\n\nReplace it anyway?",
                    "Replace drawing", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        }

        foreach (var f in group)
        {
            f.DwgPath = path;
            f.Page = page;
            f.FileHash = hash;
            if (f.HasCrop && (sx != 1 || sy != 1))
            {
                f.CropLeft *= sx; f.CropRight *= sx;
                f.CropBottom *= sy; f.CropTop *= sy;
            }
            _repo.SaveFloor(f);
        }
        int devices = 0;
        foreach (var p in _placed.Values.Where(p => group.Any(g => g.Id == p.FloorId)).ToList())
        {
            devices++;
            if (sx == 1 && sy == 1) continue;
            var moved = p with { X = p.X * sx, Y = p.Y * sy };
            _repo.PlaceDevice(moved);
            _placed[p.Key] = moved;
        }

        RefreshFloorBox();
        await ShowFloorAsync(group[0]);
        SetStatus($"Replaced the drawing for {string.Join(", ", group.Select(f => f.Name))}; " +
                  $"{devices} placed device{(devices == 1 ? "" : "s")} kept{(sx != 1 || sy != 1 ? ", scaled to the new page" : "")}.");
    }

    private async Task<List<PlanFloor>> AddDwgFloorsAsync(string path, string hash)
    {
        var plan = await LoadPlanAsync(path, 0);
        if (plan == null) return new List<PlanFloor>();
        var hidden = plan.Layers.Where(l => l.InitiallyHidden).Select(l => l.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = Path.GetFileNameWithoutExtension(path);

        var areas = await Task.Run(() => plan.FindFloorAreas());
        var floors = new List<PlanFloor>();
        if (areas.Count <= 1)
        {
            floors.Add(new PlanFloor { Name = name, DwgPath = path, HiddenLayers = hidden, FileHash = hash });
        }
        else
        {
            for (int i = 0; i < areas.Count; i++)
            {
                var a = areas[i];
                floors.Add(new PlanFloor
                {
                    Name = $"{name} ({i + 1} of {areas.Count})",
                    DwgPath = path,
                    FileHash = hash,
                    CropLeft = a.Left + plan.OriginX,
                    CropBottom = a.Top + plan.OriginY,   // SKRect Top is the low Y here (plan Y is up)
                    CropRight = a.Right + plan.OriginX,
                    CropTop = a.Bottom + plan.OriginY,
                    HiddenLayers = new HashSet<string>(hidden, StringComparer.OrdinalIgnoreCase),
                });
            }
            SetStatus($"Found {areas.Count} floors on {Path.GetFileName(path)}: rename them from the Plan menu.");
        }
        foreach (var f in floors) _repo.SaveFloor(f);
        return floors;
    }

    // Every floor set up, with its file's content fingerprint.  Floors set up before
    // fingerprints were kept get theirs now, from the file if it's still there.
    // The database is only touched on the UI thread (one SqliteConnection, not safe
    // across threads); only the file hashing runs in the background.
    private async Task<List<PlanFloor>> KnownFloorsAsync()
    {
        var floors = _repo.GetFloors();
        var missing = floors.Where(f => string.IsNullOrEmpty(f.FileHash) && File.Exists(f.DwgPath)).ToList();
        if (missing.Count > 0)
        {
            var hashes = await Task.Run(() => missing.Select(f => FileHash(f.DwgPath)).ToList());
            for (int i = 0; i < missing.Count; i++)
            {
                missing[i].FileHash = hashes[i];
                _repo.SaveFloor(missing[i]);
            }
        }
        return floors;
    }

    // A floor name not already in use: "Level 2", else "Level 2 (2)", "Level 2 (3)"...
    private string UniqueFloorName(string wanted)
    {
        var taken = new HashSet<string>(_repo.GetFloors().Select(f => f.Name.Trim()), StringComparer.OrdinalIgnoreCase);
        var name = string.IsNullOrWhiteSpace(wanted) ? "Floor" : wanted.Trim();
        if (!taken.Contains(name)) return name;
        for (int i = 2; ; i++)
            if (!taken.Contains($"{name} ({i})")) return $"{name} ({i})";
    }

    private static string FileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    // Every file type a floor plan can be opened from, in one filter, so the dialog
    // offers them all at once; add an extension here when a reader is added.
    private static readonly string[] PlanExtensions = { "dwg", "pdf" };
    private static string PlanFileFilter =>
        $"Floor plans ({string.Join("; ", PlanExtensions.Select(e => "*." + e))})|{string.Join(";", PlanExtensions.Select(e => "*." + e))}";

    private static bool IsPdf(string path) => Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    private void TrimPlanCache()
    {
        for (int i = _planCacheOrder.Count - 1; i >= PlanCacheSize; i--)
        {
            var key = _planCacheOrder[i];
            if (_planCache.TryGetValue(key, out var plan) && (ReferenceEquals(plan, _plan) || _recording.Contains(plan))) continue; // on screen or in use
            _planCacheOrder.RemoveAt(i);
            if (_planCache.Remove(key, out var gone)) gone.Dispose();
        }
    }

    private async Task<IPlanSource?> LoadPlanAsync(string path, int page, int rotation = 0)
    {
        if (!File.Exists(path))
        {
            SetStatus("Drawing not found: " + path);
            return null;
        }
        // Keyed on the file as it is now: a revision saved over the old file at the same
        // path has a new write time, so it's read again rather than served stale.
        var key = path + "|" + page + "|" + rotation + "|" + File.GetLastWriteTimeUtc(path).Ticks;
        if (_planCache.TryGetValue(key, out var cached))
        {
            _planCacheOrder.Remove(key);
            _planCacheOrder.Insert(0, key);
            return cached;
        }
        SetStatus("Loading " + Path.GetFileName(path) + "...");
        UseWaitCursor = true;
        try
        {
            IPlanSource plan = IsPdf(path) ? await Task.Run(() => PdfPlan.Load(path, page, rotation))
                : ImagePlan.Handles(path) ? await Task.Run(() => ImagePlan.Load(path))
                : await Task.Run(() => DwgPlan.Load(path));
            _planCache[key] = plan;
            _planCacheOrder.Insert(0, key);
            TrimPlanCache();
            return plan;
        }
        catch (Exception ex)
        {
            SetStatus("Could not read the drawing: " + ex.Message);
            return null;
        }
        finally
        {
            UseWaitCursor = false;
        }
    }

    // Bumped by each ShowFloorAsync: a load that finishes after a newer one started
    // (a big DWG takes seconds; floors can be switched meanwhile) is dropped.
    private int _showTicket;
    private bool _changing;   // a Plan menu change is in progress

    // Returns false if the floor couldn't be shown (the reason is in the status bar).
    // Never throws: its callers are UI event handlers, where an exception would end
    // the app.
    private async Task<bool> ShowFloorAsync(PlanFloor floor)
    {
        try
        {
            return await ShowFloorCoreAsync(floor);
        }
        catch (Exception ex)
        {
            SetStatus($"Could not show {floor.Name}: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> ShowFloorCoreAsync(PlanFloor floor)
    {
        int ticket = ++_showTicket;
        var plan = await LoadPlanAsync(floor.DwgPath, floor.Page, IsPdf(floor.DwgPath) ? floor.Rotation : 0);
        if (plan == null || ticket != _showTicket) return false;
        _boundsByFloor[floor.Id] = WorldExtents(plan);

        var sw = Stopwatch.StartNew();
        SKRect? crop = floor.HasCrop
            ? new SKRect((float)(floor.CropLeft!.Value - plan.OriginX), (float)(floor.CropBottom!.Value - plan.OriginY),
                         (float)(floor.CropRight!.Value - plan.OriginX), (float)(floor.CropTop!.Value - plan.OriginY))
            : IsPdf(floor.DwgPath) || ImagePlan.Handles(floor.DwgPath) ? null
            // A DWG floor without its own crop is drawn only within the plan area Fit
            // shows: legends, title blocks and stray annotation outside it (Level 00's
            // legend) don't appear when zooming out.
            : plan.Extents;
        SKPicture picture;
        _recording.Add(plan);
        try { picture = await Task.Run(() => plan.Record(floor.HiddenLayers, crop, Ink)); }
        finally { _recording.Remove(plan); }
        var recordMs = sw.ElapsedMilliseconds;
        if (ticket != _showTicket) { picture.Dispose(); return false; }

        // Only now does the floor become current: until its picture is ready the old
        // floor stays on screen, so a device dropped meanwhile lands on the floor shown.
        // The Floor list holds its own copies (rebuilt from the database), so select by
        // Id: selecting the object passed in matched nothing and the box kept showing the
        // previous floor (seen after a drawing was split into new floors).
        var listed = _floorBox.Items.Cast<PlanFloor>().FirstOrDefault(f => f.Id == floor.Id);
        _floor = listed ?? floor;
        _plan = plan;
        _repo.SetSetting("FloorId", floor.Id.ToString());
        if (listed != null && _floorBox.SelectedItem != listed) _floorBox.SelectedItem = listed;
        _canvas.SetPlan(picture, crop ?? plan.Extents);
        UpdateGridButton();
        RefreshCanvasItems();
        _canvas.StatusText = $"{Path.GetFileName(floor.DwgPath)}  ·  {plan.Description}, floor built in {recordMs} ms";
        SetStatus("");
        _canvas.Invalidate();
        _list.Invalidate();
        return true;
    }

    // Grid layers: any layer whose name has GRID in it (S-GRID, S-GRID-IDEN...).
    private List<string> GridLayers() =>
        _plan?.Layers.Where(l => l.Name.Contains("GRID", StringComparison.OrdinalIgnoreCase)).Select(l => l.Name).ToList()
        ?? new List<string>();

    private bool _updatingGrid;

    private void UpdateGridButton()
    {
        var grid = GridLayers();
        _updatingGrid = true;
        _gridButton.Enabled = grid.Count > 0;
        _gridButton.Checked = grid.Count == 0 || grid.Any(n => !(_floor?.HiddenLayers.Contains(n) ?? false));
        // A PDF has no layers, so its grid lines can't be told apart from the rest.
        _gridButton.ToolTipText = grid.Count > 0 ? "Show or hide the drawing’s grid lines"
            : _plan?.Layers.Count == 0 ? "A PDF or picture has no layers, so its grid lines can’t be switched off"
            : "This drawing has no grid layers";
        GridButtonText();
        _updatingGrid = false;
    }

    // Says which state it's in: a pressed/unpressed toolbar button is easy to misread.
    private void GridButtonText() =>
        _gridButton.Text = !_gridButton.Enabled ? "Grid" : _gridButton.Checked ? "Grid on" : "Grid off";

    // Switches the floor's grid layers on or off, remembered for the floor.
    private async Task ToggleGridAsync()
    {
        if (_updatingGrid || _floor == null) return;
        GridButtonText();
        var grid = GridLayers();
        if (grid.Count == 0) return;
        foreach (var n in grid)
        {
            if (_gridButton.Checked) _floor.HiddenLayers.Remove(n);
            else _floor.HiddenLayers.Add(n);
        }
        _repo.SaveFloor(_floor);
        await ShowFloorAsync(_floor);
    }

    // Crop the floor to what's on screen now: for a drawing whose plan area isn't
    // picked up right, zoom to the plan and crop.
    private async Task CropToViewAsync()
    {
        if (_floor == null || _plan == null) { SetStatus("Open a floor plan first."); return; }
        var v = _canvas.VisibleArea;
        if (v.Width <= 0 || v.Height <= 0) return;
        _floor.CropLeft = v.Left + _plan.OriginX;
        _floor.CropBottom = v.Top + _plan.OriginY;     // SKRect Top is the low Y here (plan Y is up)
        _floor.CropRight = v.Right + _plan.OriginX;
        _floor.CropTop = v.Bottom + _plan.OriginY;
        _repo.SaveFloor(_floor);
        await ShowFloorAsync(_floor);
        SetStatus($"{_floor.Name} cropped to the view.  Plan > Show the whole drawing again undoes it.");
    }

    // Turns a PDF floor a quarter turn, for a sheet drawn or scanned sideways.  The
    // crop and the devices placed on the floor turn with it, so nothing needs placing
    // again.  A DWG is drawn the right way up already.
    private async Task RotateFloorAsync(bool clockwise)
    {
        if (_floor == null || _plan == null) { SetStatus("Open a floor plan first."); return; }
        if (!IsPdf(_floor.DwgPath)) { SetStatus("Rotate is for PDF floors: a DWG is already drawn the right way up."); return; }

        var floor = _floor;
        // The page as shown now, in plan coordinates (Y up, from 0,0).
        double w = _plan.Extents.Width, h = _plan.Extents.Height;
        // Clockwise the left edge becomes the top: (x, y) -> (y, w - x).
        // Anticlockwise the bottom edge becomes the right: (x, y) -> (h - y, x).
        (double X, double Y) Turn(double x, double y) => clockwise ? (y, w - x) : (h - y, x);

        if (floor.HasCrop)
        {
            var a = Turn(floor.CropLeft!.Value, floor.CropBottom!.Value);
            var b = Turn(floor.CropRight!.Value, floor.CropTop!.Value);
            floor.CropLeft = Math.Min(a.X, b.X);
            floor.CropRight = Math.Max(a.X, b.X);
            floor.CropBottom = Math.Min(a.Y, b.Y);
            floor.CropTop = Math.Max(a.Y, b.Y);
        }
        floor.Rotation = PdfPlan.NormaliseRotation(floor.Rotation + (clockwise ? 90 : -90));
        _repo.SaveFloor(floor);

        int moved = 0;
        foreach (var p in _placed.Values.Where(p => p.FloorId == floor.Id).ToList())
        {
            var t = Turn(p.X, p.Y);
            var turned = p with { X = t.X, Y = t.Y };
            _repo.PlaceDevice(turned);
            _placed[p.Key] = turned;
            moved++;
        }

        if (await ShowFloorAsync(floor))
            SetStatus($"{floor.Name} turned {(clockwise ? "clockwise" : "anticlockwise")}" +
                      (floor.Rotation != 0 ? $" ({floor.Rotation}° from the PDF)" : " (back as the PDF has it)") +
                      (moved > 0 ? $"; {moved} placed device{(moved == 1 ? "" : "s")} turned with it." : "."));
    }

    private async Task UncropAsync()
    {
        if (_floor == null) { SetStatus("Open a floor plan first."); return; }
        if (!_floor.HasCrop) { SetStatus($"{_floor.Name} already shows the whole drawing."); return; }
        _floor.CropLeft = _floor.CropBottom = _floor.CropRight = _floor.CropTop = null;
        _repo.SaveFloor(_floor);
        await ShowFloorAsync(_floor);
    }

    private void StartAreaFloor()
    {
        if (_plan == null || _floor == null) { SetStatus("Open a floor plan first."); return; }
        SetStatus("Drag a box round the floor you want...");
        _canvas.DefineArea();
    }

    private async void OnAreaDefined(SKRect area)
    {
        if (!RequireEdit()) return;
        if (_plan == null || _floor == null) return;
        var name = AskText("Name for this floor:", "New floor", "Level " + (_floors.Count));
        if (string.IsNullOrWhiteSpace(name)) { SetStatus(""); return; }
        var floor = new PlanFloor
        {
            Name = name.Trim(),
            DwgPath = _floor.DwgPath,
            Page = _floor.Page,
            Rotation = _floor.Rotation,   // the area was drawn on the page as turned
            CropLeft = area.Left + _plan.OriginX,
            CropBottom = area.Top + _plan.OriginY,     // SKRect Top is the low Y here (plan Y is up)
            CropRight = area.Right + _plan.OriginX,
            CropTop = area.Bottom + _plan.OriginY,
            HiddenLayers = new HashSet<string>(_floor.HiddenLayers, StringComparer.OrdinalIgnoreCase),
        };
        _repo.SaveFloor(floor);
        RefreshFloorBox();
        await ShowFloorAsync(floor);
    }

    private void RenameFloor()
    {
        if (_floor == null) return;
        var name = AskText("Floor name:", "Rename floor", _floor.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        _floor.Name = name.Trim();
        _repo.SaveFloor(_floor);
        RefreshFloorBox();
    }

    private async void RemoveFloor()
    {
        if (_floor == null) return;
        int onFloor = _placed.Values.Count(p => p.FloorId == _floor.Id);
        if (MessageBox.Show(this, $"Remove the floor \"{_floor.Name}\"" + (onFloor > 0 ? $" and the {onFloor} device(s) placed on it" : "") + "?",
                "Remove floor", MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        _repo.DeleteFloor(_floor.Id);
        _placed = _repo.GetPlacedDevices().ToDictionary(p => p.Key);
        _floor = null;
        _plan = null;
        RefreshFloorBox();
        if (_floors.Count > 0) await ShowFloorAsync(_floors[0]);
        else { _canvas.SetPlan(null, SKRect.Empty); RefreshCanvasItems(); }
        FilterList(); // its devices are back as not yet placed
    }

    // Several floors at once: all the floors from one file (a DWG sheet's seven, a
    // PDF set a site has replaced), or everything.  The dialog lists them by file
    // with device counts; this confirms with the totals before removing anything.
    private async void RemoveFloors(bool all = false)
    {
        var floors = _repo.GetFloors();
        if (floors.Count == 0) { SetStatus("There are no floors to remove."); return; }
        var counts = _placed.Values.GroupBy(p => p.FloorId).ToDictionary(g => g.Key, g => g.Count());

        using var dlg = new RemoveFloorsDialog(floors, counts, selectAll: all);
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Selected.Count == 0) return;
        var chosen = dlg.Selected.ToList();
        int devices = chosen.Sum(f => counts.TryGetValue(f.Id, out var n) ? n : 0);
        // Cancel is the default button: Enter must never remove floors.  Removing every
        // floor says so in as many words.
        bool everything = chosen.Count == floors.Count;
        // Name them (the first dozen), so the confirmation shows what goes, not just how many.
        var names = string.Join("\n", chosen.Take(12).Select(f => "  " + f.Name)) +
                    (chosen.Count > 12 ? $"\n  ...and {chosen.Count - 12} more" : "");
        if (MessageBox.Show(this,
                (everything ? $"Remove ALL {chosen.Count} floors" : $"Remove {chosen.Count} floor{(chosen.Count == 1 ? "" : "s")}") +
                (devices > 0 ? $" and the {devices} device{(devices == 1 ? "" : "s")} placed on {(chosen.Count == 1 ? "it" : "them")}" : "") +
                "?\n\n" + names + "\n\n" +
                (everything ? "The plan will be empty until a floor plan is opened again.  " : "") + "This can’t be undone.",
                everything ? "Remove all floors" : "Remove floors",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;

        foreach (var f in chosen) _repo.DeleteFloor(f.Id);
        bool currentGone = _floor != null && chosen.Any(f => f.Id == _floor.Id);
        _placed = _repo.GetPlacedDevices().ToDictionary(p => p.Key);
        if (currentGone) { _floor = null; _plan = null; }
        RefreshFloorBox();
        if (currentGone)
        {
            if (_floors.Count > 0) await ShowFloorAsync(_floors[0]);
            else { _canvas.SetPlan(null, SKRect.Empty); RefreshCanvasItems(); }
        }
        else
        {
            RefreshCanvasItems();
        }
        FilterList();
        SetStatus($"Removed {chosen.Count} floor{(chosen.Count == 1 ? "" : "s")}" +
                  (devices > 0 ? $"; {devices} device{(devices == 1 ? " is" : "s are")} back in the list as not placed." : "."));
    }

    private async void ChooseLayers()
    {
        if (_plan == null || _floor == null) return;
        if (_plan.Layers.Count == 0)
        {
            MessageBox.Show(this, "A PDF or picture has no layers to switch on or off.", "Layers", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var form = new Form
        {
            Text = "Layers shown on " + _floor.Name, Width = 420, Height = 560, StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.SizableToolWindow, TopMost = true, MinimizeBox = false, MaximizeBox = false,
        };
        var list = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true };
        foreach (var l in _plan.Layers.OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase))
            list.Items.Add(l.Name, !_floor.HiddenLayers.Contains(l.Name));
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, FlowDirection = FlowDirection.RightToLeft };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK };
        var all = new Button { Text = "All" };
        var none = new Button { Text = "None" };
        all.Click += (_, _) => { for (int i = 0; i < list.Items.Count; i++) list.SetItemChecked(i, true); };
        none.Click += (_, _) => { for (int i = 0; i < list.Items.Count; i++) list.SetItemChecked(i, false); };
        buttons.Controls.AddRange(new Control[] { ok, none, all });
        form.Controls.Add(list);
        form.Controls.Add(buttons);
        form.AcceptButton = ok;
        if (form.ShowDialog(this) != DialogResult.OK) return;

        _floor.HiddenLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < list.Items.Count; i++)
            if (!list.GetItemChecked(i)) _floor.HiddenLayers.Add((string)list.Items[i]);
        _repo.SaveFloor(_floor);
        await ShowFloorAsync(_floor);
    }

    // A one-line question, in place of VB's InputBox: that box has no owner and isn't
    // TopMost, so it opened behind the TopMost main window and, being modal, locked
    // the app (Mike, AMX node offset, 2026-12-07).  Returns "" on Cancel, as InputBox did.
    private string AskText(string prompt, string title, string initial)
    {
        using var form = new Form
        {
            Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, TopMost = true,
            AutoScaleMode = AutoScaleMode.Dpi, ClientSize = new Size(420, 150), Font = new Font("Segoe UI", 9.5f),
        };
        var label = new Label { Text = prompt, Left = 12, Top = 12, Width = 396, Height = 54 };
        var box = new TextBox { Text = initial, Left = 12, Top = 72, Width = 396 };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = 252, Top = 110, Width = 75 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 333, Top = 110, Width = 75 };
        form.Controls.AddRange(new Control[] { label, box, ok, cancel });
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        form.Shown += (_, _) => { box.Focus(); box.SelectAll(); };
        return form.ShowDialog(FindForm()) == DialogResult.OK ? box.Text : "";
    }

    private void SetNodeOffset()
    {
        var text = AskText(
            "The panel's AMX node offset (giAmx1Offset in AdvMan.ini). A device on configuration panel N reports to AMX as node N + offset.",
            "AMX node offset", _nodeOffset.ToString());
        if (!int.TryParse(text, out var o)) return;
        _nodeOffset = o;
        _repo.SetSetting("NodeOffset", o.ToString());
        RebuildAmxIndex();
    }

    private void RefreshFloorBox()
    {
        // Numbered floors ("62 - Physics HV", from an AMX import) in page order, as AMX
        // lists them; the rest after, in the order they were added.
        _floors = _repo.GetFloors().OrderBy(f => PageNumber(f.Name)).ThenBy(f => f.Id).ToList();
        _floorBox.Items.Clear();
        foreach (var f in _floors) _floorBox.Items.Add(f);
        var current = _floors.FirstOrDefault(f => f.Id == _floor?.Id);
        if (current != null) { _floor = current; _floorBox.SelectedItem = current; }
    }

    private static int PageNumber(string name)
    {
        var m = System.Text.RegularExpressions.Regex.Match(name, @"^(\d+) - ");
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : int.MaxValue;
    }

    private void SetStatus(string text) => _status.Text = text;

    // ----------------------------------------------------------------- access

    // True if an Engineer is logged on; otherwise says why in the status bar.
    // ------------------------------------------------------------ site transfer

    private async Task ExportSiteAsync()
    {
        using var dlg = new SaveFileDialog
        {
            Filter = SiteTransfer.FileFilter,
            Title = "Export site",
            FileName = $"{Environment.MachineName} {DateTime.Now:yyyy-MM-dd}{SiteTransfer.Extension}",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        SetStatus("Exporting the site...");
        UseWaitCursor = true;
        try
        {
            var m = await SiteTransfer.ExportAsync(_repo, dlg.FileName);
            SetStatus($"Exported {m.Floors} floors and {m.Files.Count} files.  Plan > Import site on the other PC brings them across.");
        }
        catch (Exception ex)
        {
            Program.LogError(ex, "exporting the site");
            SetStatus("Could not export the site: " + ex.Message);
        }
        finally { UseWaitCursor = false; }
    }

    private async Task ImportSiteAsync()
    {
        if (_access.HasAccounts && !_access.CanEdit) { SetStatus("Log on as an Engineer to import a site."); return; }
        if (_changing) { SetStatus("Still finishing the last change to the plan..."); return; }
        using var dlg = new OpenFileDialog { Filter = SiteTransfer.FileFilter, Title = "Import site" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        SiteTransfer.Manifest m;
        try { m = SiteTransfer.ReadManifest(dlg.FileName); }
        catch (Exception ex) { SetStatus("Could not read the site: " + ex.Message); return; }
        if (MessageBox.Show(this,
                $"{Path.GetFileName(dlg.FileName)} was exported from {m.ExportedFrom} on {m.ExportedAt:d MMMM yyyy HH:mm}: {m.Floors} floors and {m.Files.Count} drawings and other files.\n\n" +
                "It replaces everything on this PC: floor plans, devices, accounts, alarm sounds and events.  What is here now is kept in a \"Before import\" folder.\n\n" +
                "The app restarts to finish.",
                "Import site", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;

        _changing = true;
        SetStatus("Unpacking the site...");
        UseWaitCursor = true;
        try
        {
            await SiteTransfer.BeginImportAsync(dlg.FileName);
        }
        catch (Exception ex)
        {
            Program.LogError(ex, "unpacking a site");
            SetStatus("Could not import the site: " + ex.Message);
            return;
        }
        finally { UseWaitCursor = false; _changing = false; }
        RestartRequested?.Invoke();
    }

    // ------------------------------------------------------------- test alarms

    // Demo mode (the host's Demo menu): anyone can raise test events, no log on needed.
    private bool _demoMode;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool DemoMode
    {
        get => _demoMode;
        set { _demoMode = value; if (_slideKey != null && _slide.Width > 0) ShowSlideOut(_slideKey, animate: false); }
    }

    // Every device placed on a plan, by floor then name: what the test box and the
    // demo pick from.
    public IReadOnlyList<TestPoint> PlacedPoints() =>
        _placed.Keys.Where(_devices.ContainsKey).Select(PointFor)
            .OrderBy(p => p.Floor, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(p => p.Text, StringComparer.CurrentCultureIgnoreCase).ToList();

    // Each floor's drawing area in plan coordinates, learnt as floors are shown or
    // looked at for the demo: a device placed outside it isn't on the plan.
    private readonly Dictionary<long, SKRect> _boundsByFloor = new();

    // Devices inside their floor's drawing, for floors whose size is known so far.
    // The demo's faults and disablements come from these.
    public IReadOnlyList<TestPoint> PlacedPointsInsidePlans() =>
        _placed.Where(kv => _devices.ContainsKey(kv.Key) && KnownBounds(kv.Value.FloorId) is { } b && Inside(b, kv.Value))
               .Select(kv => PointFor(kv.Key)).ToList();

    // A device for a demo fire: inside its floor's drawing, and on a different floor
    // from the one showing when there is one, so following the alarm switches floor.
    public async Task<TestPoint?> PickDemoFirePointAsync(Random rng)
    {
        var floors = _placed.Where(kv => _devices.ContainsKey(kv.Key)).GroupBy(kv => kv.Value.FloorId)
            .OrderBy(g => g.Key == _floor?.Id ? 1 : 0).ThenBy(_ => rng.Next()).ToList();
        foreach (var g in floors)
        {
            if (await FloorBoundsAsync(g.Key) is not { } b) continue;
            var inside = g.Where(kv => Inside(b, kv.Value)).ToList();
            if (inside.Count > 0) return PointFor(inside[rng.Next(inside.Count)].Key);
        }
        return null;
    }

    // Inside the drawing, less a 3% margin so nothing lands on its very edge.
    private static bool Inside(SKRect b, PlacedDevice d)
    {
        float mx = b.Width * 0.03f, my = b.Height * 0.03f;
        return d.X >= b.Left + mx && d.X <= b.Right - mx && d.Y >= b.Top + my && d.Y <= b.Bottom - my;
    }

    private SKRect? KnownBounds(long floorId)
    {
        var f = _floors.FirstOrDefault(x => x.Id == floorId);
        if (f == null) return null;
        if (f.HasCrop)
        {
            double l = f.CropLeft!.Value, r = f.CropRight!.Value, b = f.CropBottom!.Value, t = f.CropTop!.Value;
            return new SKRect((float)Math.Min(l, r), (float)Math.Min(b, t), (float)Math.Max(l, r), (float)Math.Max(b, t));
        }
        return _boundsByFloor.TryGetValue(floorId, out var known) ? known : null;
    }

    private async Task<SKRect?> FloorBoundsAsync(long floorId)
    {
        if (KnownBounds(floorId) is { } known) return known;
        var f = _floors.FirstOrDefault(x => x.Id == floorId);
        if (f == null) return null;
        try
        {
            var plan = await LoadPlanAsync(f.DwgPath, f.Page, IsPdf(f.DwgPath) ? f.Rotation : 0);
            if (plan == null) return null;
            return _boundsByFloor[floorId] = WorldExtents(plan);
        }
        catch (Exception ex) { Program.LogError(ex, "demo: reading a floor's size"); return null; }
    }

    private static SKRect WorldExtents(IPlanSource plan) => new(
        (float)(plan.Extents.Left + plan.OriginX), (float)(plan.Extents.Top + plan.OriginY),
        (float)(plan.Extents.Right + plan.OriginX), (float)(plan.Extents.Bottom + plan.OriginY));

    // The device whose details are open, if any.
    public TestPoint? SelectedPoint() => _slideKey != null && _devices.ContainsKey(_slideKey) ? PointFor(_slideKey) : null;

    private TestPoint PointFor(string key)
    {
        var d = _devices[key];
        var floor = _placed.TryGetValue(key, out var p) ? _floors.FirstOrDefault(f => f.Id == p.FloorId)?.Name ?? "" : "";
        return new TestPoint(d.Node + NodeOffsetFor(d), d.Loop, d.Address,
            string.IsNullOrEmpty(d.Location) ? d.RefText : d.Location, floor, key);
    }

    private void RaiseTest(int inputType)
    {
        // Test events are for demonstrating the desk, so only in demo mode.
        if (!_demoMode || _slideKey == null || !_devices.TryGetValue(_slideKey, out var d)) return;
        TestEvent?.Invoke(new DraxEventRow
        {
            ReceivedLocal = DateTime.Now,
            Panel = TestPanel,
            Type = "AlarmToAmx",   // as the service sends a device event
            TypeId = 1,
            On = true,
            Node = d.Node + NodeOffsetFor(d),
            Loop = d.Loop,
            Input = d.Address,
            InputType = inputType,
            Text = string.IsNullOrEmpty(d.Location) ? d.RefText : d.Location,
            Text2 = inputType == FaultInputType ? "Test fault" : "Test fire",
        });
    }

    private const int FireInputType = 0, FaultInputType = 8;

    private bool RequireEdit()
    {
        if (_access.CanEdit) return true;
        SetStatus("Log on as an Engineer to change the floor plan.");
        return false;
    }

    // Shows only what the logged-on role can use.  Viewing (floors, zoom, follow
    // alarms, device details, grid) is open to everyone.
    private void ApplyAccess()
    {
        bool edit = _access.CanEdit;
        foreach (var item in _editItems) item.Enabled = edit;
        // The device list is for placing devices: Administrators only for now (Mike,
        // 2026-12-04; Engineers may get it with a third level).  It folds away for
        // everyone else and the plan takes the full width.
        _split.Panel1Collapsed = !_access.CanManageUsers;
        _accountsItem.Visible = _access.CanManageUsers;
        _passwordItem.Visible = _access.CurrentUser != null;
        _editButton.Enabled = edit;
        _editButton.Checked = edit;   // logged on to edit, so straight into editing
        _canvas.AllowEdit = edit && _editButton.Checked;
        _sSymbol.Enabled = edit;
        _sRemove.Visible = edit;
        _sTests.Visible = _demoMode;
        _logOnButton.Text = _access.CurrentUser is { } u ? $"Log off {u.Name} ({u.Role})" : "Log on";
        _logOnButton.ToolTipText = _access.CurrentUser != null
            ? $"Logs off automatically after {_access.IdleLogOff.TotalMinutes:0} minutes without use"
            : "Log on to change the floor plans";
        if (_slideKey != null && _slide.Width > 0) ShowSlideOut(_slideKey, animate: false);
    }

    private void LogOnOrOff()
    {
        if (_access.CurrentUser != null)
        {
            var name = _access.CurrentUser.Name;
            _access.LogOff();
            SetStatus($"{name} logged off.");
            return;
        }

        if (!_access.HasAccounts)
        {
            // First use: the account made here is the Administrator, then logged on.
            using var setup = new AccountDialog(AccountDialog.Mode.FirstAccount)
            {
                Submit = d => _access.AddUser(d.UserName, d.Password, PlanRole.Administrator)
                              ?? (_access.LogOn(d.UserName, d.Password) ? null : "Could not log on with the new account."),
            };
            if (setup.ShowDialog(FindForm()) == DialogResult.OK)
                SetStatus($"Administrator account {setup.UserName} set up and logged on.  Plan > Accounts adds the engineers.");
            return;
        }

        using var dlg = new AccountDialog(AccountDialog.Mode.LogOn)
        {
            Submit = d => _access.LogOn(d.UserName, d.Password) ? null : "That name and password don’t match an account.",
        };
        if (dlg.ShowDialog(FindForm()) == DialogResult.OK) SetStatus($"{_access.CurrentUser!.Name} logged on.");
    }

    private void ManageAccounts()
    {
        if (!_access.CanManageUsers) { SetStatus("Log on as an Administrator to manage accounts."); return; }
        using var dlg = new AccountsDialog(_access);
        dlg.ShowDialog(FindForm());
    }

    private void ChangeOwnPassword()
    {
        if (_access.CurrentUser is not { } u) return;
        using var dlg = new AccountDialog(AccountDialog.Mode.ChangePassword, u.Name)
        {
            Submit = d => _access.SetPassword(u.Name, d.Password),
        };
        if (dlg.ShowDialog(FindForm()) == DialogResult.OK) SetStatus("Password changed.");
    }

    // ------------------------------------------------------------- device list

    private void BuildList()
    {
        _list.Columns.Add("Device", 96);
        _list.Columns.Add("Location", 160);
        // No Zone column: not needed for placing (Mike, 2026-12-07).  Search still finds by zone.
        _list.Columns.Add("Type", 120);
        _list.RetrieveVirtualItem += (_, e) => e.Item = ListItem(_listRows[e.ItemIndex]);
        _list.ItemDrag += (_, e) =>
        {
            if (_list.SelectedIndices.Count == 0 || !_editButton.Checked || !_access.CanEdit) return;
            var d = _listRows[_list.SelectedIndices[0]];
            _list.DoDragDrop(new DataObject(PlanCanvas.DragFormat, d.Key), DragDropEffects.Copy);
        };
        _list.DoubleClick += async (_, _) =>
        {
            if (_list.SelectedIndices.Count == 0) return;
            var d = _listRows[_list.SelectedIndices[0]];
            if (_placed.TryGetValue(d.Key, out var p)) await GoToDeviceAsync(d.Key, p);
            else ShowSlideOut(d.Key);
        };
        _search.TextChanged += (_, _) => FilterList();
        _unplacedOnly.CheckedChanged += (_, _) => FilterList();

        _split.Panel1.Controls.Add(_list);
        _split.Panel1.Controls.Add(_unplacedOnly);
        _split.Panel1.Controls.Add(_search);
        _split.Panel1.Controls.Add(_listInfo);
    }

    private ListViewItem ListItem(PanelDevice d)
    {
        var item = new ListViewItem(new[] { d.RefText, d.Location, d.DeviceName });
        if (_placed.ContainsKey(d.Key)) item.ForeColor = Color.Gray; // already on a plan
        if (_states.TryGetValue(d.Key, out var s) && s != DeviceState.Normal)
            item.BackColor = AmxSymbols.StateColor(s).ToDrawingColor(70);
        return item;
    }

    private async Task GoToDeviceAsync(string key, PlacedDevice p)
    {
        if (_floor?.Id != p.FloorId)
        {
            var floor = _floors.FirstOrDefault(f => f.Id == p.FloorId);
            if (floor == null) return;
            if (!await ShowFloorAsync(floor)) return;
        }
        if (_plan == null || _floor?.Id != p.FloorId) return;
        _canvas.ZoomTo((float)(p.X - _plan.OriginX), (float)(p.Y - _plan.OriginY));
        ShowSlideOut(key);
    }

    private void FilterList()
    {
        var q = _search.Text.Trim();
        IEnumerable<PanelDevice> rows = _devices.Values;
        if (_unplacedOnly.Checked) rows = rows.Where(d => !_placed.ContainsKey(d.Key));
        if (q.Length > 0)
            rows = rows.Where(d =>
                d.Location.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.ZoneText.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.NodeName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.DeviceName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.RefText.Contains(q, StringComparison.OrdinalIgnoreCase));
        _listRows = rows.ToList();
        _list.VirtualListSize = _listRows.Count;
        _list.Invalidate();
        UpdateListInfo();
    }

    private void UpdateListInfo()
    {
        _listInfo.Text = _config == null
            ? "No panel configuration loaded: Plan > Import panel configuration (SKF or NCF)."
            : $"{_config.SiteName} ({_config.Format})  ·  {_devices.Count:N0} devices on {_config.PanelCount} panels, {_placed.Count:N0} placed  ·  showing {_listRows.Count:N0}";
    }

    private async Task ImportConfigAsync()
    {
        using var dlg = new OpenFileDialog { Filter = PanelConfig.FileFilter, Title = "Import panel configuration" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var path = dlg.FileName;
        // The device list is an AMX backup's: the panel configuration can fill in the
        // types AMX doesn't give (devices AMX only shows inside a zone or area), or
        // replace the list as before.
        if (_config?.Format == "AMX" && !path.EndsWith(".amx", StringComparison.OrdinalIgnoreCase))
        {
            var answer = MessageBox.Show(this,
                $"The device list is from an AMX backup.\n\nYes: keep it, and give the devices AMX doesn’t name their type from {Path.GetFileName(path)}.\n\nNo: switch the device list to {Path.GetFileName(path)}.",
                "Import panel configuration", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (answer == DialogResult.Cancel) return;
            if (answer == DialogResult.Yes) { await FillTypesFromAsync(path); return; }
        }
        if (await LoadConfigAsync(path))
        {
            _repo.SetSetting("ConfigPath", path);
            _repo.SetSetting(TypesFromSetting, "");
            ForgetSymbolChoices();
        }
    }

    // The panel configuration an AMX device list takes its missing types from.
    private const string TypesFromSetting = "TypesFromPath";

    private async Task FillTypesFromAsync(string path)
    {
        SetStatus("Reading " + Path.GetFileName(path) + "...");
        PanelConfig panel;
        try { panel = await Task.Run(() => PanelConfig.Load(path)); }
        catch (Exception ex) { SetStatus("Could not read the panel configuration: " + ex.Message); return; }
        var (agree, compared) = CompareTypes(_devices.Values, panel);
        if (compared >= 10 && agree * 5 < compared * 4 &&
            MessageBox.Show(this,
                $"{Path.GetFileName(path)} may not be this site’s.\n\n" +
                $"Where AMX and the file both give a device’s type, they agree on the kind (detector, call point, sounder) for only {agree} of {compared}.  " +
                "A file from another site still matches node, loop and address, but gives the wrong types.\n\nUse it anyway?",
                "Import panel configuration", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            SetStatus("Device types not changed.");
            return;
        }
        int filled = FillTypes(_devices.Values, panel);
        if (filled == 0)
        {
            // FillTypes has put every device back to AMX's own name.
            _repo.SetSetting(TypesFromSetting, "");
            FilterList();
            RefreshCanvasItems();
            SetStatus($"No devices without a type matched {Path.GetFileName(path)} by node, loop and address (AMX node offset {_nodeOffset}).");
            return;
        }
        _repo.SetSetting(TypesFromSetting, path);
        FilterList();
        RefreshCanvasItems();
        SetStatus($"{filled:N0} devices given their type from {Path.GetFileName(path)}.");
    }

    // Gives AMX devices that AMX doesn't name (no symbol of their own, or only a zone,
    // area or button symbol) their type from the panel configuration, matched on node,
    // loop and address; the configuration's nodes are the panels' own, so the AMX node
    // offset is added.  Returns how many were given one.  (Mike, 2026-12-07.)
    private Dictionary<(int, int, int), PanelDevice> ByAmxPoint(PanelConfig panel)
    {
        var byPoint = new Dictionary<(int, int, int), PanelDevice>();
        foreach (var p in panel.Devices) byPoint.TryAdd((p.Node + _nodeOffset, p.Loop, p.Address), p);
        return byPoint;
    }

    // Whether the panel configuration looks like this site's: of the devices AMX names
    // and the configuration types at the same point, how many agree on the kind.  Most
    // devices are detectors, so another site's file still agrees about half the time
    // (Lambeth's SKF on Exeter: 70 of 124); the right site's should agree on nearly all,
    // so under 80% asks first.  (Mike loaded a different site's SKF onto Exeter,
    // 2026-12-07.)
    private (int Agree, int Compared) CompareTypes(IEnumerable<PanelDevice> amxDevices, PanelConfig panel)
    {
        var byPoint = ByAmxPoint(panel);
        int agree = 0, compared = 0;
        foreach (var d in amxDevices)
        {
            var amx = AmxSymbols.FromAmxName(d.AmxName);
            if (d.Format != "AMX" || amx == AmxSymbol.Unassigned) continue;
            if (!byPoint.TryGetValue((d.Node, d.Loop, d.Address), out var p)) continue;
            var cfg = AmxSymbols.Default(p);
            if (cfg == AmxSymbol.Unassigned) continue;
            compared++;
            if (Kind(cfg) == Kind(amx)) agree++;
        }
        return (agree, compared);
    }

    // Broad kind for that comparison: AMX often draws any detector with one detector
    // symbol, so optical, heat, multi and void count as the same.
    private static int Kind(AmxSymbol s) => s switch
    {
        AmxSymbol.OpticalDetector or AmxSymbol.HeatDetector or AmxSymbol.MultiDetector or AmxSymbol.VoidDetector => 1,
        AmxSymbol.CallPoint => 2,
        AmxSymbol.SounderBase => 3,
        _ => 4,
    };

    private int FillTypes(IEnumerable<PanelDevice> amxDevices, PanelConfig panel)
    {
        var byPoint = ByAmxPoint(panel);
        int filled = 0;
        foreach (var d in amxDevices)
        {
            if (d.Format != "AMX") continue;
            // Start again from AMX's own names, so a second file replaces the first's.
            d.TypeName = d.AmxName;
            d.TypeSymbol = null;
            if (AmxSymbols.FromAmxName(d.AmxName) != AmxSymbol.Unassigned) continue;
            if (!byPoint.TryGetValue((d.Node, d.Loop, d.Address), out var p) || p.DeviceName.Length == 0) continue;
            d.TypeName = p.DeviceName;
            var symbol = AmxSymbols.Default(p);
            d.TypeSymbol = symbol == AmxSymbol.Unassigned ? null : symbol;
            filled++;
        }
        return filled;
    }

    // After an import the devices show as the import has them: a symbol chosen for a
    // device type before (slide-out Symbol box) is forgotten for the types in the new
    // devices, rather than carried over (Mike, 2026-12-07).  Not on start-up, which
    // reloads the same configuration and keeps the choices made since.
    private void ForgetSymbolChoices()
    {
        var codes = _devices.Values.Select(d => d.SymbolCode).Distinct().Where(_symbolMap.ContainsKey).ToList();
        if (codes.Count == 0) return;
        foreach (var c in codes) _symbolMap.Remove(c);
        _repo.ForgetSymbols(codes);
        RefreshCanvasItems();
    }

    // Read fully before anything is swapped in: a file that fails part-way leaves the
    // previous configuration (devices, event routing, list) exactly as it was.
    private async Task<bool> LoadConfigAsync(string path)
    {
        SetStatus("Reading " + Path.GetFileName(path) + "...");
        try
        {
            var config = await Task.Run(() => PanelConfig.Load(path));
            var devices = config.Devices.GroupBy(d => d.Key).ToDictionary(g => g.Key, g => g.First());
            // An AMX device list takes the types AMX doesn't give from the panel
            // configuration chosen for it before.  Not being able to read that file
            // just leaves those devices without a type.
            var typesFrom = config.Format == "AMX" ? _repo.GetSetting(TypesFromSetting) : null;
            if (!string.IsNullOrEmpty(typesFrom) && File.Exists(typesFrom))
            {
                try { FillTypes(devices.Values, await Task.Run(() => PanelConfig.Load(typesFrom))); }
                catch (Exception ex) { Program.LogError(ex, "reading the panel configuration for device types " + typesFrom); }
            }
            _config = config;
            _devices = devices;
            RebuildAmxIndex();
            FilterList();
            RefreshCanvasItems();
            SetStatus("");
            return true;
        }
        catch (Exception ex)
        {
            SetStatus("Could not read the panel configuration: " + ex.Message);
            UpdateListInfo();
            return false;
        }
    }

    private void RebuildAmxIndex()
    {
        _byAmxPoint = new();
        foreach (var d in _devices.Values) _byAmxPoint[(d.Node + NodeOffsetFor(d), d.Loop, d.Address)] = d;
    }

    // Devices read from an AMX backup already carry AMX node numbers; the offset is
    // for panel configurations, whose nodes are the panels' own network addresses.
    private int NodeOffsetFor(PanelDevice d) => d.Format == "AMX" ? 0 : _nodeOffset;

    // ------------------------------------------------------------- AMX import

    // Plan > Import AMX backup: brings an existing AMX site across.  Each graphics
    // page with devices on it becomes a floor (its background picture copied out of
    // the backup), each device is placed where AMX shows it, and the device list
    // becomes the backup's devices.  A device AMX shows on several pages (a zone chart
    // and a floor plan) is placed on the page with the most single-device symbols,
    // which is the detailed floor.  Symbols covering a whole zone aren't placed.
    // Floors already imported from the same picture are reused, not duplicated.
    private async Task ImportAmxBackupAsync()
    {
        using var dlg = new OpenFileDialog { Filter = "AMX backup (*.amx)|*.amx", Title = "Import AMX backup" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        await ImportAmxBackupAsync(dlg.FileName, confirm: true);
    }

    // The import itself, given the file; `confirm` false skips the summary question
    // (tests and the screenshot harness drive it this way).
    internal async Task ImportAmxBackupAsync(string path, bool confirm)
    {
        if (!RequireEdit()) return;
        SetStatus("Reading " + Path.GetFileName(path) + "...");
        UseWaitCursor = true;
        AmxBackup backup;
        try { backup = await Task.Run(() => AmxBackup.Load(path)); }
        catch (Exception ex) { SetStatus("Could not read the AMX backup: " + ex.Message); return; }
        finally { UseWaitCursor = false; }

        // Where each device goes: the page with the most single-device symbols.
        var detail = backup.Pages.ToDictionary(p => p.Number, p => p.Symbols.Count(s => s.Devices.Count == 1));
        var spot = new Dictionary<AmxBackup.Device, (AmxBackup.Page Page, AmxBackup.Symbol Symbol)>();
        foreach (var page in backup.Pages)
            foreach (var s in page.Symbols.Where(s => s.Devices.Count == 1))
            {
                var d = s.Devices[0];
                if (!spot.TryGetValue(d, out var cur) || detail[page.Number] > detail[cur.Page.Number])
                    spot[d] = (page, s);
            }
        if (spot.Count == 0) { SetStatus($"{Path.GetFileName(path)} has no devices on its graphics pages."); return; }
        // Every page with a picture becomes a floor, so AMX's buttons and links between
        // pages (overviews, Next, Area A...) all have somewhere to go.
        var pages = backup.Pages.Where(p => !string.IsNullOrWhiteSpace(p.Background)).OrderBy(p => p.Number).ToList();

        int deviceCount = backup.Pages.SelectMany(p => p.Symbols).SelectMany(s => s.Devices).Distinct().Count();
        if (confirm && MessageBox.Show(this,
                $"{Path.GetFileName(path)}: {pages.Count} graphics pages become floors, numbered as in AMX, with their buttons and links.\n\n" +
                $"{spot.Count:N0} devices are placed where AMX shows them.\n\n" +
                $"The device list switches to the backup’s {deviceCount:N0} devices.  Floors already set up are kept.",
                "Import AMX backup", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) { SetStatus(""); return; }

        // Pictures go next to the database, in a folder per backup.
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AmxEventsFormPoc", "AmxImport", Path.GetFileNameWithoutExtension(path));
        SetStatus("Copying the page pictures out of the backup...");
        UseWaitCursor = true;
        List<(AmxBackup.Page Page, string File, string Hash, int Width, int Height)> extracted;
        try
        {
            extracted = await Task.Run(() => pages.Select(p =>
            {
                // A page whose picture is missing or unreadable is left out, not the import.
                try
                {
                    var file = AmxBackup.ExtractBackground(path, p.Background, folder);
                    using var codec = SKCodec.Create(file);
                    return codec == null ? default : (p, file, FileHash(file), codec.Info.Width, codec.Info.Height);
                }
                catch (FileNotFoundException) { return default; }
            }).Where(x => x.p != null).ToList());
            if (extracted.Count == 0) throw new InvalidDataException("The backup has no page pictures.");
        }
        catch (Exception ex) { SetStatus("Could not copy the pictures: " + ex.Message); return; }
        finally { UseWaitCursor = false; }

        // AMX's own symbol pictures, so devices show as they do in AMX rather than as "?".
        // Not being able to copy them doesn't stop the import: devices then show as "?".
        var symbolsFolder = Path.Combine(folder, "Symbols");
        int symbolCount = 0;
        try
        {
            var numbers = backup.Pages.SelectMany(p => p.Symbols).Select(s => s.Number).ToList();
            symbolCount = await Task.Run(() => AmxBackup.ExtractSymbols(path, numbers, symbolsFolder));
            _repo.SetSetting(AmxSymbolsSetting, symbolsFolder);
            ResetAmxImages();
        }
        catch (Exception ex) { Program.LogError(ex, "copying the AMX symbols"); }

        // A page's name: the label most used by the symbols that link to it ("Harrison
        // Building"), else its picture's file name ("EU-IC-Grd-Left").
        var named = backup.Pages.SelectMany(p => p.Symbols)
            .Where(s => s.LinkPage > 0 && s.Label.Length > 0 && s.Label.All(c => c >= ' ' && c < 127) && !s.Label.StartsWith('"')
                        && !AmxBackup.ZoneLabel.IsMatch(s.Label))   // zone labels name a zone, not the page
            .GroupBy(s => s.LinkPage)
            .ToDictionary(g => g.Key, g => g.GroupBy(s => s.Label.Trim()).OrderByDescending(x => x.Count()).First().Key);

        var known = await KnownFloorsAsync();
        var floorFor = new Dictionary<int, (PlanFloor Floor, int Height)>();
        int added = 0, reused = 0;
        foreach (var (page, file, hash, _, height) in extracted)
        {
            var floor = known.FirstOrDefault(f => f.FileHash.Equals(hash, StringComparison.OrdinalIgnoreCase));
            if (floor != null)
            {
                reused++;
                floor.DwgPath = file;
                // Earlier imports named floors "Name (page 61)" or "61 - Name" by entry
                // number; now by the number AMX lists the page under, "62 - Name".
                var old = System.Text.RegularExpressions.Regex.Match(floor.Name, @"^(?:\d+ - )?(.*?)(?: \(page \d+\))?$");
                if (old.Success && (floor.Name.Contains(" (page ") || System.Text.RegularExpressions.Regex.IsMatch(floor.Name, @"^\d+ - ")))
                    floor.Name = $"{page.ListNumber} - {old.Groups[1].Value}";
                _repo.SaveFloor(floor);
            }
            else
            {
                var name = $"{page.ListNumber} - " + (named.TryGetValue(page.Number, out var n) ? n : Path.GetFileNameWithoutExtension(page.Background));
                floor = new PlanFloor { Name = UniqueFloorName(name), DwgPath = file, FileHash = hash };
                _repo.SaveFloor(floor);
                known.Add(floor);
                added++;
            }
            floorFor[page.Number] = (floor, height);
        }

        // The device list first, so the placements have devices to show.  An import shows
        // the devices as AMX has them: the panel configuration types were filled in from
        // is dropped, even for the same backup, so a wrong file is undone by importing
        // again (Mike, 2026-12-07).
        _repo.SetSetting(TypesFromSetting, "");
        if (await LoadConfigAsync(path)) { _repo.SetSetting("ConfigPath", path); ForgetSymbolChoices(); }

        // Placed at the symbol's centre, at the screen scaling the pages were laid out
        // at (AmxBackup.DetectScale).  AMX measures y down from the top of the picture,
        // the plan measures it up from the bottom.
        float scale = AmxBackup.DetectScale(extracted.Select(e => (e.Page, e.Width, e.Height)));
        var placements = spot.Select(kv =>
        {
            var (floor, height) = floorFor[kv.Value.Page.Number];
            return new PlacedDevice(floor.Id, kv.Key.Node, kv.Key.Loop, kv.Key.Address,
                kv.Value.Symbol.CentreX * scale, height - kv.Value.Symbol.CentreY * scale);
        }).ToList();
        // On the UI thread, like every other use of the database connection: SQLite
        // connections aren't safe to share across threads, and alarms arriving during
        // a background write could fail or stall.  Placing a whole site takes well
        // under a second.
        _repo.PlaceDevices(placements);
        await Task.Yield();
        _placed = _repo.GetPlacedDevices().ToDictionary(p => p.Key);

        // AMX's buttons and link symbols, per floor, so the pages work as they do in AMX.
        int linkCount = 0;
        try
        {
            var buttons = await Task.Run(() => AmxBackup.ReadButtons(path));
            var controls = await Task.Run(() => AmxBackup.ReadControlsFile(path));
            var placedSpots = new HashSet<AmxBackup.Symbol>(spot.Values.Select(v => v.Symbol), ReferenceEqualityComparer.Instance);
            var links = new Dictionary<string, List<LinkDef>>();
            foreach (var (page, (floor, height)) in floorFor)
            {
                long FloorOf(int target) => floorFor.TryGetValue(target, out var t) ? t.Floor.Id : 0;
                var list = new List<LinkDef>();
                foreach (var b in buttons.GetValueOrDefault(page) ?? new())
                {
                    float x = b.Left / (float)AmxBackup.TwipsPerPixel * scale, y = b.Top / (float)AmxBackup.TwipsPerPixel * scale;
                    float w = b.Width / (float)AmxBackup.TwipsPerPixel * scale, h = b.Height / (float)AmxBackup.TwipsPerPixel * scale;
                    list.Add(new LinkDef(x, height - y - h, w, h, b.Caption, b.Fore, b.Back, b.Appearance, b.FontName,
                        b.FontSize * 96f / 72f * scale, b.Bold, 0, b.Kind == 1 ? FloorOf(b.Target) : 0)
                    {
                        Control = b.Kind == 2 && controls != null
                            ? AmxBackup.ReadControl(controls, b.Target).Select(a => new[] { a.Code, a.Node, a.Loop, a.Address }).ToList()
                            : null,
                    });
                }
                foreach (var sym in backup.Pages.First(p => p.Number == page).Symbols)
                {
                    // A symbol that links to another page and isn't where one of its
                    // devices is placed: AMX's Home, building and area links.
                    if (sym.LinkPage <= 0 || placedSpots.Contains(sym)) continue;
                    float x = sym.Left / (float)AmxBackup.TwipsPerPixel * scale, y = sym.Top / (float)AmxBackup.TwipsPerPixel * scale;
                    float w = sym.Width / (float)AmxBackup.TwipsPerPixel * scale, h = sym.Height / (float)AmxBackup.TwipsPerPixel * scale;
                    list.Add(new LinkDef(x, height - y - h, w, h, "", 0, 0, 0, "Arial", 0, false, sym.Number, FloorOf(sym.LinkPage)));
                }
                if (list.Count > 0) { links[floor.Id.ToString()] = list; linkCount += list.Count; }
            }
            var linksFile = Path.Combine(folder, AmxLinksFile);
            File.WriteAllText(linksFile, System.Text.Json.JsonSerializer.Serialize(links));
            _repo.SetSetting(AmxLinksSetting, linksFile);
            _amxLinks = null;
        }
        catch (Exception ex) { Program.LogError(ex, "reading the AMX buttons"); }

        RefreshFloorBox();
        FilterList();
        var first = floorFor.Values.Select(v => v.Floor).OrderByDescending(f => _placed.Values.Count(p => p.FloorId == f.Id)).First();
        await ShowFloorAsync(first);
        SetStatus($"Imported {Path.GetFileName(path)}: {added} floors added" + (reused > 0 ? $", {reused} updated" : "") +
                  $", {placements.Count:N0} devices placed as laid out at {scale:P0} screen scaling, with AMX’s own symbols ({symbolCount} of them) and {linkCount} buttons and links.");
    }

    // -------------------------------------------------------------- placement

    private void OnDeviceDropped(string key, float x, float y)
    {
        if (!RequireEdit()) return;
        if (_floor == null || _plan == null || !_devices.TryGetValue(key, out var d)) return;
        var placed = new PlacedDevice(_floor.Id, d.Node, d.Loop, d.Address, x + _plan.OriginX, y + _plan.OriginY);
        _repo.PlaceDevice(placed);
        _placed[key] = placed;
        RefreshCanvasItems();
        _canvas.SelectedKey = key;
        if (_unplacedOnly.Checked) FilterList(); else { _list.Invalidate(); UpdateListInfo(); }
    }

    private void OnDeviceMoved(string key, float x, float y)
    {
        // Logged off mid-drag: put the device back where it was saved.
        if (!RequireEdit()) { RefreshCanvasItems(); return; }
        if (_floor == null || _plan == null || !_placed.TryGetValue(key, out var p)) return;
        var moved = p with { FloorId = _floor.Id, X = x + _plan.OriginX, Y = y + _plan.OriginY };
        _repo.PlaceDevice(moved);
        _placed[key] = moved;
    }

    private AmxSymbol SymbolFor(PanelDevice d) =>
        _symbolMap.TryGetValue(d.SymbolCode, out var s) ? s : AmxSymbols.Default(d);

    // ------------------------------------------------------------ AMX symbols

    // AMX's buttons and link symbols per floor (floor id -> list), from an AMX import.
    public sealed record LinkDef(float X, float Y, float Width, float Height, string Caption, int Fore, int Back, int Style,
                                 string FontName, float FontSize, bool Bold, int Symbol, long Target)
    {
        // A control button's actions: code, node, loop, address (AmxBackup.ReadControl).
        public List<int[]>? Control { get; init; }
    }

    // An AMX control button was clicked: its caption and actions.  The host decides
    // what happens (MainForm.Controls.cs).
    public event Action<string, IReadOnlyList<int[]>>? ControlRequested;

    // AMX's control action codes for one device (Controls.vld; MainForm.Controls).
    private const int DisableDeviceAction = 108, EnableDeviceAction = 109;

    // Right-clicking a device on the plan opens AMX's isolation box: Disable Input,
    // Enable Input, Close (Mike's AMX screenshot, 2026-12-07).  AMX opens it with a
    // double-click; here a click opens the side panel, so it's a right-click.  Open
    // to every user, as in AMX (Mike).  A choice goes the same
    // way as an AMX control button (ControlRequested), so demo mode acts it out and
    // live sends it to the panel (MainForm.Controls).
    private void ShowIsolationBox(string key)
    {
        if (!_devices.TryGetValue(key, out var d)) return;
        int node = d.Node + NodeOffsetFor(d);
        string point = $"{node}-{d.Loop}-{d.Address}";
        int? action = null;

        using var box = new Form
        {
            Text = "Isolation - " + point,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false,
            // The main window is TopMost: without this the box went behind it and,
            // being modal, left the app looking locked up (Mike, 2026-12-07).
            TopMost = true,
            BackColor = Color.FromArgb(0xC0, 0xC0, 0x00),   // AMX's olive
            AutoScaleMode = AutoScaleMode.Dpi,
            ClientSize = new Size(300, 210),
            Font = new Font("Segoe UI", 11f),
        };
        Button Make(string text, int y, int width) => new()
        {
            Text = text, Width = width, Height = 40, Top = y, Left = (300 - width) / 2,
            BackColor = SystemColors.Control, UseVisualStyleBackColor = true,
        };
        var disable = Make("Disable Input", 18, 240);
        var enable = Make("Enable Input", 70, 240);
        var line = new Label { Top = 124, Left = 30, Width = 240, Height = 2, BorderStyle = BorderStyle.Fixed3D };
        var close = Make("Close", 146, 120);
        disable.Click += (_, _) => { action = DisableDeviceAction; box.Close(); };
        enable.Click += (_, _) => { action = EnableDeviceAction; box.Close(); };
        close.Click += (_, _) => box.Close();
        box.CancelButton = close;
        box.Controls.AddRange(new Control[] { disable, enable, line, close });
        box.ShowDialog(FindForm());

        if (action is { } a)
            ControlRequested?.Invoke((a == DisableDeviceAction ? "Disable Input " : "Enable Input ") + point,
                new[] { new[] { a, node, d.Loop, d.Address } });
    }

    // A device's name for a control's confirm box: its location, else its AMX point.
    public string Describe(int node, int loop, int address) =>
        _byAmxPoint.TryGetValue((node, loop, address), out var d) && d.Location.Length > 0
            ? $"N{node} L{loop} D{address} ({d.Location})" : $"N{node} L{loop} D{address}";

    // The name of an AMX node (Nodes.dat), for zone controls.
    public string NodeName(int node) =>
        _devices.Values.FirstOrDefault(d => d.Node + NodeOffsetFor(d) == node && d.NodeName.Length > 0)?.NodeName ?? "";
    public const string AmxLinksSetting = "AmxLinks";
    private const string AmxLinksFile = "links.json";
    private Dictionary<string, List<LinkDef>>? _amxLinks;

    private IEnumerable<PlotLink> LinksFor(long floorId)
    {
        if (_amxLinks == null)
        {
            _amxLinks = new();
            try
            {
                var file = _repo.GetSetting(AmxLinksSetting);
                if (!string.IsNullOrEmpty(file) && File.Exists(file))
                    _amxLinks = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, List<LinkDef>>>(File.ReadAllText(file)) ?? new();
            }
            catch (Exception ex) { Program.LogError(ex, "reading the AMX buttons"); }
        }
        if (!_amxLinks.TryGetValue(floorId.ToString(), out var list)) yield break;
        foreach (var l in list)
            yield return new PlotLink
            {
                Rect = new SKRect(l.X, l.Y, l.X + l.Width, l.Y + l.Height),
                Caption = l.Caption,
                Fore = VbColour(l.Fore), Back = VbColour(l.Back), Style = l.Style,
                FontName = l.FontName, FontSize = l.FontSize, Bold = l.Bold,
                Image = l.Symbol > 0 ? SymbolPicture(l.Symbol) : null,
                Target = _floors.Any(f => f.Id == l.Target) ? l.Target : 0,
                Control = l.Control,
            };
    }

    // VB colour numbers are red + green*256 + blue*65536.
    private static SKColor VbColour(int c) => new((byte)(c & 0xFF), (byte)((c >> 8) & 0xFF), (byte)((c >> 16) & 0xFF));

    // An AMX symbol's normal picture, by symbol id.
    private SKImage? SymbolPicture(int id)
    {
        _amxSymbolsFolder ??= _repo.GetSetting(AmxSymbolsSetting) ?? "";
        if (_amxSymbolsFolder.Length == 0) return null;
        if (_amxSymbolMap == null) AmxImages(new PanelDevice { Format = "AMX", DeviceId = id }, DeviceState.Normal);
        return _amxSymbolMap != null && _amxSymbolMap.TryGetValue(id.ToString(), out var pictures) ? Picture(pictures.GetValueOrDefault("Normal")) : null;
    }

    // Where an AMX backup's symbol pictures were copied to (Plan > Import AMX backup).
    public const string AmxSymbolsSetting = "AmxSymbols";
    private string? _amxSymbolsFolder;
    // Symbol id -> state ("Normal", "Alarm", "PreAlarm", "Fault", "Disabled") -> picture
    // file, from symbols.json in that folder.  Null until read.
    private Dictionary<string, Dictionary<string, string>>? _amxSymbolMap;
    private readonly Dictionary<string, SKImage?> _amxImages = new(StringComparer.OrdinalIgnoreCase);

    private void ResetAmxImages()
    {
        foreach (var img in _amxImages.Values) img?.Dispose();
        _amxImages.Clear();
        _amxSymbolsFolder = null;
        _amxSymbolMap = null;
    }

    // A device from an AMX backup is drawn with AMX's own pictures: its symbol's
    // normal picture, and in an alarm, fault or disablement that state's picture,
    // alternating with the normal one as AMX does.  Unless a symbol has been chosen
    // for it here (choosing Unassigned goes back to AMX's).  Nulls mean the plan's own
    // symbol is drawn instead.
    // `Amx` says the device is drawn AMX's way, so with no normal picture it shows
    // nothing until something happens, as in AMX (hotspots and highlight areas).
    private (SKImage? Normal, SKImage? State, bool Amx) AmxImages(PanelDevice d, DeviceState state)
    {
        if (d.Format != "AMX" || d.DeviceId <= 0) return (null, null, false);
        if (_symbolMap.TryGetValue(d.SymbolCode, out var chosen) && chosen != AmxSymbol.Unassigned) return (null, null, false);
        _amxSymbolsFolder ??= _repo.GetSetting(AmxSymbolsSetting) ?? "";
        if (_amxSymbolsFolder.Length == 0) return (null, null, false);
        if (_amxSymbolMap == null)
        {
            _amxSymbolMap = new();
            try
            {
                var json = Path.Combine(_amxSymbolsFolder, AmxBackup.SymbolsMapFile);
                if (File.Exists(json))
                    _amxSymbolMap = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(json)) ?? new();
            }
            catch (Exception ex) { Program.LogError(ex, "reading the AMX symbol list"); }
        }
        // An import from before symbols.json: the picture named after the id.
        if (!_amxSymbolMap.TryGetValue(d.DeviceId.ToString(), out var pictures))
            pictures = new() { ["Normal"] = AmxBackup.SymbolExtensions.Select(x => $"S{d.DeviceId:00000}.{x}").FirstOrDefault(n => File.Exists(Path.Combine(_amxSymbolsFolder, n))) ?? "" };
        var normal = Picture(pictures.GetValueOrDefault("Normal"));
        var active = state switch
        {
            DeviceState.Alarm => "Alarm",
            DeviceState.PreAlarm => "PreAlarm",
            DeviceState.Fault => "Fault",
            DeviceState.Disabled => "Disabled",
            _ => null,
        };
        var stateImage = active == null ? null : Picture(pictures.GetValueOrDefault(active));
        return (normal, stateImage, true);
    }

    private SKImage? Picture(string? file)
    {
        if (string.IsNullOrEmpty(file) || _amxSymbolsFolder == null) return null;
        if (_amxImages.TryGetValue(file, out var cached)) return cached;
        SKImage? image = null;
        var path = Path.Combine(_amxSymbolsFolder, Path.GetFileName(file));
        try
        {
            // Read into memory, not mapped, so the file isn't held open (ImagePlan.Load).
            if (File.Exists(path)) { using var data = SKData.CreateCopy(File.ReadAllBytes(path)); image = data == null ? null : SKImage.FromEncodedData(data); }
        }
        catch (Exception ex) { Program.LogError(ex, "reading AMX symbol " + path); }
        _amxImages[file] = image;
        return image;
    }

    private void RefreshCanvasItems()
    {
        if (_deferRefresh) { _refreshPending = true; return; }
        if (_floor == null || _plan == null) { _canvas.SetLinks(Array.Empty<PlotLink>()); _canvas.SetItems(Array.Empty<PlotItem>()); return; }
        var items = new List<PlotItem>();
        foreach (var p in _placed.Values.Where(p => p.FloorId == _floor.Id))
        {
            if (!_devices.TryGetValue(p.Key, out var d)) continue; // not in the loaded configuration
            items.Add(new PlotItem
            {
                Key = p.Key,
                X = (float)(p.X - _plan.OriginX),
                Y = (float)(p.Y - _plan.OriginY),
                Symbol = SymbolFor(d),
                State = _states.TryGetValue(p.Key, out var s) ? s : DeviceState.Normal,
            });
        }
        foreach (var item in items)
            if (_devices.TryGetValue(item.Key, out var dev)) (item.Image, item.StateImage, item.AmxStyle) = AmxImages(dev, item.State);
        _canvas.SetLinks(LinksFor(_floor.Id).ToList());
        _canvas.SetItems(items);
        _list.Invalidate();
    }

    // -------------------------------------------------------------- slide-out

    private void BuildSlideOut()
    {
        foreach (AmxSymbol s in Enum.GetValues<AmxSymbol>()) _sSymbol.Items.Add(new SymbolChoice(s));
        _sSymbol.SelectionChangeCommitted += (_, _) =>
        {
            if (_slideKey == null || !_devices.TryGetValue(_slideKey, out var d) || _sSymbol.SelectedItem is not SymbolChoice c) return;
            if (!RequireEdit()) { ShowSlideOut(_slideKey, animate: false); return; }
            // One choice sets the symbol for every device with this panel device code,
            // so the site's symbols are mapped in a handful of clicks.
            _symbolMap[d.SymbolCode] = c.Symbol;
            _repo.SetSymbol(d.SymbolCode, c.Symbol);
            RefreshCanvasItems();
            ShowSlideOut(_slideKey, animate: false);
        };
        _sClose.Click += (_, _) => HideSlideOut();
        _sRemove.Click += (_, _) =>
        {
            if (_slideKey == null || !_devices.TryGetValue(_slideKey, out var d) || !RequireEdit()) return;
            _repo.RemoveDevice(d.Node, d.Loop, d.Address);
            _placed.Remove(_slideKey);
            RefreshCanvasItems();
            FilterList();
            HideSlideOut();
        };
        _sButtons.Controls.AddRange(new Control[] { _sClose, _sRemove });
        _sTestFire.Click += (_, _) => RaiseTest(FireInputType);
        _sTestFault.Click += (_, _) => RaiseTest(FaultInputType);
        _sTests.Controls.AddRange(new Control[] { _sTestFault, _sTestFire });

        // Docked controls stack in reverse order of adding: last added sits on top.
        _slide.Controls.Add(_sEvents);
        _slide.Controls.Add(_sEventsLabel);
        _slide.Controls.Add(_sSymbolNote);
        _slide.Controls.Add(_sSymbol);
        _slide.Controls.Add(_sSymbolLabel);
        _slide.Controls.Add(_sDetails);
        _slide.Controls.Add(_sState);
        _slide.Controls.Add(_sTitle);
        _slide.Controls.Add(_sTests);
        _slide.Controls.Add(_sButtons);

        _slideTimer.Tick += (_, _) =>
        {
            int step = Math.Max(12, Math.Abs(_slideTarget - _slide.Width) / 3);
            _slide.Width = _slide.Width < _slideTarget ? Math.Min(_slideTarget, _slide.Width + step) : Math.Max(_slideTarget, _slide.Width - step);
            if (_slide.Width == _slideTarget) _slideTimer.Stop();
        };
    }

    private void ShowSlideOut(string key, bool animate = true)
    {
        if (!_devices.TryGetValue(key, out var d)) return;
        _slideKey = key;
        _canvas.SelectedKey = key;

        _sTitle.Text = string.IsNullOrEmpty(d.Location) ? d.RefText : d.Location;
        var state = _states.TryGetValue(key, out var s) ? s : DeviceState.Normal;
        _sState.Text = state switch
        {
            DeviceState.Alarm => "FIRE ALARM",
            DeviceState.PreAlarm => "PRE-ALARM",
            DeviceState.Fault => "FAULT",
            DeviceState.Disabled => "DISABLED",
            _ => "Normal",
        };
        _sState.BackColor = state == DeviceState.Normal ? Theme.NormalState : AmxSymbols.StateColor(state).ToDrawingColor(255);
        _sState.ForeColor = state is DeviceState.Alarm or DeviceState.Disabled ? Color.White
                         : state == DeviceState.Normal ? Theme.Text : Color.Black;

        _sDetails.Text =
            $"AMX point   N{d.Node + NodeOffsetFor(d)} L{d.Loop} D{d.Address}\n" +
            $"Panel       {d.Node}  {d.NodeName}\n" +
            $"Zone        {d.Zone}  {d.ZoneText}\n" +
            $"Type        {DeviceTypeText(d)}\n" +
            $"Device code {d.CodeText}\n" +
            (_placed.TryGetValue(key, out var p) ? $"Plan        {_floors.FirstOrDefault(f => f.Id == p.FloorId)?.Name}" : "Plan        not placed yet");

        var symbol = SymbolFor(d);
        _sSymbol.SelectedItem = _sSymbol.Items.Cast<SymbolChoice>().First(c => c.Symbol == symbol);
        int sameCode = _devices.Values.Count(x => x.SymbolCode == d.SymbolCode);
        _sSymbolNote.Text = $"Applies to all {sameCode:N0} devices with {d.Format} device code {d.DeviceId}" +
                            (d.DeviceName.Length > 0 ? $" ({d.DeviceName})." : ".");
        _sRemove.Visible = _placed.ContainsKey(key) && _access.CanEdit;
        _sTests.Visible = _demoMode;

        _sEvents.Items.Clear();
        if (_recent.TryGetValue(key, out var events))
            foreach (var e in events)
                _sEvents.Items.Add($"{e.ReceivedLocal:dd/MM HH:mm:ss}  {(e.On ? "ON " : "off")}  {e.Type}  {e.CombinedText}");
        else
            _sEvents.Items.Add("No events since the app started.");

        _slideTarget = 320;
        if (animate && _slide.Width < _slideTarget) _slideTimer.Start(); else _slide.Width = _slideTarget;
    }

    // "input + output, 3 channels".  An NCF doesn't record input/output, so it shows
    // just the channels, or "not given".
    private static string DeviceTypeText(PanelDevice d)
    {
        var parts = new List<string>();
        if (d.DeviceName.Length > 0) parts.Add(d.DeviceName);
        var io = string.Join(" + ", new[] { d.IsInput ? "input" : null, d.IsOutput ? "output" : null }.Where(x => x != null));
        if (io.Length > 0) parts.Add(io);
        if (d.Channels > 1) parts.Add($"{d.Channels} channels");
        return parts.Count > 0 ? string.Join(", ", parts) : "not given";
    }

    private void HideSlideOut()
    {
        _slideKey = null;
        _canvas.SelectedKey = null;
        _slideTarget = 0;
        _slideTimer.Start();
    }

    private sealed record SymbolChoice(AmxSymbol Symbol)
    {
        public override string ToString() => AmxSymbols.Label(Symbol);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _slideTimer.Dispose(); _access.Dispose(); }
        base.Dispose(disposing);
    }
}

internal static class SkColorExtensions
{
    public static Color ToDrawingColor(this SKColor c, byte alpha) => Color.FromArgb(alpha, c.Red, c.Green, c.Blue);
}
