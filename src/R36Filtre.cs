// R36 Filtre: one small window with an on/off switch for the microphone leak filter.
//   X button      : quits completely (and stops the filter).
//   Minimise      : hides the window in the notification area (tray); the filter keeps running.
//   Gear button   : switches to the settings view (start with Windows).
//   --tray        : start hidden in the tray; this is how the "start with Windows" entry runs it.
// The same exe is also the audio engine (--engine, see Engine.cs), the filter's self-check
// (--selftest) and the uninstaller's helper (--uninstall, --remove-cable).
// Build: ..\build.ps1 (uses the C# compiler that ships with Windows).
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    // Logs, the engine's ready/stop files and the note that our install button installed VB-CABLE.
    public static string StateDir
    {
        get { return Path.GetFullPath(Path.Combine(Application.StartupPath, "..", "work", "r36-filter-state")); }
    }

    [STAThread]
    static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0] : "";
        if (mode == "--engine") return Engine.Run(args);
        if (mode == "--selftest") return SelfCheck.Run(Console.WriteLine) ? 0 : 1;
        if (mode == "--uninstall") return Cable.Uninstall(StateDir);
        if (mode == "--remove-cable") return Cable.Remove();
        bool first;
        using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\R36FiltreShow"))
        using (new Mutex(true, "Local\\R36FiltreApp", out first))
        {
            if (!first) { show.Set(); return 0; }  // already running: ask it to show its window
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.Run(new MainForm(show, Array.IndexOf(args, "--tray") >= 0));
        }
        return 0;
    }
}

class Switch : Control
{
    public bool On;
    public bool Busy;

    public Switch()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.StandardClick, true);
        Cursor = Cursors.Hand;
        TabStop = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) OnClick(EventArgs.Empty);
        base.OnKeyDown(e);
    }

    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent.BackColor);
        int h = Height - 4, w = Width - 4;
        Color track = Busy ? Color.FromArgb(150, 150, 150) : On ? Color.FromArgb(34, 160, 80) : Color.FromArgb(120, 120, 120);
        using (GraphicsPath path = new GraphicsPath())
        using (SolidBrush brush = new SolidBrush(track))
        {
            path.AddArc(2, 2, h, h, 90, 180);
            path.AddArc(2 + w - h, 2, h, h, 270, 180);
            path.CloseFigure();
            g.FillPath(brush, path);
            if (Focused)
                using (Pen pen = new Pen(Color.FromArgb(0, 90, 200), 2)) g.DrawPath(pen, path);
        }
        int knob = h - 8;
        g.FillEllipse(Brushes.White, On ? 2 + w - knob - 4 : 6, 6, knob, knob);
    }
}

class MainForm : Form
{
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr handle);

    const string RunKey = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
    const string RunName = "R36 Filtre";
    readonly string stateDir = Program.StateDir;
    readonly Supervisor supervisor;
    readonly Switch toggle = new Switch();
    readonly Label title = new Label();
    readonly Label state = new Label();
    readonly Label detail = new Label();
    readonly Button setup = new Button();
    readonly Button gear = new Button();
    readonly Label settingsTitle = new Label();
    readonly CheckBox autostart = new CheckBox();
    readonly Label settingsHint = new Label();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly NotifyIcon tray = new NotifyIcon();
    readonly ToolStripMenuItem trayToggle = new ToolStripMenuItem("Filtreyi kapat");
    readonly EventWaitHandle showRequest;
    readonly Icon iconOn = Dot(Color.FromArgb(34, 160, 80));
    readonly Icon iconOff = Dot(Color.FromArgb(120, 120, 120));
    bool startHidden;            // launched with --tray: never show the window until asked
    bool wanted;                 // what the user asked for
    bool hinted;                 // the "still running in the tray" balloon was shown once
    bool inSettings;
    bool autoStarted;            // the filter was switched on once after the microphone was found
    string failure = "";         // why the last start failed, shown until the next try
    volatile string cable = "";  // "ok", "missing", "error: ..." or "" while being checked or installed
    volatile bool installing;    // the install button is at work (not just the start-up check)

    public MainForm(EventWaitHandle show, bool hidden)
    {
        showRequest = show;
        startHidden = hidden;
        supervisor = new Supervisor(stateDir);
        Text = "R36 Filtre";
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(340, 182);
        BackColor = Color.White;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);   // the headset icon compiled into the exe

        gear.Size = new Size(34, 28);
        gear.Location = new Point(302, 2);
        gear.FlatStyle = FlatStyle.Flat;
        gear.FlatAppearance.BorderSize = 0;
        gear.Font = new Font("Segoe UI Symbol", 12f);
        gear.Text = "⚙";
        gear.AccessibleName = "Ayarlar";
        gear.Cursor = Cursors.Hand;
        gear.Click += delegate { ShowSettings(!inSettings); };

        title.Text = "Mikrofon filtresi";
        title.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
        title.AutoSize = true;
        title.Location = new Point(20, 36);

        toggle.Size = new Size(64, 32);
        toggle.Location = new Point(188, 34);
        toggle.AccessibleName = "Mikrofon filtresi";
        toggle.AccessibleRole = AccessibleRole.CheckButton;
        toggle.Click += delegate { if (cable == "ok") Ask(!wanted); };

        state.AutoSize = true;
        state.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
        state.Location = new Point(262, 38);

        detail.AutoSize = false;
        detail.Size = new Size(300, 40);
        detail.Location = new Point(20, 82);
        detail.ForeColor = Color.FromArgb(90, 90, 90);
        detail.Font = new Font("Segoe UI", 9f);

        setup.Size = new Size(300, 36);
        setup.Location = new Point(20, 130);
        setup.Enabled = false;
        setup.Text = "Kontrol ediliyor…";
        setup.Click += delegate { InstallCable(); };

        settingsTitle.Text = "Ayarlar";
        settingsTitle.Font = title.Font;
        settingsTitle.AutoSize = true;
        settingsTitle.Location = title.Location;

        autostart.Text = "Windows açılınca otomatik başlat";
        autostart.AutoSize = true;
        autostart.Location = new Point(22, 80);
        autostart.Checked = AutostartOn();
        autostart.CheckedChanged += delegate { SetAutostart(autostart.Checked); };

        settingsHint.Text = "Açılışta pencere gösterilmez; uygulama sağ alttaki simgede çalışır ve filtreyi kendiliğinden açar.";
        settingsHint.AutoSize = false;
        settingsHint.Size = new Size(300, 56);
        settingsHint.Location = new Point(20, 110);
        settingsHint.ForeColor = detail.ForeColor;
        settingsHint.Font = detail.Font;

        Controls.AddRange(new Control[] { gear, title, toggle, state, detail, setup, settingsTitle, autostart, settingsHint });
        ShowSettings(false);

        ContextMenuStrip menu = new ContextMenuStrip();
        trayToggle.Click += delegate { if (cable == "ok") Ask(!wanted); };
        menu.Items.Add(trayToggle);
        menu.Items.Add("Pencereyi göster", null, delegate { ShowWindow(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Kapat", null, delegate { Close(); });
        tray.ContextMenuStrip = menu;
        tray.Icon = iconOff;
        tray.Text = "R36 Filtre";
        tray.Visible = true;
        tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ShowWindow(); };

        timer.Interval = 500;
        timer.Tick += delegate { if (showRequest.WaitOne(0)) ShowWindow(); Refresh2(); };
        timer.Start();
        // Look for the virtual microphone straight away; Refresh2 turns the filter on once it is there.
        Background(delegate { cable = Cable.Check(stateDir); });
        if (startHidden)
            tray.ShowBalloonTip(4000, "R36 Filtre arka planda çalışıyor", "Açmak için sağ alttaki simgeye tıkla.", ToolTipIcon.Info);
    }

    static void Background(ThreadStart work)
    {
        new Thread(work) { IsBackground = true }.Start();
    }

    // Started with --tray: create the window but keep it invisible until the user asks for it.
    protected override void SetVisibleCore(bool value)
    {
        if (startHidden)
        {
            startHidden = false;
            if (!IsHandleCreated) CreateHandle();
            value = false;
        }
        base.SetVisibleCore(value);
    }

    void ShowSettings(bool show)
    {
        inSettings = show;
        gear.Text = show ? "←" : "⚙";
        gear.AccessibleName = show ? "Geri" : "Ayarlar";
        foreach (Control c in new Control[] { title, toggle, state, detail, setup }) c.Visible = !show;
        foreach (Control c in new Control[] { settingsTitle, autostart, settingsHint }) c.Visible = show;
    }

    static bool AutostartOn()
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
            return key != null && key.GetValue(RunName) != null;
    }

    static void SetAutostart(bool on)
    {
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (on) key.SetValue(RunName, "\"" + Application.ExecutablePath + "\" --tray");
            else key.DeleteValue(RunName, false);
        }
    }

    void ShowWindow()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState != FormWindowState.Minimized) return;
        Hide();                  // minimise = go to the tray; the filter keeps running
        if (!hinted)
        {
            hinted = true;
            tray.ShowBalloonTip(4000, "R36 Filtre arka planda", "Açmak için sağ alttaki simgeye tıkla.", ToolTipIcon.Info);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        tray.Visible = false;
        supervisor.StopAndWait();   // closing turns the filter off and gives Windows its microphone back
        base.OnFormClosing(e);
    }

    void Ask(bool on)
    {
        wanted = on;
        if (on)
        {
            failure = "";
            supervisor.Start();
        }
        else supervisor.Stop();
        Refresh2();
    }

    void InstallCable()
    {
        installing = true;
        cable = "";
        Refresh2();
        Background(delegate
        {
            cable = Cable.Install(stateDir);
            installing = false;
        });
    }

    static Icon Dot(Color color)
    {
        using (Bitmap bitmap = new Bitmap(32, 32))
        {
            using (Graphics g = Graphics.FromImage(bitmap))
            using (SolidBrush brush = new SolidBrush(color))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillEllipse(brush, 2, 2, 28, 28);
                g.FillRectangle(Brushes.White, 13, 8, 6, 11);   // a simple microphone shape
                g.FillEllipse(Brushes.White, 13, 5, 6, 6);
                g.FillRectangle(Brushes.White, 15, 20, 2, 4);
                g.FillRectangle(Brushes.White, 11, 24, 10, 2);
            }
            IntPtr handle = bitmap.GetHicon();
            Icon icon = (Icon)Icon.FromHandle(handle).Clone();
            DestroyIcon(handle);
            return icon;
        }
    }

    void Refresh2()
    {
        string run = supervisor.State;
        bool running = supervisor.Running;
        // Switched on again while the previous run was still shutting down: start once it is gone.
        if (wanted && !running && run != "failed") supervisor.Start();
        string c = cable;
        bool busy = c == "";
        setup.Enabled = !busy && c != "ok";
        setup.Text = busy ? (installing ? "Kuruluyor…" : "Kontrol ediliyor…")
            : c == "ok" ? "✓ R36 Filtreli Mikrofon kurulu" : "R36 Filtreli Mikrofon'u kur";
        if (c == "ok" && !autoStarted) { autoStarted = true; Ask(true); return; }
        string text, info;
        bool spinning = false;
        if (wanted && run == "ready") { text = "Açık"; info = "Uygulamalarda mikrofon olarak R36 Filtreli Mikrofon seçili olsun."; }
        else if (wanted && run == "waiting")
        {
            text = "…";
            info = "Kulaklık takılı değil. Takılınca filtre kendiliğinden açılacak.";
            spinning = true;
        }
        else if (wanted && run == "failed")
        {
            wanted = false;  // it did not start, or kept stopping by itself
            failure = "Başlatılamadı. Sürücü yeni kurulduysa bilgisayarı yeniden başlat.";
            text = "Kapalı";
            info = failure;
        }
        else if (wanted) { text = "…"; info = "Başlatılıyor"; spinning = true; }
        else if (running) { text = "…"; info = "Kapatılıyor"; spinning = true; }
        else { text = "Kapalı"; info = failure != "" ? failure : "Filtre kapalı, mikrofon olduğu gibi gidiyor."; }
        if (text == "Kapalı" && c != "ok")
            info = c.StartsWith("error: ") ? c.Substring(7)
                : installing ? "İndiriliyor. Açılan pencerede Install Driver'a bas."
                : busy ? "" : "Önce aşağıdaki butonla sanal mikrofonu kur.";
        if (state.Text == text && detail.Text == info && toggle.Busy == spinning && toggle.On == wanted) return;
        state.Text = text;
        state.ForeColor = text == "Açık" ? Color.FromArgb(24, 130, 60) : Color.FromArgb(60, 60, 60);
        detail.Text = info;
        toggle.On = wanted;
        toggle.Busy = spinning;
        toggle.Invalidate();
        tray.Icon = text == "Açık" ? iconOn : iconOff;
        tray.Text = "R36 Filtre: " + (spinning ? info : text);
        trayToggle.Text = wanted ? "Filtreyi kapat" : "Filtreyi aç";
    }
}
