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

    public sealed record Page(int Number, string Title, string Background, IReadOnlyList<Symbol> Symbols);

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

        var pages = new List<Page>();
        for (int j = 0, o = 64000; o + 148 <= idx.Length; j++, o += 148)
        {
            string title = Text(idx, o, 48);
            string background = Text(idx, o + 48, 36);
            uint ptr = BitConverter.ToUInt32(idx, o + 84);
            if (background.Length == 0) continue;
            pages.Add(new Page(j + 1, title, background, ReadSymbols(map, sym, ptr)));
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

    // AMX's own symbol pictures (Symbols/S000nn.gif, .jpg or .bmp, as AMX draws them),
    // copied out of the backup into `folder` for the symbol numbers given.  Returns
    // how many were found.  A number with no picture is left out.
    public static int ExtractSymbols(string backupPath, IEnumerable<int> numbers, string folder)
    {
        using var zip = ZipFile.OpenRead(backupPath);
        var entries = zip.Entries
            .Where(e => e.FullName.StartsWith("Symbols/", StringComparison.OrdinalIgnoreCase))
            .GroupBy(e => e.FullName.ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.First());
        Directory.CreateDirectory(folder);
        int found = 0;
        foreach (var number in numbers.Distinct())
        {
            foreach (var ext in SymbolExtensions)
            {
                if (!entries.TryGetValue($"symbols/s{number:00000}.{ext}", out var entry)) continue;
                entry.ExtractToFile(System.IO.Path.Combine(folder, $"S{number:00000}.{ext}"), overwrite: true);
                found++;
                break;
            }
        }
        return found;
    }

    public static readonly string[] SymbolExtensions = { "gif", "jpg", "bmp" };

    // The devices on the backup's pages as a panel configuration, so the device list,
    // event routing and symbols work as with an SKF or NCF.  AMX knows each device by
    // node, loop and address only; the label of a symbol showing that one device
    // becomes its location text.  Symbols are chosen per AMX symbol number.
    public PanelConfig ToConfig()
    {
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
