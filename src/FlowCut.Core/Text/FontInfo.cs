using System.Buffers.Binary;
using System.Text;

namespace FlowCut.Core.Text;

/// <summary>Names read from a TrueType/OpenType font file's 'name' table.</summary>
public sealed record FontNames(string Family, string Style, string FullName)
{
    /// <summary>Reads a .ttf/.otf file. Returns null if it isn't a font this reader understands.</summary>
    public static FontNames? Read(string path)
    {
        try { return Parse(File.ReadAllBytes(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public static FontNames? Parse(ReadOnlySpan<byte> d)
    {
        if (d.Length < 12) return null;
        uint ver = BinaryPrimitives.ReadUInt32BigEndian(d);
        if (ver != 0x00010000 && ver != 0x4F54544F /* OTTO */ && ver != 0x74727565 /* true */) return null;
        int tables = BinaryPrimitives.ReadUInt16BigEndian(d[4..]);
        for (int i = 0; i < tables; i++)
        {
            var rec = d.Slice(12 + 16 * i, 16);
            if (rec[0] != 'n' || rec[1] != 'a' || rec[2] != 'm' || rec[3] != 'e') continue;
            int off = (int)BinaryPrimitives.ReadUInt32BigEndian(rec[8..]);
            var t = d[off..];
            int count = BinaryPrimitives.ReadUInt16BigEndian(t[2..]);
            int strings = BinaryPrimitives.ReadUInt16BigEndian(t[4..]);
            var names = new Dictionary<int, string>();
            for (int j = 0; j < count; j++)
            {
                var r = t.Slice(6 + 12 * j, 12);
                int platform = BinaryPrimitives.ReadUInt16BigEndian(r);
                int id = BinaryPrimitives.ReadUInt16BigEndian(r[6..]);
                int len = BinaryPrimitives.ReadUInt16BigEndian(r[8..]);
                int o = BinaryPrimitives.ReadUInt16BigEndian(r[10..]);
                if (platform != 3 || id is not (1 or 2 or 4) || names.ContainsKey(id)) continue; // Windows, UTF-16BE
                names[id] = Encoding.BigEndianUnicode.GetString(t.Slice(strings + o, len));
            }
            if (!names.TryGetValue(1, out var fam)) return null;
            var style = names.GetValueOrDefault(2, "Regular");
            return new FontNames(fam, style, names.GetValueOrDefault(4, style == "Regular" ? fam : fam + " " + style));
        }
        return null;
    }
}
