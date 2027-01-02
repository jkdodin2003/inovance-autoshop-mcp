using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace InovanceAutoshop.Worker.EtherCat;

/// <summary>
/// Strict fail-closed reader for the native EtherCat.dat master/station identity layout.
/// Behavior follows the verified external reference `formats/ethercat_esi.py` (master frames, station
/// order, identity fields) and `projects/ethercat_pdo.py` (PDO station blocks and entry records).
/// Tag 0x19000002 after the station records is the runtime slave-bound axis count observed in native
/// samples, not the physical station count. Unknown frames, truncations, tag/size mismatches and order
/// violations are rejected instead of guessed. This reader never writes anything.
/// </summary>
public sealed class EtherCatArchiveReader
{
    private static readonly int[] MasterFieldSizes = [1, 4, 4, 1, 1, 1, 4, 4, 1, 1, 4, 1, 1];
    private const uint HeaderTag = 0x00271001;
    private const uint MasterTag = 0x10000001;
    private const uint StationMask = 0xFFF80000;
    private const uint BoundAxisCountTag = 0x19000002;

    private readonly byte[] _raw;

    public EtherCatArchiveReader(byte[] raw)
    {
        _raw = raw ?? throw new ArgumentNullException(nameof(raw));
    }

    public EtherCatArchiveParse Parse()
    {
        int cursor = 0;
        ReadOnlyMemory<byte> headerVal = ReadFrame(ref cursor, HeaderTag, 4, "archive_header");
        uint header = BinaryPrimitives.ReadUInt32LittleEndian(headerVal.Span);
        if (header is not (0x47 or 0x5B))
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.FormatUnsupported,
                $"Unobserved master archive header version 0x{header:X8}; only 0x47 and 0x5B are verified.",
                0, "archive_header");
        }

        var master = new List<ReadOnlyMemory<byte>>(13);
        for (int i = 0; i < 13; i++)
        {
            ReadOnlyMemory<byte> field = ReadFrame(ref cursor, MasterTag + (uint)i, MasterFieldSizes[i], $"master_{i}");
            master.Add(field);
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(master[10].Span) != header)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.StationLayout, "master archive identity differs from its header.",
                cursor, "master_10");
        }

        // Optional 0x10000064/65/66 descriptor block, sizes (1, 4, 4).
        uint peekTag = PeekTag(cursor);
        if (peekTag == 0x10000064)
        {
            int[] optionalSizes = [1, 4, 4];
            for (int i = 0; i < 3; i++)
            {
                ReadFrame(ref cursor, 0x10000064u + (uint)i, optionalSizes[i], $"optional_{i}");
            }
        }

        int stationCount = master[8].Span[0];
        if (stationCount < 0 || stationCount > 128)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.StationLayout, $"Station count {stationCount} is outside the verified 0..128 range.",
                cursor, "station_count");
        }

        var stations = new List<EtherCatStationInfo>(stationCount);
        for (int station = 1; station <= stationCount; station++)
        {
            uint stationBase = 0x10000000u + ((uint)station << 19);
            if (stationBase >= 0x18000000u)
            {
                throw new EtherCatFormatException(
                    EtherCatErrorCodes.StationLayout, "station index exceeds the observed tag namespace.",
                    cursor, "station_base");
            }

            int recordOffset = cursor;
            ReadOnlyMemory<byte> sampleHead = ReadFrame(ref cursor, stationBase + 1, 1, "station_head");
            ReadOnlyMemory<byte> sampleIndex = ReadFrame(ref cursor, stationBase + 2, 2, "station_index");
            ushort indexRaw = BinaryPrimitives.ReadUInt16LittleEndian(sampleIndex.Span);
            bool orderValid = indexRaw == station - 1;
            if (!orderValid)
            {
                throw new EtherCatFormatException(
                    EtherCatErrorCodes.StationLayout, "station order differs from its declared index.",
                    recordOffset, "station_index");
            }

            var identity = new Dictionary<uint, uint>();
            uint[] identityTags = [stationBase + 15, stationBase + 16, stationBase + 17];
            while (true)
            {
                uint tag = PeekTag(cursor);
                if ((tag & StationMask) != stationBase) break;
                ReadOnlyMemory<byte> value = ReadFrameValue(ref cursor, out uint valueTag);
                if (valueTag == stationBase + 1 || valueTag == stationBase + 2)
                {
                    throw new EtherCatFormatException(
                        EtherCatErrorCodes.StationLayout, "duplicate station header.",
                        cursor, "station_header");
                }

                int identitySlot = Array.IndexOf(identityTags, valueTag);
                if (identitySlot >= 0)
                {
                    if (identity.ContainsKey(valueTag) || valueTag != identityTags[identity.Count] || value.Length != 4)
                    {
                        throw new EtherCatFormatException(
                            EtherCatErrorCodes.StationLayout,
                            "station identity fields are ambiguous or out of order.",
                            cursor, "station_identity");
                    }

                    identity[valueTag] = BinaryPrimitives.ReadUInt32LittleEndian(value.Span);
                }
            }

            if (identity.Count != 3)
            {
                throw new EtherCatFormatException(
                    EtherCatErrorCodes.StationLayout, "station identity fields are incomplete.",
                    recordOffset, "station_identity");
            }

            stations.Add(new EtherCatStationInfo(
                station,
                station - 1,
                identity[stationBase + 15],
                identity[stationBase + 16],
                identity[stationBase + 17],
                recordOffset,
                orderValid,
                CountMatch: true));
        }

        // Native samples show tag 0x19000002 equals the number of runtime EtherCAT axes bound to a
        // slave station. It is independent of the physical station count (0x10000009): projects can
        // have more stations than axes or non-EtherCAT axes with zero bound axes, so do not require it
        // to equal stationCount.
        ReadOnlyMemory<byte> boundAxisCountValue = ReadFrame(ref cursor, BoundAxisCountTag, 2, "bound_axis_count");
        int boundAxisCount = BinaryPrimitives.ReadUInt16LittleEndian(boundAxisCountValue.Span);

        int? cycleUs = master[1].Length == 4 ? (int?)BinaryPrimitives.ReadInt32LittleEndian(master[1].Span) : null;
        int? schemaVersion = master[10].Length == 4 ? (int?)BinaryPrimitives.ReadInt32LittleEndian(master[10].Span) : null;

        bool? crcValid = null;
        if (_raw.Length >= 4)
        {
            uint stored = BinaryPrimitives.ReadUInt32LittleEndian(_raw.AsSpan(_raw.Length - 4));
            uint computed = HcppContainer.ComputeCrc32(_raw.AsSpan(0, _raw.Length - 4));
            crcValid = computed == stored;
        }

        // PDO station blocks and entries are an optional enhancement stage. A PDO-side layout failure
        // must not discard the strictly parsed master and station identities above.
        string pdoParseStatus;
        EtherCatPdoLayoutIssue? pdoIssue = null;
        IReadOnlyDictionary<int, int> pdoStationByOffset = new Dictionary<int, int>();
        IReadOnlyList<EtherCatPdoEntry> entries = Array.Empty<EtherCatPdoEntry>();
        try
        {
            pdoStationByOffset = ReadPdoStationBlocks(cursor, stations.Count);
            entries = ReadPdoEntries(pdoStationByOffset);
            pdoParseStatus = pdoStationByOffset.Count > 0 ? "entries_validated" : "station_blocks_absent";
        }
        catch (EtherCatFormatException ex)
        {
            pdoParseStatus = "layout_unobserved";
            pdoStationByOffset = new Dictionary<int, int>();
            entries = Array.Empty<EtherCatPdoEntry>();
            pdoIssue = new EtherCatPdoLayoutIssue(ex.Code, ex.Message, ex.Offset, ex.Field);
        }

        return new EtherCatArchiveParse(
            new EtherCatMasterInfo(
                schemaVersion, cycleUs, stationCount, boundAxisCount, HeaderValid: true, crcValid,
                _raw.Length, 0,
                "Master archive header, 13 master fields and runtime bound-axis count parsed from a verified 0x47/0x5B layout."),
            stations,
            entries,
            pdoStationByOffset,
            pdoParseStatus,
            pdoIssue);
    }

    private IReadOnlyDictionary<int, int> ReadPdoStationBlocks(int lower, int stationCount)
    {
        var offsets = new Dictionary<int, int>();
        if (stationCount == 0) return offsets;

        // Prefix: 0x20000000 / len 4 / zero / 0x20000101.
        byte[] prefix = new byte[16];
        BitConverter.TryWriteBytes(prefix.AsSpan(0), 0x20000000u);
        BitConverter.TryWriteBytes(prefix.AsSpan(4), 4u);
        BitConverter.TryWriteBytes(prefix.AsSpan(8), 0u);
        BitConverter.TryWriteBytes(prefix.AsSpan(12), 0x20000101u);
        int cursor = IndexOfPattern(_raw, prefix, lower);
        if (cursor < 0) return offsets;

        uint trailerTag = _raw[8..12].SequenceEqual(BitConverter.GetBytes(0x47u)) ? 0x50200002u : 0x9100010Du;
        var seen = new HashSet<int>();

        for (int station = 1; station <= stationCount; station++)
        {
            ReadOnlyMemory<byte> blockHead = ReadFrame(ref cursor, 0x20000000, 4, "pdo_block");
            ReadOnlyMemory<byte> blockSign = ReadFrame(ref cursor, 0x20000101, 4, "pdo_block_sign");
            ReadOnlyMemory<byte> blockFlag = ReadFrame(ref cursor, 0x20000102, 4, "pdo_block_flag");
            ReadOnlyMemory<byte> blockIndex = ReadFrame(ref cursor, 0x20000103, 4, "pdo_block_index");

            int index = unchecked((int)BinaryPrimitives.ReadUInt32LittleEndian(blockIndex.Span));
            int signedSign = unchecked((int)BinaryPrimitives.ReadUInt32LittleEndian(blockSign.Span));
            int flag = unchecked((int)BinaryPrimitives.ReadUInt32LittleEndian(blockFlag.Span));
            bool blockValid = blockHead.Span.SequenceEqual(new byte[4])
                && flag is 0 or 1
                && signedSign == -index
                && index >= 0 && index < stationCount
                && !seen.Contains(index);
            if (!blockValid)
            {
                throw new EtherCatFormatException(
                    EtherCatErrorCodes.StationLayout, "inconsistent or repeated PDO station index.",
                    cursor, "pdo_block");
            }

            seen.Add(index);
            while (true)
            {
                int start = cursor;
                uint tag = PeekTag(cursor);
                if (tag is 0x20000000 or 0x70000000)
                {
                    throw new EtherCatFormatException(
                        EtherCatErrorCodes.StationLayout, "missing end of PDO station block.",
                        start, "pdo_block_end");
                }

                ReadOnlyMemory<byte> value = ReadFrameValue(ref cursor, out uint valueTag);
                if (valueTag == trailerTag)
                {
                    if (value.Length != 4)
                    {
                        throw new EtherCatFormatException(
                            EtherCatErrorCodes.StationLayout, "unexpected PDO station trailer.",
                            start, "pdo_trailer");
                    }
                    break;
                }

                if (IsEntryTag(valueTag))
                {
                    offsets[start] = index;
                }
            }
        }

        // Axis table frame terminates the PDO station section.
        ReadFrame(ref cursor, 0x70000000, 4, "axis_table");
        return offsets;
    }

    private IReadOnlyList<EtherCatPdoEntry> ReadPdoEntries(IReadOnlyDictionary<int, int> stationByOffset)
    {
        var entries = new List<EtherCatPdoEntry>();
        var entryTags = new List<uint>();
        for (uint t = 0x30000102; t <= 0x3000010C; t++) entryTags.Add(t);
        entryTags.Add(0x30000202u);

        foreach (uint tag in entryTags)
        {
            foreach (int offset in FindTagOffsets(tag))
            {
                EtherCatPdoEntry? entry = TryParseEntry(offset, tag);
                if (entry is null) continue;
                if (entry.FlagRaw != 1 || string.IsNullOrEmpty(entry.GeneratedVariable)) continue;

                int? stationIndex = stationByOffset.TryGetValue(offset, out int station) ? station : null;
                entries.Add(entry with { StationIndex = stationIndex });
            }
        }

        return entries.OrderBy(e => e.RecordOffset).ToList();
    }

    private EtherCatPdoEntry? TryParseEntry(int offset, uint firstTag)
    {
        var fields = new List<ReadOnlyMemory<byte>>(10);
        int cursor = offset;
        for (int i = 0; i < 10; i++)
        {
            if (cursor + 8 > _raw.Length) return null;
            uint code = BinaryPrimitives.ReadUInt32LittleEndian(_raw.AsSpan(cursor));
            int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(_raw.AsSpan(cursor + 4));
            if (code != firstTag + (uint)i || length > 4096 || cursor + 8 + length > _raw.Length) return null;
            fields.Add(_raw.AsMemory(cursor + 8, length));
            cursor += 8 + length;
        }

        int[] requiredFour = [0, 2, 3, 4, 5, 6, 9];
        if (requiredFour.Any(n => fields[n].Length != 4)) return null;

        int flag = unchecked((int)BinaryPrimitives.ReadUInt32LittleEndian(fields[0].Span));
        int index = unchecked((int)BinaryPrimitives.ReadUInt32LittleEndian(fields[2].Span));
        int subIndex = unchecked((int)BinaryPrimitives.ReadUInt32LittleEndian(fields[3].Span));
        int bits = unchecked((int)BinaryPrimitives.ReadUInt32LittleEndian(fields[4].Span));

        string label, alias, wireType;
        try
        {
            label = DecodeUtf8(fields[1].Span);
            alias = DecodeUtf8(fields[7].Span);
            wireType = DecodeUtf8(fields[8].Span);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        if (index > 0xFFFF || subIndex > 0xFF || bits is < 1 or > 256) return null;
        if (label.Length == 0 || wireType.Length == 0) return null;
        if (alias.Length > 0 && !IsIdentifier(alias)) return null;

        string direction = firstTag == 0x30000202u ? "TxPDO" : "RxPDO";
        return new EtherCatPdoEntry(
            direction, index, subIndex, bits, wireType, label,
            string.IsNullOrEmpty(alias) ? null : alias, flag, offset, null);
    }

    private static bool IsIdentifier(string value)
    {
        if (value.Length == 0) return false;
        if (value[0] is not (>= 'A' and <= 'Z') and not (>= 'a' and <= 'z') and not '_') return false;
        return value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }

    private static bool IsEntryTag(uint tag) =>
        (tag is >= 0x30000102 and <= 0x3000010C) || tag == 0x30000202u;

    private List<int> FindTagOffsets(uint tag)
    {
        var result = new List<int>();
        var needle = BitConverter.GetBytes(tag);
        int pos = 0;
        while (pos + 4 <= _raw.Length)
        {
            int rel = _raw.AsSpan(pos).IndexOf(needle);
            if (rel < 0) break;
            result.Add(pos + rel);
            pos = pos + rel + 4;
        }
        return result;
    }

    private ReadOnlyMemory<byte> ReadFrame(ref int cursor, uint expectedTag, int expectedSize, string field)
    {
        ReadOnlyMemory<byte> value = ReadFrameValue(ref cursor, out uint actualTag);
        if (actualTag != expectedTag || value.Length != expectedSize)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.StationLayout, $"unexpected field tag or size at '{field}'.",
                cursor, field);
        }
        return value;
    }

    private ReadOnlyMemory<byte> ReadFrameValue(ref int cursor, out uint tag)
    {
        if (cursor + 8 > _raw.Length)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.StationLayout, "truncated record header.", cursor, "frame");
        }

        tag = BinaryPrimitives.ReadUInt32LittleEndian(_raw.AsSpan(cursor));
        int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(_raw.AsSpan(cursor + 4));
        int end = cursor + 8 + length;
        if (end > _raw.Length)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.StationLayout, "record exceeds the native file.", cursor, "frame");
        }

        var value = _raw.AsMemory(cursor + 8, length);
        cursor = end;
        return value;
    }

    private uint PeekTag(int cursor)
    {
        if (cursor + 4 > _raw.Length) return 0;
        return BinaryPrimitives.ReadUInt32LittleEndian(_raw.AsSpan(cursor));
    }

    private static int IndexOfPattern(byte[] data, byte[] pattern, int start)
    {
        for (int i = start; i <= data.Length - pattern.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < pattern.Length; j++)
            {
                if (data[i + j] != pattern[j]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }

    private static string DecodeUtf8(ReadOnlySpan<byte> value)
    {
        Encoding strict = new UTF8Encoding(false, true);
        return strict.GetString(value).Trim('\0');
    }
}

/// <summary>Parsed archive result: master summary, station identities, mapped PDO entries and station map.</summary>
public sealed record EtherCatArchiveParse(
    EtherCatMasterInfo Master,
    IReadOnlyList<EtherCatStationInfo> Stations,
    IReadOnlyList<EtherCatPdoEntry> PdoEntries,
    IReadOnlyDictionary<int, int> PdoStationByOffset,
    string PdoParseStatus,
    EtherCatPdoLayoutIssue? PdoIssue);
