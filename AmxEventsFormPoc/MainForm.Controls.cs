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
// nothing sent anywhere.  Live, nothing is sent yet: the service applies a node to
// every panel it runs, so which service owns which node, and the layout of AMX's
// control actions, are to be confirmed by Mike before the floor plan sends real
// controls to panels.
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

    private void OnControlRequested(string caption, IReadOnlyList<int[]> actions)
    {
        var lines = string.Join("\n", actions.Select(a => "  " + DescribeAction(a)));
        if (!_demoMode)
        {
            MessageBox.Show(this,
                $"“{caption}” is an AMX control:\n\n{lines}\n\n" +
                "Sending controls from the floor plan to the panels isn’t switched on yet.  Use AMX for now.",
                caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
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
