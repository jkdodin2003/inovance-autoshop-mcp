using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace InovanceAutoshop.Worker.Modbus;

/// <summary>
/// Fail-closed reader for the native TcpModbusConfig.cfg binary layout.
/// Behavior follows the verified 0x5303 archive schema; unknown versions, markers,
/// encodings and truncations are rejected instead of guessed.
/// </summary>
public static class ModbusTcpConfigReader
{
    public const string FileName = "TcpModbusConfig.cfg";
    public const uint ArchiveVersion = 0x5303;

    private static readonly byte[] RowClass =
    [
        0xFF, 0xFF, 0x03, 0x00, 0x11, 0x00,
        0x43, 0x4D, 0x6F, 0x64, 0x62, 0x75, 0x73, 0x43, 0x6F, 0x6E, 0x66, 0x69,
        0x67, 0x49, 0x74, 0x65, 0x6D
    ]; // "CModbusConfigItem" (25 bytes total)

    private static readonly byte[] RowReference = [0x01, 0x80];

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    /// <summary>Native function selector -> wire Modbus function code.</summary>
    public static readonly IReadOnlyDictionary<int, int> FunctionCodes =
        new Dictionary<int, int>
        {
            [0] = 3, [1] = 16, [2] = 1, [3] = 15, [4] = 4, [5] = 2, [6] = 5, [7] = 6
        };

    /// <summary>Wire function codes operating on bit units (coils / discrete inputs).</summary>
    public static readonly IReadOnlySet<int> BitFunctions = new HashSet<int> { 1, 2, 5, 15 };

    /// <summary>Maximum mapping length accepted per wire function code.</summary>
    public static readonly IReadOnlyDictionary<int, int> LengthLimits =
        new Dictionary<int, int>
        {
            [1] = 2000, [2] = 2000, [3] = 125, [4] = 125, [5] = 1, [6] = 1, [15] = 1968, [16] = 123
        };

    public static IReadOnlyList<ModbusConnectionSnapshot> Parse(byte[] raw)
    {
        var reader = new Reader(raw);

        int version = reader.U32("archive_version");
        if (version != unchecked((int)ArchiveVersion))
        {
            throw new ModbusFormatException(
                ModbusErrorCodes.FormatUnsupported,
                $"Unsupported archive version 0x{version:X8}, expected 0x{ArchiveVersion:X8}.",
                0, "archive_version");
        }

        int connectionBound = System.Math.Max(0, (raw.Length - 8) / 20);
        int connectionCount = reader.U32("connection_count", connectionBound);

        var connections = new List<ModbusConnectionSnapshot>(connectionCount);
        bool firstRow = true;

        for (int conn = 1; conn <= connectionCount; conn++)
        {
            reader.Connection = conn;
            int mappingCount = reader.U16("mapping_count");
            if (mappingCount >= 0xfffe)
            {
                throw new ModbusFormatException(
                    ModbusErrorCodes.FormatUnsupported,
                    "Unobserved extended mapping array count.",
                    reader.Pos - 2, "mapping_count", conn);
            }

            var mappings = new List<ModbusMappingRecord>(mappingCount);
            for (int row = 1; row <= mappingCount; row++)
            {
                reader.Row = row;
                int markerStart = reader.Pos;
                byte[] marker = firstRow ? RowClass : RowReference;
                reader.Take(marker.Length, "mapping_class");
                if (!reader.LastRead.SequenceEqual(marker))
                {
                    throw new ModbusFormatException(
                        ModbusErrorCodes.FormatUnsupported,
                        "Unexpected MFC class or reference marker.",
                        markerStart, "mapping_class", conn, row);
                }
                firstRow = false;
                int contentStart = reader.Pos;

                string name = reader.Text("mapping_name");
                int station = reader.U32("station", 255, conn, row);
                int trigger = reader.U32("trigger_mode", 1, conn, row);
                int selector = reader.U32("function_selector", 7, conn, row);
                string condition = reader.Text("polling_condition");
                int remoteStart = reader.U32("remote_start", 65535, conn, row);
                int length = reader.U32("length", 2000, conn, row);
                if (length < 1 || remoteStart + length > 65536)
                {
                    throw new ModbusFormatException(
                        ModbusErrorCodes.RemoteSpanInvalid,
                        $"Invalid remote address span: start={remoteStart}, length={length}.",
                        reader.Pos - 4, "length", conn, row);
                }

                string localStart = reader.Text("local_start");
                int[] tail = new int[4];
                for (int i = 0; i < 4; i++)
                {
                    tail[i] = reader.U32($"mapping_tail_{i + 1}", null, conn, row);
                }

                byte[] rowRaw = raw[contentStart..reader.Pos];
                FunctionCodes.TryGetValue(selector, out int wireCode);

                mappings.Add(new ModbusMappingRecord(
                    Row: row,
                    Name: name,
                    Station: station,
                    TriggerMode: trigger,
                    FunctionCode: FunctionCodes.ContainsKey(selector) ? wireCode : null,
                    FunctionSelector: selector,
                    Condition: condition,
                    RemoteStart: remoteStart,
                    Length: length,
                    LocalStart: localStart,
                    LocalRange: null,
                    LocalSymbol: null,
                    Retries: tail[0],
                    NativeTail: tail,
                    RecordOffset: contentStart,
                    RecordSha256: Sha256Hex(rowRaw),
                    Warnings: new List<string>()));
            }

            reader.Row = null;
            int connStart = reader.Pos;
            int ipRaw = reader.U32("connection_ip", null, conn, null);
            int port = reader.U16("connection_port", conn, null);
            int timeoutMs = reader.U16("connection_timeout", conn, null);
            string enableControl = reader.Text("connection_enable_control");
            string connName = reader.Text("connection_name");
            int[] connTail = new int[2];
            for (int i = 0; i < 2; i++)
            {
                connTail[i] = reader.U32($"connection_tail_{i + 1}", null, conn, null);
            }

            byte[] connRaw = raw[connStart..reader.Pos];
            connections.Add(new ModbusConnectionSnapshot(
                Ordinal: conn,
                Name: connName,
                Ip: FormatIpv4(ipRaw),
                Port: port,
                TimeoutMs: timeoutMs,
                EnableControl: enableControl,
                EnableStatus: null,
                ConnectionSha256: Sha256Hex(connRaw),
                NativeTail: connTail,
                OriginalMappingCount: mappings.Count,
                Mappings: mappings));
        }

        reader.Connection = null;
        if (reader.Pos != raw.Length)
        {
            throw new ModbusFormatException(
                ModbusErrorCodes.TrailingBytes,
                $"{raw.Length - reader.Pos} unexpected trailing bytes after archive end.",
                reader.Pos, "archive_end");
        }

        return connections;
    }

    public static string Sha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string Sha256HexFile(string path)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    private static string FormatIpv4(int raw)
    {
        byte[] bytes = BitConverter.GetBytes(raw); // little-endian
        // IPv4Address(int) orders octets as high-to-low, so reverse the LE bytes.
        return $"{bytes[3]}.{bytes[2]}.{bytes[1]}.{bytes[0]}";
    }

    private sealed class Reader
    {
        public byte[] Raw { get; }
        public int Pos { get; private set; }
        public int? Connection { get; set; }
        public int? Row { get; set; }
        public byte[] LastRead { get; private set; } = [];

        public Reader(byte[] raw) => Raw = raw;

        public byte[] Take(int size, string field)
        {
            if (Pos + size > Raw.Length)
            {
                throw new ModbusFormatException(
                    ModbusErrorCodes.FormatTruncated,
                    $"Truncated field '{field}'.",
                    Pos, field, Connection, Row);
            }
            LastRead = Raw[Pos..(Pos + size)];
            Pos += size;
            return LastRead;
        }

        public int U32(string field, int? limit = null, int? connection = null, int? row = null)
        {
            int value = BitConverter.ToInt32(Take(4, field), 0);
            if (limit.HasValue && (value < 0 || value > limit.Value))
            {
                throw new ModbusFormatException(
                    ModbusErrorCodes.ValueOutOfRange,
                    $"Value {value} exceeds {limit.Value} for '{field}'.",
                    Pos - 4, field, connection ?? Connection, row ?? Row);
            }
            return value;
        }

        public int U16(string field, int? connection = null, int? row = null)
        {
            ushort value = BitConverter.ToUInt16(Take(2, field), 0);
            return value;
        }

        public string Text(string field)
        {
            int start = Pos;
            int size = Raw.Length > Pos ? Raw[Pos] : -1;
            if (size == 255)
            {
                throw new ModbusFormatException(
                    ModbusErrorCodes.FormatUnsupported,
                    "Unobserved extended CString length (255).",
                    start, field, Connection, Row);
            }
            byte[] raw = Take(1, field);
            size = raw[0];
            byte[] textBytes = Take(size, field);
            string value;
            try
            {
                value = StrictUtf8.GetString(textBytes);
            }
            catch (DecoderFallbackException)
            {
                throw new ModbusFormatException(
                    ModbusErrorCodes.TextEncoding,
                    $"String field '{field}' is not valid UTF-8.",
                    start, field, Connection, Row);
            }

            foreach (char ch in value)
            {
                if (ch < 32)
                {
                    throw new ModbusFormatException(
                        ModbusErrorCodes.TextControlChar,
                        $"Control character in CString field '{field}'.",
                        start, field, Connection, Row);
                }
            }
            return value;
        }
    }
}
