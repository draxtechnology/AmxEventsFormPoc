using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace AmxEventsFormPoc.FloorPlan;

// An AMX backup (data.amx): a zip of the AMX data folder.  The graphics are read
// from four files, decoded from the Exeter University backup (2026-11-30):
//
//  Graphics/Graphics.idx  one 148-byte entry per page from offset 64000: title[48],
//                         background file[36], then a u32 pointer into Mapdata.vld.
//  Graphics/Mapdata.vld   a page's symbols: [u16 0][u16 byte length][60-byte objects].
//                         (The table at the top of the file is the allocator's free
//                         list, full of stale copies: never used to find pages.)
//  Graphics/SymList.vld   device lists: u16 byte length, then [address][loop][u16 node].
//  Nodes.dat              100-byte records: u32 node, name[32], panel type[12].
//
// An object is: u16 symbol number (Symbols/S000nn), u16 top, left, height, width
// (VB twips, 15 to a pixel), u16 flags, u32, an inline device (address, loop,
// u16 node: used when the list pointer is -1), label[34], u16 page it links to,
// u32 pointer to its device list in SymList.vld.
public sealed class AmxBackup
{
    public const int TwipsPerPixel = 15;

    public sealed record Device(int Node, int Loop, int Address);

    public sealed record Symbol(int Number, int Top, int Left, int Height, int Width, string Label, int LinkPage, IReadOnlyList<Device> Devices)
    {
        // Centre in background-image pixels (y down, as AMX draws it).
        public float CentreX => (Left + Width / 2f) / TwipsPerPixel;
        public float CentreY => (Top + Height / 2f) / TwipsPerPixel;
    }

    // Number is the page's entry in Graphics.idx (1-based), which links, buttons and
    // .gob files use.  ListNumber is the number AMX shows it under: its place in the
    // page order list at the start of Graphics.idx (Exeter: the welcome page, entry
    // 166, is page 1; hbac Intro, entry 1, is page 2).
    public sealed record Page(int Number, string Title, string Background, IReadOnlyList<Symbol> Symbols)
    {
        public int ListNumber { get; init; }
    }

    // A button on a page, from Graphics/<page>.gob (an INI file, one [n] section per
    // button): caption, position and size in twips (TOP, LEF, HEI, WID), colours as VB
    // colour numbers (FOR, BAC: red + green*256 + blue*65536), appearance (APP: 0 the
    // caption alone over the picture, 1 and 3 filled, 2 a standard grey button), font
    // (FNA, FSI in points, FBO bold) and what it does (TAG kind|0|target).  Kind 1 goes
    // to page `target` (0: a label, no link); kind 2 is a control ("Enable Test").
    public sealed record Button(string Caption, int Top, int Left, int Height, int Width, int Fore, int Back,
                                int Appearance, string FontName, float FontSize, bool Bold, int Kind, int Target);

    // A control button's actions, from Controls/Controls.vld at the button's TAG
    // target: u16 length, u32 action count, u32 timestamp, 8 bytes, then 44 bytes per
    // action: u32, u32, u32 code, u32 node, u32 loop, u32 address, ...  Codes: 108
    // disable device, 109 enable device, 110 disable zone, 111 enable zone (the same
    // codes the service handles from AMX).  Layout worked out from Exeter's backup:
    // "Disable Test" is 108 on N1 L1 D1 (node 1 is "Mike Test") and N2 L1 D1, and an
    // "Enable Test" is 109 on the same two, the exact reverse.  To be confirmed by
    // Mike or James.
    public sealed record ControlAction(int Code, int Node, int Loop, int Address);

    public static List<ControlAction> ReadControl(byte[] controls, int offset)
    {
        var actions = new List<ControlAction>();
        if (offset < 64 || offset + 18 > controls.Length) return actions;
        uint count = BitConverter.ToUInt32(controls, offset + 2);
        if (count is 0 or > 40) return actions;
        for (int i = 0; i < count; i++)
        {
            int o = offset + 18 + 44 * i;
            if (o + 24 > controls.Length) break;
            actions.Add(new ControlAction((int)BitConverter.ToUInt32(controls, o + 8), (int)BitConverter.ToUInt32(controls, o + 12),
                                          (int)BitConverter.ToUInt32(controls, o + 16), (int)BitConverter.ToUInt32(controls, o + 20)));
        }
        return actions;
    }

    public static byte[]? ReadControlsFile(string backupPath)
    {
        using var zip = ZipFile.OpenRead(backupPath);
        return ReadEntry(zip, "Controls/Controls.vld");
    }

    public static Dictionary<int, List<Button>> ReadButtons(string backupPath)
    {
        var all = new Dictionary<int, List<Button>>();
        using var zip = ZipFile.OpenRead(backupPath);
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.StartsWith("Graphics/", StringComparison.OrdinalIgnoreCase) ||
                !entry.Name.EndsWith(".gob", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(System.IO.Path.GetFileNameWithoutExtension(entry.Name), out int page)) continue;
            using var reader = new StreamReader(entry.Open(), Encoding.Latin1);
            var buttons = new List<Button>();
            Dictionary<string, string>? section = null;
            void Finish()
            {
                if (section == null) return;
                string S(string k) => section.TryGetValue(k, out var v) ? v.Trim() : "";
                int I(string k) => int.TryParse(S(k), out var v) ? v : 0;
                var tag = S("TAG").Split('|');
                int.TryParse(tag.Length > 0 ? tag[0] : "", out int kind);
                int.TryParse(tag.Length > 2 ? tag[2] : "", out int target);
                float.TryParse(S("FSI"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float size);
                buttons.Add(new Button(S("CAP"), I("TOP"), I("LEF"), I("HEI"), I("WID"), I("FOR"), I("BAC"), I("APP"),
                    S("FNA").Length > 0 ? S("FNA") : "Arial", size > 0 ? size : 8, S("FBO").Equals("True", StringComparison.OrdinalIgnoreCase), kind, target));
            }
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.StartsWith('[') && line.EndsWith(']')) { Finish(); section = new(StringComparer.OrdinalIgnoreCase); continue; }
                int eq = line.IndexOf('=');
                if (section != null && eq > 0) section[line[..eq]] = line[(eq + 1)..];
            }
            Finish();
            all[page] = buttons;
        }
        return all;
    }

    // AMX keeps positions in twips and turns them into pixels with the screen scaling
    // of the PC it runs on, so graphics laid out on a PC at 125% put every symbol 25%
    // further from the top left than 15 twips a pixel would (James: AMX's devices move
    // when the resolution changes).  The scaling a backup was laid out at is taken as
    // the largest standard one at which its symbols still fit inside their pages'
    // pictures.  Exeter: 125%; at 100% its symbols reach only three-quarters of the
    // way across, at 150% one in eight falls off the picture.
    public static float DetectScale(IEnumerable<(Page Page, int Width, int Height)> pages)
    {
        var symbols = pages.SelectMany(p => p.Page.Symbols.Select(s => (Symbol: s, p.Width, p.Height))).ToList();
        if (symbols.Count == 0) return 1f;
        foreach (var scale in new[] { 2f, 1.75f, 1.5f, 1.25f })
        {
            int inside = symbols.Count(x =>
                (x.Symbol.Left + x.Symbol.Width) / (float)TwipsPerPixel * scale <= x.Width + 1 &&
                (x.Symbol.Top + x.Symbol.Height) / (float)TwipsPerPixel * scale <= x.Height + 1);
            if (inside >= symbols.Count * 0.995) return scale;
        }
        return 1f;
    }

    public string Path { get; }
    public IReadOnlyList<Page> Pages { get; }
    public IReadOnlyDictionary<int, (string Name, string PanelType)> Nodes { get; }

    private AmxBackup(string path, List<Page> pages, Dictionary<int, (string, string)> nodes)
    {
        Path = path;
        Pages = pages;
        Nodes = nodes;
    }

    public static AmxBackup Load(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        byte[] Read(string name) =>
            ReadEntry(zip, name) ?? throw new InvalidDataException($"{System.IO.Path.GetFileName(path)} has no {name}: is it an AMX backup?");

        var idx = Read("Graphics/Graphics.idx");
        var map = Read("Graphics/Mapdata.vld");
        var sym = Read("Graphics/SymList.vld");
        var nodesDat = ReadEntry(zip, "Nodes.dat") ?? Array.Empty<byte>();

        var nodes = new Dictionary<int, (string, string)>();
        for (int o = 0; o + 100 <= nodesDat.Length; o += 100)
        {
            int n = BitConverter.ToInt32(nodesDat, o);
            if (n > 0) nodes[n] = (Text(nodesDat, o + 4, 32), Text(nodesDat, o + 36, 12));
        }

        // AMX's page order: u16 entry numbers from the start of the file, up to the
        // first 0.  A page's place in it is the number AMX shows it under.
        var listNumber = new Dictionary<int, int>();
        for (int k = 0; 2 * k + 1 < Math.Min(idx.Length, 64000); k++)
        {
            int entry = BitConverter.ToUInt16(idx, 2 * k);
            if (entry == 0) break;
            listNumber.TryAdd(entry, k + 1);
        }

        var pages = new List<Page>();
        for (int j = 0, o = 64000; o + 148 <= idx.Length; j++, o += 148)
        {
            string title = Text(idx, o, 48);
            string background = Text(idx, o + 48, 36);
            uint ptr = BitConverter.ToUInt32(idx, o + 84);
            if (background.Length == 0) continue;
            pages.Add(new Page(j + 1, title, background, ReadSymbols(map, sym, ptr))
            {
                ListNumber = listNumber.TryGetValue(j + 1, out var n) ? n : j + 1,
            });
        }
        return new AmxBackup(path, pages, nodes);
    }

    // The page's block: ptr points at its byte length, just after a u16 zero.
    private static List<Symbol> ReadSymbols(byte[] map, byte[] sym, uint ptr)
    {
        var list = new List<Symbol>();
        if (ptr < 2 || ptr + 2 > map.Length || BitConverter.ToUInt16(map, (int)ptr - 2) != 0) return list;
        int bytes = BitConverter.ToUInt16(map, (int)ptr);
        if (bytes % 60 != 0 || ptr + 2 + bytes > map.Length) return list;
        for (int o = (int)ptr + 2; o < ptr + 2 + bytes; o += 60)
        {
            uint listPtr = BitConverter.ToUInt32(map, o + 56);
            var devices = DeviceList(sym, listPtr);
            if (devices.Count == 0 && listPtr == uint.MaxValue)
            {
                int node = BitConverter.ToUInt16(map, o + 18);
                if (node > 0) devices = new List<Device> { new(node, map[o + 17], map[o + 16]) };
            }
            list.Add(new Symbol(
                Number: BitConverter.ToUInt16(map, o),
                Top: BitConverter.ToUInt16(map, o + 2),
                Left: BitConverter.ToUInt16(map, o + 4),
                Height: BitConverter.ToUInt16(map, o + 6),
                Width: BitConverter.ToUInt16(map, o + 8),
                Label: Text(map, o + 20, 34),
                LinkPage: BitConverter.ToUInt16(map, o + 54),
                Devices: devices));
        }
        return list;
    }

    private static List<Device> DeviceList(byte[] sym, uint ptr)
    {
        var list = new List<Device>();
        if (ptr == 0 || ptr == uint.MaxValue || ptr + 2 > sym.Length) return list;
        int bytes = BitConverter.ToUInt16(sym, (int)ptr);
        if (bytes % 4 != 0 || ptr + 2 + bytes > sym.Length) return list;
        for (int o = (int)ptr + 2; o < ptr + 2 + bytes; o += 4)
            list.Add(new Device(BitConverter.ToUInt16(sym, o + 2), sym[o + 1], sym[o]));
        return list;
    }

    // The background picture of a page, copied out of the backup into `folder`.
    public static string ExtractBackground(string backupPath, string background, string folder)
    {
        using var zip = ZipFile.OpenRead(backupPath);
        var entry = zip.GetEntry("Graphics/" + background)
                    ?? zip.Entries.FirstOrDefault(e => e.FullName.Equals("Graphics/" + background, StringComparison.OrdinalIgnoreCase))
                    ?? throw new FileNotFoundException($"The backup has no Graphics/{background}.");
        Directory.CreateDirectory(folder);
        // File name only: a name from the backup like "..\..\x" must not write outside the folder.
        var target = System.IO.Path.Combine(folder, System.IO.Path.GetFileName(background));
        entry.ExtractToFile(target, overwrite: true);
        return target;
    }

    // AMX's symbol definitions, from Symbols/Symbol.idx.  A page stores a symbol's id;
    // the definition names its picture in each state ("ASD": S00024.gif normally,
    // S00025.gif in alarm, S00074.gif in pre-alarm...), which AMX swaps between.
    //   u16 ids, one per entry, from the start of the file
    //   from offset 64000, one 704-byte entry per id: name[32], normal picture[12],
    //   normal label[24], then up to 8 state records of 72 bytes: picture[12],
    //   label[24], and other fields not needed here.
    public sealed record SymbolDef(int Id, string Name, string Normal, IReadOnlyDictionary<string, string> States);

    // The plan's states, from AMX's state labels ("Pre Alarm", "Isolated", "FIRE"...).
    public static string? PlanState(string label)
    {
        var l = label.ToLowerInvariant();
        if (l.Contains("pre")) return "PreAlarm";
        if (l.Contains("alarm") || l.Contains("fire")) return "Alarm";
        if (l.Contains("fault")) return "Fault";
        if (l.Contains("isol") || l.Contains("disab")) return "Disabled";
        return null;   // test mode, contamination, maintenance: not shown on the plan
    }

    public static Dictionary<int, SymbolDef> ReadSymbolIndex(byte[] idx)
    {
        const int First = 64000, Size = 704;
        var defs = new Dictionary<int, SymbolDef>();
        int count = idx.Length > First ? (idx.Length - First) / Size : 0;
        for (int k = 0; k < count && 2 * k + 1 < First; k++)
        {
            int id = BitConverter.ToUInt16(idx, 2 * k);
            int e = First + k * Size;
            var states = new Dictionary<string, string>();
            for (int o = e + 68; o + 72 <= e + 644; o += 72)
            {
                var picture = Text(idx, o, 12);
                if (picture.Length == 0) continue;
                if (PlanState(Text(idx, o + 12, 24)) is { } state) states.TryAdd(state, picture);
            }
            defs.TryAdd(id, new SymbolDef(id, Text(idx, e, 32), Text(idx, e + 32, 12), states));
        }
        return defs;

        static string Text(byte[] b, int o, int n)
        {
            int end = Array.IndexOf(b, (byte)0, o, n);
            return Encoding.Latin1.GetString(b, o, (end < 0 ? o + n : end) - o).Trim();
        }
    }

    // AMX's symbol pictures for the symbol ids given, copied out of the backup into
    // `folder`, with symbols.json there saying which picture is which (id, then
    // "Normal", "Alarm", "PreAlarm", "Fault", "Disabled").  A backup without
    // Symbol.idx falls back to S000nn named by id.  Returns how many symbols have a
    // picture.
    public static int ExtractSymbols(string backupPath, IEnumerable<int> ids, string folder)
    {
        using var zip = ZipFile.OpenRead(backupPath);
        var entries = zip.Entries
            .Where(e => e.FullName.StartsWith("Symbols/", StringComparison.OrdinalIgnoreCase))
            .GroupBy(e => e.Name.ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.First());
        Dictionary<int, SymbolDef> defs = new();
        if (entries.TryGetValue("symbol.idx", out var idxEntry))
        {
            using var s = idxEntry.Open();
            using var m = new MemoryStream();
            s.CopyTo(m);
            defs = ReadSymbolIndex(m.ToArray());
        }
        Directory.CreateDirectory(folder);
        var map = new Dictionary<string, Dictionary<string, string>>();
        foreach (var id in ids.Distinct())
        {
            var pictures = new Dictionary<string, string>();
            if (defs.TryGetValue(id, out var def))
            {
                if (def.Normal.Length > 0) pictures["Normal"] = def.Normal;
                foreach (var (state, picture) in def.States) pictures[state] = picture;
            }
            else
            {
                var named = SymbolExtensions.Select(x => $"S{id:00000}.{x}").FirstOrDefault(n => entries.ContainsKey(n.ToLowerInvariant()));
                if (named != null) pictures["Normal"] = named;
            }
            var copied = new Dictionary<string, string>();
            foreach (var (state, picture) in pictures)
            {
                // File name only: a name from the backup must not write outside the folder.
                var name = System.IO.Path.GetFileName(picture);
                if (!entries.TryGetValue(name.ToLowerInvariant(), out var entry)) continue;
                var target = System.IO.Path.Combine(folder, name);
                if (!File.Exists(target)) entry.ExtractToFile(target, overwrite: true);
                copied[state] = name;
            }
            if (copied.Count > 0) map[id.ToString()] = copied;
        }
        File.WriteAllText(System.IO.Path.Combine(folder, SymbolsMapFile), System.Text.Json.JsonSerializer.Serialize(map));
        return map.Count;
    }

    public const string SymbolsMapFile = "symbols.json";

    public static readonly string[] SymbolExtensions = { "gif", "jpg", "bmp" };

    // The devices on the backup's pages as a panel configuration, so the device list,
    // event routing and symbols work as with an SKF or NCF.  AMX knows each device by
    // node, loop and address only; the label of a symbol showing that one device
    // becomes its location text.  Symbols are chosen per AMX symbol number.
    public PanelConfig ToConfig()
    {
        var symbolNames = SymbolNames();
        var labels = new Dictionary<Device, (string Label, int Symbol)>();
        var zones = new Dictionary<Device, (int Zone, string Text)>();
        var all = new HashSet<Device>();
        foreach (var s in Pages.SelectMany(p => p.Symbols))
        {
            foreach (var d in s.Devices) all.Add(d);
            if (s.Devices.Count == 1 && !labels.ContainsKey(s.Devices[0]))
                labels[s.Devices[0]] = (IsTextLabel(s.Label) ? s.Label : "", s.Number);
            // A zone label ("Z4:Level 0") lists every device in its zone.
            var z = ZoneLabel.Match(s.Label);
            if (z.Success)
                foreach (var d in s.Devices) zones.TryAdd(d, (int.Parse(z.Groups[1].Value), z.Groups[2].Value.Trim()));
        }
        var devices = all.Select(d =>
        {
            labels.TryGetValue(d, out var l);
            zones.TryGetValue(d, out var zn);
            return new PanelDevice
            {
                Format = "AMX",
                Node = d.Node,
                Loop = d.Loop,
                Address = d.Address,
                Zone = zn.Zone,
                ZoneText = zn.Text ?? "",
                NodeName = Nodes.TryGetValue(d.Node, out var n) ? n.Name : "",
                Location = string.IsNullOrEmpty(l.Label) ? zn.Text ?? "" : l.Label,
                DeviceId = l.Symbol,
                TypeName = symbolNames.TryGetValue(l.Symbol, out var sn) ? sn : "",
                AmxName = sn ?? "",
                Channels = 1,
            };
        });
        return new PanelConfig
        {
            Format = "AMX",
            SiteName = PanelConfig.SiteFromFileName(Path),
            Devices = PanelConfig.Order(devices),
            PointCount = all.Count,
            PanelCount = all.Select(d => d.Node).Distinct().Count(),
        };
    }

    // Each AMX symbol's name (Symbol.idx), by symbol number: what type a device shown
    // with it is.  None when the backup has no index or it can't be read.
    private Dictionary<int, string> SymbolNames()
    {
        try
        {
            using var zip = ZipFile.OpenRead(Path);
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.StartsWith("Symbols/", StringComparison.OrdinalIgnoreCase)
                                                        && e.Name.Equals("Symbol.idx", StringComparison.OrdinalIgnoreCase));
            if (entry == null) return new();
            using var s = entry.Open();
            using var m = new MemoryStream();
            s.CopyTo(m);
            return ReadSymbolIndex(m.ToArray()).Where(kv => kv.Value.Name.Length > 0).ToDictionary(kv => kv.Key, kv => kv.Value.Name);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return new(); }
    }

    public static readonly System.Text.RegularExpressions.Regex ZoneLabel = new(@"^Z(\d+):\s*(.*)$");

    // Some symbols keep binary data in the label field rather than text.
    private static bool IsTextLabel(string s) => s.Length > 0 && s.All(c => c >= ' ' && c < 127);

    private static byte[]? ReadEntry(ZipArchive zip, string name)
    {
        var e = zip.GetEntry(name) ?? zip.Entries.FirstOrDefault(x => x.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (e == null) return null;
        using var s = e.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static string Text(byte[] b, int offset, int length)
    {
        int end = Array.IndexOf(b, (byte)0, offset, length);
        int n = (end < 0 ? length : end - offset);
        return Encoding.Latin1.GetString(b, offset, n).Trim();
    }
}
