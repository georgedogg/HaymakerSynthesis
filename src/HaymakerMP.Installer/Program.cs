using System.Drawing;
using System.Windows.Forms;
using HaymakerMP.Installer;

// HaymakerMP-Setup.exe
//   (no args)                 GUI
//   --install [gameRoot]      silent install (auto-detects the game if no path is given)
//   --uninstall [gameRoot]    silent uninstall
//   --detect                  print the detected game folder
static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0) return Cli(args);
        ApplicationConfiguration.Initialize();
        Application.Run(new SetupForm());
        return 0;
    }

    static int Cli(string[] args)
    {
        var log = new List<string>();
        var core = new InstallerCore(log.Add);
        string? root = args.Length > 1 ? args[1] : GameLocator.Find();
        void Out(string s) { Console.WriteLine(s); File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "HaymakerMP-Setup.log"), s + Environment.NewLine); }
        try
        {
            switch (args[0])
            {
                case "--detect": Out(root ?? "NOT FOUND"); return root == null ? 2 : 0;
                case "--install":
                    if (root == null) { Out("Haymaker not found. Pass the game folder."); return 2; }
                    using (var p = InstallerCore.OpenPayload() ?? throw new InvalidOperationException("Installer has no payload (build with tools/build_release.ps1)."))
                        core.Install(root, p);
                    log.ForEach(Out); Out("OK installed to " + root); return 0;
                case "--uninstall":
                    if (root == null) { Out("Haymaker not found. Pass the game folder."); return 2; }
                    core.Uninstall(root); log.ForEach(Out); Out("OK uninstalled from " + root); return 0;
            }
        }
        catch (Exception ex) { Out("ERROR " + ex.Message); return 1; }
        Out("Unknown option " + args[0]); return 3;
    }
}

sealed class SetupForm : Form
{
    readonly TextBox _path = new() { Dock = DockStyle.Fill };
    readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, BackColor = Color.White };
    readonly Button _install = new() { Text = "Install", AutoSize = true, Padding = new Padding(12, 4, 12, 4) };
    readonly Button _uninstall = new() { Text = "Uninstall", AutoSize = true, Padding = new Padding(12, 4, 12, 4) };
    readonly Button _browse = new() { Text = "Browse…", AutoSize = true };
    readonly InstallerCore _core;

    public SetupForm()
    {
        Text = "HaymakerMP 0.3.0 Setup";
        Width = 640; Height = 420; StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 10);
        _core = new InstallerCore(Log);

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 5, Padding = new Padding(12) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var intro = new Label
        {
            AutoSize = true, MaximumSize = new Size(590, 0),
            Text = "Adds player-hosted multiplayer PvP to Haymaker. Installs UE4SS (mod loader) next to the game " +
                   "exe; original game files are not changed and anything replaced is backed up. " +
                   "In VR, raise both hands above your head for a second to open the multiplayer menu.",
        };
        grid.Controls.Add(intro, 0, 0); grid.SetColumnSpan(intro, 2);
        grid.Controls.Add(new Label { Text = "Haymaker folder:", AutoSize = true, Margin = new Padding(0, 10, 0, 2) }, 0, 1);
        grid.Controls.Add(_path, 0, 2); grid.Controls.Add(_browse, 1, 2);
        grid.Controls.Add(_log, 0, 3); grid.SetColumnSpan(_log, 2);
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true };
        buttons.Controls.Add(_install); buttons.Controls.Add(_uninstall);
        grid.Controls.Add(buttons, 0, 4); grid.SetColumnSpan(buttons, 2);
        Controls.Add(grid);

        _browse.Click += (_, _) =>
        {
            using var d = new FolderBrowserDialog { Description = "Select the Haymaker folder (contains the Haymaker subfolder)" };
            if (d.ShowDialog(this) == DialogResult.OK) { _path.Text = d.SelectedPath; Refresh(); }
        };
        _path.TextChanged += (_, _) => UpdateButtons();
        _install.Click += (_, _) => Run(() =>
        {
            using var p = InstallerCore.OpenPayload() ?? throw new InvalidOperationException("This setup has no payload.");
            _core.Install(_path.Text, p);
            Log("Done. Start Haymaker from Steam; the first launch takes a little longer while UE4SS starts.");
        });
        _uninstall.Click += (_, _) => Run(() => { _core.Uninstall(_path.Text); Log("HaymakerMP removed."); });

        var found = GameLocator.Find();
        _path.Text = found ?? "";
        Log(found != null ? "Found Haymaker at " + found : "Couldn't find Haymaker automatically. Click Browse and pick the game folder.");
        if (found != null && _core.IsInstalled(found)) Log("HaymakerMP is already installed here. Install again to update.");
        UpdateButtons();
    }

    void UpdateButtons()
    {
        bool ok = GameLocator.IsGameRoot(_path.Text);
        _install.Enabled = ok;
        _uninstall.Enabled = ok && _core.IsInstalled(_path.Text);
    }

    void Run(Action a)
    {
        if (InstallerCore.GameRunning()) { MessageBox.Show(this, "Close Haymaker first.", Text); return; }
        UseWaitCursor = true;
        try { a(); }
        catch (Exception ex) { Log("ERROR: " + ex.Message); MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally { UseWaitCursor = false; UpdateButtons(); }
    }

    void Log(string s) => _log.AppendText(s + Environment.NewLine);
}
