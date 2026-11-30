// Randomizes the order of a Wallpaper Engine playlist, for playlists set to "Sorted".
// Install.cmd compiles this and FluentUI.cs with the C# 5 compiler that ships with Windows (.NET Framework 4),
// so newer C# syntax (string interpolation, ?., => members, out var) isn't available.
//
// How it works: Wallpaper Engine keeps its playlists in config.json (<user>.general.playlists), and also
// copies the playlist into each monitor's current selection. This tool rewrites only the text of the
// playlist's "items" entries, in place, so the rest of the file stays byte-for-byte identical. Reload the
// playlist in Wallpaper Engine afterwards to pick up the new order.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using FluentUI;
using Microsoft.Win32;

static class Native
{
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hwnd, StringBuilder name, int maxCount);
    [DllImport("user32.dll")] public static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] public static extern int SetWindowTheme(IntPtr hwnd, string appName, string idList);
}

// ---- A JSON reader that remembers where each value sits in the text ------------------------------------------

class Node
{
    public char Kind;            // 'o' object, 'a' array, 's' string, 'p' number / true / false / null
    public int Start, End;       // span in the text; End is exclusive
    public string Str;           // unescaped value of a string
    public List<string> Keys;    // members of an object, in file order
    public List<Node> Children;  // member values of an object, or elements of an array

    public Node Get(string key)
    {
        if (Kind != 'o') return null;
        for (int i = 0; i < Keys.Count; i++)
            if (Keys[i] == key) return Children[i];
        return null;
    }
}

class Scanner
{
    readonly string s;
    int p;

    Scanner(string text) { s = text; }

    public static Node Parse(string text)
    {
        var scanner = new Scanner(text);
        Node node = scanner.Value();
        scanner.Skip();
        if (scanner.p != text.Length) throw scanner.Fail("Unexpected text after the JSON value");
        return node;
    }

    Exception Fail(string message) { return new FormatException(message + " (at character " + p + ")"); }

    void Skip() { while (p < s.Length && char.IsWhiteSpace(s[p])) p++; }

    void Expect(char c)
    {
        if (p >= s.Length || s[p] != c) throw Fail("Expected '" + c + "'");
        p++;
    }

    Node Value()
    {
        Skip();
        if (p >= s.Length) throw Fail("Unexpected end of text");
        var node = new Node { Start = p };
        char c = s[p];
        if (c == '{')
        {
            node.Kind = 'o';
            node.Keys = new List<string>();
            node.Children = new List<Node>();
            p++;
            Skip();
            if (p < s.Length && s[p] == '}') p++;
            else
            {
                for (;;)
                {
                    Skip();
                    if (p >= s.Length || s[p] != '"') throw Fail("Expected a member name");
                    node.Keys.Add(ReadString());
                    Skip();
                    Expect(':');
                    node.Children.Add(Value());
                    Skip();
                    if (p < s.Length && s[p] == ',') { p++; continue; }
                    Expect('}');
                    break;
                }
            }
        }
        else if (c == '[')
        {
            node.Kind = 'a';
            node.Children = new List<Node>();
            p++;
            Skip();
            if (p < s.Length && s[p] == ']') p++;
            else
            {
                for (;;)
                {
                    node.Children.Add(Value());
                    Skip();
                    if (p < s.Length && s[p] == ',') { p++; continue; }
                    Expect(']');
                    break;
                }
            }
        }
        else if (c == '"')
        {
            node.Kind = 's';
            node.Str = ReadString();
        }
        else
        {
            node.Kind = 'p';
            while (p < s.Length && !char.IsWhiteSpace(s[p]) && ",]}".IndexOf(s[p]) < 0) p++;
            if (p == node.Start) throw Fail("Unexpected character '" + c + "'");
        }
        node.End = p;
        return node;
    }

    string ReadString()
    {
        var sb = new StringBuilder();
        p++; // opening quote
        for (;;)
        {
            if (p >= s.Length) throw Fail("Unterminated string");
            char c = s[p++];
            if (c == '"') return sb.ToString();
            if (c != '\\') { sb.Append(c); continue; }
            if (p >= s.Length) throw Fail("Unterminated string");
            char e = s[p++];
            switch (e)
            {
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u':
                    if (p + 4 > s.Length) throw Fail("Bad \\u escape");
                    sb.Append((char)Convert.ToInt32(s.Substring(p, 4), 16));
                    p += 4;
                    break;
                default: sb.Append(e); break; // \" \\ \/
            }
        }
    }
}

// ---- Wallpaper Engine's config.json ---------------------------------------------------------------------------

class Playlist
{
    public string Name;
    public string Order;   // "sorted" or "random": Wallpaper Engine's own play order
    public Node Node;
    public Node Items;

    public List<string> Values()
    {
        return Items.Children.Select(c => c.Str).ToList();
    }
}

class Edit
{
    public int Start, End;
    public string Text;
}

class WeConfig
{
    public string Text;
    public bool Bom;
    public Node Root;
    public Node General;   // <user>.general
    public Node PlaylistArray;
    public readonly List<Playlist> Playlists = new List<Playlist>();

    public static WeConfig Load(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        int skip = bom ? 3 : 0;
        // Strict decoding, so a file that isn't valid UTF-8 is refused instead of being damaged on save
        string text = new UTF8Encoding(false, true).GetString(bytes, skip, bytes.Length - skip);
        return FromText(text, bom);
    }

    public static WeConfig FromText(string text, bool bom)
    {
        var cfg = new WeConfig { Text = text, Bom = bom, Root = Scanner.Parse(text) };
        if (cfg.Root.Kind != 'o') throw new InvalidDataException("config.json isn't a JSON object.");
        // The Steam user's section is the one holding general.playlists
        foreach (Node user in cfg.Root.Children)
        {
            Node general = user.Get("general");
            Node playlists = general == null ? null : general.Get("playlists");
            if (playlists != null && playlists.Kind == 'a')
            {
                cfg.General = general;
                cfg.PlaylistArray = playlists;
                break;
            }
        }
        if (cfg.General == null) throw new InvalidDataException("No playlists section found in config.json.");

        foreach (Node element in cfg.PlaylistArray.Children)
        {
            Node name = element.Get("name");
            Node items = element.Get("items");
            if (name == null || name.Kind != 's' || items == null || items.Kind != 'a') continue;
            if (items.Children.Any(c => c.Kind != 's')) continue;
            Node settings = element.Get("settings");
            Node order = settings == null ? null : settings.Get("order");
            cfg.Playlists.Add(new Playlist
            {
                Name = name.Str,
                Order = order != null && order.Kind == 's' ? order.Str : "",
                Node = element,
                Items = items,
            });
        }
        return cfg;
    }

    // The playlist is also copied into each monitor's current selection (and the recent-configuration
    // history). Those copies that hold the same wallpapers are reordered along with the playlist, so the
    // change takes effect right away; copies of an older version of the playlist are left alone.
    void FindCopies(Node node, string name, List<string> sortedValues, List<Node> found)
    {
        if (node == PlaylistArray) return;
        if (node.Kind == 'o')
        {
            Node n = node.Get("name");
            Node items = node.Get("items");
            if (n != null && n.Kind == 's' && n.Str == name && items != null && items.Kind == 'a'
                && items.Children.All(c => c.Kind == 's')
                && items.Children.Select(c => c.Str).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(sortedValues))
                found.Add(items);
        }
        if (node.Children != null)
            foreach (Node child in node.Children)
                if (child.Kind == 'o' || child.Kind == 'a') FindCopies(child, name, sortedValues, found);
    }

    static void AddEdits(string text, Node items, List<string> order, List<Edit> edits)
    {
        // Reuse each entry's own text, so quoting and escaping stay exactly as Wallpaper Engine wrote them
        var raw = new Dictionary<string, string>();
        foreach (Node child in items.Children) raw[child.Str] = text.Substring(child.Start, child.End - child.Start);
        for (int i = 0; i < items.Children.Count; i++)
            edits.Add(new Edit { Start = items.Children[i].Start, End = items.Children[i].End, Text = raw[order[i]] });
    }

    // Returns the config text with the playlist (and its current copies) in the given order. order must be
    // a permutation of the playlist's wallpapers.
    public string Reorder(Playlist target, List<string> order, out int copies)
    {
        List<string> sorted = target.Values().OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (!order.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(sorted))
            throw new InvalidOperationException("The new order doesn't hold the same wallpapers as the playlist.");

        var edits = new List<Edit>();
        AddEdits(Text, target.Items, order, edits);
        var found = new List<Node>();
        FindCopies(General, target.Name, sorted, found);
        foreach (Node items in found) AddEdits(Text, items, order, edits);
        copies = found.Count;

        edits.Sort((a, b) => a.Start.CompareTo(b.Start));
        var sb = new StringBuilder(Text.Length);
        int pos = 0;
        foreach (Edit e in edits)
        {
            sb.Append(Text, pos, e.Start - pos);
            sb.Append(e.Text);
            pos = e.End;
        }
        sb.Append(Text, pos, Text.Length - pos);
        return sb.ToString();
    }

    public static void Save(string path, string text, bool bom)
    {
        Scanner.Parse(text); // never write something that isn't well-formed
        byte[] body = new UTF8Encoding(false).GetBytes(text);
        byte[] all = body;
        if (bom) all = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(body).ToArray();
        string temp = path + ".shuffle.tmp";
        File.WriteAllBytes(temp, all);
        File.Replace(temp, path, null);
    }
}

static class Shuffling
{
    // Fisher-Yates
    public static List<string> Shuffled(List<string> values)
    {
        var rng = new Random(BitConverter.ToInt32(Guid.NewGuid().ToByteArray(), 0));
        var list = new List<string>(values);
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            string t = list[i]; list[i] = list[j]; list[j] = t;
        }
        return list;
    }

    // The saved order for the wallpapers still in the playlist, then any added since, in their current order
    public static List<string> RestoreOrder(List<string> saved, List<string> current)
    {
        var remaining = new Dictionary<string, int>();
        foreach (string c in current)
        {
            int n;
            remaining.TryGetValue(c, out n);
            remaining[c] = n + 1;
        }
        var result = new List<string>();
        foreach (string s in saved)
        {
            int n;
            if (remaining.TryGetValue(s, out n) && n > 0) { result.Add(s); remaining[s] = n - 1; }
        }
        foreach (string c in current)
        {
            if (remaining[c] > 0) { result.Add(c); remaining[c]--; }
        }
        return result;
    }
}

// ---- Undo history, kept in a file next to the exe so it survives restarts ----------------------------------

class History
{
    const int PerPlaylist = 10;
    readonly string path;
    readonly List<Dictionary<string, object>> entries = new List<Dictionary<string, object>>();

    static JavaScriptSerializer Serializer() { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }; }

    static List<string> Strings(object value)
    {
        var result = new List<string>();
        var list = value as System.Collections.IEnumerable;
        if (list != null && !(value is string))
            foreach (object o in list) result.Add(o as string ?? "");
        return result;
    }

    public History(string path)
    {
        this.path = path;
        try
        {
            var list = Serializer().DeserializeObject(File.ReadAllText(path)) as System.Collections.IEnumerable;
            if (list != null)
                foreach (object o in list)
                {
                    var d = o as Dictionary<string, object>;
                    if (d != null && d.ContainsKey("playlist") && d.ContainsKey("items")) entries.Add(d);
                }
        }
        catch (Exception)
        {
        }
    }

    public int Count(string playlist)
    {
        return entries.Count(e => (e["playlist"] as string) == playlist);
    }

    public List<string> Latest(string playlist)
    {
        Dictionary<string, object> entry = entries.LastOrDefault(e => (e["playlist"] as string) == playlist);
        return entry == null ? null : Strings(entry["items"]);
    }

    public void Push(string playlist, List<string> items)
    {
        entries.Add(new Dictionary<string, object>
        {
            { "time", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") },
            { "playlist", playlist },
            { "items", items },
        });
        while (Count(playlist) > PerPlaylist)
            entries.Remove(entries.First(e => (e["playlist"] as string) == playlist));
        Save();
    }

    public void DropLatest(string playlist)
    {
        Dictionary<string, object> entry = entries.LastOrDefault(e => (e["playlist"] as string) == playlist);
        if (entry != null) entries.Remove(entry);
        Save();
    }

    void Save()
    {
        try { File.WriteAllText(path, Serializer().Serialize(entries)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

// ---- Finding, closing and restarting Wallpaper Engine ----------------------------------------------------------

class WeProcess
{
    public int Id;
    public string Exe;
    public string CommandLine;

    public bool IsEngine
    {
        get
        {
            string name = Path.GetFileName(Exe).ToLowerInvariant();
            return (name == "wallpaper64.exe" || name == "wallpaper32.exe")
                && (CommandLine == null || CommandLine.IndexOf("-control", StringComparison.OrdinalIgnoreCase) < 0);
        }
    }
}

static class WallpaperEngine
{
    // Every process started from Wallpaper Engine's folder (engine, UI, web wallpaper helpers), except its
    // elevated helper service
    public static List<WeProcess> Running(string folder)
    {
        var list = new List<WeProcess>();
        string root = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
        using (var searcher = new ManagementObjectSearcher("SELECT ProcessId, ExecutablePath, CommandLine FROM Win32_Process"))
        using (ManagementObjectCollection results = searcher.Get())
        {
            foreach (ManagementBaseObject mo in results)
            {
                string exe = mo["ExecutablePath"] as string;
                if (exe == null || !exe.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                if (Path.GetFileName(exe).StartsWith("wallpaperservice", StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(new WeProcess { Id = Convert.ToInt32(mo["ProcessId"]), Exe = exe, CommandLine = mo["CommandLine"] as string });
                mo.Dispose();
            }
        }
        return list;
    }

    static bool Alive(WeProcess wp)
    {
        try
        {
            using (Process p = Process.GetProcessById(wp.Id)) return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    // The thread that owns one of the engine's hidden windows, i.e. the one running its message loop
    static uint WindowThread(uint pid, string className)
    {
        uint thread = 0;
        Native.EnumWindows(delegate(IntPtr hwnd, IntPtr lParam)
        {
            uint owner;
            uint t = Native.GetWindowThreadProcessId(hwnd, out owner);
            if (owner == pid)
            {
                var name = new StringBuilder(256);
                Native.GetClassName(hwnd, name, 256);
                if (name.ToString() == className) thread = t;
            }
            return true;
        }, IntPtr.Zero);
        return thread;
    }

    // Quits the way the tray menu's Quit does. Wallpaper Engine has no quit command and its tray menu can't be
    // reached reliably (the taskbar may be auto-hidden), so the engine's message loop is ended with WM_QUIT: it
    // shuts down normally, and the UI processes go with it. Ending the processes instead leaves the
    // HKCU\Software\WallpaperEngine\faultyShutdown flag set, and Wallpaper Engine then shows its "did not shut
    // down correctly" Safe Start dialog on the next start. Anything still running after 10 s is ended.
    public static void Stop(List<WeProcess> processes)
    {
        foreach (WeProcess wp in processes.Where(p => p.IsEngine))
        {
            uint thread = WindowThread((uint)wp.Id, "WPEEventWindow");
            if (thread != 0) Native.PostThreadMessage(thread, 0x0012, IntPtr.Zero, IntPtr.Zero); // WM_QUIT
        }
        for (int i = 0; i < 50 && processes.Any(Alive); i++) Thread.Sleep(200);

        foreach (WeProcess wp in processes.Where(Alive))
        {
            try
            {
                using (Process p = Process.GetProcessById(wp.Id)) p.Kill();
            }
            catch (ArgumentException) { }            // already gone
            catch (InvalidOperationException) { }
            catch (Win32Exception ex)
            {
                throw new InvalidOperationException("Couldn't close " + Path.GetFileName(wp.Exe) + ": " + ex.Message + " Close Wallpaper Engine yourself and try again.");
            }
        }
        foreach (WeProcess wp in processes)
        {
            try
            {
                using (Process p = Process.GetProcessById(wp.Id)) p.WaitForExit(10000);
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
        Thread.Sleep(500); // let go of config.json
    }

    // Starts the engine again with the arguments it had; does nothing if it's already running
    public static void Restart(string folder, List<WeProcess> before)
    {
        WeProcess engine = before.FirstOrDefault(p => p.IsEngine);
        if (engine == null || Running(folder).Any(p => p.IsEngine)) return;
        string args = "";
        string command = (engine.CommandLine ?? "").Trim();
        if (command.StartsWith("\""))
        {
            int end = command.IndexOf('"', 1);
            if (end >= 0) args = command.Substring(end + 1).Trim();
        }
        else
        {
            int space = command.IndexOf(' ');
            if (space >= 0) args = command.Substring(space + 1).Trim();
        }
        Process.Start(new ProcessStartInfo(engine.Exe, args) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(engine.Exe) });
    }

    // Wallpaper Engine's config.json: remembered path, the running engine's folder, then the Steam libraries
    public static string FindConfig(JsonSettings settings)
    {
        string saved = settings.GetString("configPath", null);
        if (saved != null && File.Exists(saved)) return saved;

        var folders = new List<string>();
        foreach (string name in new[] { "wallpaper64", "wallpaper32" })
            foreach (Process p in Process.GetProcessesByName(name))
            {
                try { folders.Add(Path.GetDirectoryName(p.MainModule.FileName)); }
                catch (Exception) { }
                p.Dispose();
            }

        var steamRoots = new List<string>();
        using (RegistryKey steam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
        {
            string steamPath = steam == null ? null : steam.GetValue("SteamPath") as string;
            if (steamPath != null) steamRoots.Add(steamPath.Replace('/', '\\'));
        }
        steamRoots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"));
        foreach (string root in steamRoots.ToList())
        {
            try
            {
                string vdf = File.ReadAllText(Path.Combine(root, @"steamapps\libraryfolders.vdf"));
                foreach (Match m in Regex.Matches(vdf, "\"path\"\\s+\"([^\"]+)\""))
                    steamRoots.Add(m.Groups[1].Value.Replace("\\\\", "\\"));
            }
            catch (Exception) { }
        }
        foreach (string root in steamRoots) folders.Add(Path.Combine(root, @"steamapps\common\wallpaper_engine"));

        foreach (string folder in folders)
        {
            string config = Path.Combine(folder, "config.json");
            if (File.Exists(config)) return config;
        }
        return null;
    }
}

// ---- The window -----------------------------------------------------------------------------------------------

// Text that wraps inside its box; the Danger color marks errors
class StatusLabel : GlassControl
{
    bool isError;

    public StatusLabel()
    {
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
    }

    public bool IsError
    {
        get { return isError; }
        set { isError = value; Invalidate(); }
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        Invalidate();
    }

    protected override void PaintContent(Graphics g)
    {
        using (var brush = new SolidBrush(isError ? Palette.Danger : Palette.Text))
            g.DrawString(Text, Font, brush, new RectangleF(0, 0, Width, Height));
    }
}

class MainForm : FluentForm
{
    readonly string configPath;
    readonly string folder;
    readonly bool devMode;   // --config: edit that file only; never touch Wallpaper Engine's processes
    readonly History history;
    readonly JsonSettings settings = JsonSettings.NextToExecutable();
    readonly CheckedListBox list;
    readonly SurfacePanel listPanel;
    readonly ButtonBar buttonBar;
    readonly IconButton shuffle, undo, theme;
    readonly StatusLabel status;
    WeConfig cfg;
    bool loading;

    public MainForm(string configPath, bool devMode, string historyPath)
    {
        this.configPath = configPath;
        this.devMode = devMode;
        folder = Path.GetDirectoryName(configPath);
        history = new History(historyPath);

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9);
        Text = "Wallpaper Playlist Shuffler";
        ClientSize = new Size(560, 260);
        MinimumSize = new Size(200, 200);
        StartPosition = FormStartPosition.CenterScreen;
        MinimizeBox = false;
        MaximizeBox = false;

        var label = new GlassLabel { Text = "Playlists to shuffle:", Location = new Point(12, 12) };

        list = new CheckedListBox
        {
            CheckOnClick = true,
            BorderStyle = BorderStyle.None,
            IntegralHeight = false,
            Font = new Font("Segoe UI", 10),
            Dock = DockStyle.Fill,
        };
        listPanel = new SurfacePanel
        {
            Location = new Point(12, 34),
            Size = new Size(404, 170),
            Padding = new Padding(8, 6, 4, 6),
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
        };
        listPanel.Controls.Add(list);

        shuffle = new IconButton { Icon = ShuffleIcon };
        undo = new IconButton { Icon = Icons.Undo };
        theme = new IconButton();
        buttonBar = new ButtonBar
        {
            Location = new Point(424, 34),
            Size = new Size(124, 32),
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
        };
        buttonBar.AddGroup(shuffle, undo);
        buttonBar.AddTrailingGroup(theme);

        status = new StatusLabel
        {
            Location = new Point(12, 212),
            Size = new Size(536, 40),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
        };

        Controls.AddRange(new Control[] { label, listPanel, buttonBar, status });
        SolidContent = listPanel;
        ResumeLayout();

        ThemeChanged += OnThemeChanged;
        ThemeMode = settings.GetEnum("theme", ThemeMode.System);

        theme.Click += delegate
        {
            ThemeMode = (ThemeMode)(((int)ThemeMode + 1) % 3);
            settings.Set("theme", ThemeMode);
        };
        shuffle.Click += delegate { Run(false); };
        undo.Click += delegate { Run(true); };
        // ItemCheck fires before the item's state changes, so look at the list afterwards
        list.ItemCheck += delegate
        {
            if (loading) return;
            BeginInvoke(new Action(delegate
            {
                settings.Set("checked", string.Join("\n", CheckedNames().ToArray()));
                RefreshState();
            }));
        };

        string saved = settings.GetString("checked", settings.GetString("playlist", ""));
        LoadConfig(new HashSet<string>(saved.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries)));
    }

    // Two arrows crossing
    static void ShuffleIcon(Graphics g, Palette palette, Color tint)
    {
        using (var pen = new Pen(palette.Accent, 2.4f))
        {
            pen.StartCap = pen.EndCap = LineCap.Round;
            pen.LineJoin = LineJoin.Round;
            g.DrawBezier(pen, 3, 7, 10, 7, 11, 17, 19, 17);
            g.DrawBezier(pen, 3, 17, 10, 17, 11, 7, 19, 7);
            g.DrawLines(pen, new[] { new PointF(15.5f, 13.5f), new PointF(19, 17), new PointF(15.5f, 20.5f) });
            g.DrawLines(pen, new[] { new PointF(15.5f, 3.5f), new PointF(19, 7), new PointF(15.5f, 10.5f) });
        }
    }

    void OnThemeChanged(object sender, EventArgs e)
    {
        theme.Icon = ThemeMode == ThemeMode.Dark ? Icons.Moon : ThemeMode == ThemeMode.Light ? (IconPainter)Icons.Sun : Icons.Monitor;
        theme.ToolTipText = "Theme: " + ThemeMode;
        list.BackColor = Palette.Surface;
        list.ForeColor = Palette.Text;
        SystemTheme.ApplyToControl(list, IsDark);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        MinimumSize = new Size(Width * 2 / 3, Height * 3 / 4);
    }

    void SetStatus(string text, bool error)
    {
        status.Text = text;
        status.IsError = error;
    }

    List<string> CheckedNames()
    {
        var names = new List<string>();
        if (cfg == null) return names;
        foreach (int i in list.CheckedIndices) names.Add(cfg.Playlists[i].Name);
        return names;
    }

    // (Re)reads config.json into the list, checking the playlists with these names
    void LoadConfig(HashSet<string> check)
    {
        loading = true;
        list.Items.Clear();
        try
        {
            cfg = WeConfig.Load(configPath);
        }
        catch (Exception ex)
        {
            cfg = null;
            loading = false;
            shuffle.Enabled = undo.Enabled = false;
            SetStatus("Couldn't read " + configPath + ": " + ex.Message, true);
            return;
        }
        foreach (Playlist p in cfg.Playlists)
            list.Items.Add(p.Name + "   (" + p.Items.Children.Count + (p.Order == "random" ? ", plays random)" : ")"), check.Contains(p.Name));
        loading = false;
        RefreshState();
    }

    void RefreshState()
    {
        if (cfg == null) return;
        var names = CheckedNames();
        int undoable = names.Count(n => history.Count(n) > 0);
        shuffle.Enabled = names.Count > 0;
        undo.Enabled = undoable > 0;
        shuffle.ToolTipText = "Shuffle the checked playlists (closes Wallpaper Engine, then starts it again)";
        undo.ToolTipText = undoable > 0
            ? "Undo the last shuffle of the checked playlists (" + undoable + " with history); closes and restarts Wallpaper Engine"
            : "Nothing to undo for the checked playlists";

        if (cfg.Playlists.Count == 0) { SetStatus("No playlists found.", true); return; }
        string text = names.Count == 0
            ? "Check the playlists to shuffle."
            : names.Count + (names.Count == 1 ? " playlist" : " playlists") + " checked.";
        var random = cfg.Playlists.Where(p => p.Order == "random" && names.Contains(p.Name)).Select(p => p.Name).ToList();
        if (random.Count > 0)
            text += " Wallpaper Engine plays " + string.Join(", ", random.ToArray()) + " in Random order, which ignores the list order until set to Sorted.";
        SetStatus(text, false);
    }

    void BackupConfig()
    {
        string dir = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "backups");
        Directory.CreateDirectory(dir);
        File.Copy(configPath, Path.Combine(dir, "config_" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json"), true);
        foreach (string old in Directory.GetFiles(dir, "config_*.json").OrderByDescending(f => f).Skip(5)) File.Delete(old);
    }

    // Reorders the playlist in the file as it is now (not as it was when the window opened)
    void Apply(int index, string name, bool undoLast)
    {
        WeConfig fresh = WeConfig.Load(configPath);
        Playlist p = index < fresh.Playlists.Count && fresh.Playlists[index].Name == name
            ? fresh.Playlists[index]
            : fresh.Playlists.FirstOrDefault(x => x.Name == name);
        if (p == null) throw new InvalidOperationException("The playlist \"" + name + "\" is no longer in the config.");

        List<string> current = p.Values();
        List<string> order;
        if (undoLast)
        {
            List<string> saved = history.Latest(name);
            if (saved == null) throw new InvalidOperationException("Nothing to undo for \"" + name + "\".");
            order = Shuffling.RestoreOrder(saved, current);
        }
        else order = Shuffling.Shuffled(current);

        int copies;
        string text = fresh.Reorder(p, order, out copies);
        WeConfig.Save(configPath, text, fresh.Bom);
        if (undoLast) history.DropLatest(name); else history.Push(name, current);

    }

    // Wallpaper Engine ignores edits to config.json while it runs and writes its own copy back when it closes,
    // so it is closed once, every checked playlist is edited, and it is started again
    void Run(bool undoLast)
    {
        if (cfg == null) return;
        var targets = new List<KeyValuePair<int, string>>();
        foreach (int i in list.CheckedIndices)
        {
            string name = cfg.Playlists[i].Name;
            if (!undoLast || history.Count(name) > 0) targets.Add(new KeyValuePair<int, string>(i, name));
        }
        if (targets.Count == 0) return;
        var checkedBefore = new HashSet<string>(CheckedNames());

        Cursor = Cursors.WaitCursor;
        shuffle.Enabled = undo.Enabled = false;
        var done = new List<string>();
        var failed = new List<string>();
        var running = new List<WeProcess>();
        try
        {
            if (!devMode) running = WallpaperEngine.Running(folder);
            if (running.Count > 0) WallpaperEngine.Stop(running);
            BackupConfig();
            foreach (KeyValuePair<int, string> target in targets)
            {
                try
                {
                    Apply(target.Key, target.Value, undoLast);
                    done.Add(target.Value);
                }
                catch (Exception ex)
                {
                    failed.Add(target.Value + ": " + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            failed.Add(ex.Message);
        }

        string message = "";
        if (done.Count > 0)
            message = (undoLast ? "Restored the previous order of " : "Shuffled ")
                + (done.Count == 1 ? "\"" + done[0] + "\"" : done.Count + " playlists") + ". ";
        if (failed.Count > 0) message += "Failed: " + string.Join("; ", failed.ToArray()) + ". ";
        bool error = failed.Count > 0;
        // Start it again even if the edit failed, so the wallpapers come back
        if (running.Count > 0)
        {
            try
            {
                WallpaperEngine.Restart(folder, running);
                message += "Wallpaper Engine restarted.";
            }
            catch (Exception ex)
            {
                message += "Couldn't restart Wallpaper Engine: " + ex.Message;
                error = true;
            }
        }
        Cursor = Cursors.Default;
        LoadConfig(checkedBefore);
        SetStatus(message.Trim(), error);
    }
}

static class Program
{
    static string ArgValue(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--selftest") return SelfTest.Run(args[1]);

        Native.SetProcessDPIAware();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        string configOverride = ArgValue(args, "--config");
        string historyPath = ArgValue(args, "--history") ?? Path.ChangeExtension(Application.ExecutablePath, ".history.json");
        string configPath = configOverride;
        if (configPath == null)
        {
            var settings = JsonSettings.NextToExecutable();
            configPath = WallpaperEngine.FindConfig(settings);
            if (configPath == null)
            {
                using (var dialog = new OpenFileDialog { Title = "Select Wallpaper Engine's config.json", Filter = "config.json|config.json" })
                {
                    if (dialog.ShowDialog() != DialogResult.OK) return 1;
                    configPath = dialog.FileName;
                }
            }
            settings.Set("configPath", configPath);
        }
        Application.Run(new MainForm(configPath, configOverride != null, historyPath));
        return 0;
    }
}

// Run with the console build: Shuffler.exe --selftest <copy of config.json>. Checks, for every playlist, that a
// shuffle changes only the order of wallpapers (nothing else in the file) and that undo restores the original.
static class SelfTest
{
    static bool SameTree(object a, object b)
    {
        var da = a as Dictionary<string, object>;
        var db = b as Dictionary<string, object>;
        if (da != null || db != null)
        {
            if (da == null || db == null || da.Count != db.Count) return false;
            foreach (KeyValuePair<string, object> kv in da)
            {
                object other;
                if (!db.TryGetValue(kv.Key, out other)) return false;
                if (kv.Key == "items" && kv.Value is object[] && other is object[])
                {
                    var x = ((object[])kv.Value).Select(o => (string)o).OrderBy(s => s, StringComparer.Ordinal);
                    var y = ((object[])other).Select(o => (string)o).OrderBy(s => s, StringComparer.Ordinal);
                    if (!x.SequenceEqual(y)) return false;
                }
                else if (!SameTree(kv.Value, other)) return false;
            }
            return true;
        }
        var la = a as object[];
        var lb = b as object[];
        if (la != null || lb != null)
        {
            if (la == null || lb == null || la.Length != lb.Length) return false;
            for (int i = 0; i < la.Length; i++) if (!SameTree(la[i], lb[i])) return false;
            return true;
        }
        return Equals(a, b);
    }

    public static int Run(string path)
    {
        WeConfig cfg = WeConfig.Load(path);
        var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 200 };
        object originalTree = json.DeserializeObject(cfg.Text);
        int failures = 0;
        for (int i = 0; i < cfg.Playlists.Count; i++)
        {
            Playlist p = cfg.Playlists[i];
            List<string> current = p.Values();
            List<string> order = Shuffling.Shuffled(current);
            int copies, copiesBack;
            string text = cfg.Reorder(p, order, out copies);
            WeConfig after = WeConfig.FromText(text, cfg.Bom);

            bool sameLength = text.Length == cfg.Text.Length;
            bool orderApplied = after.Playlists[i].Values().SequenceEqual(order);
            bool changed = current.Count < 2 || !current.SequenceEqual(order);
            bool otherPlaylistsUntouched = cfg.Playlists.Where((x, k) => k != i).Select(x => x.Values())
                .Zip(after.Playlists.Where((x, k) => k != i).Select(x => x.Values()), (x, y) => x.SequenceEqual(y)).All(b => b);
            bool sameTree = SameTree(originalTree, json.DeserializeObject(text));

            // Undo: restore from the saved order, on the shuffled config
            List<string> restored = Shuffling.RestoreOrder(current, after.Playlists[i].Values());
            string back = after.Reorder(after.Playlists[i], restored, out copiesBack);
            bool undoItems = WeConfig.FromText(back, cfg.Bom).Playlists[i].Values().SequenceEqual(current);
            bool undoText = back == cfg.Text;

            bool ok = sameLength && orderApplied && changed && otherPlaylistsUntouched && sameTree && undoItems;
            if (!ok) failures++;
            Console.WriteLine((ok ? "ok   " : "FAIL ") + p.Name + ": " + current.Count + " items, " + copies + " copies updated"
                + " | length " + sameLength + ", order " + orderApplied + ", changed " + changed + ", others " + otherPlaylistsUntouched
                + ", tree " + sameTree + ", undo items " + undoItems + ", undo byte-identical " + undoText);
        }
        // Wallpapers added after a shuffle must survive an undo, at the end
        Playlist q = cfg.Playlists.OrderByDescending(x => x.Items.Children.Count).First();
        List<string> cur = q.Values();
        List<string> saved = Shuffling.Shuffled(cur);
        List<string> now = new List<string>(cur);
        now.RemoveAt(0);
        now.Add("C:/new/one.pkg");
        List<string> r = Shuffling.RestoreOrder(saved, now);
        bool perm = r.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(now.OrderBy(x => x, StringComparer.Ordinal));
        bool addedLast = r[r.Count - 1] == "C:/new/one.pkg";
        if (!perm || !addedLast) failures++;
        Console.WriteLine((perm && addedLast ? "ok   " : "FAIL ") + "undo with added/removed wallpapers: permutation " + perm + ", new one last " + addedLast);
        // File round trip and history file
        string tmp = path + ".roundtrip.json";
        string hist = path + ".history.json";
        try
        {
            Playlist big = cfg.Playlists[cfg.Playlists.Count - 1];
            int c;
            List<string> before = big.Values();
            List<string> shuffled = Shuffling.Shuffled(before);
            File.Copy(path, tmp, true);
            WeConfig.Save(tmp, cfg.Reorder(big, shuffled, out c), cfg.Bom);
            bool fileOk = WeConfig.Load(tmp).Playlists[cfg.Playlists.Count - 1].Values().SequenceEqual(shuffled) && !File.Exists(tmp + ".shuffle.tmp");
            var h = new History(hist);
            h.Push(big.Name, before);
            var h2 = new History(hist);
            bool hist1 = h2.Count(big.Name) == 1 && h2.Latest(big.Name).SequenceEqual(before);
            h2.DropLatest(big.Name);
            bool hist2 = new History(hist).Count(big.Name) == 0;
            if (!fileOk || !hist1 || !hist2) failures++;
            Console.WriteLine((fileOk && hist1 && hist2 ? "ok   " : "FAIL ") + "save + history round trip: saved " + fileOk + ", history " + hist1 + ", drop " + hist2);
        }
        finally
        {
            File.Delete(tmp);
            File.Delete(hist);
        }
        Console.WriteLine(failures == 0 ? "ALL PASSED" : failures + " FAILED");
        return failures == 0 ? 0 : 1;
    }
}
