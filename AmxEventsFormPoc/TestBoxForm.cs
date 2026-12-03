using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using AmxEventsFormPoc.FloorPlan;
using AmxEventsFormPoc.Models;

namespace AmxEventsFormPoc;

// The demo test box: the same job as the client's test box, without the client, the
// service or a broker.  Pick a device (by name, or the one selected on the plan, or
// by its AMX point), pick what happens to it, and Send: the event goes through
// exactly the path a real one from the panel takes, so the list, the sound, the
// several-fires bar and the plan all respond.  Test events show panel "Test".
public sealed class TestBoxForm : Form
{
    private readonly Func<IReadOnlyList<TestPoint>> _points;
    private readonly Func<TestPoint?> _selected;
    private readonly Action<DraxEventRow> _send;
    private readonly Action _resetAll;

    private readonly ComboBox _device = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 420 };
    private readonly NumericUpDown _node = new() { Minimum = 0, Maximum = 65535, Width = 70 };
    private readonly NumericUpDown _loop = new() { Minimum = 0, Maximum = 255, Width = 60 };
    private readonly NumericUpDown _input = new() { Minimum = 0, Maximum = 255, Width = 60 };
    private readonly ComboBox _type = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
    private readonly Label _status = new() { AutoSize = false, Width = 520, Height = 36, ForeColor = Color.DimGray };
    private bool _filling;

    private sealed record Kind(string Name, int InputType, string Type, int TypeId)
    {
        public override string ToString() => Name;
    }

    private static readonly Kind[] Kinds =
    {
        new("Fire", 0, "AlarmToAmx", 1),
        new("Pre-alarm", 2, "AlarmToAmx", 1),
        new("Fault", 8, "AlarmToAmx", 1),
        new("Disablement", 4, "IsolationToAmx", 2),
    };

    public TestBoxForm(Func<IReadOnlyList<TestPoint>> points, Func<TestPoint?> selected, Action<DraxEventRow> sendEvent, Action resetAll)
    {
        _points = points; _selected = selected; _send = sendEvent; _resetAll = resetAll;
        Text = "Test box (demo)";
        TopMost = true;
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(10);
        Font = new Font("Segoe UI", 9.5f);

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        Row(layout, new Label { Text = "Device", AutoSize = true, Margin = new Padding(0, 6, 6, 0) }, _device);
        var useSelected = new Button { Text = "Use the device selected on the plan", AutoSize = true };
        useSelected.Click += (_, _) => UseSelected();
        Row(layout, useSelected);
        Row(layout,
            new Label { Text = "Node", AutoSize = true, Margin = new Padding(0, 6, 4, 0) }, _node,
            new Label { Text = "Loop", AutoSize = true, Margin = new Padding(10, 6, 4, 0) }, _loop,
            new Label { Text = "Device", AutoSize = true, Margin = new Padding(10, 6, 4, 0) }, _input);
        foreach (var k in Kinds) _type.Items.Add(k);
        _type.SelectedIndex = 0;
        Row(layout, new Label { Text = "Event", AutoSize = true, Margin = new Padding(0, 6, 6, 0) }, _type);

        var send = new Button { Text = "Send", Width = 100, Height = 32, BackColor = Color.Firebrick, ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
        var clear = new Button { Text = "Clear", Width = 100, Height = 32 };
        var reset = new Button { Text = "Reset all", Width = 100, Height = 32 };
        send.Click += (_, _) => Send(on: true);
        clear.Click += (_, _) => Send(on: false);
        reset.Click += (_, _) => { _resetAll(); _status.Text = "Every test event cleared, with a reset."; };
        Row(layout, send, clear, reset);
        layout.Controls.Add(_status);
        Controls.Add(layout);
        AcceptButton = send;

        _device.SelectedIndexChanged += (_, _) =>
        {
            if (_filling || _device.SelectedItem is not TestPoint p) return;
            _filling = true;
            _node.Value = Clamp(_node, p.Node); _loop.Value = Clamp(_loop, p.Loop); _input.Value = Clamp(_input, p.Input);
            _filling = false;
        };
        Activated += (_, _) => RefreshDevices();
        RefreshDevices();
        UseSelected();
    }

    private static void Row(FlowLayoutPanel parent, params Control[] controls)
    {
        var row = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 2) };
        row.Controls.AddRange(controls);
        parent.Controls.Add(row);
    }

    private static decimal Clamp(NumericUpDown box, int value) => Math.Max(box.Minimum, Math.Min(box.Maximum, value));

    // The placed devices, by floor then name.  Kept current each time the box is brought up.
    private void RefreshDevices()
    {
        var keep = _device.SelectedItem as TestPoint;
        var points = _points();
        _filling = true;
        _device.BeginUpdate();
        _device.Items.Clear();
        foreach (var p in points) _device.Items.Add(p);
        if (keep != null) _device.SelectedItem = points.FirstOrDefault(p => p.Key == keep.Key);
        _device.EndUpdate();
        _filling = false;
        if (points.Count == 0) _status.Text = "No devices are on a plan yet: put some on, or type the AMX point.";
    }

    private void UseSelected()
    {
        if (_selected() is not { } p) return;
        RefreshDevices();
        _device.SelectedItem = _device.Items.Cast<TestPoint>().FirstOrDefault(x => x.Key == p.Key);
    }

    private void Send(bool on)
    {
        if (_type.SelectedItem is not Kind kind) return;
        int node = (int)_node.Value, loop = (int)_loop.Value, input = (int)_input.Value;
        var point = _device.Items.Cast<TestPoint>().FirstOrDefault(p => p.Node == node && p.Loop == loop && p.Input == input);
        var name = point?.Text ?? $"Test device N{node} L{loop} D{input}";
        _send(new DraxEventRow
        {
            ReceivedLocal = DateTime.Now,
            Panel = FloorPlanPage.TestPanel,
            Type = kind.Type,
            TypeId = kind.TypeId,
            On = on,
            Node = node, Loop = loop, Input = input,
            InputType = kind.InputType,
            Text = name,
            Text2 = "Test " + kind.Name.ToLowerInvariant(),
        });
        _status.Text = on ? $"Sent: {kind.Name.ToLowerInvariant()} on {name}." : $"Cleared: {kind.Name.ToLowerInvariant()} on {name}.";
    }
}
