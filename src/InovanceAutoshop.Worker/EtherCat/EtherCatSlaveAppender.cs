using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace InovanceAutoshop.Worker.EtherCat;

/// <summary>
/// Pure file-level appender for adding one same-model EtherCAT slave to an existing 0x5B archive.
/// The new station is cloned from the last station and its matching PDO block, appended at the end
/// of both sections, and validated by reading the generated archive back. It never guesses layouts:
/// unsupported station/PDO signatures are rejected instead of modifying bytes.
/// </summary>
public static class EtherCatSlaveAppender
{
    private const uint HeaderTag = 0x00271001;
    private const uint MasterStationCountTag = 0x10000009;
    private const uint BoundAxisCountTag = 0x19000002;
    private const uint AxisTableTag = 0x70000000;
    private const uint PdoBlockTag = 0x20000000;
    private const uint PdoBlockSignTag = 0x20000101;
    private const uint PdoBlockIndexTag = 0x20000103;
    private const uint PdoNextStationTag = 0x20000120;
    private const uint PdoPrevStationTag = 0x20000121;
    private const uint PdoNameTag = 0x20000122;
    private const uint PdoTemplateIndexTag = 0x20000132;
    private const uint PdoRxEntryFirstTag = 0x30000102;
    private const uint PdoTxEntryFirstTag = 0x30000202;
    private const uint PdoBlockEndTag = 0x9100010D;
    private const int ExpectedMappingEntries = 13;

    private static readonly int[] MappingOffsets =
    [
        0x10201, 0x10202, 0x10203, 0x10204,
        0x30201, 0x30202, 0x30203, 0x30204, 0x30205, 0x30206, 0x30207, 0x30208, 0x30209
    ];

    private static readonly uint[] EntryFirstTags =
    [
        0x30000102, 0x30000103, 0x30000104, 0x30000105, 0x30000106,
        0x30000107, 0x30000108, 0x30000109, 0x3000010A, 0x3000010B,
        0x3000010C, 0x30000202
    ];

    public static EtherCatSlaveAppendResult AppendSameModelSlave(byte[] sourceArchive, string newStationName)
    {
        if (sourceArchive is null) throw new ArgumentNullException(nameof(sourceArchive));
        ValidateStationName(newStationName);

        if (sourceArchive.Length < 8)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.FormatUnsupported, "EtherCat.dat is too small to be an archive.", 0, "archive");
        }

        uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(sourceArchive.AsSpan(sourceArchive.Length - 4));
        uint computedCrc = HcppContainer.ComputeCrc32(sourceArchive.AsSpan(0, sourceArchive.Length - 4));
        if (storedCrc != computedCrc)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.ArchiveCrc, "The source archive CRC32 is invalid; refusing to edit it.", null, "archive_crc32");
        }

        int bodyEnd = sourceArchive.Length - 4;
        List<Frame> frames = Walk(sourceArchive, 0, bodyEnd);
        if (frames.Count == 0 || frames[0].Tag != HeaderTag || frames[0].Length != 4)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.FormatUnsupported, "The archive header is missing or has an unsupported layout.", 0, "archive_header");
        }

        uint schema = BinaryPrimitives.ReadUInt32LittleEndian(sourceArchive.AsSpan(frames[0].ValueOffset, 4));
        if (schema != 0x5B)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.FormatUnsupported,
                $"Only schema 0x5B archives can be appended; found 0x{schema:X2}.", 0, "archive_header");
        }

        Frame masterStationFrame = SingleFrame(frames, MasterStationCountTag, 1, "master_station_count");
        int sourceStationCount = sourceArchive[masterStationFrame.ValueOffset];
        if (sourceStationCount < 1 || sourceStationCount >= 128)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.FormatUnsupported,
                $"Appending requires an existing station template and a free station index (found {sourceStationCount}).",
                masterStationFrame.Offset, "master_station_count");
        }

        Frame boundAxisFrame = SingleFrame(frames, BoundAxisCountTag, 2, "bound_axis_count");
        int boundAxisCount = BinaryPrimitives.ReadUInt16LittleEndian(sourceArchive.AsSpan(boundAxisFrame.ValueOffset, 2));
        Frame axisTableFrame = SingleFrame(frames, AxisTableTag, 4, "axis_table");

        int newStation = sourceStationCount + 1;
        uint templateBase = StationBase(sourceStationCount);
        int templateStationStart = -1;
        int stationHeadCount = 0;
        foreach (Frame frame in frames)
        {
            if (frame.Offset > boundAxisFrame.Offset) break;
            if (frame.Tag >= 0x10080000 && frame.Tag < 0x18000000 && (frame.Tag & 0x7FFFF) == 1)
            {
                stationHeadCount++;
                uint @base = frame.Tag & 0xFFF80000;
                if (@base == templateBase) templateStationStart = frame.Offset;
            }
        }

        if (stationHeadCount != sourceStationCount || templateStationStart < 0)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.StationLayout,
                "The source station identity blocks do not match the declared station count.", templateStationStart, "station_layout");
        }

        var templateStationFrames = frames.Where(f => f.Offset >= templateStationStart && f.Offset < boundAxisFrame.Offset).ToList();
        if (templateStationFrames.Count == 0)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.StationLayout, "The template station block is empty.", templateStationStart, "station_template");
        }

        var pdoBlocks = FindPdoBlocks(sourceArchive, frames, boundAxisFrame.Offset, axisTableFrame.Offset, sourceStationCount);
        PdoBlock? templatePdo = pdoBlocks.SingleOrDefault(b => ReadBlockIndex(sourceArchive, b) == sourceStationCount - 1);
        if (templatePdo is null)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.FormatUnsupported,
                "The PDO block matching the last station template was not found or is ambiguous.", null, "pdo_template");
        }

        var pdoSummary = ReadPdoEntrySummary(sourceArchive, templatePdo);
        if (pdoSummary.Count != ExpectedMappingEntries || pdoSummary.BitLength <= 0)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.FormatUnsupported,
                $"The template PDO block has {pdoSummary.Count} mapped entries / {pdoSummary.BitLength} bits; expected {ExpectedMappingEntries} mapped entries.",
                templatePdo.Start, "pdo_template");
        }

        byte[] newStationBlock = BuildStationBlock(
            sourceArchive, templateStationFrames, templateBase, newStation, pdoSummary.BitLength);
        byte[] newPdoBlock = BuildPdoBlock(
            sourceArchive, frames.Where(f => f.Offset >= templatePdo.Start && f.Offset < templatePdo.End).ToList(),
            sourceStationCount, newStation, newStationName, pdoSummary.Count);

        var sourceParsed = new EtherCatArchiveReader(sourceArchive).Parse();
        if (sourceParsed.PdoIssue is not null)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.FormatUnsupported,
                $"The source PDO layout is not supported: {sourceParsed.PdoIssue.Message}",
                sourceParsed.PdoIssue.Offset, sourceParsed.PdoIssue.Field);
        }

        EtherCatStationInfo templateStation = sourceParsed.Stations[sourceStationCount - 1];

        byte[] prefix = sourceArchive[..boundAxisFrame.Offset];
        prefix[masterStationFrame.ValueOffset] = (byte)newStation;
        var body = new MemoryStream(sourceArchive.Length + newStationBlock.Length + newPdoBlock.Length);
        body.Write(prefix, 0, prefix.Length);
        body.Write(newStationBlock, 0, newStationBlock.Length);
        body.Write(sourceArchive, boundAxisFrame.Offset, axisTableFrame.Offset - boundAxisFrame.Offset);
        body.Write(newPdoBlock, 0, newPdoBlock.Length);
        body.Write(sourceArchive, axisTableFrame.Offset, bodyEnd - axisTableFrame.Offset);
        byte[] newBody = body.ToArray();
        uint newCrc = HcppContainer.ComputeCrc32(newBody);
        byte[] result = new byte[newBody.Length + 4];
        Buffer.BlockCopy(newBody, 0, result, 0, newBody.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(newBody.Length, 4), newCrc);

        var parsed = new EtherCatArchiveReader(result).Parse();
        if (parsed.Master.CrcValid != true ||
            parsed.Master.StationCountRaw != newStation ||
            parsed.Master.BoundAxisCountRaw != boundAxisCount ||
            parsed.Stations.Count != newStation ||
            parsed.PdoIssue is not null)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.StationLayout, "Generated archive failed readback validation.", null, "readback");
        }

        EtherCatStationInfo added = parsed.Stations[^1];
        if (added.Station != newStation ||
            added.StationIndexRaw != newStation - 1 ||
            added.VendorId != templateStation.VendorId ||
            added.ProductCode != templateStation.ProductCode ||
            added.Revision != templateStation.Revision)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.StationLayout, "Generated station identity failed readback validation.", null, "readback_station");
        }

        string newAliasPrefix = $"_IQ{newStation}_";
        int addedEntries = parsed.PdoEntries.Count(e =>
            e.StationIndex == newStation - 1 &&
            e.GeneratedVariable is string alias &&
            alias.StartsWith(newAliasPrefix, StringComparison.Ordinal));
        if (addedEntries != pdoSummary.Count)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.StationLayout,
                $"Generated PDO entries failed readback validation: found {addedEntries}, expected {pdoSummary.Count}.",
                null, "readback_pdo");
        }

        return new EtherCatSlaveAppendResult(
            sourceStationCount, newStation, sourceStationCount, boundAxisCount,
            pdoSummary.BitLength, newStationBlock.Length, newPdoBlock.Length,
            Sha256(sourceArchive), Sha256(result), result);
    }

    private static byte[] BuildStationBlock(
        byte[] source, List<Frame> templateFrames, uint templateBase, int newStation, int bitLengthDelta)
    {
        var values = templateFrames.ToDictionary(f => f.Offset, f => source.AsSpan(f.ValueOffset, f.Length).ToArray());
        var mappingSeen = new HashSet<int>();
        uint newBase = StationBase(newStation);
        var output = new MemoryStream();
        bool hasHead = false, hasPrev = false, hasIndex = false, hasIndex32 = false;

        foreach (Frame frame in templateFrames)
        {
            if (frame.Tag < templateBase) throw new EtherCatFormatException(
                EtherCatErrorCodes.FormatUnsupported, "Stale template station tag.", frame.Offset, "station_template");
            int rel = checked((int)(frame.Tag - templateBase));
            if (rel >= 0x80000) throw new EtherCatFormatException(
                EtherCatErrorCodes.FormatUnsupported, "Station template tag is outside the station namespace.", frame.Offset, "station_template");

            byte[] value = values[frame.Offset];
            if (rel == 1)
            {
                if (frame.Length != 1) throw new EtherCatFormatException(EtherCatErrorCodes.FormatUnsupported, "Unexpected station head size.", frame.Offset, "station_template");
                hasHead = true;
            }
            else if (rel == 2)
            {
                if (frame.Length != 2) throw new EtherCatFormatException(EtherCatErrorCodes.FormatUnsupported, "Unexpected station index size.", frame.Offset, "station_template");
                BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(), (ushort)(newStation - 1));
                hasPrev = true;
            }
            else if (rel == 4)
            {
                if (frame.Length != 2) throw new EtherCatFormatException(EtherCatErrorCodes.FormatUnsupported, "Unexpected station index size.", frame.Offset, "station_template");
                BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(), (ushort)newStation);
                hasIndex = true;
            }
            else if (rel == 0x1F)
            {
                if (frame.Length != 4) throw new EtherCatFormatException(EtherCatErrorCodes.FormatUnsupported, "Unexpected station index32 size.", frame.Offset, "station_template");
                BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(), (uint)newStation);
                hasIndex32 = true;
            }
            else if (MappingOffsets.Contains(rel))
            {
                if (frame.Length != 10 || !mappingSeen.Add(rel))
                    throw new EtherCatFormatException(EtherCatErrorCodes.FormatUnsupported, "Unexpected duplicate or malformed station mapping entry.", frame.Offset, "station_template");
                uint oldBit = BinaryPrimitives.ReadUInt32LittleEndian(value.AsSpan(6, 4));
                uint newBit = checked(oldBit + (uint)bitLengthDelta);
                BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(6, 4), newBit);
            }

            WriteFrame(output, newBase + (uint)rel, value);
        }

        if (!hasHead || !hasPrev || !hasIndex || !hasIndex32 || mappingSeen.Count != ExpectedMappingEntries)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.FormatUnsupported,
                $"Station template does not match the verified layout (head/prev/index/index32/mapping={hasHead}/{hasPrev}/{hasIndex}/{hasIndex32}/{mappingSeen.Count}).",
                null, "station_template");
        }

        return output.ToArray();
    }

    private static byte[] BuildPdoBlock(
        byte[] source, List<Frame> templateFrames, int templateStation, int newStation, string newName, int expectedMappedEntries)
    {
        var output = new MemoryStream();
        int newAliasStation = newStation;
        int newNodeIndex = newStation - 1;
        string oldAliasPrefix = $"_IQ{templateStation}_";
        string newAliasPrefix = $"_IQ{newAliasStation}_";
        byte[] nameBytes = new UTF8Encoding(false, true).GetBytes(newName);
        int nameTags = 0, signTags = 0, indexTags = 0, nextStationTags = 0, prevStationTags = 0, templateIndexTags = 0, aliases = 0, endTags = 0;

        foreach (Frame frame in templateFrames)
        {
            byte[] value;
            switch (frame.Tag)
            {
                case PdoBlockSignTag:
                    if (frame.Length != 4) throw new EtherCatFormatException(EtherCatErrorCodes.FormatUnsupported, "Unexpected PDO sign size.", frame.Offset, "pdo_template");
                    value = new byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(value, -newNodeIndex);
                    signTags++;
                    break;
                case PdoBlockIndexTag:
                    if (frame.Length != 4) throw new EtherCatFormatException(EtherCatErrorCodes.FormatUnsupported, "Unexpected PDO index size.", frame.Offset, "pdo_template");
                    value = new byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(value, newNodeIndex);
                    indexTags++;
                    break;
                case PdoNextStationTag:
                case PdoPrevStationTag:
                    if (frame.Length != 4) throw new EtherCatFormatException(EtherCatErrorCodes.FormatUnsupported, "Unexpected PDO station link size.", frame.Offset, "pdo_template");
                    value = new byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(value, newStation);
                    if (frame.Tag == PdoNextStationTag) nextStationTags++; else prevStationTags++;
                    break;
                case PdoTemplateIndexTag:
                    if (frame.Length != 4) throw new EtherCatFormatException(EtherCatErrorCodes.FormatUnsupported, "Unexpected PDO template index size.", frame.Offset, "pdo_template");
                    value = new byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(value, newNodeIndex);
                    templateIndexTags++;
                    break;
                case PdoNameTag:
                    value = nameBytes;
                    nameTags++;
                    break;
                case PdoBlockEndTag:
                    value = source.AsSpan(frame.ValueOffset, frame.Length).ToArray();
                    endTags++;
                    break;
                default:
                    value = source.AsSpan(frame.ValueOffset, frame.Length).ToArray();
                    if (frame.Length > oldAliasPrefix.Length &&
                        StartsWithAscii(value, oldAliasPrefix))
                    {
                        byte[] suffix = value.AsSpan(oldAliasPrefix.Length).ToArray();
                        byte[] newValue = new byte[newAliasPrefix.Length + suffix.Length];
                        Encoding.ASCII.GetBytes(newAliasPrefix, newValue);
                        Buffer.BlockCopy(suffix, 0, newValue, newAliasPrefix.Length, suffix.Length);
                        value = newValue;
                        aliases++;
                    }
                    break;
            }

            WriteFrame(output, frame.Tag, value);
        }

        if (nameTags != 1 || signTags != 1 || indexTags != 1 || nextStationTags != 1 || prevStationTags != 1 ||
            templateIndexTags != 1 || endTags != 1 || aliases != expectedMappedEntries)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.FormatUnsupported,
                $"PDO template does not match the verified layout (name/sign/index/next/prev/tplIndex/end/alias={nameTags}/{signTags}/{indexTags}/{nextStationTags}/{prevStationTags}/{templateIndexTags}/{endTags}/{aliases}).",
                null, "pdo_template");
        }

        return output.ToArray();
    }

    private static PdoSummary ReadPdoEntrySummary(byte[] source, PdoBlock block)
    {
        List<Frame> frames = Walk(source, block.Start, block.End);
        int count = 0;
        int totalBits = 0;
        for (int i = 0; i < frames.Count; i++)
        {
            Frame first = frames[i];
            if (!EntryFirstTags.Contains(first.Tag)) continue;
            if (i + 9 >= frames.Count) continue;
            bool sequence = true;
            for (int k = 0; k < 10; k++)
            {
                if (frames[i + k].Tag != first.Tag + (uint)k) { sequence = false; break; }
            }
            if (!sequence) continue;

            Frame flagFrame = frames[i];
            Frame labelFrame = frames[i + 1];
            Frame indexFrame = frames[i + 2];
            Frame subIndexFrame = frames[i + 3];
            Frame bitsFrame = frames[i + 4];
            Frame aliasFrame = frames[i + 7];
            Frame wireFrame = frames[i + 8];
            if (flagFrame.Length != 4 || indexFrame.Length != 4 || subIndexFrame.Length != 4 || bitsFrame.Length != 4)
                continue;

            int flag = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(flagFrame.ValueOffset, 4));
            int index = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(indexFrame.ValueOffset, 4));
            int subIndex = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(subIndexFrame.ValueOffset, 4));
            int bits = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(bitsFrame.ValueOffset, 4));
            if (flag != 1 || index < 0 || index > 0xFFFF || subIndex < 0 || subIndex > 0xFF || bits < 1 || bits > 256)
                continue;
            if (labelFrame.Length == 0 || wireFrame.Length == 0 || aliasFrame.Length == 0)
                continue;
            if (!StartsWithAscii(source.AsSpan(aliasFrame.ValueOffset, aliasFrame.Length).ToArray(), "_IQ"))
                continue;
            count++;
            totalBits = checked(totalBits + bits);
            i += 9;
        }

        // The template block must end with the expected trailer so truncated or malformed frames
        // cannot be accepted silently.
        if (frames.Count == 0 || frames[^1].Tag != PdoBlockEndTag || frames[^1].Length != 4)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.FormatUnsupported, "PDO block is missing its expected end marker.", block.End, "pdo_template");
        }
        return new PdoSummary(count, totalBits);
    }

    private static List<PdoBlock> FindPdoBlocks(byte[] source, List<Frame> frames, int lower, int upper, int stationCount)
    {
        var starts = frames
            .Where(f => f.Offset > lower && f.Offset < upper && f.Tag == PdoBlockTag && f.Length == 4)
            .Where(f => BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(f.ValueOffset, 4)) == 0)
            .Select(f => f.Offset)
            .ToList();

        var result = new List<PdoBlock>();
        for (int i = 0; i < starts.Count; i++)
        {
            int start = starts[i];
            int end = i + 1 < starts.Count ? starts[i + 1] : upper;
            result.Add(new PdoBlock(start, end));
        }

        if (result.Count != stationCount)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.FormatUnsupported,
                $"PDO block count {result.Count} differs from declared station count {stationCount}.",
                null, "pdo_layout");
        }
        return result;
    }

    private static int ReadBlockIndex(byte[] source, PdoBlock block)
    {
        List<Frame> frames = Walk(source, block.Start, block.End);
        Frame index = SingleFrame(frames, PdoBlockIndexTag, 4, "pdo_block_index");
        return BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(index.ValueOffset, 4));
    }

    private static uint StationBase(int station) => 0x10000000u + ((uint)station << 19);

    private static void ValidateStationName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new EtherCatFormatException(EtherCatErrorCodes.InvalidArgument, "newStationName is required.", null, "new_station_name");
        }
        if (name.IndexOf('\0') >= 0 || name.Any(char.IsControl))
        {
            throw new EtherCatFormatException(EtherCatErrorCodes.InvalidArgument, "newStationName contains control characters.", null, "new_station_name");
        }
        int bytes;
        try { bytes = new UTF8Encoding(false, true).GetByteCount(name); }
        catch (EncoderFallbackException)
        {
            throw new EtherCatFormatException(EtherCatErrorCodes.InvalidArgument, "newStationName is not valid UTF-8 text.", null, "new_station_name");
        }
        if (bytes > 128)
        {
            throw new EtherCatFormatException(EtherCatErrorCodes.InvalidArgument, "newStationName exceeds 128 UTF-8 bytes.", null, "new_station_name");
        }
    }

    private static Frame SingleFrame(List<Frame> frames, uint tag, int length, string field)
    {
        var matches = frames.Where(f => f.Tag == tag).ToList();
        if (matches.Count != 1 || matches[0].Length != length)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.FormatUnsupported,
                $"Expected exactly one frame 0x{tag:X8} with length {length} for '{field}'.", matches.FirstOrDefault().Offset, field);
        }
        return matches[0];
    }

    private static List<Frame> Walk(byte[] data, int start, int end)
    {
        var result = new List<Frame>();
        int pos = start;
        while (pos + 8 <= end)
        {
            uint tag = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
            uint lenRaw = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 4, 4));
            if (tag == 0 && (lenRaw == 0 || lenRaw == 4) && pos + 9 <= end && data[pos + 8] <= 1)
            {
                pos += 9;
                continue;
            }
            if (lenRaw > int.MaxValue || (long)pos + 8 + lenRaw > end)
            {
                throw new EtherCatFormatException(
                    EtherCatErrorCodes.FormatUnsupported, "TLV frame exceeds its section.", pos, "frame");
            }
            int len = (int)lenRaw;
            result.Add(new Frame(pos, tag, len, pos + 8));
            pos += 8 + len;
        }
        if (pos != end)
        {
            throw new EtherCatFormatException(
                EtherCatErrorCodes.FormatUnsupported, "TLV section has trailing bytes.", pos, "frame");
        }
        return result;
    }

    private static void WriteFrame(MemoryStream output, uint tag, byte[] value)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(header[..4], tag);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)value.Length);
        output.Write(header);
        output.Write(value, 0, value.Length);
    }

    private static bool StartsWithAscii(byte[] value, string prefix)
    {
        if (value.Length < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++)
        {
            if (value[i] != (byte)prefix[i]) return false;
        }
        return true;
    }

    private static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private readonly record struct Frame(int Offset, uint Tag, int Length, int ValueOffset);
    private sealed record PdoBlock(int Start, int End);
    private record struct PdoSummary(int Count, int BitLength);
}

public sealed record EtherCatSlaveAppendResult(
    int SourceStationCount,
    int NewStation,
    int TemplateStation,
    int BoundAxisCountRaw,
    int PdoBitLength,
    int StationBlockBytes,
    int PdoBlockBytes,
    string SourceSha256,
    string ResultSha256,
    byte[] Content);

public sealed class EtherCatMirrorWriteException : IOException
{
    public bool RolledBack { get; }
    public string FailedFileName { get; }

    public EtherCatMirrorWriteException(string failedFileName, bool rolledBack, string message, Exception inner)
        : base(message, inner)
    {
        FailedFileName = failedFileName;
        RolledBack = rolledBack;
    }
}

public sealed record EtherCatMirrorSyncResult(
    string ProjectDir,
    int ArchiveBytes,
    string ArchiveSha256,
    int StationCount,
    int BoundAxisCountRaw,
    IReadOnlyList<string> Files);

/// <summary>
/// Synchronizes the three on-disk EtherCat archive mirrors with rollback on any write or readback
/// failure. This is the file-level primitive; MCP tools should wrap it in the project transaction layer.
/// </summary>
public static class EtherCatMirrorWriter
{
    public static readonly string[] MirrorFileNames = ["EtherCat.dat", "EtherCat.tmp", "EtherCat.datBAK"];

    public static EtherCatMirrorSyncResult AppendSameModelSlaveToProject(
        string projectDir, string newStationName, Action<string, int>? beforeReplace = null)
    {
        if (string.IsNullOrWhiteSpace(projectDir))
        {
            throw new EtherCatFormatException(EtherCatErrorCodes.InvalidArgument, "projectDir is required.", null, "projectDir");
        }
        if (!Directory.Exists(projectDir))
        {
            throw new EtherCatFormatException(EtherCatErrorCodes.InvalidArgument, $"Project directory not found: {projectDir}", null, "projectDir");
        }

        string datPath = Path.Combine(projectDir, "EtherCat.dat");
        if (!File.Exists(datPath))
        {
            throw new EtherCatFormatException(EtherCatErrorCodes.FormatUnsupported, "EtherCat.dat was not found in the project directory.", null, "EtherCat.dat");
        }

        byte[] source = File.ReadAllBytes(datPath);
        EtherCatSlaveAppendResult appended = EtherCatSlaveAppender.AppendSameModelSlave(source, newStationName);
        byte[] content = appended.Content;
        string[] paths = MirrorFileNames.Select(name => Path.Combine(projectDir, name)).ToArray();
        byte[]?[] originals = new byte[]?[paths.Length];
        string?[] tempPaths = new string?[paths.Length];
        for (int i = 0; i < paths.Length; i++)
        {
            originals[i] = File.Exists(paths[i]) ? File.ReadAllBytes(paths[i]) : null;
        }

        string currentFile = MirrorFileNames[0];
        try
        {
            for (int i = 0; i < paths.Length; i++)
            {
                currentFile = MirrorFileNames[i];
                string temp = Path.Combine(projectDir, "." + currentFile + ".ethercat-" + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllBytes(temp, content);
                tempPaths[i] = temp;
            }

            for (int i = 0; i < paths.Length; i++)
            {
                currentFile = MirrorFileNames[i];
                beforeReplace?.Invoke(currentFile, i);
                File.Move(tempPaths[i]!, paths[i], overwrite: true);
                tempPaths[i] = null;
            }

            for (int i = 0; i < paths.Length; i++)
            {
                currentFile = MirrorFileNames[i];
                byte[] readback = File.ReadAllBytes(paths[i]);
                if (!readback.AsSpan().SequenceEqual(content))
                {
                    throw new IOException($"Readback verification failed for {currentFile}.");
                }
            }
        }
        catch (Exception ex)
        {
            bool rolledBack = true;
            for (int i = paths.Length - 1; i >= 0; i--)
            {
                try
                {
                    if (originals[i] is null)
                    {
                        if (File.Exists(paths[i])) File.Delete(paths[i]);
                    }
                    else
                    {
                        File.WriteAllBytes(paths[i], originals[i]!);
                    }
                }
                catch
                {
                    rolledBack = false;
                }
            }
            for (int i = 0; i < tempPaths.Length; i++)
            {
                string? temp = tempPaths[i];
                if (temp is null) continue;
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
            throw new EtherCatMirrorWriteException(
                currentFile, rolledBack,
                rolledBack
                    ? $"Failed while synchronizing {currentFile}; all existing mirror files were restored."
                    : $"Failed while synchronizing {currentFile}; rollback was incomplete.",
                ex);
        }

        return new EtherCatMirrorSyncResult(
            projectDir, content.Length, appended.ResultSha256, appended.NewStation,
            appended.BoundAxisCountRaw, MirrorFileNames);
    }
}
