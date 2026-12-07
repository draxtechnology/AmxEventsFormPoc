using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using AmxEventsFormPoc.FloorPlan;
using AmxEventsFormPoc.Models;
using AmxEventsFormPoc.Services;
using Microsoft.VisualBasic;

namespace AmxEventsFormPoc;

public partial class MainForm : Form
{
    // POC-level only: this proves the database is genuinely encrypted (see
    // EventsRepository.Initialize/SetKey/Rekey) so it's demonstrable today, but a fixed
    // string in source code is readable by anyone with the built .exe (or this file) —
    // it is NOT where a real deployment's key should live. Before this goes near real
    // site data, move it to something per-install and not shipped in the binary, e.g.
    // Windows DPAPI (System.Security.Cryptography.ProtectedData) writing a generated
    // key out to a file under LocalApplicationData the first time the app runs, or the
    // Windows Credential Manager.
    private const string EventsDbEncryptionKey = "Drax-AmxEventsFormPoc-POC-Key-Change-Me";

    private readonly List<DraxEventRow> _allEvents = new();
    private readonly BindingList<DraxEventRow> _visibleEvents = new();
    private MqttEventsClient _mqtt = null!; // not readonly — assigned in OnLoad, not the constructor
    private EventsRepository _repo = null!; // not readonly — assigned in OnLoad, not the constructor

    // --- History page: a second "page" that swaps into the same space eventsGrid
    //     occupies, rather than a separate window — btHistory hides eventsGrid and
    //     shows this instead; btBack swaps back. Built entirely in code, same as
    //     eventsGrid's own columns, and for the same reason (see the comment on
    //     ConfigureEventsGridColumns below). ---
    private readonly Panel pnlHistoryPage = new() { Dock = DockStyle.Fill, Visible = false };
    private readonly Panel pnlHistoryFilter = new() { Dock = DockStyle.Top, Height = 50 };
    private readonly DataGridView historyGrid = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AutoGenerateColumns = false,
        RowHeadersWidth = 25,
    };
    private readonly Label lblHistoryFrom = new() { Text = "From", AutoSize = true, Location = new Point(10, 16) };
    private readonly DateTimePicker dtHistoryFrom = new()
    {
        Format = DateTimePickerFormat.Short,
        Location = new Point(50, 12),
        Size = new Size(120, 23),
        Value = DateTime.Today.AddDays(-7),
    };
    private readonly Label lblHistoryTo = new() { Text = "To", AutoSize = true, Location = new Point(186, 16) };
    private readonly DateTimePicker dtHistoryTo = new()
    {
        Format = DateTimePickerFormat.Short,
        Location = new Point(210, 12),
        Size = new Size(120, 23),
        Value = DateTime.Today,
    };
    private readonly Button btHistorySearch = new() { Text = "Search", Location = new Point(346, 11), Size = new Size(90, 25) };
    private readonly Label lblHistoryCount = new() { AutoSize = true, Location = new Point(452, 16) };
    private readonly BindingList<DraxEventRow> _historyRows = new();

    // --- Floor plan page: a third page alongside Events and History (FloorPlan/).
    //     Undock moves it into its own window for a second screen; closing that
    //     window docks it back. ---
    private FloorPlanRepository _planRepo = null!;
    private FloorPlanPage _planPage = null!;
    // Sounds at the desk for fire, pre-alarm, faults and resets (Services/AlarmSounds.cs).
    private AlarmSounds _sounds = null!;
    private readonly Button btSilence = new()
    {
        Text = "Silence", AutoSize = true, Visible = false, BackColor = Color.Firebrick, ForeColor = Color.White,
        FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 9f, FontStyle.Bold), Margin = new Padding(0, 2, 12, 2),
    };
    private Form? _planWindow;
    private readonly Button btPlan = new();

    private readonly DataGridViewTextBoxColumn hColDate = new();
    private readonly DataGridViewTextBoxColumn hColTime = new();
    private readonly DataGridViewTextBoxColumn hColType = new();
    private readonly DataGridViewTextBoxColumn hColAmxRef = new();
    private readonly DataGridViewTextBoxColumn hColInputType = new();
    private readonly DataGridViewTextBoxColumn hColText = new();

    // eventsGrid's own columns — built here in code rather than in
    // MainForm.Designer.cs, and instantiated up front so ConfigureEventsGridColumns()
    // below can be called from the constructor. See the comment on eventsGrid in
    // MainForm.Designer.cs for why: this exact set of columns has twice now been
    // silently dropped by a Designer resave triggered by an unrelated edit, so it no
    // longer lives anywhere the Designer can touch it.
    private readonly DataGridViewTextBoxColumn colDate = new();
    private readonly DataGridViewTextBoxColumn colTime = new();
    private readonly DataGridViewTextBoxColumn colType = new();
    private readonly DataGridViewTextBoxColumn colAmxRef = new();
    private readonly DataGridViewTextBoxColumn colInputType = new();
    private readonly DataGridViewTextBoxColumn colText = new();

    public MainForm()
    {
        InitializeComponent();

        // Safe, side-effect-free — always runs, including at design time. Everything
        // else (images loaded from disk, MQTT, the database, the keyboard hook, data
        // binding) is deliberately NOT here — it's in OnLoad below instead. Checking
        // DesignMode in the constructor itself is unreliable (the Designer hasn't
        // finished "siting" the control yet at this point), which is exactly the
        // problem we hit: the old "if (IsDesignTime) return;" check in this
        // constructor never actually evaluated true, even when genuinely running
        // inside the Designer, so the image-loading code below used to run anyway and
        // throw (relative paths don't resolve the same way in the Designer's own
        // process), aborting the constructor before the grid ever got its columns.
        // DesignMode becomes reliable once we're in OnLoad instead, because by then
        // the Designer has finished siting the control.
        ConfigureEventsGridColumns();
        eventsGrid.AutoGenerateColumns = false;
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);

        TopMost = true;

        var bmp = IconImage("Events.png");
        bmp.MakeTransparent(Color.White);
        btEvents.Image = bmp;
        btEvents.FlatStyle = FlatStyle.Flat;
        btEvents.FlatAppearance.BorderSize = 0;
        btEvents.BackColor = Color.Transparent;
        btEvents.Text = "\nEvents";
        btEvents.TextAlign = ContentAlignment.BottomCenter;
        btEvents.TextImageRelation = TextImageRelation.ImageAboveText;
        btEvents.FlatAppearance.MouseOverBackColor = Color.FromArgb(210, 209, 198);
        btEvents.FlatAppearance.MouseDownBackColor = Color.FromArgb(190, 189, 178);

        bmp = IconImage("History.png");
        bmp.MakeTransparent(Color.White);
        btHistory.Image = bmp;
        btHistory.FlatStyle = FlatStyle.Flat;
        btHistory.FlatAppearance.BorderSize = 0;
        btHistory.BackColor = Color.Transparent;
        btHistory.Text = "\nHistory";
        btHistory.TextAlign = ContentAlignment.BottomCenter;
        btHistory.TextImageRelation = TextImageRelation.ImageAboveText;
        btHistory.FlatAppearance.MouseOverBackColor = Color.FromArgb(210, 209, 198);
        btHistory.FlatAppearance.MouseDownBackColor = Color.FromArgb(190, 189, 178);

        // Make the button wide enough for its text at any scaling
        Size textSize = TextRenderer.MeasureText(btHistory.Text, btHistory.Font);
        btHistory.Width = Math.Max(btHistory.Width, Math.Max(bmp.Width, textSize.Width) + 12);

        bmp = IconImage("Back.png");
        bmp.MakeTransparent(Color.White);
        btBack.Image = bmp;
        btBack.FlatStyle = FlatStyle.Flat;
        btBack.FlatAppearance.BorderSize = 0;
        btBack.BackColor = Color.Transparent;
        btBack.Text = "\nBack";
        btBack.FlatAppearance.MouseOverBackColor = Color.FromArgb(210, 209, 198);
        btBack.FlatAppearance.MouseDownBackColor = Color.FromArgb(190, 189, 178);
        btBack.Click += (_, _) => ShowEventsPage(); // only meaningful action it has right now: leave the History page
        btEvents.Click += (_, _) => ShowEventsPage();

        bmp = IconImage("Forward.png");
        bmp.MakeTransparent(Color.White);
        btForward.Image = bmp;
        btForward.FlatStyle = FlatStyle.Flat;
        btForward.FlatAppearance.BorderSize = 0;
        btForward.BackColor = Color.Transparent;
        btForward.Text = "\nForward";
        btForward.TextAlign = ContentAlignment.BottomCenter;
        btForward.TextImageRelation = TextImageRelation.ImageAboveText;
        btForward.FlatAppearance.MouseOverBackColor = Color.FromArgb(210, 209, 198);
        btForward.FlatAppearance.MouseDownBackColor = Color.FromArgb(190, 189, 178);

        // Make the button wide enough for its text at any scaling
        textSize = TextRenderer.MeasureText(btForward.Text, btForward.Font);
        btForward.Width = Math.Max(btForward.Width, Math.Max(bmp.Width, textSize.Width) + 12);

        // Force the Dock stacking order every time, regardless of whatever order
        // a Designer resave happened to leave the Controls.Add(...) calls in:
        // eventsGrid (Fill) has to be "furthest back" so it fills whatever space
        // is left over; pnlToolbar and pnlStatus dock outward from the top, with
        // pnlStatus outermost (drawn at the very top), and pnlFooter docks
        // outward from the bottom, at the very bottom edge. If that relative
        // order ever gets scrambled, one of the docked panels can end up
        // rendered over the grid's edge — e.g. hiding its column header row —
        // which is what editing an unrelated control and triggering a Designer
        // resave can do.
        BuildHistoryPage();
        BuildPlanPage();

        Controls.SetChildIndex(eventsGrid, 0);
        Controls.SetChildIndex(_planPage, 1);
        Controls.SetChildIndex(pnlHistoryPage, 2);
        Controls.SetChildIndex(pnlToolbar, 3);
        Controls.SetChildIndex(pnlStatus, 4);
        Controls.SetChildIndex(pnlFooter, 5);

        InstallLowLevelKeyboardHook();

        eventsGrid.DataSource = _visibleEvents;
        eventsGrid.CellFormatting += EventsGrid_CellFormatting;

        txtFilter.TextChanged += (_, _) => ApplyFilter();

        // Open (and, on first run, create) the events database, then reload whatever
        // was still "not accepted" from the last run — so Current Events survives an
        // app restart instead of starting empty every time.
        // _repo is opened in BuildPlanPage above (the floor plan tables share its file).
        Db(() => _allEvents.AddRange(_repo.GetCurrentEvents()), "reading the current events");

        // _mqtt has to exist before the first ApplyFilter()/UpdateStatusBar() call
        // below, since UpdateStatusBar reads _mqtt.Panels/_mqtt.IsConnected.
        _mqtt = new MqttEventsClient(MqttSettings.Load());
        _mqtt.StateChanged += OnMqttStateChanged;
        _mqtt.EventReceived += OnMqttEventReceived;
        _eventTimer.Tick += (_, _) => ProcessPendingEvents();

        ApplyFilter();

        // Demo mode (Demo menu) runs on made-up events and doesn't go
        // looking for a broker.
        BuildMenus();
        BuildDemo();
        BuildControls();
        if (!_demoMode) StartMqtt();
    }

    private bool _mqttStarted;
    private void StartMqtt()
    {
        if (_mqttStarted) return;
        _mqttStarted = true;
        _mqtt.Start();
    }

    // Builds and adds eventsGrid's six columns. To add, remove, reorder, rename, or
    // resize a column, edit it here — not in MainForm.Designer.cs or the visual
    // designer's "Edit Columns…" dialog, since that section of the Designer file no
    // longer defines any columns at all (see the comment on eventsGrid in
    // MainForm.Designer.cs). DataPropertyName has to match a real public property on
    // DraxEventRow (Models/DraxEventRow.cs) or the column shows blank.
    private void ConfigureEventsGridColumns()
    {
        colDate.DataPropertyName = "Date";
        colDate.HeaderText = "Date";
        colDate.Name = "colDate";
        colDate.Width = 90;

        colTime.DataPropertyName = "Time";
        colTime.HeaderText = "Time";
        colTime.Name = "colTime";
        colTime.Width = 90;

        colType.DataPropertyName = "Type";
        colType.HeaderText = "Type";
        colType.Name = "colType";
        colType.Width = 120;

        colAmxRef.DataPropertyName = "AmxRef";
        colAmxRef.HeaderText = "AMX ref";
        colAmxRef.Name = "colAmxRef";
        colAmxRef.Width = 110;

        colInputType.DataPropertyName = "InputType";
        colInputType.HeaderText = "Input Type";
        colInputType.Name = "colInputType";
        colInputType.Width = 80;

        colText.DataPropertyName = "CombinedText";
        colText.HeaderText = "Text";
        colText.Name = "colText";
        colText.Width = 320;
        colText.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;

        eventsGrid.Columns.AddRange(colDate, colTime, colType, colAmxRef, colInputType, colText);
    }

    // Builds the History page's controls and adds them to the form, hidden
    // (pnlHistoryPage starts Visible = false) until btHistory shows it. Same column
    // layout as eventsGrid (Models/DraxEventRow.cs), and built in code for the same
    // reason — see ConfigureEventsGridColumns above.
    private void BuildHistoryPage()
    {
        hColDate.DataPropertyName = "Date"; hColDate.HeaderText = "Date"; hColDate.Name = "hColDate"; hColDate.Width = 90;
        hColTime.DataPropertyName = "Time"; hColTime.HeaderText = "Time"; hColTime.Name = "hColTime"; hColTime.Width = 90;
        hColType.DataPropertyName = "Type"; hColType.HeaderText = "Type"; hColType.Name = "hColType"; hColType.Width = 120;
        hColAmxRef.DataPropertyName = "AmxRef"; hColAmxRef.HeaderText = "AMX ref"; hColAmxRef.Name = "hColAmxRef"; hColAmxRef.Width = 110;
        hColInputType.DataPropertyName = "InputType"; hColInputType.HeaderText = "Input Type"; hColInputType.Name = "hColInputType"; hColInputType.Width = 80;
        hColText.DataPropertyName = "CombinedText"; hColText.HeaderText = "Text"; hColText.Name = "hColText"; hColText.Width = 320; hColText.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        historyGrid.Columns.AddRange(hColDate, hColTime, hColType, hColAmxRef, hColInputType, hColText);
        historyGrid.DataSource = _historyRows;

        btHistorySearch.Click += (_, _) => RunHistorySearch();

        pnlHistoryFilter.Controls.Add(lblHistoryFrom);
        pnlHistoryFilter.Controls.Add(dtHistoryFrom);
        pnlHistoryFilter.Controls.Add(lblHistoryTo);
        pnlHistoryFilter.Controls.Add(dtHistoryTo);
        pnlHistoryFilter.Controls.Add(btHistorySearch);
        pnlHistoryFilter.Controls.Add(lblHistoryCount);

        pnlHistoryPage.Controls.Add(historyGrid);
        pnlHistoryPage.Controls.Add(pnlHistoryFilter);
        Controls.Add(pnlHistoryPage);
    }

    // Builds the Plan button (after History in the top bar) and the floor plan page.
    // The page's tables live in the same events.db, so the events repository is
    // opened here, first (its Initialize does SQLCipher's one-time setup).
    private void BuildPlanPage()
    {
        btPlan.Image = IconImage("Plan.png");
        btPlan.Font = btHistory.Font;
        btPlan.Size = btHistory.Size;
        btPlan.Margin = btHistory.Margin;
        btPlan.TextAlign = ContentAlignment.BottomCenter;
        btPlan.TextImageRelation = TextImageRelation.ImageAboveText;
        btPlan.FlatStyle = FlatStyle.Flat;
        btPlan.FlatAppearance.BorderSize = 0;
        btPlan.BackColor = Color.Transparent;
        btPlan.Text = "\nPlan";
        btPlan.FlatAppearance.MouseOverBackColor = Color.FromArgb(210, 209, 198);
        btPlan.FlatAppearance.MouseDownBackColor = Color.FromArgb(190, 189, 178);
        btPlan.Click += (_, _) => ShowPlanPage();
        pnlStatus.Controls.Add(btPlan);
        pnlStatus.Controls.SetChildIndex(btPlan, pnlStatus.Controls.GetChildIndex(btHistory) + 1);

        // A site brought from another PC (Plan > Import site) is swapped in before the
        // database is opened.
        var imported = FloorPlan.SiteTransfer.ApplyPending(EventsDbEncryptionKey);
        OpenDatabases();
        _planPage = new FloorPlanPage(_planRepo) { Visible = false };
        BuildAlarmSounds();
        _planPage.UndockRequested += TogglePlanWindow;
        _planPage.AlarmShown += () => { if (_planWindow == null) ShowPlanPage(); else _planWindow.Activate(); };
        _planPage.TestEvent += OnMqttEventReceived;
        _planPage.RestartRequested += () => { Program.RestartRequested = true; Close(); };
        Controls.Add(_planPage);
        Shown += async (_, _) =>
        {
            if (imported != null)
                MessageBox.Show(this, imported, "Import site", MessageBoxButtons.OK, MessageBoxIcon.Information);
            // A fault loading the plans mustn't leave the plan without the alarms that
            // are already active.
            try { await _planPage.InitialiseAsync(); }
            catch (Exception ex) { Program.LogError(ex, "loading the floor plans"); }
            _planPage.LoadActiveEvents(_allEvents);
        };
    }

    // The Silence button (on the toolbar, shown only while a sound repeats) and
    // Tools > Alarm sounds..., which needs an Engineer logged on (Plan page).
    private void BuildAlarmSounds()
    {
        _sounds = new AlarmSounds(_planRepo);
        _sounds.Changed += () => btSilence.Visible = _sounds.IsSounding;
        btSilence.FlatAppearance.BorderSize = 0;
        btSilence.Click += (_, _) => _sounds.Silence();
        pnlToolbar.Controls.Add(btSilence);
        pnlToolbar.Controls.SetChildIndex(btSilence, 0);   // first on the toolbar, where it's seen

        engineerToolStripMenuItem.DropDownItems.Insert(0, new ToolStripMenuItem("&Alarm sounds...", null, (_, _) =>
        {
            if (!_planPage.Access.CanEdit)
            {
                MessageBox.Show(this, "Log on as an Engineer to change the alarm sounds: Plan page, Log on.", "Alarm sounds",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using var dlg = new AlarmSoundsDialog(_sounds);
            dlg.ShowDialog(this);
            _sounds.Refresh(_allEvents);
        }));
    }

    // Icons from the app's own folder, not the working folder (a Startup-folder or
    // scheduled-task launch runs elsewhere).  A missing icon leaves the button plain.
    private static Bitmap IconImage(string name)
    {
        try { return new Bitmap(Path.Combine(AppContext.BaseDirectory, "Icons", name)); }
        catch (Exception ex) { Program.LogError(ex, "icon " + name); return new Bitmap(1, 1); }
    }

    // Opens events.db.  If it can't be read (damaged, or encrypted with another key) it
    // is set aside and a fresh one started; if even that fails (disk, permissions),
    // the databases run in memory.  Either way the desk comes up and listens for events.
    private void OpenDatabases()
    {
        for (int attempt = 0; ; attempt++)
        {
            string? path = attempt == 2 ? EventsRepository.InMemory : null;
            try
            {
                _repo = new EventsRepository(path) { EncryptionKey = EventsDbEncryptionKey };
                _repo.Initialize();
                _planRepo = new FloorPlanRepository(EventsDbEncryptionKey, path);
                if (attempt == 2) ShowDbWarning("Events can’t be saved on this PC, so they won’t be kept after the app closes.  Details are in " + Program.CrashLog);
                return;
            }
            catch (Exception ex) when (attempt < 2)
            {
                Program.LogError(ex, "opening events.db");
                _repo?.Dispose();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                if (attempt == 0)
                {
                    try
                    {
                        var db = _repo?.DatabasePath;
                        if (db != null && File.Exists(db))
                        {
                            var aside = Path.ChangeExtension(db, $".unreadable-{DateTime.Now:yyyyMMdd-HHmmss}.db");
                            File.Move(db, aside);
                            ShowDbWarning($"The events database couldn’t be read, so a new one was started.  The old one is kept as {Path.GetFileName(aside)}.");
                        }
                    }
                    catch (Exception moveEx) { Program.LogError(moveEx, "setting events.db aside"); }
                }
            }
        }
    }

    // A database call that mustn't stop events: on failure it is logged once per
    // kind of failure and a warning shows in the footer.
    private string? _lastDbError;
    private void Db(Action action, string what)
    {
        try
        {
            action();
            if (_lastDbError != null) { _lastDbError = null; lblDbWarning.Visible = false; }
        }
        catch (Exception ex)
        {
            if (_lastDbError != ex.Message) Program.LogError(ex, what);
            _lastDbError = ex.Message;
            ShowDbWarning($"Events are still showing, but {what} failed: {ex.Message}");
        }
    }

    private readonly Label lblDbWarning = new()
    {
        AutoSize = true, Visible = false, ForeColor = Color.White, BackColor = Color.Firebrick,
        Padding = new Padding(6, 2, 6, 2), Margin = new Padding(16, 2, 0, 0),
    };

    private void ShowDbWarning(string text)
    {
        if (!pnlFooter.Controls.Contains(lblDbWarning)) pnlFooter.Controls.Add(lblDbWarning);
        lblDbWarning.Text = text;
        lblDbWarning.Visible = true;
    }

    private void ShowPlanPage()
    {
        if (_planWindow != null) { _planWindow.Activate(); return; }
        eventsGrid.Visible = false;
        pnlHistoryPage.Visible = false;
        _planPage.Visible = true;
        _planPage.BringToFront();
    }

    // Moves the plan page between this window and a window of its own.
    private void TogglePlanWindow()
    {
        if (_planWindow != null)
        {
            _planWindow.Close(); // FormClosed docks it back
            return;
        }

        bool wasShowing = _planPage.Visible;
        Controls.Remove(_planPage);
        _planWindow = new Form
        {
            Text = "Floor plan",
            Icon = Icon,
            TopMost = true,
            StartPosition = FormStartPosition.Manual,
            Size = new Size(1400, 900),
        };
        // Open it on another screen when there is one.
        var here = Screen.FromControl(this);
        var other = Screen.AllScreens.FirstOrDefault(sc => !sc.Equals(here));
        _planWindow.Location = (other ?? here).WorkingArea.Location + new Size(40, 40);
        _planPage.Visible = true;
        _planPage.IsUndocked = true;
        _planWindow.Controls.Add(_planPage);
        _planWindow.FormClosed += (_, _) =>
        {
            _planWindow!.Controls.Remove(_planPage);
            _planWindow = null;
            _planPage.IsUndocked = false;
            _planPage.Visible = false;
            Controls.Add(_planPage);
            Controls.SetChildIndex(_planPage, 1);
            ShowPlanPage();
        };
        _planWindow.Show();
        if (wasShowing) ShowEventsPage();
    }

    private void ShowHistoryPage()
    {
        if (_planWindow == null) _planPage.Visible = false;
        eventsGrid.Visible = false;
        pnlHistoryPage.Visible = true;
        pnlHistoryPage.BringToFront();
        RunHistorySearch();
    }

    private void ShowEventsPage()
    {
        if (_planWindow == null) _planPage.Visible = false;
        pnlHistoryPage.Visible = false;
        eventsGrid.Visible = true;
        eventsGrid.BringToFront();
    }

    // A year's history could be hundreds of thousands of rows, all read on the UI thread.
    private const int HistoryLimit = 5000;

    private void RunHistorySearch()
    {
        // dtHistoryFrom/dtHistoryTo are date-only pickers, so push "To" to the very
        // end of that day — otherwise picking today as "To" would exclude everything
        // accepted today.
        var from = dtHistoryFrom.Value.Date;
        var to = dtHistoryTo.Value.Date.AddDays(1).AddTicks(-1);

        _historyRows.RaiseListChangedEvents = false;
        _historyRows.Clear();
        Db(() => { foreach (var row in _repo.GetHistory(from, to, HistoryLimit)) _historyRows.Add(row); }, "searching the history");
        _historyRows.RaiseListChangedEvents = true;
        _historyRows.ResetBindings();

        lblHistoryCount.Text = _historyRows.Count >= HistoryLimit ? $"The latest {HistoryLimit:N0} events: narrow the dates to see earlier ones"
                             : _historyRows.Count == 1 ? "1 event" : $"{_historyRows.Count} events";
    }

    // --- MQTT callbacks: these fire on a background thread (MQTTnet's own),
    //     so every one of them has to marshal back onto the UI thread before
    //     touching a control — that's what the InvokeRequired check is for. ---

    private void OnMqttStateChanged()
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(OnMqttStateChanged)); } catch (ObjectDisposedException) { } catch (InvalidOperationException) { }
            return;
        }

        UpdateStatusBar();
    }

    private void OnMqttEventReceived(DraxEventRow row)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => OnMqttEventReceived(row))); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }   // window closing: no handle any more
            return;
        }

        // Handled in batches: a burst of hundreds of events is saved in one database
        // transaction and the list and plan are redrawn once, instead of per event.
        // A lone event waits at most 100 ms.
        _pendingEvents.Add(row);
        if (!_eventTimer.Enabled) _eventTimer.Start();
    }

    // Plan > Reset test alarms: each test alarm still showing clears, as the panel's
    // own offs would, then a reset, so the sounds stop and the plan zooms back out.
    private void ResetTestAlarms()
    {
        var offs = _allEvents.Concat(_pendingEvents)
            .Where(e => e.On && e.Panel == FloorPlanPage.TestPanel)
            .Select(e => new DraxEventRow
            {
                ReceivedLocal = DateTime.Now, Panel = e.Panel, Type = e.Type, TypeId = e.TypeId, On = false,
                Node = e.Node, Loop = e.Loop, Input = e.Input, InputType = e.InputType, Text = e.Text, Text2 = e.Text2,
            }).ToList();
        foreach (var off in offs) OnMqttEventReceived(off);
        OnMqttEventReceived(new DraxEventRow
        {
            ReceivedLocal = DateTime.Now, Panel = FloorPlanPage.TestPanel, Type = "Reset", On = true,
            InputType = DraxEventRow.NoInputType, Text = "Test reset",
        });
    }

    private readonly List<DraxEventRow> _pendingEvents = new();
    private readonly System.Windows.Forms.Timer _eventTimer = new() { Interval = 100 };

    private void ProcessPendingEvents()
    {
        _eventTimer.Stop();
        if (_pendingEvents.Count == 0 || IsDisposed) return;
        var batch = _pendingEvents.ToList();
        _pendingEvents.Clear();

        bool inTransaction = false;
        Db(() => { _repo.BeginBatch(); inTransaction = true; }, "saving events");
        foreach (var row in batch) ProcessEvent(row);
        if (inTransaction) Db(_repo.CommitBatch, "saving events");

        ApplyFilter();
        _planPage.OnEvents(batch);
    }

    private void ProcessEvent(DraxEventRow row)
    {
        bool repeat = row.On && IsDuplicateActiveRow(row);
        if (row.On)
        {
            // Same physical point already showing as active (same AMX ref — Panel +
            // Node + Loop + Input — and Input Type) — drop it rather than adding a
            // second row, so a panel re-announcing the same active point doesn't
            // pile up repeats in the list.
            if (!IsDuplicateActiveRow(row))
            {
                // Recorded as "not accepted" the moment it arrives, so it's on Current
                // Events (and survives a restart) regardless of whether an operator
                // ever actually looks at it.
                // Newest first, same as DraxView's EventStore.  No cap: everything here
                // is still active and not accepted, and dropping the oldest could drop
                // the first fire (it would also stop its sound).  Accepting or clearing
                // is what removes a row.
                _allEvents.Insert(0, row);
                // Shown (and sounded) first, saved second: a database fault mustn't
                // lose the alarm.  Insert stamps row.Id with the database row's id.
                Db(() => _repo.Insert(row), "saving an event");
            }
        }
        else
        {
            // An "off" (cleared) event doesn't get its own row — it removes whichever
            // "on" row raised this same point, the way a panel's current event list
            // drops the entry once it clears rather than adding a second "cleared" line.
            // The point clearing itself is what moves it to History here (per the
            // "auto-moves to History" behaviour) — no operator click required — so the
            // matching database row is marked Accepted at the same time.
            Db(() => _repo.AcceptMatching(row), "saving a cleared event");
            RemoveMatchingOnRow(row);
        }

        // A panel re-announcing a point already showing doesn't sound again (or undo
        // a Silence); anything new does.
        if (repeat) _sounds.Refresh(_allEvents);
        else _sounds.OnEvent(row, _allEvents);
    }

    // Same point/event identity as AmxRef plus Type: Panel + Node + Loop + Input
    // narrows down the physical point, and Type distinguishes an Alarm clearing
    // from, say, a Fault clearing on that same point.
    private void RemoveMatchingOnRow(DraxEventRow offRow)
    {
        var match = _allEvents.FirstOrDefault(e =>
            e.On &&
            e.Panel.Equals(offRow.Panel, StringComparison.OrdinalIgnoreCase) &&
            e.Type.Equals(offRow.Type, StringComparison.OrdinalIgnoreCase) &&
            e.InputType == offRow.InputType &&
            e.Node == offRow.Node &&
            e.Loop == offRow.Loop &&
            e.Input == offRow.Input);

        if (match != null) _allEvents.Remove(match);
    }

    // Deliberately narrower than RemoveMatchingOnRow above: only AMX ref (Node +
    // Loop + Input, scoped to the same Panel) plus Input Type — not Type — so a
    // repeat "on" for the same physical point is treated as a duplicate even if
    // you want a different Type to still show as its own row, say so and Type
    // can be added to this match too.
    private bool IsDuplicateActiveRow(DraxEventRow newRow)
    {
        return _allEvents.Any(e =>
            e.On &&
            e.Panel.Equals(newRow.Panel, StringComparison.OrdinalIgnoreCase) &&
            e.Node == newRow.Node &&
            e.Loop == newRow.Loop &&
            e.Input == newRow.Input &&
            e.InputType == newRow.InputType &&
            (newRow.InputType != DraxEventRow.NoInputType ||
             e.Type.Equals(newRow.Type, StringComparison.OrdinalIgnoreCase)));
    }

    private void ApplyFilter()
    {
        IEnumerable<DraxEventRow> rows = _allEvents.OrderByDescending(e => e.ReceivedLocal);

        var filter = txtFilter.Text.Trim();
        if (!string.IsNullOrEmpty(filter))
        {
            rows = rows.Where(e =>
                e.Panel.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                e.Type.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                e.Text.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                e.Text2.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                e.AmxRef.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }

        _visibleEvents.RaiseListChangedEvents = false;
        _visibleEvents.Clear();
        foreach (var row in rows) _visibleEvents.Add(row);
        _visibleEvents.RaiseListChangedEvents = true;
        _visibleEvents.ResetBindings();

        UpdateStatusBar();
    }

    private void UpdateStatusBar()
    {
        var activeCount = _allEvents.Count(e => e.On && e.Family == "alarm");
        var panels = _mqtt.Panels;

        if (activeCount > 1)
        {
            lblActive.Text = $"{activeCount} Events";
        }
        else
        {
            lblActive.Text = $"{activeCount} Event";
        }
    }

    private Font? _boldGridFont;

    private void EventsGrid_CellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _visibleEvents.Count) return;
        var row = _visibleEvents[e.RowIndex];
        if (e.ColumnIndex == colInputType.Index && row.InputType == DraxEventRow.NoInputType) { e.Value = ""; e.FormattingApplied = true; }

        e.CellStyle!.ForeColor = row.Family switch
        {
            "alarm" => Color.Firebrick,
            "fault" => Color.DarkOrange,
            "isolation" => Color.DarkGoldenrod,
            "control" => Color.SteelBlue,
            _ => SystemColors.ControlText,
        };

        if (row.On && (row.Family == "alarm" || row.Family == "fault"))
        {
            e.CellStyle.Font = _boldGridFont ??= new Font(eventsGrid.Font, FontStyle.Bold);
        }
    }

    // Synchronous, so the databases and sound are really closed before the process
    // ends (an async void here never got past its first await once the message loop
    // stopped).  MQTT gets three seconds to disconnect, off the UI thread.
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        UninstallLowLevelKeyboardHook();
        _eventTimer.Stop();
        ProcessPendingEvents();
        try { if (_mqtt != null) Task.Run(() => _mqtt.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(3)); }
        catch (Exception ex) { Program.LogError(ex, "closing MQTT"); }
        _eventTimer.Dispose();
        _demoTimer.Dispose();
        _sounds?.Dispose();
        _planRepo?.Dispose();
        _repo?.Dispose();
        // Pooled connections keep events.db open; let go of it so a restarting copy
        // (after Plan > Import site) can swap it.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _boldGridFont?.Dispose();
    }

    private void helpToolStripMenuItem_Click(object sender, EventArgs e)
    {

    }

    private void eventsGrid_CellMouseDown(object sender, DataGridViewCellMouseEventArgs e)
    {
        if (e.Button != MouseButtons.Right) return;

        var hit = eventsGrid.HitTest(e.X, e.Y);

        System.Diagnostics.Debug.WriteLine(
            $"e=({e.X},{e.Y}) gridBounds={eventsGrid.ClientRectangle} " +
            $"hitType={hit.Type} row={hit.RowIndex} " +
            $"headerHeight={eventsGrid.ColumnHeadersHeight} rowCount={eventsGrid.RowCount} " +
            $"row0Bounds={(eventsGrid.RowCount > 0 ? eventsGrid.GetRowDisplayRectangle(0, false).ToString() : "n/a")}");

        if (hit.Type == DataGridViewHitTestType.Cell && hit.RowIndex >= 0)
        {
            eventsGrid.ClearSelection();
            eventsGrid.Rows[hit.RowIndex].Selected = true;
            eventsGrid.CurrentCell = eventsGrid.Rows[hit.RowIndex].Cells[Math.Max(hit.ColumnIndex, 0)];
            eventsGrid.ContextMenuStrip = contextMenuStrip1; // only now does Windows have a menu to show
        }
        else
        {
            eventsGrid.ContextMenuStrip = null; // header, empty space below last row, etc. — no menu
        }
    }

    private void eventsGrid_CellContextMenuStripNeeded(object sender, DataGridViewCellContextMenuStripNeededEventArgs e)
    {
        if (e.RowIndex >= 0)
        {
            eventsGrid.ClearSelection();
            eventsGrid.Rows[e.RowIndex].Selected = true;
            eventsGrid.CurrentCell = eventsGrid.Rows[e.RowIndex].Cells[Math.Max(e.ColumnIndex, 0)];
            e.ContextMenuStrip = contextMenuStrip1;
        }
        // e.RowIndex < 0 (header, or empty area below the last row) — leave
        // e.ContextMenuStrip unset, so no menu shows there at all.
    }

    private void acceptToolStripMenuItem_Click(object sender, EventArgs e)
    {
        if (eventsGrid.CurrentRow?.DataBoundItem is not DraxEventRow row) return;

        // Manual "Accept the Alarm": mark it accepted in the database (so it's on
        // History from now on) and drop it off Current Events immediately.
        Db(() => _repo.Accept(row.Id), "saving an accept");
        _allEvents.Remove(row);
        ApplyFilter();
        _sounds.Refresh(_allEvents);   // stops once nothing that repeats is left
    }

    private void clearTheAlarmToolStripMenuItem_Click(object sender, EventArgs e)
    {
        if (eventsGrid.CurrentRow?.DataBoundItem is not DraxEventRow row) return;

        // POC-level "Clear the Alarm" — no real MQTT command is sent to the panel.
        // It also marks the row accepted in the database (same as the manual Accept
        // action above) rather than just removing it from the in-memory list, so it
        // doesn't come back as a dangling Current Event the next time the app starts,
        // and still turns up on History the same way an accepted alarm would.
        Db(() => _repo.Accept(row.Id), "saving a clear");
        _allEvents.Remove(row);
        ApplyFilter();
        _sounds.Refresh(_allEvents);
    }

    private void btHistory_Click(object sender, EventArgs e) => ShowHistoryPage();

    private void aboutToolStripMenuItem_Click(object sender, EventArgs e)
    {
        // Owned by this window: with no owner the box could open behind this TopMost
        // window and leave the app looking locked up.
        System.Windows.Forms.MessageBox.Show(this, "AMX c# 64 bit native form", "About");
    }
}
