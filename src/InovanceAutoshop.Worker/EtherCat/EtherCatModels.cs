using System.Collections.Generic;

namespace InovanceAutoshop.Worker.EtherCat;

/// <summary>Error codes for the read-only EtherCAT diagnostic tool. Independent from the Modbus codes.</summary>
public static class EtherCatErrorCodes
{
    public const string InvalidArgument = "E_ETHERCAT_INVALID_ARGUMENT";
    public const string FormatUnsupported = "E_ETHERCAT_FORMAT_UNSUPPORTED";
    public const string StationLayout = "E_ETHERCAT_STATION_LAYOUT";
    public const string ArchiveCrc = "E_ETHERCAT_ARCHIVE_CRC";
    public const string AxisLayout = "E_ETHERCAT_AXIS_LAYOUT";
    public const string AxisBindingUnverified = "E_ETHERCAT_AXIS_BINDING_UNVERIFIED";
    public const string GeneratedTableUnsupported = "E_ETHERCAT_GENERATED_TABLE_UNSUPPORTED";
    public const string EsiUnrecognized = "E_ESI_UNRECOGNIZED";
    public const string EsiMissing = "E_ESI_MISSING";
    public const string EsiRevisionMismatch = "E_ESI_REVISION_MISMATCH";
    public const string EsiAmbiguous = "E_ESI_AMBIGUOUS";
    public const string EsiCatalogIncomplete = "E_ESI_CATALOG_INCOMPLETE";
    public const string PdoEntryUnverified = "E_PDO_ENTRY_UNVERIFIED";
    public const string PdoLayoutUnobserved = "E_PDO_LAYOUT_UNOBSERVED";
    public const string HcpRegistration = "E_HCP_REGISTRATION";
    public const string HcpUnavailable = "E_HCP_UNAVAILABLE";
}

/// <summary>
/// Fail-closed EtherCat.dat layout exception carrying the byte offset, field tag and reason so the
/// caller can report the exact location. Raised only for rejected frames; missing optional files are
/// reported as findings, not exceptions.
/// </summary>
public sealed class EtherCatFormatException : Exception
{
    public string Code { get; }
    public int? Offset { get; }
    public string? Field { get; }

    public EtherCatFormatException(string code, string message, int? offset = null, string? field = null)
        : base(message)
    {
        Code = code;
        Offset = offset;
        Field = field;
    }
}

/// <summary>Master/archive level snapshot parsed from EtherCat.dat.</summary>
public sealed record EtherCatMasterInfo(
    int? SchemaVersion,
    int? CycleUs,
    int StationCountRaw,
    int BoundAxisCountRaw,
    bool HeaderValid,
    bool? CrcValid,
    int ArchiveSizeBytes,
    int? RecordOffset,
    string ArchiveVersionNote);

/// <summary>One ordered EtherCAT station identity record.</summary>
public sealed record EtherCatStationInfo(
    int Station,
    int StationIndexRaw,
    long? VendorId,
    long? ProductCode,
    long? Revision,
    int RecordOffset,
    bool OrderValid,
    bool CountMatch);

/// <summary>Axis snapshot reused from the existing managed reader; binding status is decided conservatively.</summary>
public sealed record EtherCatAxisSnapshot(
    int AxisId,
    string Name,
    string AxisType,
    int PulseChannel,
    int SlaveStationId,
    string SlaveModelName,
    string BindingStatus,
    int? RecordOffset,
    string? BindingNote);

/// <summary>PDO optional-stage layout failure captured without discarding the already parsed station identities.</summary>
public sealed record EtherCatPdoLayoutIssue(
    string Code,
    string Message,
    int? Offset,
    string? Field);

/// <summary>One strictly validated mapped PDO entry. Station attribution is null when it cannot be proven.</summary>
public sealed record EtherCatPdoEntry(
    string Direction,
    int Index,
    int SubIndex,
    int BitLength,
    string WireType,
    string Label,
    string? GeneratedVariable,
    int FlagRaw,
    int RecordOffset,
    int? StationIndex);

/// <summary>One parsed ESI device record from an explicit catalog directory.</summary>
public sealed record EsiDeviceInfo(
    int DeviceIndex,
    long VendorId,
    long ProductCode,
    long Revision,
    string Type,
    string? Name,
    string SourceFile,
    string Sha256);

/// <summary>ESI match result for one station.</summary>
public sealed record EsiMatchInfo(
    int Station,
    string EsiStatus,
    IReadOnlyList<EsiDeviceInfo> Matches,
    IReadOnlyList<EsiDeviceInfo> OtherRevisions);

/// <summary>HCP registration state for one EtherCAT-related file.</summary>
public sealed record HcpRegistrationInfo(
    int FileType,
    string FileName,
    string RegistrationState,
    int RecordCount,
    string? Note);

/// <summary>Read file provenance: path, size and SHA256. Snapshot temp paths are reported as such.</summary>
public sealed record DiagnosticFileInfo(
    string FileName,
    string Path,
    long SizeBytes,
    string Sha256,
    bool FromSnapshot);

/// <summary>One diagnostic finding; findings never abort the read unless the archive itself is unparseable.</summary>
public sealed record EtherCatFinding(
    string Code,
    string Severity,
    string Message,
    string? File,
    int? Offset,
    string? Evidence);

/// <summary>Result of the generated (ecgvt) variable table inspection. Binary layout is not reverse-verified.</summary>
public sealed record GeneratedTableInfo(
    string FileName,
    bool Exists,
    long SizeBytes,
    string Sha256,
    string Status,
    IReadOnlyList<string> Hints);
