using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace AmxEventsFormPoc.FloorPlan;

// One small form for every account prompt: log on, set up the first (Administrator)
// account, add an account, change a password.  Which fields show depends on the
// mode; Submit is given the entries and returns an error to show, or null to close.
public sealed class AccountDialog : Form
{
    public enum Mode { LogOn, FirstAccount, AddAccount, ChangePassword }

    private readonly TextBox _name = new() { Width = 260 };
    private readonly ComboBox _role = new() { Width = 260, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _password = new() { Width = 260, UseSystemPasswordChar = true };
    private readonly TextBox _confirm = new() { Width = 260, UseSystemPasswordChar = true };
    private readonly Label _error = new() { AutoSize = false, Width = 360, Height = 36, ForeColor = Color.Firebrick };

    public string UserName => _name.Text.Trim();
    public string Password => _password.Text;
    public PlanRole Role => _role.SelectedItem is PlanRole r ? r : PlanRole.Engineer;

    // Called on OK: return an error message to keep the dialog open, or null.
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<AccountDialog, string?>? Submit { get; set; }

    public AccountDialog(Mode mode, string? name = null)
    {
        Text = mode switch
        {
            Mode.LogOn => "Log on",
            Mode.FirstAccount => "Set up the Administrator account",
            Mode.AddAccount => "Add an account",
            _ => "Change password",
        };
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = false;
        TopMost = true;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Font = new Font("Segoe UI", 9f);

        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Padding = new Padding(12), Dock = DockStyle.Fill };
        void Row(string label, Control c)
        {
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 12, 6) });
            grid.Controls.Add(c);
        }

        if (mode == Mode.FirstAccount)
        {
            var intro = new Label
            {
                AutoSize = false, Width = 360, Height = 52,
                Text = "No accounts are set up yet.  This first account is the Administrator: it can edit the plans and add accounts for the engineers.",
            };
            grid.Controls.Add(intro);
            grid.SetColumnSpan(intro, 2);
        }

        if (mode == Mode.ChangePassword)
        {
            _name.Text = name ?? "";
            _name.ReadOnly = true;
        }
        Row("Name", _name);
        if (mode == Mode.AddAccount)
        {
            _role.Items.AddRange(new object[] { PlanRole.Engineer, PlanRole.Administrator });
            _role.SelectedIndex = 0;
            Row("Role", _role);
        }
        Row(mode == Mode.ChangePassword ? "New password" : "Password", _password);
        if (mode != Mode.LogOn)
        {
            Row("Confirm password", _confirm);
            var hint = new Label { Text = $"At least {PlanAccess.MinPasswordLength} characters.", AutoSize = true, ForeColor = Color.DimGray };
            grid.Controls.Add(new Label());
            grid.Controls.Add(hint);
        }
        grid.Controls.Add(_error);
        grid.SetColumnSpan(_error, 2);

        var ok = new Button { Text = mode == Mode.LogOn ? "Log on" : "OK", Width = 90 };
        var cancel = new Button { Text = "Cancel", Width = 90, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        grid.Controls.Add(buttons);
        grid.SetColumnSpan(buttons, 2);
        Controls.Add(grid);

        AcceptButton = ok;
        CancelButton = cancel;
        ok.Click += (_, _) =>
        {
            if (mode != Mode.LogOn && _password.Text != _confirm.Text) { ShowError("The two passwords don’t match."); return; }
            var error = Submit?.Invoke(this);
            if (error != null) { ShowError(error); return; }
            DialogResult = DialogResult.OK;
        };
        Shown += (_, _) => (mode == Mode.ChangePassword ? _password : _name).Focus();
    }

    private void ShowError(string text)
    {
        _error.Text = text;
        _password.SelectAll();
        _password.Focus();
    }
}

// Plan > Accounts... (Administrators only): the accounts, with their roles, and
// buttons to add one, change its role or password, or remove it.
public sealed class AccountsDialog : Form
{
    private readonly PlanAccess _access;
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false };

    public AccountsDialog(PlanAccess access)
    {
        _access = access;
        Text = "Floor plan accounts";
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(480, 380);
        MinimumSize = new Size(420, 300);
        TopMost = true;
        MinimizeBox = MaximizeBox = false;
        Font = new Font("Segoe UI", 9f);

        _list.Columns.Add("Name", 200);
        _list.Columns.Add("Role", 120);

        var add = new Button { Text = "Add...", Width = 110 };
        var role = new Button { Text = "Change role", Width = 110 };
        var password = new Button { Text = "Password...", Width = 110 };
        var remove = new Button { Text = "Remove", Width = 110 };
        var close = new Button { Text = "Close", Width = 110, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Right, Width = 130, FlowDirection = FlowDirection.TopDown, Padding = new Padding(8) };
        buttons.Controls.AddRange(new Control[] { add, role, password, remove, close });
        Controls.Add(_list);
        Controls.Add(buttons);
        CancelButton = close;

        var note = new Label
        {
            Dock = DockStyle.Bottom, Height = 40, Padding = new Padding(8, 4, 8, 4), ForeColor = Color.DimGray,
            Text = "Engineers can change the floor plans.  Administrators can as well, and manage these accounts.  Anyone can view the plans without logging on.",
        };
        Controls.Add(note);

        add.Click += (_, _) =>
        {
            using var dlg = new AccountDialog(AccountDialog.Mode.AddAccount)
            {
                Submit = d => _access.AddUser(d.UserName, d.Password, d.Role),
            };
            if (dlg.ShowDialog(this) == DialogResult.OK) Reload(dlg.UserName);
        };
        role.Click += (_, _) =>
        {
            if (Selected() is not { } u) return;
            var to = u.Role == PlanRole.Administrator ? PlanRole.Engineer : PlanRole.Administrator;
            if (MessageBox.Show(this, $"Make {u.Name} an {to}?", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            Report(_access.SetRole(u.Name, to));
            Reload(u.Name);
        };
        password.Click += (_, _) =>
        {
            if (Selected() is not { } u) return;
            using var dlg = new AccountDialog(AccountDialog.Mode.ChangePassword, u.Name)
            {
                Submit = d => _access.SetPassword(u.Name, d.Password),
            };
            dlg.ShowDialog(this);
        };
        remove.Click += (_, _) =>
        {
            if (Selected() is not { } u) return;
            if (MessageBox.Show(this, $"Remove the account {u.Name}?", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            Report(_access.RemoveUser(u.Name));
            Reload(null);
        };
        _list.DoubleClick += (_, _) => password.PerformClick();
        Reload(_access.CurrentUser?.Name);
    }

    private PlanUser? Selected() =>
        _list.SelectedItems.Count == 1 ? (PlanUser)_list.SelectedItems[0].Tag! : null;

    private void Report(string? error)
    {
        if (error != null) MessageBox.Show(this, error, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void Reload(string? select)
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var u in _access.Users())
        {
            var item = new ListViewItem(new[] { u.Name, u.Role.ToString() }) { Tag = u };
            if (_access.CurrentUser != null && string.Equals(u.Name, _access.CurrentUser.Name, StringComparison.OrdinalIgnoreCase))
                item.SubItems[0].Text += "  (you)";
            _list.Items.Add(item);
            if (select != null && string.Equals(u.Name, select, StringComparison.OrdinalIgnoreCase)) item.Selected = true;
        }
        if (_list.SelectedItems.Count == 0 && _list.Items.Count > 0) _list.Items[0].Selected = true;
        _list.EndUpdate();
    }
}
