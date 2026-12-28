using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using Convert = System.Convert;

namespace RpaTool;

[SuppressMessage("ReSharper", "UnusedType.Global")]
public static class RpaExtractor
{
    private const string Rpa2Magic = "RPA-2.0 ";
    private const string Rpa3Magic = "RPA-3.0 ";
    private const string Rpa32Magic = "RPA-3.2 ";

    [SuppressMessage("ReSharper", "UnusedMember.Global")]
    public static void Extract(string archivePath, string outputDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDir);

        using var handle = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var version = GetVersion(handle, archivePath);
        var indexes = ExtractIndexes(handle, version);

        if (!Directory.Exists(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        foreach (var kv in indexes)
        {
            var entry = kv.Value[0];
            var contents = ReadEntry(handle, entry);
            var normalized = ConvertFilename(kv.Key);
            var fullPath = Path.Combine(outputDir, normalized);
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllBytes(fullPath, contents);
        }
    }

    private static string ConvertFilename(string filename)
    {
        var normalized = filename.Replace('\\', '/');
        if (normalized is [_, ':', ..] && char.IsLetter(normalized[0]))
        {
            normalized = normalized[2..];
        }

        return normalized;
    }

    private static string ReadLineUtf8(Stream handle)
    {
        var bytes = new List<byte>();
        int b;
        while ((b = handle.ReadByte()) != -1)
        {
            bytes.Add((byte)b);
            if (b == '\n')
            {
                break;
            }
        }

        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static double GetVersion(Stream handle, string archivePath)
    {
        handle.Seek(0, SeekOrigin.Begin);
        var magic = ReadLineUtf8(handle);
        if (magic.StartsWith(Rpa32Magic, StringComparison.Ordinal))
        {
            return 3.2;
        }

        if (magic.StartsWith(Rpa3Magic, StringComparison.Ordinal))
        {
            return 3;
        }

        if (magic.StartsWith(Rpa2Magic, StringComparison.Ordinal))
        {
            return 2;
        }

        if (archivePath.EndsWith(".rpi", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        throw new InvalidDataException("The given file is not a valid Ren'Py archive or an unsupported version.");
    }

    private static byte[] ZlibDecompress(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        zlib.CopyTo(output);
        return output.ToArray();
    }

    private static Dictionary<string, List<ArchiveEntry>> ExtractIndexes(Stream handle, double version)
    {
        handle.Seek(0, SeekOrigin.Begin);
        ulong key = 0;
        byte[] compressed;

        if (version is 2 or 3 or 3.2)
        {
            var metadata = ReadLineUtf8(handle).Trim();
            var vals = metadata.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            var offset = long.Parse(vals[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture);

            switch (version)
            {
                case 3:
                {
                    for (var i = 2; i < vals.Length; i++)
                    {
                        key ^= ulong.Parse(vals[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    }

                    break;
                }
                case 3.2:
                {
                    for (var i = 3; i < vals.Length; i++)
                    {
                        key ^= ulong.Parse(vals[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    }

                    break;
                }
            }

            handle.Seek(offset, SeekOrigin.Begin);
            compressed = new byte[handle.Length - offset];
        }
        else
        {
            compressed = new byte[handle.Length];
        }

        ReadExact(handle, compressed, 0, compressed.Length);

        var raw = ZlibDecompress(compressed);
        var indexes = LoadPickleIndexes(raw);

        if (version is not (3 or 3.2))
        {
            return indexes;
        }

        var deobfuscated = new Dictionary<string, List<ArchiveEntry>>(indexes.Count, StringComparer.Ordinal);
        var k = unchecked((long)key);
        foreach (var kv in indexes)
        {
            var list = new List<ArchiveEntry>(kv.Value.Count);
            list.AddRange(kv.Value.Select(entry => new ArchiveEntry(entry.Offset ^ k, entry.Length ^ k, entry.Prefix)));
            deobfuscated[kv.Key] = list;
        }

        return deobfuscated;
    }

    private static byte[] ReadEntry(Stream handle, ArchiveEntry entry)
    {
        handle.Seek(entry.Offset, SeekOrigin.Begin);
        var remaining = (int)(entry.Length - entry.Prefix.Length);
        var result = new byte[entry.Prefix.Length + remaining];
        if (entry.Prefix.Length > 0)
        {
            Buffer.BlockCopy(entry.Prefix, 0, result, 0, entry.Prefix.Length);
        }

        if (remaining > 0)
        {
            ReadExact(handle, result, entry.Prefix.Length, remaining);
        }

        return result;
    }

    private static void ReadExact(Stream stream, byte[] buffer, int offset, int count)
    {
        var total = 0;
        while (total < count)
        {
            var read = stream.Read(buffer, offset + total, count - total);
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            total += read;
        }
    }

    private static readonly object Mark = new();

    private static Dictionary<string, List<ArchiveEntry>> LoadPickleIndexes(byte[] data)
    {
        var stack = new List<object>();
        var memo = new Dictionary<int, object>();
        var pos = 0;

        while (pos < data.Length)
        {
            var op = data[pos++];
            switch (op)
            {
                case 0x80:
                    pos++;
                    break;
                case 0x28:
                    stack.Add(Mark);
                    break;
                case 0x7d:
                    stack.Add(new Dictionary<string, object>(StringComparer.Ordinal));
                    break;
                case 0x5d:
                    stack.Add(new List<object>());
                    break;
                case 0x4b:
                    stack.Add((long)data[pos++]);
                    break;
                case 0x4d:
                    stack.Add((long)BitConverter.ToUInt16(data, pos));
                    pos += 2;
                    break;
                case 0x4a:
                    stack.Add((long)BitConverter.ToInt32(data, pos));
                    pos += 4;
                    break;
                case 0x8a:
                {
                    int n = data[pos++];
                    stack.Add(ReadSignedLittleEndian(data, pos, n));
                    pos += n;
                    break;
                }
                case 0x8b:
                {
                    var n = BitConverter.ToInt32(data, pos);
                    pos += 4;
                    stack.Add(ReadSignedLittleEndian(data, pos, n));
                    pos += n;
                    break;
                }
                case 0x58:
                {
                    var n = BitConverter.ToInt32(data, pos);
                    pos += 4;
                    stack.Add(Encoding.UTF8.GetString(data, pos, n));
                    pos += n;
                    break;
                }
                case 0x8c:
                {
                    int n = data[pos++];
                    stack.Add(Encoding.UTF8.GetString(data, pos, n));
                    pos += n;
                    break;
                }
                case 0x54:
                case 0x42:
                {
                    var n = BitConverter.ToInt32(data, pos);
                    pos += 4;
                    stack.Add(Slice(data, pos, n));
                    pos += n;
                    break;
                }
                case 0x55:
                case 0x43:
                {
                    int n = data[pos++];
                    stack.Add(Slice(data, pos, n));
                    pos += n;
                    break;
                }
                case 0x85:
                {
                    var a = Pop(stack);
                    stack.Add(new[] { a });
                    break;
                }
                case 0x86:
                {
                    var b = Pop(stack);
                    var a = Pop(stack);
                    stack.Add(new[] { a, b });
                    break;
                }
                case 0x87:
                {
                    var c = Pop(stack);
                    var b = Pop(stack);
                    var a = Pop(stack);
                    stack.Add(new[] { a, b, c });
                    break;
                }
                case 0x74:
                    stack.Add(PopMark(stack));
                    break;
                case 0x61:
                {
                    var val = Pop(stack);
                    ((List<object>)stack[^1]).Add(val);
                    break;
                }
                case 0x65:
                {
                    var items = PopMark(stack);
                    ((List<object>)stack[^1]).AddRange(items);
                    break;
                }
                case 0x73:
                {
                    var val = Pop(stack);
                    var key = ToStringKey(Pop(stack));
                    ((Dictionary<string, object>)stack[^1])[key] = val;
                    break;
                }
                case 0x75:
                {
                    var items = PopMark(stack);
                    var dict = (Dictionary<string, object>)stack[^1];
                    for (var i = 0; i < items.Length; i += 2)
                    {
                        dict[ToStringKey(items[i])] = items[i + 1];
                    }

                    break;
                }
                case 0x71:
                    memo[data[pos++]] = stack[^1];
                    break;
                case 0x72:
                    memo[BitConverter.ToInt32(data, pos)] = stack[^1];
                    pos += 4;
                    break;
                case 0x94:
                    memo[memo.Count] = stack[^1];
                    break;
                case 0x68:
                    stack.Add(memo[data[pos++]]);
                    break;
                case 0x6a:
                    stack.Add(memo[BitConverter.ToInt32(data, pos)]);
                    pos += 4;
                    break;
                case 0x95:
                    pos += 8;
                    break;
                case 0x2e:
                    return ConvertToIndexes((Dictionary<string, object>)Pop(stack));
                default:
                    throw new NotSupportedException($"Unsupported pickle opcode: 0x{op:X2}");
            }
        }

        throw new InvalidDataException("Unexpected end of pickle stream.");
    }

    private static Dictionary<string, List<ArchiveEntry>> ConvertToIndexes(Dictionary<string, object> raw)
    {
        var result = new Dictionary<string, List<ArchiveEntry>>(raw.Count, StringComparer.Ordinal);
        foreach (var kv in raw)
        {
            var srcList = (List<object>)kv.Value;
            var dstList = new List<ArchiveEntry>(srcList.Count);
            dstList.AddRange(srcList.Cast<object[]?>()
                .Select(tuple => new { tuple, offset = Convert.ToInt64(tuple?[0], CultureInfo.InvariantCulture) })
                .Select(t => new { t, length = Convert.ToInt64(t.tuple?[1], CultureInfo.InvariantCulture) })
                .Select(t => new
                {
                    t,
                    prefix = t.t.tuple is { Length: >= 3 }
                        ? t.t.tuple[2] as byte[] ?? Encoding.Latin1.GetBytes((string)t.t.tuple[2])
                        : []
                })
                .Select(t => new ArchiveEntry(t.t.t.offset, t.t.length, t.prefix)));

            result[kv.Key] = dstList;
        }

        return result;
    }

    private static string ToStringKey(object obj) =>
        obj switch
        {
            string s => s,
            byte[] b => Encoding.UTF8.GetString(b),
            _ => Convert.ToString(obj, CultureInfo.InvariantCulture) ?? string.Empty
        };

    private static byte[] Slice(byte[] data, int offset, int length)
    {
        var result = new byte[length];
        Buffer.BlockCopy(data, offset, result, 0, length);
        return result;
    }

    private static long ReadSignedLittleEndian(byte[] data, int offset, int length) =>
        length == 0 ? 0 : (long)new BigInteger(Slice(data, offset, length));

    private static object Pop(List<object> stack)
    {
        var val = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        return val;
    }

    private static object[] PopMark(List<object> stack)
    {
        var markIdx = stack.LastIndexOf(Mark);
        var count = stack.Count - markIdx - 1;
        var items = new object[count];
        for (var i = 0; i < count; i++)
        {
            items[i] = stack[markIdx + 1 + i];
        }

        stack.RemoveRange(markIdx, count + 1);
        return items;
    }

    private sealed record ArchiveEntry(long Offset, long Length, byte[] Prefix);
}