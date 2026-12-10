using System.Windows.Forms;

namespace AmxEventsFormPoc;

// The menu bar, laid out like a standard Windows application:
//   File    Log off, Demo >, Exit
//   View    Events, History, Plan (the same as the toolbar buttons), Theme >
//   Tools   Alarm sounds..., Service reports >
//   Help    About
// The designer still holds AMX's original menus (Main Menu, Smart, Management,
// Engineer, Window); this renames and regroups them in code so the designer file
// doesn't have to change.
public partial class MainForm
{
    private readonly ToolStripSeparator _exitSeparator = new();

    private void BuildMenus()
    {
        // File: what was Main Menu.
        mainMenuToolStripMenuItem.Text = "&File";
        logOffToolStripMenuItem.Text = "Log &off";
        logOffToolStripMenuItem.Click += (_, _) => _planPage.Access.LogOff();
        mainMenuToolStripMenuItem.DropDownOpening += (_, _) =>
            logOffToolStripMenuItem.Enabled = _planPage.Access.CurrentUser != null;
        var exit = new ToolStripMenuItem("E&xit", null, (_, _) => Close()) { ShortcutKeyDisplayString = "Alt+F4" };
        mainMenuToolStripMenuItem.DropDownItems.Add(_exitSeparator);
        mainMenuToolStripMenuItem.DropDownItems.Add(exit);

        // View: the pages the toolbar switches between.
        var view = new ToolStripMenuItem("&View");
        view.DropDownItems.Add("&Events", null, (_, _) => ShowEventsPage());
        view.DropDownItems.Add("&History", null, (_, _) => ShowHistoryPage());
        view.DropDownItems.Add("&Plan", null, (_, _) => ShowPlanPage());
        view.DropDownItems.Add(new ToolStripSeparator());
        view.DropDownItems.Add(ThemeMenu());
        menuStrip1.Items.Insert(menuStrip1.Items.IndexOf(mainMenuToolStripMenuItem) + 1, view);

        // Tools: what was Engineer (Alarm sounds...) and Smart (Service reports).
        engineerToolStripMenuItem.Text = "&Tools";
        menuStrip1.Items.Remove(engineerToolStripMenuItem);
        menuStrip1.Items.Insert(menuStrip1.Items.IndexOf(view) + 1, engineerToolStripMenuItem);
        serviceReportsToolStripMenuItem.Text = "&Service reports";
        contractCompletionReportToolStripMenuItem.Text = "&Contract completion report";
        smartToolStripMenuItem.DropDownItems.Remove(serviceReportsToolStripMenuItem);
        engineerToolStripMenuItem.DropDownItems.Add(serviceReportsToolStripMenuItem);
        smartToolStripMenuItem.Visible = false;

        // Nothing in these yet.
        managementToolStripMenuItem.Visible = false;
        windowToolStripMenuItem.Visible = false;
    }

    // View > Theme: Light, Dark or Follow Windows, for this PC.  Windows Forms sets its
    // colour mode as the app starts, so a change asks to restart.
    private ToolStripMenuItem ThemeMenu()
    {
        var menu = new ToolStripMenuItem("&Theme");
        foreach (var (choice, text) in new[] { (ThemeChoice.Light, "&Light"), (ThemeChoice.Dark, "&Dark"), (ThemeChoice.FollowWindows, "&Follow Windows") })
        {
            var item = new ToolStripMenuItem(text) { Checked = Theme.Choice == choice };
            item.Click += (_, _) => ChooseTheme(choice);
            menu.DropDownItems.Add(item);
        }
        return menu;
    }

    private void ChooseTheme(ThemeChoice choice)
    {
        if (choice == Theme.Choice) return;
        try { Theme.Save(choice); }
        catch (System.Exception ex)
        {
            MessageBox.Show(this, "Couldn’t save the theme: " + ex.Message, "Theme", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (MessageBox.Show(this, "The new theme shows when the app next starts.  Restart now?", "Theme",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
        {
            Program.RestartRequested = true;
            Close();
        }
    }
}
