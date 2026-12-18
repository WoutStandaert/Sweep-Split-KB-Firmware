using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using Microsoft.Win32;

namespace SweepOverlay;

/*  Ferris Sweep layer overlay for Windows.

    Shows the active layer of the keyboard on screen while it is held. The
    firmware writes "L<n> <pos>..." to a second USB serial port (enabled by
    boot.py) when the layer changes; this program reads that, takes the key
    labels from keymap.json on the keyboard drive, and draws the layer in an
    always-on-top, click-through window. Layer 0 (Base) hides it.

        SweepOverlay.exe                     run (tray icon)
        SweepOverlay.exe --demo              cycle through the layers, no keyboard needed
        SweepOverlay.exe --autostart on|off  start with Windows

    Options: --port COM7 (skip auto-detection), --keymap path\to\keymap.json,
    --position bottom|top, --opacity 0.92, --scale 1.0.
*/

sealed class Options
{
    public string? Port, Keymap, Autostart;
    public bool Top, Demo;
    public float Opacity = 0.92f, Scale = 1.0f;

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].ToLowerInvariant();
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            float NextFloat() => float.Parse(Next(), CultureInfo.InvariantCulture);
            switch (a)
            {
                case "--port": o.Port = Next().ToUpperInvariant(); break;
                case "--keymap": o.Keymap = Path.GetFullPath(Next()); break;
                case "--position":
                    var p = Next().ToLowerInvariant();
                    if (p is not ("top" or "bottom")) throw new ArgumentException("--position is top or bottom");
                    o.Top = p == "top";
                    break;
                case "--opacity": o.Opacity = Math.Clamp(NextFloat(), 0.1f, 1f); break;
                case "--scale": o.Scale = Math.Clamp(NextFloat(), 0.3f, 4f); break;
                case "--demo": o.Demo = true; break;
                case "--autostart":
                    o.Autostart = Next().ToLowerInvariant();
                    if (o.Autostart is not ("on" or "off")) throw new ArgumentException("--autostart is on or off");
                    break;
                default: throw new ArgumentException("unknown option " + args[i]);
            }
        }
        return o;
    }
}

static class Log
{
    static readonly object Gate = new();
    public static readonly string Path = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SweepOverlay", "overlay.log");

    public static void Write(string msg)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {msg}";
        lock (Gate)
        {
            try { Console.WriteLine(msg); } catch { }
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                var fi = new FileInfo(Path);
                if (fi.Exists && fi.Length > 512 * 1024) File.Move(Path, Path + ".old", true);
                File.AppendAllText(Path, line + Environment.NewLine);
            }
            catch { }
        }
    }
}

static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "SweepLayerOverlay";
    static readonly string OldShortcut = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Sweep layer overlay.lnk");

    public static bool IsOn
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(Name) is string;
        }
    }

    public static void Set(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue(Name, $"\"{Environment.ProcessPath}\"");
        else k.DeleteValue(Name, false);
        // The Python overlay started from a Startup-folder shortcut; this replaces it.
        try { if (File.Exists(OldShortcut)) File.Delete(OldShortcut); } catch { }
    }
}

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        Native.AttachConsole(-1); // so messages show when started from a terminal
        Options opts;
        try { opts = Options.Parse(args); }
        catch (Exception e)
        {
            Console.WriteLine(e.Message);
            return 2;
        }

        if (opts.Autostart != null)
        {
            Autostart.Set(opts.Autostart == "on");
            Console.WriteLine("autostart " + opts.Autostart);
            return 0;
        }

        // Started from inside a job object (a terminal, an IDE, a launcher)? Then
        // whatever owns that job can end us along with itself. Start a copy outside
        // it and leave; if the job doesn't allow that, carry on here.
        if (RelaunchOutsideJob()) return 0;

        // One overlay at a time: a second one couldn't open the port anyway.
        // Same name as the old Python overlay, so the two can't run together.
        using var mutex = new Mutex(false, "SweepLayerOverlay", out bool first);
        if (!opts.Demo && !first)
        {
            Console.WriteLine("The overlay is already running.");
            return 0;
        }
        // Don't stay tied to the terminal we may have been started from:
        // closing a console ends every process attached to it.
        Native.FreeConsole();

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Write("error: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("fatal: " + e.ExceptionObject);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Log.Write("exited");
        Microsoft.Win32.SystemEvents.SessionEnding += (_, e) => Log.Write("Windows session ending: " + e.Reason);
        ApplicationConfiguration.Initialize();
        // If it does crash or hang, Windows starts it again (after it ran for a minute).
        Native.RegisterApplicationRestart(string.Join(' ', args.Select(a => $"\"{a}\"")), 4 | 8);

        Log.Write($"started (version {typeof(Program).Assembly.GetName().Version}, pid {Environment.ProcessId})");
        var keymap = new Keymap(opts.Keymap);
        keymap.Refresh();
        var overlay = new OverlayWindow(opts, keymap);

        if (opts.Demo) StartDemo(overlay, keymap);
        else new KeyboardLink(opts.Port,
                (n, down) => overlay.Post(() => overlay.SetState(n, down)),
                dev => overlay.Post(() => Tray.SetStatus(dev))).Start();

        Tray.Create(overlay, keymap);
        Application.Run();
        Log.Write("quit");
        Tray.Dispose();
        overlay.DestroyHandle();
        return 0;
    }

    static bool RelaunchOutsideJob()
    {
        try
        {
            if (!Native.IsProcessInJob(Native.GetCurrentProcess(), IntPtr.Zero, out bool inJob) || !inJob)
                return false;
            var si = new Native.STARTUPINFO { cb = System.Runtime.InteropServices.Marshal.SizeOf<Native.STARTUPINFO>() };
            var cmd = new System.Text.StringBuilder(Environment.CommandLine);
            if (!Native.CreateProcessW(Environment.ProcessPath, cmd, IntPtr.Zero, IntPtr.Zero, false,
                                       Native.CREATE_BREAKAWAY_FROM_JOB, IntPtr.Zero, Environment.CurrentDirectory,
                                       ref si, out var pi))
                return false; // the job doesn't allow breaking away
            Native.CloseHandle(pi.hThread);
            Native.CloseHandle(pi.hProcess);
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Holds each layer's key and presses a few keys on it, then rests.</summary>
    static void StartDemo(OverlayWindow overlay, Keymap keymap)
    {
        var t = new Thread(() =>
        {
            var rnd = new Random();
            void Send(int n, HashSet<int> d) => overlay.Post(() => overlay.SetState(n, d));
            while (true)
            {
                for (int n = 1; n < Math.Max(2, keymap.Count); n++)
                {
                    var names = keymap.Names;
                    var hold = keymap.Keys(0).Select((k, p) => (k, p))
                        .Where(x => Labels.FaceOf(x.k, names).Layer == n.ToString()).Select(x => x.p).ToHashSet();
                    foreach (var p in Enumerable.Range(0, Keymap.NumKeys).OrderBy(_ => rnd.Next()).Take(4))
                    {
                        Send(n, [.. hold, p]);
                        Thread.Sleep(450);
                        Send(n, [.. hold]);
                        Thread.Sleep(150);
                    }
                    Send(0, []);
                    Thread.Sleep(800);
                }
            }
        }) { IsBackground = true, Name = "demo" };
        t.Start();
    }
}

static class Tray
{
    static NotifyIcon? icon;
    static IntPtr hIcon;

    public static void Create(OverlayWindow overlay, Keymap keymap)
    {
        var menu = new ContextMenuStrip();
        var status = new ToolStripMenuItem("Looking for the keyboard…") { Enabled = false, Name = "status" };
        var preview = new ToolStripMenuItem("Preview layer");
        preview.DropDownItems.Add("(none)"); // so the arrow shows; filled when opened
        preview.DropDownOpening += (_, _) =>
        {
            keymap.Refresh();
            preview.DropDownItems.Clear();
            var names = keymap.Names;
            for (int i = 1; i < names.Count; i++)
            {
                int n = i;
                preview.DropDownItems.Add($"{i}: {names[i]}", null, (_, _) => overlay.Preview(n));
            }
            if (preview.DropDownItems.Count == 0) preview.DropDownItems.Add("(no layers)").Enabled = false;
        };
        var startup = new ToolStripMenuItem("Start with Windows") { CheckOnClick = true };
        menu.Opening += (_, _) => startup.Checked = Autostart.IsOn;
        startup.Click += (_, _) => Autostart.Set(startup.Checked);
        menu.Items.AddRange([
            status, new ToolStripSeparator(), preview, startup,
            new ToolStripMenuItem("Open log", null, (_, _) => OpenLog()),
            new ToolStripSeparator(),
            new ToolStripMenuItem("Quit", null, (_, _) => Application.ExitThread()),
        ]);

        icon = new NotifyIcon { Icon = MakeIcon(), Text = "Sweep layer overlay", ContextMenuStrip = menu, Visible = true };
    }

    public static void SetStatus(string? port)
    {
        if (icon?.ContextMenuStrip?.Items["status"] is { } item)
            item.Text = port != null ? $"Keyboard on {port}" : "Looking for the keyboard…";
        if (icon != null) icon.Text = port != null ? $"Sweep layer overlay ({port})" : "Sweep layer overlay (no keyboard)";
    }

    static void OpenLog()
    {
        try
        {
            if (!File.Exists(Log.Path)) Log.Write("log opened");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Log.Path) { UseShellExecute = true });
        }
        catch (Exception e) { Log.Write("could not open log: " + e.Message); }
    }

    public static void Dispose()
    {
        if (icon != null) { icon.Visible = false; icon.Dispose(); }
        if (hIcon != IntPtr.Zero) Native.DestroyIcon(hIcon);
    }

    /// <summary>A little keyboard: a rounded case with six keys, one of them blue.</summary>
    static Icon MakeIcon()
    {
        using var bmp = new Bitmap(64, 64);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            static GraphicsPath R(float x0, float y0, float x1, float y1, float r)
            {
                var p = new GraphicsPath();
                float d = r * 2;
                p.AddArc(x0, y0, d, d, 180, 90); p.AddArc(x1 - d, y0, d, d, 270, 90);
                p.AddArc(x1 - d, y1 - d, d, d, 0, 90); p.AddArc(x0, y1 - d, d, d, 90, 90);
                p.CloseFigure();
                return p;
            }
            var blue = Color.FromArgb(122, 162, 247);
            using (var c = R(4, 10, 60, 54, 10))
            using (var b = new SolidBrush(Color.FromArgb(38, 40, 48)))
            using (var pen = new Pen(blue, 4))
            {
                g.FillPath(b, c);
                g.DrawPath(pen, c);
            }
            using var light = new SolidBrush(Color.FromArgb(236, 238, 243));
            using var accent = new SolidBrush(blue);
            int i = 0;
            foreach (var x in new[] { 14, 28, 42 })
            {
                using (var k = R(x, 22, x + 9, 31, 2)) g.FillPath(light, k);
                using (var k = R(x, 36, x + 9, 45, 2)) g.FillPath(i == 1 ? accent : light, k);
                i++;
            }
        }
        hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
    }
}
