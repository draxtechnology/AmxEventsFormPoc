using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using AmxEventsFormPoc.FloorPlan;
using AmxEventsFormPoc.Models;

namespace AmxEventsFormPoc;

// AMX's control buttons ("Disable Test", "Enable Test"), from an AMX import.
// Clicking one says exactly what it does, device by device.  In demo mode it then
// acts the control out on the plan (devices go disabled, or come back), with
// nothing sent anywhere.  Live, it goes to the service as the same pipe command
// AMX's own controls arrive as (DISABLEDEVICE|node,loop,zone,device on
// drax/<panel>/cmd), with AMX's node number, offset included, exactly as AMX sends
// it: panels that use an offset take it off themselves.  The service that owns a
// node is the one whose events carry it; with one service connected, that one.
public partial class MainForm
{
    private const int DisableDevice = 108, EnableDevice = 109, DisableZone = 110, EnableZone = 111;

    private void BuildControls()
    {
        _planPage.ControlRequested += OnControlRequested;
    }

    private string DescribeAction(int[] a) => a[0] switch
    {
        DisableDevice => "Disable device " + _planPage.Describe(a[1], a[2], a[3]),
        EnableDevice => "Enable device " + _planPage.Describe(a[1], a[2], a[3]),
        DisableZone => $"Disable zone {a[2]} on node {a[1]} {_planPage.NodeName(a[1])}".TrimEnd(),
        EnableZone => $"Enable zone {a[2]} on node {a[1]} {_planPage.NodeName(a[1])}".TrimEnd(),
        _ => $"AMX control {a[0]} on node {a[1]}",
    };

    // The service (MQTT panel name) that owns an AMX node: the one whose events
    // carry that node, latest first.  With a single service connected, that one.
    private string? OwnerOf(int node)
    {
        var seen = _allEvents.Where(e => e.Node == node && e.Panel.Length > 0 && e.Panel != FloorPlanPage.TestPanel)
                             .OrderByDescending(e => e.ReceivedLocal).FirstOrDefault();
        if (seen != null) return seen.Panel;
        var panels = _mqtt.Panels;
        return panels.Count == 1 ? panels[0] : null;
    }

    // The service's pipe command for an AMX control (DraxService.handlepiperesponse).
    private static string? Command(int[] a) => a[0] switch
    {
        DisableDevice => $"DISABLEDEVICE|{a[1]},{a[2]},0,{a[3]}",
        EnableDevice => $"ENABLEDEVICE|{a[1]},{a[2]},0,{a[3]}",
        DisableZone => $"DISABLEZONE|0,0,{a[2]},0",
        EnableZone => $"ENABLEZONE|0,0,{a[2]},0",
        _ => null,
    };

    private async void SendLive(string caption, IReadOnlyList<int[]> actions)
    {
        if (!_mqtt.IsConnected)
        {
            MessageBox.Show(this, $"“{caption}”: not connected to the panels, so nothing was sent.  Use AMX for now.",
                caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var sends = actions.Select(a => (a, cmd: Command(a), panel: OwnerOf(a[1]))).ToList();
        var ready = sends.Where(x => x.cmd != null && x.panel != null).ToList();
        var unknown = sends.Where(x => x.cmd == null || x.panel == null).ToList();
        string List(IEnumerable<(int[] a, string? cmd, string? panel)> xs) => string.Join("\n", xs.Select(x => "  " + DescribeAction(x.a)));
        if (ready.Count == 0)
        {
            MessageBox.Show(this,
                $"“{caption}”:\n\n{List(unknown)}\n\nNo panel has reported node {string.Join(", ", unknown.Select(x => x.a[1]).Distinct())} yet, " +
                "so it isn’t known where to send this.  Use AMX for now.",
                caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var to = string.Join(", ", ready.Select(x => x.panel).Distinct());
        var skipped = unknown.Count == 0 ? "" : $"\n\nNot sent (no panel has reported that node yet):\n{List(unknown)}";
        if (MessageBox.Show(this, $"Send to the panel ({to})?\n\n{List(ready)}{skipped}",
                caption, MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;

        int failed = 0;
        foreach (var x in ready)
            if (!await _mqtt.SendCommandAsync(x.panel!, x.cmd!)) failed++;
        if (failed > 0)
            MessageBox.Show(this, $"“{caption}”: {failed} of {ready.Count} couldn’t be sent.  Check the connection, or use AMX.",
                caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void OnControlRequested(string caption, IReadOnlyList<int[]> actions)
    {
        var lines = string.Join("\n", actions.Select(a => "  " + DescribeAction(a)));
        if (!_demoMode)
        {
            SendLive(caption, actions);
            return;
        }
        if (MessageBox.Show(this,
                $"“{caption}” is an AMX control:\n\n{lines}\n\n" +
                "Demo mode: show it on the plan?  Nothing is sent to any panel.",
                caption, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

        // Acted out with the demo's made-up events: a disablement on each device, or
        // its clearing.  Zone controls have no devices to show here.
        foreach (var a in actions.Where(a => a[0] is DisableDevice or EnableDevice))
        {
            OnMqttEventReceived(new DraxEventRow
            {
                ReceivedLocal = DateTime.Now,
                Panel = FloorPlanPage.TestPanel,
                Type = "IsolationToAmx",
                TypeId = 2,
                On = a[0] == DisableDevice,
                Node = a[1], Loop = a[2], Input = a[3],
                InputType = 4,
                Text = _planPage.Describe(a[1], a[2], a[3]),
                Text2 = "Demo: " + caption,
            });
        }
    }
}
