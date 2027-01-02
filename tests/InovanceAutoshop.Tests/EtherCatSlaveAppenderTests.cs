using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using InovanceAutoshop.Worker;
using InovanceAutoshop.Worker.EtherCat;
using Xunit;

namespace InovanceAutoshop.Tests;

public class EtherCatSlaveAppenderTests
{
    [Fact]
    public void AppendSameModelSlave_ClonesLastStationAndPdo_WithLongerUtf8Name()
    {
        byte[] source = SlaveArchiveFixture.Build(2, boundAxes: 1, templateName: "驱二");
        EtherCatSlaveAppendResult result = EtherCatSlaveAppender.AppendSameModelSlave(source, "新增驱动器三号");

        Assert.Equal(2, result.SourceStationCount);
        Assert.Equal(3, result.NewStation);
        Assert.Equal(2, result.TemplateStation);
        Assert.Equal(1, result.BoundAxisCountRaw);
        Assert.Equal(320, result.PdoBitLength);
        Assert.True(result.PdoBlockBytes > 0);
        Assert.Equal(source.Length + result.StationBlockBytes + result.PdoBlockBytes, result.Content.Length);

        EtherCatArchiveParse sourceParsed = new EtherCatArchiveReader(source).Parse();
        EtherCatArchiveParse parsed = new EtherCatArchiveReader(result.Content).Parse();
        Assert.True(parsed.Master.CrcValid);
        Assert.Equal(3, parsed.Master.StationCountRaw);
        Assert.Equal(1, parsed.Master.BoundAxisCountRaw);
        Assert.Equal(3, parsed.Stations.Count);
        Assert.Equal("entries_validated", parsed.PdoParseStatus);
        Assert.Null(parsed.PdoIssue);

        EtherCatStationInfo template = sourceParsed.Stations[1];
        EtherCatStationInfo added = parsed.Stations[2];
        Assert.Equal(3, added.Station);
        Assert.Equal(2, added.StationIndexRaw);
        Assert.Equal(template.VendorId, added.VendorId);
        Assert.Equal(template.ProductCode, added.ProductCode);
        Assert.Equal(template.Revision, added.Revision);

        Assert.Equal(sourceParsed.PdoEntries.Count + 13, parsed.PdoEntries.Count);
        var addedEntries = parsed.PdoEntries.Where(e => e.StationIndex == 2).ToList();
        Assert.Equal(13, addedEntries.Count);
        Assert.Equal(320, addedEntries.Sum(e => e.BitLength));
        Assert.Equal(
            Enumerable.Range(0, 13).Select(i => $"_IQ3_{i}").OrderBy(x => x).ToArray(),
            addedEntries.Select(e => e.GeneratedVariable!).OrderBy(x => x).ToArray());

        byte[] nameBytes = Encoding.UTF8.GetBytes("新增驱动器三号");
        Assert.Equal(1, CountSequence(result.Content, nameBytes));
        Assert.Equal(1, CountSequence(result.Content, Encoding.UTF8.GetBytes("驱二")));
    }

    [Fact]
    public void AppendSameModelSlave_PreservesSourceStationsAndMappedBits()
    {
        byte[] source = SlaveArchiveFixture.Build(2, boundAxes: 2, templateName: "电机乙");
        EtherCatSlaveAppendResult result = EtherCatSlaveAppender.AppendSameModelSlave(source, "电机丙");
        EtherCatArchiveParse before = new EtherCatArchiveReader(source).Parse();
        EtherCatArchiveParse after = new EtherCatArchiveReader(result.Content).Parse();

        Assert.Equal(2, before.Stations.Count);
        Assert.Equal(3, after.Stations.Count);
        for (int i = 0; i < before.Stations.Count; i++)
        {
            Assert.Equal(before.Stations[i].Station, after.Stations[i].Station);
            Assert.Equal(before.Stations[i].VendorId, after.Stations[i].VendorId);
        }
        Assert.Equal(2, after.Master.BoundAxisCountRaw);
        Assert.Equal(before.PdoEntries.Count, after.PdoEntries.Count(e => e.StationIndex != 2));
        Assert.Equal(13, after.PdoEntries.Count(e => e.StationIndex == 2));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("bad\nname")]
    public void AppendSameModelSlave_RejectsInvalidName(string name)
    {
        byte[] source = SlaveArchiveFixture.Build(2, boundAxes: 1, templateName: "驱二");
        EtherCatFormatException ex = Assert.Throws<EtherCatFormatException>(() =>
            EtherCatSlaveAppender.AppendSameModelSlave(source, name));
        Assert.Equal(EtherCatErrorCodes.InvalidArgument, ex.Code);
    }

    [Fact]
    public void AppendSameModelSlave_RejectsTooLongName()
    {
        byte[] source = SlaveArchiveFixture.Build(2, boundAxes: 1, templateName: "驱二");
        string name = new string('站', 43);
        EtherCatFormatException ex = Assert.Throws<EtherCatFormatException>(() =>
            EtherCatSlaveAppender.AppendSameModelSlave(source, name));
        Assert.Equal(EtherCatErrorCodes.InvalidArgument, ex.Code);
    }

    [Fact]
    public void AppendSameModelSlave_RejectsUnsupportedPdoLayout()
    {
        byte[] source = SlaveArchiveFixture.Build(2, boundAxes: 1, templateName: "驱二", mappedEntryCount: 12);
        EtherCatFormatException ex = Assert.Throws<EtherCatFormatException>(() =>
            EtherCatSlaveAppender.AppendSameModelSlave(source, "新站"));
        Assert.Equal(EtherCatErrorCodes.FormatUnsupported, ex.Code);
    }

    [Fact]
    public void AppendSameModelSlave_RejectsBadSourceCrc()
    {
        byte[] source = SlaveArchiveFixture.Build(2, boundAxes: 1, templateName: "驱二");
        source[^1] ^= 0xFF;
        EtherCatFormatException ex = Assert.Throws<EtherCatFormatException>(() =>
            EtherCatSlaveAppender.AppendSameModelSlave(source, "新站"));
        Assert.Equal(EtherCatErrorCodes.ArchiveCrc, ex.Code);
    }

    [Fact]
    public void MirrorWriter_SynchronizesAllThreeMirrors()
    {
        string dir = CreateTempDirectory();
        try
        {
            byte[] source = SlaveArchiveFixture.Build(2, boundAxes: 1, templateName: "驱二");
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.dat"), source);
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.tmp"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.datBAK"), [4, 5]);

            EtherCatMirrorSyncResult result = EtherCatMirrorWriter.AppendSameModelSlaveToProject(dir, "新站三号");

            Assert.Equal(3, result.StationCount);
            Assert.Equal(1, result.BoundAxisCountRaw);
            Assert.Equal(["EtherCat.dat", "EtherCat.tmp", "EtherCat.datBAK"], result.Files);
            byte[] expected = File.ReadAllBytes(Path.Combine(dir, "EtherCat.dat"));
            Assert.Equal(result.ArchiveBytes, expected.Length);
            Assert.Equal(result.ArchiveSha256, HexSha256(expected));
            Assert.Equal(expected, File.ReadAllBytes(Path.Combine(dir, "EtherCat.tmp")));
            Assert.Equal(expected, File.ReadAllBytes(Path.Combine(dir, "EtherCat.datBAK")));
            Assert.Equal(3, new EtherCatArchiveReader(expected).Parse().Master.StationCountRaw);
            Assert.Empty(Directory.GetFiles(dir, ".*.ethercat-*.tmp"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MirrorWriter_RestoresAllMirrors_WhenLaterReplaceFails()
    {
        string dir = CreateTempDirectory();
        try
        {
            byte[] source = SlaveArchiveFixture.Build(2, boundAxes: 1, templateName: "驱二");
            byte[] originalTmp = [1, 2, 3];
            byte[] originalBak = [4, 5, 6];
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.dat"), source);
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.tmp"), originalTmp);
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.datBAK"), originalBak);

            EtherCatMirrorWriteException ex = Assert.Throws<EtherCatMirrorWriteException>(() =>
                EtherCatMirrorWriter.AppendSameModelSlaveToProject(dir, "新站三号",
                    (fileName, index) =>
                    {
                        if (fileName == "EtherCat.datBAK") throw new IOException("injected failure");
                    }));

            Assert.True(ex.RolledBack);
            Assert.Equal("EtherCat.datBAK", ex.FailedFileName);
            Assert.Equal(source, File.ReadAllBytes(Path.Combine(dir, "EtherCat.dat")));
            Assert.Equal(originalTmp, File.ReadAllBytes(Path.Combine(dir, "EtherCat.tmp")));
            Assert.Equal(originalBak, File.ReadAllBytes(Path.Combine(dir, "EtherCat.datBAK")));
            Assert.Empty(Directory.GetFiles(dir, ".*.ethercat-*.tmp"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MirrorWriter_CreatesMissingCompanionMirrors_OnSuccess()
    {
        string dir = CreateTempDirectory();
        try
        {
            byte[] source = SlaveArchiveFixture.Build(2, boundAxes: 1, templateName: "驱二");
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.dat"), source);

            EtherCatMirrorSyncResult result = EtherCatMirrorWriter.AppendSameModelSlaveToProject(dir, "新站三号");

            byte[] expected = File.ReadAllBytes(Path.Combine(dir, "EtherCat.dat"));
            Assert.Equal(result.ArchiveBytes, expected.Length);
            Assert.Equal(result.ArchiveSha256, HexSha256(expected));
            Assert.True(File.Exists(Path.Combine(dir, "EtherCat.tmp")));
            Assert.True(File.Exists(Path.Combine(dir, "EtherCat.datBAK")));
            Assert.Equal(expected, File.ReadAllBytes(Path.Combine(dir, "EtherCat.tmp")));
            Assert.Equal(expected, File.ReadAllBytes(Path.Combine(dir, "EtherCat.datBAK")));
            Assert.Equal(3, new EtherCatArchiveReader(expected).Parse().Master.StationCountRaw);
            Assert.Empty(Directory.GetFiles(dir, ".*.ethercat-*.tmp"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MirrorWriter_DeletesNewlyCreatedCompanionMirrors_WhenRollbackRuns()
    {
        string dir = CreateTempDirectory();
        try
        {
            byte[] source = SlaveArchiveFixture.Build(2, boundAxes: 1, templateName: "驱二");
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.dat"), source);

            EtherCatMirrorWriteException ex = Assert.Throws<EtherCatMirrorWriteException>(() =>
                EtherCatMirrorWriter.AppendSameModelSlaveToProject(dir, "新站三号",
                    (fileName, index) =>
                    {
                        if (fileName == "EtherCat.datBAK") throw new IOException("injected failure");
                    }));

            Assert.True(ex.RolledBack);
            Assert.Equal("EtherCat.datBAK", ex.FailedFileName);
            Assert.Equal(source, File.ReadAllBytes(Path.Combine(dir, "EtherCat.dat")));
            Assert.False(File.Exists(Path.Combine(dir, "EtherCat.tmp")));
            Assert.False(File.Exists(Path.Combine(dir, "EtherCat.datBAK")));
            Assert.Empty(Directory.GetFiles(dir, ".*.ethercat-*.tmp"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MirrorWriter_RestoresAllMirrors_WhenReadbackDetectsMismatch()
    {
        string dir = CreateTempDirectory();
        try
        {
            byte[] source = SlaveArchiveFixture.Build(2, boundAxes: 1, templateName: "驱二");
            byte[] originalTmp = [1, 2, 3];
            byte[] originalBak = [4, 5, 6];
            string datPath = Path.Combine(dir, "EtherCat.dat");
            File.WriteAllBytes(datPath, source);
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.tmp"), originalTmp);
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.datBAK"), originalBak);

            EtherCatMirrorWriteException ex = Assert.Throws<EtherCatMirrorWriteException>(() =>
                EtherCatMirrorWriter.AppendSameModelSlaveToProject(dir, "新站三号",
                    (fileName, index) =>
                    {
                        if (fileName == "EtherCat.datBAK") File.WriteAllBytes(datPath, [9, 9, 9]);
                    }));

            Assert.True(ex.RolledBack);
            Assert.Equal("EtherCat.dat", ex.FailedFileName);
            Assert.IsType<IOException>(ex.InnerException);
            Assert.Contains("Readback verification failed for EtherCat.dat", ex.InnerException!.Message);
            Assert.Equal(source, File.ReadAllBytes(datPath));
            Assert.Equal(originalTmp, File.ReadAllBytes(Path.Combine(dir, "EtherCat.tmp")));
            Assert.Equal(originalBak, File.ReadAllBytes(Path.Combine(dir, "EtherCat.datBAK")));
            Assert.Empty(Directory.GetFiles(dir, ".*.ethercat-*.tmp"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MirrorWriter_ReportsIncompleteRollback_WhenRestoreWriteFails()
    {
        string dir = CreateTempDirectory();
        FileStream? lockStream = null;
        try
        {
            byte[] source = SlaveArchiveFixture.Build(2, boundAxes: 1, templateName: "驱二");
            byte[] originalTmp = [1, 2, 3];
            byte[] originalBak = [4, 5, 6];
            string datPath = Path.Combine(dir, "EtherCat.dat");
            File.WriteAllBytes(datPath, source);
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.tmp"), originalTmp);
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.datBAK"), originalBak);

            EtherCatMirrorWriteException ex = Assert.Throws<EtherCatMirrorWriteException>(() =>
                EtherCatMirrorWriter.AppendSameModelSlaveToProject(dir, "新站三号",
                    (fileName, index) =>
                    {
                        if (fileName == "EtherCat.datBAK")
                        {
                            lockStream = new FileStream(datPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                            throw new IOException("injected failure");
                        }
                    }));

            Assert.False(ex.RolledBack);
            Assert.Equal("EtherCat.datBAK", ex.FailedFileName);
            Assert.Contains("rollback was incomplete", ex.Message);
            Assert.IsType<IOException>(ex.InnerException);
            Assert.Equal(originalTmp, File.ReadAllBytes(Path.Combine(dir, "EtherCat.tmp")));
            Assert.Equal(originalBak, File.ReadAllBytes(Path.Combine(dir, "EtherCat.datBAK")));

            lockStream!.Dispose();
            lockStream = null;
            byte[] remainingDat = File.ReadAllBytes(datPath);
            Assert.NotEqual(source, remainingDat);
            Assert.Equal(3, new EtherCatArchiveReader(remainingDat).Parse().Master.StationCountRaw);
            Assert.Empty(Directory.GetFiles(dir, ".*.ethercat-*.tmp"));
        }
        finally
        {
            lockStream?.Dispose();
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "ethercat-writer-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string HexSha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static int CountSequence(byte[] haystack, byte[] needle)
    {
        int count = 0;
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) count++;
        }
        return count;
    }
}

/// <summary>Synthetic 0x5B archive fixture only; contains no real project or customer bytes.</summary>
internal static class SlaveArchiveFixture
{
    private static readonly int[] MappingOffsets =
    [
        0x10201, 0x10202, 0x10203, 0x10204,
        0x30201, 0x30202, 0x30203, 0x30204, 0x30205, 0x30206, 0x30207, 0x30208, 0x30209
    ];

    private static readonly int[] EntryBits = [16, 32, 16, 32, 16, 32, 16, 32, 16, 32, 16, 32, 32];

    public static byte[] Build(int stationCount, int boundAxes, string templateName, int mappedEntryCount = 13)
    {
        var body = new MemoryStream();
        WriteFrame(body, 0x00271001, U32(0x5B));
        int[] masterSizes = [1, 4, 4, 1, 1, 1, 4, 4, 1, 1, 4, 1, 1];
        for (int i = 0; i < 13; i++)
        {
            byte[] value = new byte[masterSizes[i]];
            if (i == 1) BinaryPrimitives.WriteInt32LittleEndian(value, 1000);
            if (i == 8) value[0] = (byte)stationCount;
            if (i == 10) BinaryPrimitives.WriteUInt32LittleEndian(value, 0x5B);
            WriteFrame(body, 0x10000001u + (uint)i, value);
        }

        for (int station = 1; station <= stationCount; station++)
        {
            WriteStationBlock(body, station, mappedEntryCount);
        }
        WriteFrame(body, 0x19000002, U16((ushort)boundAxes));

        for (int station = 1; station <= stationCount; station++)
        {
            WritePdoBlock(body, station, station == stationCount ? templateName : $"站{station}", mappedEntryCount);
        }
        WriteFrame(body, 0x70000000, U32(0));

        byte[] bodyBytes = body.ToArray();
        byte[] raw = new byte[bodyBytes.Length + 4];
        Buffer.BlockCopy(bodyBytes, 0, raw, 0, bodyBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(bodyBytes.Length, 4), HcppContainer.ComputeCrc32(raw.AsSpan(0, bodyBytes.Length)));
        return raw;
    }

    private static void WriteStationBlock(MemoryStream body, int station, int mappedEntryCount)
    {
        uint b = 0x10000000u + ((uint)station << 19);
        WriteFrame(body, b + 1, [0]);
        WriteFrame(body, b + 2, U16((ushort)(station - 1)));
        WriteFrame(body, b + 4, U16((ushort)station));
        WriteFrame(body, b + 15, U32(0x00000001));
        WriteFrame(body, b + 16, U32(0x00001234));
        WriteFrame(body, b + 17, U32(0x00005678));
        WriteFrame(body, b + 0x1F, U32((uint)station));
        int bit = 0;
        for (int m = 0; m < mappedEntryCount && m < MappingOffsets.Length; m++)
        {
            byte[] value = new byte[10];
            value[0] = 1;
            value[1] = (byte)station;
            BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(6, 4), (uint)bit);
            WriteFrame(body, b + (uint)MappingOffsets[m], value);
            bit += EntryBits[m];
        }
    }

    private static void WritePdoBlock(MemoryStream body, int station, string name, int mappedEntryCount)
    {
        int index = station - 1;
        WriteFrame(body, 0x20000000, U32(0));
        WriteFrame(body, 0x20000101, I32(-index));
        WriteFrame(body, 0x20000102, U32(1));
        WriteFrame(body, 0x20000103, I32(index));
        WriteFrame(body, 0x20000120, I32(station));
        WriteFrame(body, 0x20000121, I32(station));
        WriteFrame(body, 0x20000122, Encoding.UTF8.GetBytes(name));
        WriteFrame(body, 0x20000132, I32(index));

        for (int e = 0; e < mappedEntryCount && e < 13; e++)
        {
            uint firstTag = e < 4 ? 0x30000102u : 0x30000202u;
            WriteFrame(body, firstTag + 0, U32(1));
            WriteFrame(body, firstTag + 1, Encoding.UTF8.GetBytes($"信号{e}"));
            WriteFrame(body, firstTag + 2, U32((uint)(0x6000 + e)));
            WriteFrame(body, firstTag + 3, U32(0));
            WriteFrame(body, firstTag + 4, U32((uint)EntryBits[e]));
            WriteFrame(body, firstTag + 5, U32(0));
            WriteFrame(body, firstTag + 6, U32(0));
            WriteFrame(body, firstTag + 7, Encoding.ASCII.GetBytes($"_IQ{station}_{e}"));
            WriteFrame(body, firstTag + 8, Encoding.ASCII.GetBytes("UINT"));
            WriteFrame(body, firstTag + 9, U32(0));
        }
        WriteFrame(body, 0x9100010D, U32(0));
    }

    private static byte[] U16(ushort value)
    {
        byte[] b = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, value);
        return b;
    }

    private static byte[] U32(uint value)
    {
        byte[] b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, value);
        return b;
    }

    private static byte[] I32(int value) => U32(unchecked((uint)value));

    private static void WriteFrame(MemoryStream output, uint tag, byte[] value)
    {
        output.Write(U32(tag));
        output.Write(U32((uint)value.Length));
        output.Write(value);
    }
}
