using System.Text.Json;

namespace SweepOverlay;

/// <summary>What one key shows: a main label, an optional small one under it.</summary>
sealed class Face
{
    public string Main = "", Sub = "", Kind = "key"; // key | trns | no | layer
    public string? Layer;

    public Face(string main = "", string sub = "", string kind = "key", string? layer = null)
    {
        Main = main; Sub = sub; Kind = kind; Layer = layer;
    }
}

/// <summary>Turns KMK key names from keymap.json into labels. Same rules as the configurator.</summary>
static class Labels
{
    static readonly Dictionary<string, string> Label = new()
    {
        ["MINS"] = "-", ["EQL"] = "=", ["LBRC"] = "[", ["RBRC"] = "]", ["BSLS"] = "\\", ["SCLN"] = ";", ["QUOT"] = "'",
        ["GRV"] = "`", ["COMM"] = ",", ["DOT"] = ".", ["SLSH"] = "/", ["EXLM"] = "!", ["AT"] = "@", ["HASH"] = "#",
        ["DLR"] = "$", ["PERC"] = "%", ["CIRC"] = "^", ["AMPR"] = "&", ["ASTR"] = "*", ["LPRN"] = "(", ["RPRN"] = ")",
        ["UNDS"] = "_", ["PLUS"] = "+", ["LCBR"] = "{", ["RCBR"] = "}", ["PIPE"] = "|", ["COLN"] = ":", ["DQUO"] = "\"",
        ["TILD"] = "~", ["LABK"] = "<", ["RABK"] = ">", ["QUES"] = "?",
        ["ESC"] = "Esc", ["TAB"] = "Tab", ["ENT"] = "Enter", ["SPC"] = "Space", ["BSPC"] = "⌫", ["DEL"] = "Del",
        ["INS"] = "Ins", ["CAPS"] = "Caps", ["PSCR"] = "PrtSc", ["PAUS"] = "Pause", ["SLCK"] = "ScrLk", ["NLCK"] = "NumLk",
        ["LEFT"] = "←", ["DOWN"] = "↓", ["UP"] = "↑", ["RGHT"] = "→", ["RIGHT"] = "→", ["HOME"] = "Home", ["END"] = "End",
        ["PGUP"] = "PgUp", ["PGDN"] = "PgDn",
        ["LCTL"] = "Ctrl", ["LSFT"] = "Shift", ["LALT"] = "Alt", ["LGUI"] = "Win", ["RCTL"] = "Ctrl",
        ["RSFT"] = "Shift", ["RALT"] = "AltGr", ["RGUI"] = "Win",
        ["MUTE"] = "Mute", ["VOLD"] = "Vol−", ["VOLU"] = "Vol+", ["MPLY"] = "Play", ["MPRV"] = "Prev",
        ["MNXT"] = "Next", ["MSTP"] = "Stop", ["BRID"] = "Bri−", ["BRIU"] = "Bri+",
        ["MB_LMB"] = "LClk", ["MB_RMB"] = "RClk", ["MB_MMB"] = "MClk", ["MS_UP"] = "M↑", ["MS_DOWN"] = "M↓",
        ["MS_LEFT"] = "M←", ["MS_RIGHT"] = "M→", ["MW_UP"] = "Wh↑", ["MW_DOWN"] = "Wh↓",
        ["BOOTLOADER"] = "Boot", ["RELOAD"] = "Reload",
        ["N0"] = "0", ["N1"] = "1", ["N2"] = "2", ["N3"] = "3", ["N4"] = "4",
        ["N5"] = "5", ["N6"] = "6", ["N7"] = "7", ["N8"] = "8", ["N9"] = "9",
    };
    static readonly Dictionary<string, string> ModGlyph = new()
    {
        ["LCTL"] = "^", ["RCTL"] = "^", ["LSFT"] = "⇧", ["RSFT"] = "⇧", ["LALT"] = "⌥", ["RALT"] = "⌥",
        ["LGUI"] = "⊞", ["RGUI"] = "⊞",
    };
    static readonly HashSet<string> TrnsNames = ["", "_", "__", "___", "TRNS", "TRANSPARENT"];
    static readonly HashSet<string> NoNames = ["NO", "XXX", "XXXXXXX"];
    static readonly Dictionary<string, string> LayerVerbs = new()
    {
        ["MO"] = "hold", ["TG"] = "toggle", ["TO"] = "go to", ["DF"] = "default", ["TT"] = "tap-toggle",
    };

    static string Lookup(string name) => Label.TryGetValue(name, out var l) ? l : name;

    static List<string> SplitArgs(string s)
    {
        var args = new List<string>();
        int depth = 0;
        var cur = new System.Text.StringBuilder();
        foreach (char ch in s)
        {
            if (ch == '(') depth++;
            else if (ch == ')') depth--;
            if (ch == ',' && depth == 0) { args.Add(cur.ToString().Trim()); cur.Clear(); }
            else cur.Append(ch);
        }
        if (cur.ToString().Trim().Length > 0) args.Add(cur.ToString().Trim());
        return args;
    }

    /// <summary>"HT(Z, LSFT)" -> ("HT", ["Z", "LSFT"]). Keyword arguments are dropped.</summary>
    public static (string Name, List<string> Args) Parse(string expr)
    {
        string s = (expr ?? "").Trim();
        if (s.StartsWith("KC.")) s = s[3..];
        int open = s.IndexOf('(');
        if (open >= 0 && s.EndsWith(')'))
        {
            var args = SplitArgs(s[(open + 1)..^1]).Where(a => !a.Split('(')[0].Contains('=')).ToList();
            return (s[..open].Trim().ToUpperInvariant(), args);
        }
        return (s.ToUpperInvariant(), []);
    }

    static string LabelOf(string expr)
    {
        var (name, args) = Parse(expr);
        if (ModGlyph.TryGetValue(name, out var glyph) && args.Count > 0)
            return glyph + LabelOf(args[0]);
        return Lookup(name);
    }

    public static Face FaceOf(string expr, IReadOnlyList<string> layerNames)
    {
        string LayerName(string arg) =>
            int.TryParse(arg, out int n) ? (n < layerNames.Count ? layerNames[n] : $"Layer {n}") : arg;

        var (name, args) = Parse(expr);
        if (TrnsNames.Contains(name)) return new Face(kind: "trns");
        if (NoNames.Contains(name)) return new Face(kind: "no");
        if (name == "HT" && args.Count >= 2) return new Face(LabelOf(args[0]), Lookup(Parse(args[1]).Name));
        if (name == "LT" && args.Count >= 2) return new Face(LabelOf(args[1]), LayerName(args[0]), "layer", args[0]);
        if (LayerVerbs.TryGetValue(name, out var verb) && args.Count > 0)
            return new Face(LayerName(args[0]), verb, "layer", args[0]);
        return new Face(LabelOf(expr));
    }
}

/// <summary>
/// The keymap in use: keymap.json on a mounted SWEEP* drive, else the one built
/// into this program (firmware/keymap.json at build time). Reloads when it changes.
/// </summary>
sealed class Keymap(string? explicitPath)
{
    public const int NumKeys = 34;
    const string Builtin = "(built in)";

    string? path;
    DateTime mtime;
    List<(string Name, List<string> Keys)> layers = [];

    public IReadOnlyList<string> Names => layers.Select(l => l.Name).ToList();
    public int Count => layers.Count;

    static IEnumerable<string> Candidates(string? explicitPath)
    {
        if (explicitPath != null) { yield return explicitPath; yield break; }
        foreach (var d in DriveInfo.GetDrives())
        {
            string? label = null;
            try
            {
                if (d.DriveType is DriveType.Removable or DriveType.Fixed && d.IsReady)
                    label = d.VolumeLabel;
            }
            catch (Exception) { }
            if (label != null && label.StartsWith("SWEEP", StringComparison.OrdinalIgnoreCase))
                yield return Path.Combine(d.RootDirectory.FullName, "keymap.json");
        }
    }

    /// <summary>Reload if a different file is now the best source, or it changed.</summary>
    public void Refresh()
    {
        foreach (var p in Candidates(explicitPath))
        {
            DateTime t;
            try
            {
                if (!File.Exists(p)) continue;
                t = File.GetLastWriteTimeUtc(p);
            }
            catch (Exception) { continue; }
            if (p == path && t == mtime) return;
            try
            {
                Load(File.ReadAllText(p));
                path = p; mtime = t;
                Log.Write("keymap: " + p);
                return;
            }
            catch (Exception e) { Log.Write($"could not read {p} - {e.Message}"); }
        }
        if (path == Builtin) return;
        try
        {
            using var s = typeof(Keymap).Assembly.GetManifestResourceStream("keymap.json")!;
            Load(new StreamReader(s).ReadToEnd());
            path = Builtin;
            Log.Write("keymap: built-in copy (no keyboard drive found)");
        }
        catch (Exception e) { Log.Write("built-in keymap unreadable: " + e.Message); }
    }

    void Load(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var result = new List<(string, List<string>)>();
        if (doc.RootElement.TryGetProperty("layers", out var ls) && ls.ValueKind == JsonValueKind.Array)
        {
            int i = 0;
            foreach (var l in ls.EnumerateArray())
            {
                string name = l.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() != ""
                    ? n.GetString()! : $"Layer {i}";
                var keys = new List<string>();
                if (l.TryGetProperty("keys", out var ks) && ks.ValueKind == JsonValueKind.Array)
                    foreach (var k in ks.EnumerateArray())
                        keys.Add(k.ValueKind == JsonValueKind.String ? k.GetString()! : k.ToString());
                result.Add((name, keys));
                i++;
            }
        }
        layers = result;
    }

    public string NameOf(int n) => n < layers.Count ? layers[n].Name : $"Layer {n}";

    public string[] Keys(int n)
    {
        var keys = n < layers.Count ? layers[n].Keys : [];
        var result = new string[NumKeys];
        for (int i = 0; i < NumKeys; i++) result[i] = i < keys.Count ? keys[i] : "NO";
        return result;
    }
}
