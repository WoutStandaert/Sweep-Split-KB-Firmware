using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace SweepOverlay;

/// <summary>
/// Finds the keyboard's data port (the second USB serial port boot.py turns on)
/// and reports "L&lt;layer&gt; &lt;pos&gt; &lt;pos&gt;..." lines as states. Uses the Win32 serial
/// API directly: a keyboard that is unplugged mid-read just ends the read.
/// </summary>
sealed class KeyboardLink(string? portName, Action<int, IReadOnlySet<int>> onState, Action<string?> onConnection)
{
    const string AdafruitVid = "VID_239A";

    public void Start()
    {
        var t = new Thread(Run) { IsBackground = true, Name = "keyboard link" };
        t.Start();
    }

    /// <summary>"L1 31 16" -> (1, {31, 16}): layer, then the positions held down.</summary>
    public static (int Layer, HashSet<int> Down)? ParseState(string line)
    {
        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !parts[0].StartsWith('L')) return null;
        if (!int.TryParse(parts[0].AsSpan(1), out int layer)) return null;
        var down = new HashSet<int>();
        foreach (var p in parts.Skip(1))
        {
            if (!int.TryParse(p, out int pos)) return null;
            down.Add(pos);
        }
        return (layer, down);
    }

    /// <summary>COM ports that exist right now and belong to an Adafruit USB device.</summary>
    static List<string> AdafruitPorts()
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var map = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM"))
            if (map != null)
                foreach (var v in map.GetValueNames())
                    if (map.GetValue(v) is string com) present.Add(com);

        var found = new List<string>();
        using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
        if (usb == null) return found;
        foreach (var dev in usb.GetSubKeyNames())
        {
            if (!dev.StartsWith(AdafruitVid, StringComparison.OrdinalIgnoreCase)) continue;
            using var devKey = usb.OpenSubKey(dev);
            if (devKey == null) continue;
            foreach (var inst in devKey.GetSubKeyNames())
            {
                using var p = devKey.OpenSubKey(inst + @"\Device Parameters");
                if (p?.GetValue("PortName") is string com && present.Contains(com) && !found.Contains(com))
                    found.Add(com);
            }
        }
        found.Sort(StringComparer.OrdinalIgnoreCase);
        return found;
    }

    void Run()
    {
        string? lastPort = null;
        while (true)
        {
            try
            {
                var ports = portName != null ? [portName] : AdafruitPorts();
                if (lastPort != null && ports.Remove(lastPort)) ports.Insert(0, lastPort); // the one that worked before first
                foreach (var dev in ports)
                {
                    if (Listen(dev))
                    {
                        lastPort = dev;
                        Log.Write("keyboard gone from " + dev);
                        onConnection(null);
                        onState(0, new HashSet<int>());
                        break;
                    }
                }
            }
            catch (Exception e) { Log.Write("keyboard link: " + e); }
            Thread.Sleep(1000);
        }
    }

    /// <summary>Reads states from one port until it goes away. False if it isn't the data port.</summary>
    bool Listen(string dev)
    {
        using var h = Native.CreateFileW(@"\\.\" + dev, Native.GENERIC_READ | Native.GENERIC_WRITE, 0,
                                         IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid) return false; // busy (e.g. a serial monitor has it) or gone

        var dcb = new Native.DCB { DCBlength = (uint)Marshal.SizeOf<Native.DCB>() };
        Native.GetCommState(h, ref dcb);
        dcb.BaudRate = 115200;
        dcb.Flags = 0x1 | 0x10 | 0x1000; // binary, DTR on, RTS on
        dcb.ByteSize = 8; dcb.Parity = 0; dcb.StopBits = 0;
        Native.SetCommState(h, ref dcb);
        // Return as soon as any bytes arrive, or after 500 ms with none.
        var to = new Native.COMMTIMEOUTS
        {
            ReadIntervalTimeout = uint.MaxValue, ReadTotalTimeoutMultiplier = uint.MaxValue,
            ReadTotalTimeoutConstant = 500, WriteTotalTimeoutConstant = 500,
        };
        if (!Native.SetCommTimeouts(h, ref to))
            return false; // without timeouts a read could block forever; try again later
        Native.EscapeCommFunction(h, Native.SETDTR);

        if (!Native.WriteFile(h, "?"u8.ToArray(), 1, out _, IntPtr.Zero)) // ask for the current layer
            return false;

        bool gotOne = false;
        var deadline = DateTime.UtcNow.AddSeconds(1.5);
        var buf = new byte[256];
        var line = new StringBuilder();
        var lastData = DateTime.UtcNow;
        while (true)
        {
            if (!Native.ReadFile(h, buf, buf.Length, out int n, IntPtr.Zero))
                return gotOne; // unplugged, or the port broke
            if (n > 0) lastData = DateTime.UtcNow;
            else if (gotOne && DateTime.UtcNow - lastData > TimeSpan.FromSeconds(5))
            {
                // Quiet is normal (it only talks on changes), but make sure it's still there.
                if (!Native.WriteFile(h, "?"u8.ToArray(), 1, out _, IntPtr.Zero)) return true;
                lastData = DateTime.UtcNow;
            }
            for (int i = 0; i < n; i++)
            {
                char c = (char)buf[i];
                if (c != '\n') { if (line.Length < 512) line.Append(c); continue; }
                var state = ParseState(line.ToString());
                line.Clear();
                if (state is not { } s) continue;
                if (!gotOne)
                {
                    gotOne = true;
                    Log.Write("keyboard on " + dev);
                    onConnection(dev);
                }
                onState(s.Layer, s.Down);
            }
            if (!gotOne && DateTime.UtcNow > deadline)
                return false; // not the data port (probably the REPL console)
        }
    }
}
