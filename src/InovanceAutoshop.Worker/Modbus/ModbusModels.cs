using System.Collections.Generic;

namespace InovanceAutoshop.Worker.Modbus;

/// <summary>
/// Resolved local memory range expressed in bit offsets. Unresolved operands (symbols,
/// struct members, array elements, unknown areas) are represented as <c>null</c> and must
/// never be fabricated with a guessed address or width.
/// </summary>
public sealed record ModbusBitRange(string Area, long Start, long End, string Unit);

/// <summary>One parsed Modbus mapping row from TcpModbusConfig.cfg.</summary>
public sealed record ModbusMappingRecord(
    int Row,
    string Name,
    int Station,
    int TriggerMode,
    int? FunctionCode,
    int FunctionSelector,
    string Condition,
    int RemoteStart,
    int Length,
    string LocalStart,
    ModbusBitRange? LocalRange,
    string? LocalSymbol,
    int Retries,
    IReadOnlyList<int> NativeTail,
    int RecordOffset,
    string RecordSha256,
    List<string> Warnings);

/// <summary>One parsed Modbus connection group from TcpModbusConfig.cfg.</summary>
public sealed record ModbusConnectionSnapshot(
    int Ordinal,
    string Name,
    string Ip,
    int Port,
    int TimeoutMs,
    string EnableControl,
    string? EnableStatus,
    string ConnectionSha256,
    IReadOnlyList<int> NativeTail,
    int OriginalMappingCount,
    IReadOnlyList<ModbusMappingRecord> Mappings);

/// <summary>
/// Review finding. Findings never abort the read; only an unparseable file format raises.
/// </summary>
public sealed record ModbusFinding(
    string Code,
    string Severity,
    int? Connection,
    int? Row,
    string? Operand,
    string Detail,
    IReadOnlyDictionary<string, object> Members);

/// <summary>Baseline hashes and provenance for a read/review result.</summary>
public sealed record ModbusBaseline(
    string Project,
    string ConfigPath,
    string HcpSha256,
    string ConfigSha256,
    IReadOnlyDictionary<string, string> SymbolTableHashes);

/// <summary>Error codes for the Modbus read-only tools.</summary>
public static class ModbusErrorCodes
{
    public const string ConfigMissing = "E_MODBUS_CONFIG_MISSING";
    public const string FormatUnsupported = "E_MODBUS_FORMAT_UNSUPPORTED";
    public const string FormatTruncated = "E_MODBUS_FORMAT_TRUNCATED";
    public const string TextEncoding = "E_MODBUS_TEXT_ENCODING";
    public const string TextControlChar = "E_MODBUS_TEXT_CONTROL_CHAR";
    public const string ValueOutOfRange = "E_MODBUS_VALUE_OUT_OF_RANGE";
    public const string RemoteSpanInvalid = "E_MODBUS_REMOTE_SPAN_INVALID";
    public const string TrailingBytes = "E_MODBUS_TRAILING_BYTES";
    public const string InvalidArgument = "E_MODBUS_INVALID_ARGUMENT";
    public const string OutputInsideSource = "E_MODBUS_OUTPUT_INSIDE_SOURCE";
    public const string OutputExists = "E_MODBUS_OUTPUT_EXISTS";
    public const string UnsupportedPath = "E_MODBUS_UNSUPPORTED_PATH";
}

/// <summary>
/// Fail-closed format exception carrying the byte offset, field name and connection/row
/// context so the caller can report the location precisely.
/// </summary>
public sealed class ModbusFormatException : Exception
{
    public string Code { get; }
    public int? Offset { get; }
    public string? Field { get; }
    public int? Connection { get; }
    public int? Row { get; }

    public ModbusFormatException(
        string code,
        string message,
        int? offset = null,
        string? field = null,
        int? connection = null,
        int? row = null)
        : base(message)
    {
        Code = code;
        Offset = offset;
        Field = field;
        Connection = connection;
        Row = row;
    }
}
