// Running the filter: the audio engine (its own hidden process), the supervisor that keeps it
// running while the switch is on, and the VB-CABLE virtual microphone it plays into.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Management;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

// Audio from one device on the shared clock: frame numbers count from the first microphone packet,
// so the reference and the microphone line up no matter when their packets arrive.
sealed class Timeline : ITimeline
{
    const int Size = Dsp.Rate * 7;
    readonly int channels;
    readonly float[] data;
    readonly long[] tags = new long[Size];   // which frame each slot holds
    long offset;
    bool hasOffset;

    public long? Latest { get; private set; }

    public Timeline(int channels)
    {
        this.channels = channels;
        data = new float[Size * channels];
        for (int i = 0; i < Size; i++) tags[i] = long.MinValue;
    }

    static int Slot(long frame)
    {
        long slot = frame % Size;
        return (int)(slot < 0 ? slot + Size : slot);
    }

    // Frames between two QPC times (100 ns units) at 48 kHz, rounded to the nearest frame.
    static long ClockFrame(long stamp, long origin)
    {
        long scaled = (stamp - origin) * 3;   // * 48000 / 10 000 000 == * 3 / 625
        long q = scaled / 625, r = scaled % 625;
        if (r < 0) { q--; r += 625; }
        return 2 * r > 625 ? q + 1 : q;       // 625 is odd, so never exactly half way
    }

    public void Add(Packet packet, long origin)
    {
        if ((packet.Flags & 4) != 0) return;
        long estimate = ClockFrame(packet.Clock, origin) - packet.Position;
        if (!hasOffset || ((packet.Flags & 1) != 0 && Math.Abs(offset - estimate) > 100))
        {
            offset = estimate;
            hasOffset = true;
        }
        long first = packet.Position + offset;
        for (int i = 0; i < packet.Frames; i++)
        {
            int slot = Slot(first + i);
            Array.Copy(packet.Values, i * channels, data, slot * channels, channels);
            tags[slot] = first + i;
        }
        Latest = first + packet.Frames;
    }

    public float[] Extract(long first, int count)
    {
        float[] values = new float[count * channels];
        for (int i = 0; i < count; i++)
        {
            int slot = Slot(first + i);
            if (tags[slot] == first + i) Array.Copy(data, slot * channels, values, i * channels, channels);
        }
        return values;
    }
}

// "R36 Filtre.exe --engine <headphone> <headset mic> <cable input> <state folder> <app process id>"
// Captures what the headset plays (loopback) and its microphone, removes the leak, and plays the
// result into the virtual cable. Writes "ready" into the state folder once running; stops when
// "stop" appears there, when the app is gone, or when a device goes away (exit code 1).
static class Engine
{
    [DllImport("winmm.dll")]
    static extern int timeBeginPeriod(int milliseconds);

    public static int Run(string[] args)
    {
        string stateDir = args[4];
        Process app;
        try { app = Process.GetProcessById(int.Parse(args[5])); }
        catch (ArgumentException) { return 1; }   // the app is already gone
        string logPath = Path.Combine(stateDir, "filter.log");
        if (File.Exists(logPath) && new FileInfo(logPath).Length > 1000000) File.Delete(logPath);
        using (StreamWriter log = new StreamWriter(logPath, true))
        {
            log.AutoFlush = true;
            Action<string> write = delegate(string text) { log.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " " + text); };
            try
            {
                Loop(args[1], args[2], args[3], stateDir, app, write);
                return 0;
            }
            catch (Exception e)
            {
                write("STOPPED " + e.GetType().Name + ": " + e.Message);
                return 1;
            }
        }
    }

    static AudioStream OpenMicrophone(IMMDeviceEnumerator devices, string id)
    {
        try { return new AudioStream(devices, id, StreamKind.Capture, 1, true); }  // raw: no Windows voice processing
        catch (COMException) { return new AudioStream(devices, id, StreamKind.Capture, 1, false); }
        catch (InvalidCastException) { return new AudioStream(devices, id, StreamKind.Capture, 1, false); }
    }

    static void Loop(string usbOut, string usbMic, string cableIn, string stateDir, Process app, Action<string> log)
    {
        timeBeginPeriod(1);   // so the 4 ms pauses below really are 4 ms, not 15.6
        Timeline reference = new Timeline(2), mic = new Timeline(1);
        Tracker tracker = new Tracker(reference, mic, log);
        long? origin = null;
        List<float> toSend = new List<float>();
        string stop = Path.Combine(stateDir, "stop");
        IMMDeviceEnumerator devices = AudioDevices.Enumerator();
        try
        {
            using (AudioStream loopback = new AudioStream(devices, usbOut, StreamKind.Loopback, 2, false))
            using (AudioStream microphone = OpenMicrophone(devices, usbMic))
            // A silent render stream keeps loopback packets flowing while nothing else is playing.
            using (AudioStream silence = new AudioStream(devices, usbOut, StreamKind.Render, 2, false))
            using (AudioStream output = new AudioStream(devices, cableIn, StreamKind.Render, 2, false))
            {
                loopback.Start();
                microphone.Start();
                silence.Start();
                output.Start();
                log("FILTER ACTIVE");
                File.WriteAllText(Path.Combine(stateDir, "ready"), "ready\n");
                Packet packet;
                while (!File.Exists(stop) && !app.HasExited)
                {
                    int quiet = Math.Max(0, silence.Remaining - (silence.Capacity - Dsp.Rate / 30));
                    if (quiet > 0) silence.Write(new float[2 * quiet], quiet);
                    while (microphone.Read(out packet))
                    {
                        if (origin == null)
                        {
                            if ((packet.Flags & 4) != 0) continue;
                            origin = packet.Clock;
                        }
                        mic.Add(packet, origin.Value);
                    }
                    while (loopback.Read(out packet))
                        if (origin != null) reference.Add(packet, origin.Value);
                    toSend.AddRange(tracker.Pull());
                    int count = Math.Min(toSend.Count, Math.Max(0, output.Remaining - (output.Capacity - Dsp.Rate / 20)));
                    if (count > 0)
                    {
                        float[] stereo = new float[2 * count];
                        for (int i = 0; i < count; i++) stereo[2 * i] = stereo[2 * i + 1] = toSend[i];
                        output.Write(stereo, count);
                        toSend.RemoveRange(0, count);
                    }
                    if (toSend.Count > Dsp.Rate / 5) toSend.RemoveRange(0, toSend.Count - Dsp.Rate / 20);
                    Thread.Sleep(4);
                }
            }
        }
        finally { Marshal.ReleaseComObject(devices); }
    }
}

// Keeps the engine running while the switch is on: waits for the headset when it is unplugged,
// starts the engine again when it stops by itself, and points Windows' default microphone at the
// filtered one while it runs (and back at the headset afterwards).
sealed class Supervisor
{
    public volatile string State = "off";   // off, starting, waiting, ready, stopping, failed
    readonly string stateDir;
    Thread thread;
    volatile bool stopping;

    public Supervisor(string stateDir) { this.stateDir = stateDir; }

    public bool Running { get { return thread != null && thread.IsAlive; } }

    public void Start()
    {
        if (Running) return;
        stopping = false;
        State = "starting";
        thread = new Thread(Run) { IsBackground = true };
        thread.Start();
    }

    public void Stop()
    {
        if (!Running) return;
        stopping = true;
        State = "stopping";
    }

    public void StopAndWait()
    {
        Stop();
        if (thread != null) thread.Join(10000);
    }

    void Log(string text)
    {
        try { File.AppendAllText(Path.Combine(stateDir, "control.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + text + "\r\n"); }
        catch (IOException) { }
    }

    void Pause(int milliseconds)
    {
        for (int waited = 0; waited < milliseconds && !stopping; waited += 100) Thread.Sleep(100);
    }

    static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
    }

    // When the filter is off, Windows should not keep pointing at the (now silent) virtual microphone.
    static void RestoreMicrophone(Devices devices)
    {
        if (devices.CableMic == null || devices.HeadsetMic == null) return;
        for (int role = 0; role < 3; role++)
            if (string.Equals(AudioDevices.DefaultId(1, role), devices.CableMic.Id, StringComparison.OrdinalIgnoreCase))
            {
                AudioDevices.SetDefault(devices.HeadsetMic.Id, 1);
                return;
            }
    }

    void StopEngine(Process engine, string stop)
    {
        File.WriteAllText(stop, "stop");
        if (!engine.WaitForExit(5000)) engine.Kill();
    }

    void Run()
    {
        string ready = Path.Combine(stateDir, "ready"), stop = Path.Combine(stateDir, "stop");
        Process engine = null;
        int failures = 0;
        bool failed = false, waitingLogged = false;
        try
        {
            Directory.CreateDirectory(stateDir);
            Delete(ready);
            Delete(stop);
            while (!stopping)
            {
                Devices devices = Devices.Find();
                if (!devices.Complete)
                {
                    // Unplugged (or the cable went away): wait for it to come back.
                    State = "waiting";
                    if (!waitingLogged) Log("Waiting for the headset.");
                    waitingLogged = true;
                    Pause(2000);
                    continue;
                }
                waitingLogged = false;
                State = "starting";
                Cable.KeepName(devices.CableMic, stateDir);
                RestoreMicrophone(devices);
                string arguments = string.Format("--engine \"{0}\" \"{1}\" \"{2}\" \"{3}\" {4}", devices.Headphone.Id,
                    devices.HeadsetMic.Id, devices.CableIn.Id, stateDir, Process.GetCurrentProcess().Id);
                engine = Process.Start(new ProcessStartInfo(Application.ExecutablePath, arguments) { UseShellExecute = false, CreateNoWindow = true });
                DateTime deadline = DateTime.UtcNow.AddSeconds(45);
                while (!File.Exists(ready) && !engine.HasExited && !stopping && DateTime.UtcNow < deadline) Thread.Sleep(250);
                if (File.Exists(ready))
                {
                    failures = 0;
                    AudioDevices.SetDefault(devices.CableMic.Id, 1);
                    State = "ready";
                    while (!engine.WaitForExit(250))
                        if (stopping) StopEngine(engine, stop);
                }
                else if (!engine.HasExited)
                {
                    if (stopping) StopEngine(engine, stop);
                    else engine.Kill();   // hung while opening the audio devices
                }
                Delete(ready);
                if (stopping) break;
                // The engine ended by itself: the headset was unplugged, or the audio devices changed.
                RestoreMicrophone(Devices.Find());
                failures++;
                Log("The filter stopped (attempt " + failures + "); starting it again.");
                // ponytail: gives up after 5 failed starts in a row so a broken audio setup cannot loop
                // forever; a successful start resets the count.
                if (failures >= 5)
                {
                    Log("The filter could not be started.");
                    failed = true;
                    break;
                }
                Pause(2000);
            }
        }
        catch (Exception e)
        {
            Log(e.ToString());
            failed = true;
        }
        finally
        {
            try { if (engine != null && !engine.HasExited) StopEngine(engine, stop); }
            catch (Exception e) { Log(e.Message); }
            try { RestoreMicrophone(Devices.Find()); }
            catch (Exception e) { Log(e.Message); }
            Delete(ready);
            Delete(stop);
            State = failed ? "failed" : "off";
        }
    }
}

// The VB-CABLE virtual cable the filtered sound goes through, shown to other apps as
// "R36 Filtreli Mikrofon".
static class Cable
{
    public const string Name = "R36 Filtreli Mikrofon";
    public const string Interface = "VB-Audio Virtual Cable";
    const string FactoryName = "CABLE Output";
    const string Download = "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip";

    // The user has agreed to R36 using the cable: our install button installed it, or they pressed the
    // button for a cable that was already there. Until then R36 neither uses nor renames it.
    static bool Agreed(string stateDir)
    {
        return File.Exists(Path.Combine(stateDir, "cable-by-r36")) || File.Exists(Path.Combine(stateDir, "cable-agreed"));
    }

    static void Agree(string stateDir)
    {
        Directory.CreateDirectory(stateDir);
        File.WriteAllText(Path.Combine(stateDir, "cable-agreed"), Name);
    }

    // Windows sometimes puts the cable's factory name back; ours goes on again whenever that happens,
    // once the user has agreed. A name the user chose is left alone.
    public static void KeepName(Endpoint mic, string stateDir)
    {
        if (mic != null && mic.Name == FactoryName && Agreed(stateDir)) AudioDevices.Rename(mic.Id, Name);
    }

    // "ok" when the virtual microphone is there and the user has agreed to R36 using it, "missing"
    // otherwise (the install button then installs VB-CABLE, or takes the one already there).
    public static string Check(string stateDir)
    {
        Endpoint mic = Devices.FindCableMic(AudioDevices.List());
        if (mic == null) return "missing";
        if (mic.Name == Name && !Agreed(stateDir)) Agree(stateDir);   // named ours by an earlier version's button
        if (!Agreed(stateDir)) return "missing";
        KeepName(mic, stateDir);
        return "ok";
    }

    // The Kurulum button: downloads VB-CABLE from its official site and runs its own setup (VB-Audio's
    // licence does not allow shipping the driver inside our installer, but lets users install it from
    // vb-audio.com). Returns "ok" or "error: <message for the user>".
    public static string Install(string stateDir)
    {
        try
        {
            Endpoint mic = Devices.FindCableMic(AudioDevices.List());
            if (mic == null)
            {
                string folder = Path.Combine(Path.GetTempPath(), "r36-vbcable");
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
                Directory.CreateDirectory(folder);
                string zip = Path.Combine(folder, "vbcable.zip");
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;   // TLS 1.2
                using (WebClient web = new WebClient()) web.DownloadFile(Download, zip);
                ZipFile.ExtractToDirectory(zip, folder);
                // VB-Audio's own setup window: it asks for administrator rights and has an "Install Driver"
                // button. Do not wait for that window to be closed: it stays open with a "please reboot"
                // message. Watch for the new microphone instead, and carry on the moment Windows shows it.
                Process setup;
                try { setup = Process.Start(new ProcessStartInfo(Path.Combine(folder, "VBCABLE_Setup_x64.exe")) { UseShellExecute = true, Verb = "runas" }); }
                catch (Win32Exception) { return "error: Yönetici izni verilmedi. Kur butonuna tekrar bas."; }
                DateTime deadline = DateTime.UtcNow.AddMinutes(10);
                DateTime? closedAt = null;
                while ((mic = Devices.FindCableMic(AudioDevices.List())) == null && DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(1000);
                    bool closed;
                    try { closed = setup == null || setup.HasExited; }
                    catch (Exception) { closed = false; }   // an elevated process may not be readable
                    if (closed && closedAt == null) closedAt = DateTime.UtcNow;
                    if (closedAt != null && (DateTime.UtcNow - closedAt.Value).TotalSeconds > 30) break;   // closed without installing
                }
                if (mic == null) return "error: Sanal kablo görünmedi. Bilgisayarı yeniden başlatıp kur butonuna tekrar bas.";
                // We installed it, so our uninstaller removes it again. A cable the user had before stays.
                Directory.CreateDirectory(stateDir);
                File.WriteAllText(Path.Combine(stateDir, "cable-by-r36"), "VB-CABLE");
            }
            // The user pressed the button, so R36 may use this cable and give it our name.
            Agree(stateDir);
            if (mic.Name != Name) AudioDevices.Rename(mic.Id, Name);
            return "ok";
        }
        catch (Exception e)
        {
            return "error: " + e.Message;
        }
    }

    // "R36 Filtre.exe --uninstall": run by the uninstaller. If our install button installed VB-CABLE,
    // removes it too; that needs administrator rights, so Windows asks first. (Decided here rather
    // than in setup.iss: Inno Setup evaluates [UninstallRun] conditions at install time, before the
    // button has been pressed.)
    public static int Uninstall(string stateDir)
    {
        if (!File.Exists(Path.Combine(stateDir, "cable-by-r36"))) return 0;
        try
        {
            ProcessStartInfo info = new ProcessStartInfo(Application.ExecutablePath, "--remove-cable") { UseShellExecute = true, Verb = "runas" };
            using (Process remover = Process.Start(info)) if (remover != null) remover.WaitForExit();
        }
        catch (Win32Exception) { }   // the user said no: the cable stays
        return 0;
    }

    // "R36 Filtre.exe --remove-cable", as administrator: removes the VB-CABLE device and its driver.
    public static int Remove()
    {
        using (ManagementObjectSearcher search = new ManagementObjectSearcher(
            "SELECT DeviceID, InfName FROM Win32_PnPSignedDriver WHERE DeviceName = 'VB-Audio Virtual Cable'"))
            foreach (ManagementObject driver in search.Get())
            {
                PnpUtil("/remove-device \"" + driver["DeviceID"] + "\" /subtree");
                string inf = driver["InfName"] as string;
                if (inf != null && inf.StartsWith("oem", StringComparison.OrdinalIgnoreCase)) PnpUtil("/delete-driver " + inf + " /uninstall /force");
            }
        string vb = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VB");
        try { Directory.Delete(Path.Combine(vb, "CABLE"), true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        try { if (Directory.Exists(vb) && Directory.GetFileSystemEntries(vb).Length == 0) Directory.Delete(vb); }
        catch (IOException) { }
        return 0;
    }

    static void PnpUtil(string arguments)
    {
        ProcessStartInfo info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"), arguments) { UseShellExecute = false, CreateNoWindow = true };
        using (Process process = Process.Start(info)) process.WaitForExit(60000);
    }
}
