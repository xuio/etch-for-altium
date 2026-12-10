using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Etch.Plugin;

/// <summary>
/// Reported content hash of a saved SchDoc (SAVE-HASH). Altium writes new random ids on every save, so two saves of the
/// same op give different file bytes; this hash masks exactly those volatile fields and nothing else: the CFB root
/// entry CLSID (the container id), the UniqueID of the FileHeader document header record, and the UniqueID of every
/// RECORD=41 parameter named PinUniqueId. Every other stream byte and every other directory field is hashed.
/// Reported only; never an observe source, write guard or change detector. Receipts carry it as output_content_sha256
/// next to the raw output_sha256; if_hash and expected_sha256 stay the raw file SHA-256 (which also guards against
/// concurrent edits), and nothing reads this value back to decide a write.
/// </summary>
internal static class SchDocContentHash
{
    private const uint EndOfChain = 0xFFFFFFFE;
    private const uint NoStream = 0xFFFFFFFF;

    /// <summary>The content hash, or null when the file is missing or not a readable compound file.</summary>
    internal static string? TrySha256(string path)
    {
        try { return Sha256(path); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or IndexOutOfRangeException) { return null; }
    }

    internal static string Sha256(string path)
    {
        var file = File.ReadAllBytes(path);
        var reader = new Cfb(file);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.ASCII.GetBytes("org.etch.schdoc-content-hash/1\n"));
        foreach (var (entryPath, entry) in reader.Entries().OrderBy(item => item.Path, StringComparer.Ordinal))
        {
            hash.AppendData(new[] { entry.Type });
            hash.AppendData(Encoding.UTF8.GetBytes(entryPath + "\0"));
            if (entry.Type != 5) hash.AppendData(reader.Raw, entry.Offset + 0x50, 0x24); // CLSID, state bits, times
            if (entry.Type != 2) continue;
            var data = reader.Stream(entry);
            if (entryPath == "FileHeader") MaskVolatileIds(data);
            hash.AppendData(BitConverter.GetBytes((long)data.Length));
            hash.AppendData(data);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>Overwrites, in place and at equal length, the UniqueID value of the header record and of PinUniqueId
    /// parameters. Records are a 3-byte little-endian length, a type byte (0 = text) and "|KEY=VALUE|...\0".</summary>
    internal static void MaskVolatileIds(byte[] data)
    {
        var at = 0;
        while (at + 4 <= data.Length)
        {
            var length = data[at] | (data[at + 1] << 8) | (data[at + 2] << 16);
            var start = at + 4;
            if (start + length > data.Length) return;
            if (data[at + 3] == 0) MaskRecord(data, start, length);
            at = start + length;
        }
    }

    private static void MaskRecord(byte[] data, int start, int length)
    {
        var fields = new List<(string Key, int ValueStart, int ValueLength)>();
        var end = start + length;
        while (end > start && data[end - 1] == 0) end--;
        var position = start;
        while (position < end)
        {
            var next = Array.IndexOf(data, (byte)'|', position, end - position);
            var stop = next < 0 ? end : next;
            var equals = Array.IndexOf(data, (byte)'=', position, stop - position);
            if (equals > position) fields.Add((Encoding.Latin1.GetString(data, position, equals - position), equals + 1, stop - equals - 1));
            position = stop + 1;
        }
        string? Value(string key)
        {
            var field = fields.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
            return field.Key is null ? null : Encoding.Latin1.GetString(data, field.ValueStart, field.ValueLength);
        }
        var header = Value("HEADER") is not null;
        var pinUniqueId = Value("RECORD") == "41" && string.Equals(Value("Name"), "PinUniqueId", StringComparison.OrdinalIgnoreCase);
        if (!header && !pinUniqueId) return;
        foreach (var field in fields.Where(item => string.Equals(item.Key, "UniqueID", StringComparison.OrdinalIgnoreCase)))
            Array.Fill(data, (byte)'*', field.ValueStart, field.ValueLength);
    }

    internal readonly record struct Entry(int Offset, byte Type, int Left, int Right, int Child, uint Start, long Size);

    /// <summary>Read-only compound file (MS-CFB v3/v4) reader: FAT, DIFAT, directory, mini stream.</summary>
    private sealed class Cfb
    {
        internal byte[] Raw { get; }
        private readonly int sectorSize;
        private readonly int miniSectorSize;
        private readonly uint miniCutoff;
        private readonly uint[] fat;
        private readonly uint[] miniFat;
        private readonly byte[] directory;
        private readonly byte[] miniStream;

        internal Cfb(byte[] raw)
        {
            Raw = raw;
            if (raw.Length < 512 || BitConverter.ToUInt64(raw, 0) != 0xE11AB1A1E011CFD0UL) throw new InvalidDataException("not a compound file");
            sectorSize = 1 << BitConverter.ToUInt16(raw, 0x1E);
            miniSectorSize = 1 << BitConverter.ToUInt16(raw, 0x20);
            if (sectorSize is not (512 or 4096) || miniSectorSize != 64) throw new InvalidDataException("unsupported compound file sector size");
            miniCutoff = BitConverter.ToUInt32(raw, 0x38);
            var fatSectors = new List<uint>();
            for (var i = 0; i < 109; i++) fatSectors.Add(BitConverter.ToUInt32(raw, 0x4C + i * 4));
            var difat = BitConverter.ToUInt32(raw, 0x44);
            for (var guard = 0; difat < EndOfChain && guard < 1 << 16; guard++)
            {
                var offset = SectorOffset(difat);
                for (var i = 0; i < sectorSize / 4 - 1; i++) fatSectors.Add(BitConverter.ToUInt32(raw, offset + i * 4));
                difat = BitConverter.ToUInt32(raw, offset + sectorSize - 4);
            }
            var fatCount = (int)BitConverter.ToUInt32(raw, 0x2C);
            fat = fatSectors.Where(sector => sector < EndOfChain).Take(fatCount)
                .SelectMany(sector => Words(raw, SectorOffset(sector), sectorSize)).ToArray();
            directory = ReadChain(BitConverter.ToUInt32(raw, 0x30), long.MaxValue);
            miniFat = Words(ReadChain(BitConverter.ToUInt32(raw, 0x3C), long.MaxValue), 0, -1);
            var root = EntryAt(0);
            if (root.Type != 5) throw new InvalidDataException("compound file root entry missing");
            miniStream = root.Size > 0 ? ReadChain(root.Start, root.Size) : Array.Empty<byte>();
        }

        private int SectorOffset(uint sector)
        {
            var offset = ((long)sector + 1) * sectorSize;
            if (offset + sectorSize > Raw.Length) throw new InvalidDataException("compound file sector out of range");
            return (int)offset;
        }

        private static uint[] Words(byte[] data, int offset, int length)
        {
            var count = (length < 0 ? data.Length - offset : length) / 4;
            var words = new uint[count];
            for (var i = 0; i < count; i++) words[i] = BitConverter.ToUInt32(data, offset + i * 4);
            return words;
        }

        private byte[] ReadChain(uint start, long size)
        {
            using var output = new MemoryStream();
            var visited = new HashSet<uint>();
            for (var sector = start; sector < EndOfChain && output.Length < size; sector = sector < fat.Length ? fat[sector] : throw new InvalidDataException("compound file FAT chain out of range"))
            {
                if (!visited.Add(sector)) throw new InvalidDataException("compound file FAT chain loops");
                output.Write(Raw, SectorOffset(sector), sectorSize);
            }
            var bytes = output.ToArray();
            if (size != long.MaxValue && bytes.Length < size) throw new InvalidDataException("compound file stream truncated");
            return size == long.MaxValue ? bytes : bytes.AsSpan(0, (int)size).ToArray();
        }

        private Entry EntryAt(int index)
        {
            var offset = index * 128;
            if (index < 0 || offset + 128 > directory.Length) throw new InvalidDataException("compound file directory entry out of range");
            var size = BitConverter.ToInt64(directory, offset + 0x78);
            if (sectorSize == 512) size &= 0xFFFFFFFF;
            return new Entry(offset, directory[offset + 0x42], (int)BitConverter.ToUInt32(directory, offset + 0x44),
                (int)BitConverter.ToUInt32(directory, offset + 0x48), (int)BitConverter.ToUInt32(directory, offset + 0x4C),
                BitConverter.ToUInt32(directory, offset + 0x74), size);
        }

        private string Name(Entry entry)
        {
            var length = Math.Clamp(BitConverter.ToUInt16(directory, entry.Offset + 0x40), (ushort)2, (ushort)64);
            return Encoding.Unicode.GetString(directory, entry.Offset, length - 2);
        }

        /// <summary>Every storage and stream under the root with its path ("Storage/Stream"); entry offsets point into
        /// <see cref="Raw"/> only through <see cref="Stream"/>, so directory fields are hashed from the directory copy.</summary>
        internal IEnumerable<(string Path, Entry Entry)> Entries()
        {
            var result = new List<(string, Entry)>();
            var seen = new HashSet<int>();
            void Walk(int index, string prefix)
            {
                if (index == unchecked((int)NoStream)) return;
                if (!seen.Add(index) || seen.Count > directory.Length / 128) throw new InvalidDataException("compound file directory tree loops");
                var entry = EntryAt(index);
                Walk(entry.Left, prefix);
                var path = prefix + Name(entry);
                result.Add((path, entry with { Offset = DirectoryOffsetInRaw(entry.Offset) }));
                if (entry.Type == 1) Walk(entry.Child, path + "/");
                Walk(entry.Right, prefix);
            }
            result.Add(("", EntryAt(0) with { Offset = -1 }));
            Walk(EntryAt(0).Child, "");
            return result;
        }

        private int DirectoryOffsetInRaw(int directoryOffset)
        {
            // Directory entries are hashed from the assembled directory stream: map the entry back to its sector.
            var sector = BitConverter.ToUInt32(Raw, 0x30);
            for (var skip = directoryOffset / sectorSize; skip > 0; skip--) sector = fat[sector];
            return SectorOffset(sector) + directoryOffset % sectorSize;
        }

        internal byte[] Stream(Entry entry)
        {
            if (entry.Size < 0 || entry.Size > Raw.Length) throw new InvalidDataException("compound file stream size out of range");
            if (entry.Size == 0) return Array.Empty<byte>();
            if (entry.Size >= miniCutoff) return ReadChain(entry.Start, entry.Size);
            using var output = new MemoryStream();
            var visited = new HashSet<uint>();
            for (var sector = entry.Start; sector < EndOfChain && output.Length < entry.Size; sector = sector < miniFat.Length ? miniFat[sector] : throw new InvalidDataException("compound file mini chain out of range"))
            {
                if (!visited.Add(sector)) throw new InvalidDataException("compound file mini chain loops");
                var offset = (long)sector * miniSectorSize;
                if (offset + miniSectorSize > miniStream.Length) throw new InvalidDataException("compound file mini sector out of range");
                output.Write(miniStream, (int)offset, miniSectorSize);
            }
            if (output.Length < entry.Size) throw new InvalidDataException("compound file mini stream truncated");
            return output.ToArray().AsSpan(0, (int)entry.Size).ToArray();
        }
    }
}
