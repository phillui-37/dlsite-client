using DlsiteClient.Platform;
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace DlsiteClient.Core.Services;

public sealed class SteamShortcutsVdf
{
    public const int MaxFieldCount = 100_000;
    private const byte Map = 0;
    private const byte String = 1;
    private const byte UInt32 = 2;
    private const byte End = 8;
    private const string PlayPrefix = "dlsite-client://play/";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly List<Field> entries;

    private sealed record Field(byte Tag, string Name, object Value)
    {
        public ReadOnlyMemory<byte> Raw { get; init; }
        public List<Field> Children => (List<Field>)Value;
    }

    private SteamShortcutsVdf(List<Field> entries) => this.entries = entries;

    public int Count => entries.Count;

    public static SteamShortcutsVdf Parse(byte[] bytes)
    {
        if (bytes.Length == 0)
            return new([]);

        var reader = new Reader(bytes);
        var root = reader.ReadField(reader.ReadByte(), 0);
        if (root.Tag != Map || root.Name != "shortcuts" ||
            reader.ReadByte() != End || reader.Offset != bytes.Length)
            throw new InvalidDataException("Invalid Steam shortcuts root.");

        return new(root.Children);
    }

    private sealed class Reader(byte[] bytes)
    {
        private int fieldCount;
        public int Offset { get; private set; }

        public byte ReadByte() => Take(1)[0];

        private ReadOnlySpan<byte> Take(int count)
        {
            if (count > bytes.Length - Offset)
                throw new InvalidDataException("Truncated Steam shortcuts data.");
            var value = bytes.AsSpan(Offset, count);
            Offset += count;
            return value;
        }

        private string ReadString()
        {
            var length = bytes.AsSpan(Offset).IndexOf((byte)0);
            if (length < 0)
                throw new InvalidDataException("Unterminated Steam shortcuts string.");
            try
            {
                return Utf8.GetString(Take(length + 1)[..length]);
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("Invalid Steam shortcuts UTF-8.", ex);
            }
        }

        private List<Field> ReadMap(int depth)
        {
            var fields = new List<Field>();
            byte tag;
            while ((tag = ReadByte()) != End)
                fields.Add(ReadField(tag, depth));
            return fields;
        }

        public Field ReadField(byte tag, int depth)
        {
            if (++fieldCount > MaxFieldCount)
                throw new InvalidDataException("Steam shortcuts contain too many fields.");
            if (depth > 32)
                throw new InvalidDataException("Steam shortcuts nesting is too deep.");
            if (tag == End)
                throw new InvalidDataException("Unexpected Steam shortcuts terminator.");
            if (tag is not (Map or String or UInt32))
                throw new SteamShortcutFormatException(tag);

            var start = Offset - 1;
            var name = ReadString();
            object value = tag switch
            {
                Map => ReadMap(depth + 1),
                String => ReadString(),
                _ => BinaryPrimitives.ReadUInt32LittleEndian(Take(4))
            };
            return new(tag, name, value) { Raw = bytes.AsMemory(start, Offset - start) };
        }
    }

    public byte[] Serialize()
    {
        var root = new Field(Map, "shortcuts", entries);
        if (CountFields(root) > MaxFieldCount)
            throw new InvalidDataException("Steam shortcuts contain too many fields.");

        using var stream = new MemoryStream();
        WriteField(stream, root);
        stream.WriteByte(End);
        return stream.ToArray();
    }

    private static int CountFields(Field field) =>
        field.Tag == Map ? 1 + field.Children.Sum(CountFields) : 1;

    private static void WriteString(Stream stream, string value)
    {
        if (value.Contains('\0'))
            throw new InvalidDataException("Steam shortcuts strings cannot contain NUL.");
        stream.Write(Utf8.GetBytes(value));
        stream.WriteByte(0);
    }

    private static void WriteField(Stream stream, Field field)
    {
        if (!field.Raw.IsEmpty)
        {
            stream.Write(field.Raw.Span);
            return;
        }

        stream.WriteByte(field.Tag);
        WriteString(stream, field.Name);
        switch (field.Tag)
        {
            case Map:
                foreach (var child in field.Children)
                    WriteField(stream, child);
                stream.WriteByte(End);
                break;
            case String:
                WriteString(stream, (string)field.Value);
                break;
            case UInt32:
                Span<byte> bytes = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)field.Value);
                stream.Write(bytes);
                break;
        }
    }

    public static uint ComputeShortcutAppId(string storedExe, string appName)
    {
        var crc = uint.MaxValue;
        foreach (var value in Utf8.GetBytes(storedExe + appName))
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xEDB88320u);
        }
        return ~crc | 0x80000000u;
    }

    private static int Find(List<Field> fields, string name, byte tag) =>
        fields.FindIndex(field => field.Tag == tag && field.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static object? Get(List<Field> fields, string name, byte tag)
    {
        var index = Find(fields, name, tag);
        return index < 0 ? null : fields[index].Value;
    }

    private static void SetString(List<Field> fields, string name, string value)
    {
        var index = Find(fields, name, String);
        if (index < 0)
            fields.Add(new(String, name, value));
        else if (!Equals(fields[index].Value, value))
            fields[index] = new(String, fields[index].Name, value);
    }

    internal bool TryUpsert(string workno, string title, string exe, string startDir, out uint appId)
    {
        appId = 0;
        var legacyLaunch = PlayPrefix + workno;
        var launch = $"{AppProtocol.SteamLaunchFlag} {legacyLaunch}";
        var matches = entries.Where(entry => entry.Tag == Map &&
            Get(entry.Children, "LaunchOptions", String) is string options &&
            (options.Equals(launch, StringComparison.OrdinalIgnoreCase) ||
             options.Equals(legacyLaunch, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (matches.Length > 1)
            return false;

        var existing = matches.SingleOrDefault();
        var otherIds = entries.Where(entry => entry.Tag == Map && !ReferenceEquals(entry, existing))
            .Select(entry => Get(entry.Children, "appid", UInt32)).OfType<uint>().ToHashSet();
        var disambiguated = $"{title} [{workno}]";
        var baseId = ComputeShortcutAppId(exe, title);
        if (existing is not null)
        {
            if (Get(existing.Children, "appid", UInt32) is not uint storedId)
                throw new InvalidDataException("Steam shortcut is missing its AppID.");
            if (otherIds.Contains(storedId))
                return false;

            appId = storedId;
            if (otherIds.Contains(baseId) && Equals(Get(existing.Children, "AppName", String), disambiguated))
                title = disambiguated;
            var fields = new List<Field>(existing.Children);
            SetString(fields, "AppName", title);
            SetString(fields, "Exe", exe);
            SetString(fields, "StartDir", startDir);
            SetString(fields, "LaunchOptions", launch);
            entries[entries.IndexOf(existing)] = new(Map, existing.Name, fields);
            return true;
        }

        appId = baseId;
        if (otherIds.Contains(appId))
        {
            title = disambiguated;
            appId = ComputeShortcutAppId(exe, title);
            if (otherIds.Contains(appId))
                return false;
        }

        var maxKey = entries.Select(entry => BigInteger.TryParse(entry.Name, NumberStyles.None,
            CultureInfo.InvariantCulture, out var key) ? key : -1).DefaultIfEmpty(-1).Max();
        var nextKey = (maxKey + 1).ToString(CultureInfo.InvariantCulture);
        entries.Add(new(Map, nextKey, new List<Field>
        {
            new(UInt32, "appid", appId),
            new(String, "AppName", title),
            new(String, "Exe", exe),
            new(String, "StartDir", startDir),
            new(String, "icon", ""),
            new(String, "ShortcutPath", ""),
            new(String, "LaunchOptions", launch),
            new(UInt32, "IsHidden", 0u),
            new(UInt32, "AllowDesktopConfig", 1u),
            new(UInt32, "AllowOverlay", 1u),
            new(UInt32, "OpenVR", 0u),
            new(UInt32, "Devkit", 0u),
            new(String, "DevkitGameID", ""),
            new(UInt32, "DevkitOverrideAppID", 0u),
            new(UInt32, "LastPlayTime", 0u),
            new(String, "FlatpakAppID", ""),
            new(Map, "tags", new List<Field>())
        }));
        return true;
    }
}

public sealed class SteamShortcutFormatException(byte tag) : Exception($"Unsupported Steam shortcuts wire tag: 0x{tag:X2}.")
{
    public byte Tag { get; } = tag;
}
