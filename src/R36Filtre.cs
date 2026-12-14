// R36 Filtre: one small window with an on/off switch for the microphone leak filter.
// It only starts and stops work\r36_filter_control.ps1 and shows whether the filter is running.
//   X button      : quits completely (and stops the filter).
//   Minimise      : hides the window in the notification area (tray); the filter keeps running.
//   Gear button   : switches to the settings view (start with Windows).
//   --tray        : start hidden in the tray; this is how the "start with Windows" entry runs it.
// Build: ..\build.ps1 (uses the C# compiler that ships with Windows).
using System;
using System.Diagnostics;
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

    [STAThread]
    static void Main(string[] args)
    {
        bool first;
        using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\R36FiltreShow"))
        using (new Mutex(true, "Local\\R36FiltreApp", out first))
        {
            if (!first) { show.Set(); return; }  // already running: ask it to show its window
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.Run(new MainForm(show, Array.IndexOf(args, "--tray") >= 0));
        }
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

    const string FilterMutex = "Local\\R36MicrophoneFilter";
    const string RunKey = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
    const string RunName = "R36 Filtre";
    readonly string work = Path.GetFullPath(Path.Combine(Application.StartupPath, "..", "work"));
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
    Process installer;           // install_cable.ps1, checking or installing the virtual microphone
    bool checking;               // the running installer is only looking
    bool autoStarted;            // the filter was switched on once after the microphone was found
    DateTime asked = DateTime.MinValue;
    DateTime started = DateTime.MinValue;

    public MainForm(EventWaitHandle show, bool hidden)
    {
        showRequest = show;
        startHidden = hidden;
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
        toggle.Click += delegate { if (CableState() == "ok") Ask(!wanted); };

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
        setup.Click += delegate { RunCable(false); };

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
        trayToggle.Click += delegate { if (CableState() == "ok") Ask(!wanted); };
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
        // Check for the virtual microphone straight away; Refresh2 turns the filter on once it is there.
        RunCable(true);
        if (startHidden)
            tray.ShowBalloonTip(4000, "R36 Filtre arka planda çalışıyor", "Açmak için sağ alttaki simgeye tıkla.", ToolTipIcon.Info);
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
        if (Running()) Control("Stop", true);        // closing turns the filter off
        base.OnFormClosing(e);
    }

    void Ask(bool on)
    {
        wanted = on;
        asked = DateTime.Now;
        if (on != Running()) Control(on ? "Start" : "Stop", false);
        Refresh2();
    }

    ProcessStartInfo Script(string name, string arguments)
    {
        ProcessStartInfo info = new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "WindowsPowerShell\\v1.0\\powershell.exe"),
            "-NoProfile -ExecutionPolicy RemoteSigned -File \"" + Path.Combine(work, name) + "\" " + arguments);
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        return info;
    }

    void Control(string mode, bool wait)
    {
        started = DateTime.Now;
        try
        {
            using (Process p = Process.Start(Script("r36_filter_control.ps1", "-Mode " + mode))) { if (wait) p.WaitForExit(8000); }
        }
        catch (Exception e) { detail.Text = e.Message; }
    }

    static bool Running()
    {
        Mutex m;
        if (!Mutex.TryOpenExisting(FilterMutex, out m)) return false;
        m.Dispose();
        return true;
    }

    string CableFile { get { return Path.Combine(work, "r36-filter-state", "cable.txt"); } }

    // "ok", "missing", "error: ..." as written by install_cable.ps1, or "" while it is still running.
    string CableState()
    {
        if (installer != null && !installer.HasExited) return "";
        try { return File.ReadAllText(CableFile).Trim(); }
        catch (IOException) { return ""; }
    }

    void RunCable(bool check)
    {
        try { File.Delete(CableFile); } catch (IOException) { }
        checking = check;
        try { installer = Process.Start(Script("install_cable.ps1", check ? "-Check" : "")); }
        catch (Exception e) { detail.Text = e.Message; }
        Refresh2();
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
        bool running = Running();
        bool ready = running && File.Exists(Path.Combine(work, "r36-filter-state", "ready"));
        bool waiting = (DateTime.Now - asked).TotalSeconds < 25;
        if (!wanted && ready && !waiting) wanted = true;  // started from outside the app
        // A previous filter that is still shutting down makes a start request do nothing: ask again.
        if (wanted && !running && waiting && (DateTime.Now - started).TotalSeconds > 4) Control("Start", false);
        string cable = CableState();
        bool installing = installer != null && !installer.HasExited;
        setup.Enabled = !installing && cable != "ok";
        setup.Text = installing ? (checking ? "Kontrol ediliyor…" : "Kuruluyor…")
            : cable == "ok" ? "✓ R36 Filtreli Mikrofon kurulu" : "R36 Filtreli Mikrofon'u kur";
        if (cable == "ok" && !autoStarted) { autoStarted = true; Ask(true); return; }
        string text, info;
        bool busy = false;
        if (wanted && ready) { text = "Açık"; info = "Uygulamalarda mikrofon olarak R36 Filtreli Mikrofon seçili olsun."; }
        else if (wanted && running && File.Exists(Path.Combine(work, "r36-filter-state", "waiting")))
        {
            text = "…";          // the supervisor script is waiting for the headset to be plugged in
            info = "Kulaklık takılı değil. Takılınca filtre kendiliğinden açılacak.";
            busy = true;
        }
        else if (wanted && (running || waiting)) { text = "…"; info = "Başlatılıyor"; busy = true; }
        else if (wanted)
        {
            wanted = false;  // it did not start, or it stopped by itself
            text = "Kapalı";
            info = "Başlatılamadı. Sürücü yeni kurulduysa bilgisayarı yeniden başlat.";
        }
        else if (running && waiting) { text = "…"; info = "Kapatılıyor"; busy = true; }
        else { text = "Kapalı"; info = detail.Text.StartsWith("Başlatılamadı") ? detail.Text : "Filtre kapalı, mikrofon olduğu gibi gidiyor."; }
        if (text == "Kapalı" && cable != "ok")
            info = cable.StartsWith("error: ") ? cable.Substring(7)
                : installing ? (checking ? "" : "İndiriliyor. Açılan pencerede Install Driver'a bas.")
                : "Önce aşağıdaki butonla sanal mikrofonu kur.";
        if (state.Text == text && detail.Text == info && toggle.Busy == busy && toggle.On == wanted) return;
        state.Text = text;
        state.ForeColor = text == "Açık" ? Color.FromArgb(24, 130, 60) : Color.FromArgb(60, 60, 60);
        detail.Text = info;
        toggle.On = wanted;
        toggle.Busy = busy;
        toggle.Invalidate();
        tray.Icon = text == "Açık" ? iconOn : iconOff;
        tray.Text = "R36 Filtre: " + (busy ? info : text);
        trayToggle.Text = wanted ? "Filtreyi kapat" : "Filtreyi aç";
    }
}
