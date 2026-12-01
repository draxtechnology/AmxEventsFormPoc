using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using AmxEventsFormPoc.Services;

namespace AmxEventsFormPoc;

// Engineer > Alarm sounds...: one row per kind of event, each with a sound (built-in,
// a WAV file on this PC, or none) and a Test button.  Saved on OK.
public sealed class AlarmSoundsDialog : Form
{
    private sealed record Choice(string Value, string Text)
    {
        public override string ToString() => Text;
    }

    private static readonly (AlarmSoundKind Kind, string Label, string Note)[] Rows =
    {
        (AlarmSoundKind.Fire, "Fire", "Repeats until silenced or accepted"),
        (AlarmSoundKind.PreAlarm, "Pre-alarm", "Repeats until silenced or accepted"),
        (AlarmSoundKind.Fault, "Fault", "Plays once"),
        (AlarmSoundKind.Disablement, "Disablement", "Plays once"),
        (AlarmSoundKind.Reset, "Reset", "Plays once"),
    };

    private readonly AlarmSounds _sounds;
    private readonly CheckBox _enabled = new() { Text = "Play alarm sounds at this desk", AutoSize = true, Margin = new Padding(0, 4, 0, 10) };
    private readonly Dictionary<AlarmSoundKind, ComboBox> _boxes = new();
    private const string ChooseFile = "\u0001choose";

    public AlarmSoundsDialog(AlarmSounds sounds)
    {
        _sounds = sounds;
        Text = "Alarm sounds";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = false;
        TopMost = true;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Font = new Font("Segoe UI", 9f);

        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 4, Padding = new Padding(14), Dock = DockStyle.Fill };
        _enabled.Checked = sounds.Enabled;
        grid.Controls.Add(_enabled); grid.SetColumnSpan(_enabled, 4);

        foreach (var (kind, label, note) in Rows)
        {
            var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
            Fill(box, sounds.GetChoice(kind));
            box.SelectionChangeCommitted += (_, _) =>
            {
                if (box.SelectedItem is Choice { Value: ChooseFile }) PickFile(box);
            };
            _boxes[kind] = box;
            var test = new Button { Text = "Test", Width = 70 };
            test.Click += (_, _) => { if (box.SelectedItem is Choice c && c.Value != ChooseFile) _sounds.Test(c.Value); };
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(0, 8, 14, 0) });
            grid.Controls.Add(box);
            grid.Controls.Add(test);
            grid.Controls.Add(new Label { Text = note, AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = Color.DimGray, Margin = new Padding(8, 8, 0, 0) });
        }

        var hint = new Label
        {
            AutoSize = false, Width = 620, Height = 40, ForeColor = Color.DimGray, Margin = new Padding(0, 12, 0, 0),
            Text = "A new fire or pre-alarm always sounds, even after Silence.  These sounds are for the operator: the panel’s own sounders remain the building’s alarm.",
        };
        grid.Controls.Add(hint); grid.SetColumnSpan(hint, 4);

        var ok = new Button { Text = "OK", Width = 90 };
        var cancel = new Button { Text = "Cancel", Width = 90, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.Add(cancel); buttons.Controls.Add(ok);
        grid.Controls.Add(buttons); grid.SetColumnSpan(buttons, 4);
        Controls.Add(grid);
        AcceptButton = ok; CancelButton = cancel;

        ok.Click += (_, _) =>
        {
            _sounds.Enabled = _enabled.Checked;
            foreach (var (kind, box) in _boxes)
                if (box.SelectedItem is Choice c && c.Value != ChooseFile) _sounds.SetChoice(kind, c.Value);
            DialogResult = DialogResult.OK;
        };
    }

    private static void Fill(ComboBox box, string current)
    {
        box.Items.Clear();
        box.Items.Add(new Choice(AlarmSounds.NoSound, "No sound"));
        foreach (var n in BuiltInSounds.Names) box.Items.Add(new Choice(AlarmSounds.BuiltInPrefix + n, n));
        if (!string.IsNullOrEmpty(current) && !current.StartsWith(AlarmSounds.BuiltInPrefix, StringComparison.Ordinal))
            box.Items.Add(new Choice(current, Path.GetFileName(current)));
        box.Items.Add(new Choice(ChooseFile, "Choose a WAV file..."));
        box.SelectedItem = box.Items.Cast<Choice>().FirstOrDefault(c => c.Value == current) ?? box.Items[0];
        box.Tag = (box.SelectedItem as Choice)?.Value;   // what to go back to if a file pick is cancelled
    }

    private void PickFile(ComboBox box)
    {
        using var dlg = new OpenFileDialog { Filter = "WAV sound (*.wav)|*.wav", Title = "Choose a sound" };
        Fill(box, dlg.ShowDialog(this) == DialogResult.OK ? dlg.FileName : (box.Tag as string) ?? AlarmSounds.NoSound);
    }
}
