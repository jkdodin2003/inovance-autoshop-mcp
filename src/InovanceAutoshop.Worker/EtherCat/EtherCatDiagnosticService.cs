using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using InovanceAutoshop.Worker;

namespace InovanceAutoshop.Worker.EtherCat;

/// <summary>
/// Read-only EtherCAT/ESI/PDO diagnostic assembly. Resolves the project through the existing read-only
/// workspace, locates registered EtherCat.dat / SYS_ETHERCAT.ecgvt files, reuses the existing managed
/// axis/slave readers, and assembles a JSON diagnostic report. This service never writes project files,
/// does not scan the bus, and does not import or copy ESI catalogs.
/// </summary>
public static class EtherCatDiagnosticService
{
    private const string EtherCatDat = "EtherCat.dat";
    private const string GeneratedEcGvt = "SYS_ETHERCAT.ecgvt";
    private const int EtherCatDatFileType = 36;
    private const int GeneratedTableFileType = 52;

    public static object Diagnose(string projectPath, List<string> esiDirs)
    {
        var findings = new List<EtherCatFinding>();
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            throw new ToolErrorException(EtherCatErrorCodes.InvalidArgument, "projectPath is required.");
        }

        ProjectWorkspaceContext ws = HcppContainer.ResolveReadOnly(projectPath);

        var registrations = new List<HcpRegistrationInfo>();
        var files = new List<DiagnosticFileInfo>();
        string hcpSha256 = "";
        bool hcpAvailable = true;
        List<HcpFileRecord> records;

        try
        {
            XDocument hcpDoc = HcpProjectXml.LoadHcp(ws.HcpPath);
            records = HcpProjectXml.GetFileRecords(hcpDoc);
            hcpSha256 = Sha256HexFile(ws.HcpPath);
        }
        catch (Exception ex)
        {
            hcpAvailable = false;
            records = new List<HcpFileRecord>();
            findings.Add(new EtherCatFinding(
                EtherCatErrorCodes.HcpUnavailable, "warning",
                $"HCP project XML could not be read: {ex.Message}. File lookup falls back to the project directory.",
                Path.GetFileName(ws.HcpPath), null, ws.HcpPath));
        }

        // EtherCat.dat registration and on-disk read.
        var datRegistration = LocateRegistration(records, hcpAvailable, EtherCatDat, EtherCatDatFileType, findings);
        registrations.Add(datRegistration);
        string datPath = Path.Combine(ws.ProjectDir, EtherCatDat);

        EtherCatArchiveParse? archive = null;
        byte[]? datBytes = null;
        if (File.Exists(datPath))
        {
            datBytes = File.ReadAllBytes(datPath);
            files.Add(new DiagnosticFileInfo(EtherCatDat, datPath, datBytes.Length, Sha256Hex(datBytes), ws.SnapshotPath != null));
            try
            {
                archive = new EtherCatArchiveReader(datBytes).Parse();
                if (archive.Master.CrcValid == false)
                {
                    findings.Add(new EtherCatFinding(
                        EtherCatErrorCodes.ArchiveCrc, "error",
                        "The stored archive CRC32 does not match the CRC32 computed over the preceding bytes; the archive may be truncated or altered.",
                        EtherCatDat, null, "archive_crc32"));
                }
            }
            catch (EtherCatFormatException ex)
            {
                findings.Add(new EtherCatFinding(
                    ex.Code, ex.Code == EtherCatErrorCodes.ArchiveCrc ? "error" : "warning",
                    ex.Message, EtherCatDat, ex.Offset, ex.Field));
            }
        }
        else
        {
            findings.Add(new EtherCatFinding(
                EtherCatErrorCodes.HcpRegistration, "warning",
                $"{EtherCatDat} was not found on disk; station, axis and PDO sections are empty.",
                EtherCatDat, null, datPath));
        }

        // Generated ecgvt table: existence/hash only; binary layout is not reverse-verified.
        var ecgvtRegistration = LocateRegistration(records, hcpAvailable, GeneratedEcGvt, GeneratedTableFileType, findings);
        registrations.Add(ecgvtRegistration);
        string ecgvtPath = Path.Combine(ws.ProjectDir, GeneratedEcGvt);
        GeneratedTableInfo generatedTable;
        if (File.Exists(ecgvtPath))
        {
            byte[] ecgvt = File.ReadAllBytes(ecgvtPath);
            files.Add(new DiagnosticFileInfo(GeneratedEcGvt, ecgvtPath, ecgvt.Length, Sha256Hex(ecgvt), ws.SnapshotPath != null));
            generatedTable = new GeneratedTableInfo(
                GeneratedEcGvt, true, ecgvt.Length, Sha256Hex(ecgvt),
                "unsupported_binary_layout", ExtractPrintableHints(ecgvt));
            findings.Add(new EtherCatFinding(
                EtherCatErrorCodes.GeneratedTableUnsupported, "info",
                "Generated SYS_ETHERCAT.ecgvt variable names, types and addresses are not parsed; its binary layout is not reverse-verified. Strings below are diagnostic hints only.",
                GeneratedEcGvt, null, "unsupported_binary_layout"));
        }
        else
        {
            generatedTable = new GeneratedTableInfo(GeneratedEcGvt, false, 0, "", "not_found", Array.Empty<string>());
        }

        // Axis snapshots reused from the existing managed reader; binding status is decided conservatively.
        var axisSpecs = HardwareAndMotionConfig.ReadAxesFromProject(ws.ProjectDir);
        var slaveNames = HardwareAndMotionConfig.ReadEtherCatSlaveNames(ws.ProjectDir);
        var axes = new List<EtherCatAxisSnapshot>();
        foreach (MotionAxisSpec spec in axisSpecs)
        {
            var (bindingStatus, bindingNote) = ResolveBinding(spec, archive, findings);
            axes.Add(new EtherCatAxisSnapshot(
                spec.AxisId,
                spec.Name,
                spec.AxisType,
                spec.PulseChannel,
                spec.SlaveStationId,
                spec.SlaveModelName,
                bindingStatus,
                null,
                bindingNote));
        }

        if (archive is not null)
        {
            int boundAxisCountInTable = axisSpecs.Count(a => a.AxisType == "EtherCAT" && a.SlaveStationId >= 0);
            if (archive.Master.BoundAxisCountRaw != boundAxisCountInTable)
            {
                findings.Add(new EtherCatFinding(
                    EtherCatErrorCodes.AxisLayout, "warning",
                    "The runtime slave-bound axis count in the EtherCat.dat trailer differs from the EtherCAT axes bound to station ids in the axis table.",
                    EtherCatDat, null,
                    $"trailer_bound_axis_count={archive.Master.BoundAxisCountRaw} axis_table_bound_axis_count={boundAxisCountInTable}"));
            }
        }

        IReadOnlyList<EtherCatStationInfo> stations = archive?.Stations ?? Array.Empty<EtherCatStationInfo>();
        IReadOnlyList<EtherCatPdoEntry> pdoEntries = archive?.PdoEntries ?? Array.Empty<EtherCatPdoEntry>();

        // A PDO-side layout failure is reported as an isolated finding; station identities are preserved.
        if (archive?.PdoIssue is { } pdoIssue)
        {
            findings.Add(new EtherCatFinding(
                EtherCatErrorCodes.PdoLayoutUnobserved, "warning",
                $"PDO optional stage layout is not verified: {pdoIssue.Message}",
                EtherCatDat, pdoIssue.Offset, pdoIssue.Field));
        }

        // PDO station attribution is only reported when the station block map proved it.
        foreach (EtherCatPdoEntry entry in pdoEntries)
        {
            if (entry.StationIndex is null)
            {
                findings.Add(new EtherCatFinding(
                    EtherCatErrorCodes.PdoEntryUnverified, "info",
                    "PDO entry could not be attributed to a proven station block; stationIndex is null.",
                    EtherCatDat, entry.RecordOffset, $"index=0x{entry.Index:X4}:{entry.SubIndex:X2}"));
            }
        }

        // ESI catalog: only caller-provided directories are scanned.
        IReadOnlyList<EsiMatchInfo> esiMatches;
        IReadOnlyList<EsiDeviceInfo> catalog = Array.Empty<EsiDeviceInfo>();
        bool catalogChecked = esiDirs is { Count: > 0 };
        if (catalogChecked)
        {
            catalog = EsiCatalog.Load(esiDirs, findings, out IReadOnlyList<string> unrecognized);
            esiMatches = EsiCatalog.Match(stations, catalog, unrecognized.Count > 0);
        }
        else
        {
            esiMatches = stations
                .Select(s => new EsiMatchInfo(s.Station, "not_checked", Array.Empty<EsiDeviceInfo>(), Array.Empty<EsiDeviceInfo>()))
                .ToList();
        }

        var unverified = new List<string>
        {
            "PDO active group, sync manager and wire-width assignment are not verified; listed entries are recorded but not proven active.",
            "Generated ecgvt variable names, types and addresses are not parsed; binary layout remains unverified.",
            "Axis-to-slave station binding is unresolved: the raw SlaveStationId (axis tag 0x80000101) is kept, but the native index base and physical slave correspondence are not verified on a real sample; no online scan or online state check was performed.",
            "ESI match describes on-disk catalog identity only; it does not prove the online device, PDO runnability or bus state.",
            "Cycle period and station identity rely on the verified 0x47/0x5B layout; older observed schemas are not parsed.",
        };

        return new
        {
            ok = true,
            status = "ethercat_diagnostic",
            read_only = true,
            baseline = new
            {
                project = ws.ProjectName,
                hcpPath = ws.HcpPath,
                hcpSha256,
                fromSnapshot = ws.SnapshotPath != null,
                snapshotWarning = ws.SnapshotWarning
            },
            files,
            hcpRegistrations = registrations,
            master = archive?.Master,
            stations,
            axes,
            slaveNames,
            pdo = new
            {
                parseStatus = archive is null ? "archive_unavailable" : archive.PdoParseStatus,
                entries = pdoEntries
            },
            generatedTable,
            esiMatches,
            esiCatalog = new
            {
                catalogChecked,
                deviceCount = catalog.Count,
                devices = catalog
            },
            findings,
            unverified
        };
    }

    private static (string BindingStatus, string? BindingNote) ResolveBinding(
        MotionAxisSpec spec, EtherCatArchiveParse? archive, List<EtherCatFinding> findings)
    {
        if (spec.AxisType != "EtherCAT" || spec.SlaveStationId < 0) return ("unbound", null);

        bool inTable = archive is { Stations: var stations } && stations.Any(s => s.Station == spec.SlaveStationId);
        string bindingNote = archive is null
            ? $"axis_tag=0x80000101 rawStationId={spec.SlaveStationId}; EtherCat.dat archive unavailable; native index base and physical slave binding are unverified."
            : $"axis_tag=0x80000101 rawStationId={spec.SlaveStationId}; 1-based station index "
              + (inTable ? "matches the parsed station table" : "is absent from the parsed station table")
              + "; native index base and physical slave binding are not verified on a real sample.";

        findings.Add(new EtherCatFinding(
            EtherCatErrorCodes.AxisBindingUnverified, "info",
            "Axis-to-slave station binding is not verified; the raw station id is kept without conversion or name inference.",
            EtherCatDat, null, $"axis={spec.Name} rawStationId={spec.SlaveStationId}"));
        return ("unresolved", bindingNote);
    }

    private static HcpRegistrationInfo LocateRegistration(
        List<HcpFileRecord> records,
        bool hcpAvailable,
        string fileName,
        int expectedFileType,
        List<EtherCatFinding> findings)
    {
        if (!hcpAvailable)
        {
            return new HcpRegistrationInfo(expectedFileType, fileName, "unavailable", 0,
                "HCP XML could not be read; directory fallback used.");
        }

        var matches = records
            .Where(r => string.Equals(r.FileName, fileName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            findings.Add(new EtherCatFinding(
                EtherCatErrorCodes.HcpRegistration, "warning",
                $"{fileName} is not registered in the HCP file list; directory fallback used.",
                fileName, null, null));
            return new HcpRegistrationInfo(expectedFileType, fileName, "missing_record", 0, null);
        }

        if (matches.Count > 1)
        {
            findings.Add(new EtherCatFinding(
                EtherCatErrorCodes.HcpRegistration, "warning",
                $"{fileName} is registered {matches.Count} times; only the first record was consulted.",
                fileName, null, null));
        }

        HcpFileRecord record = matches[0];
        if (record.FileType != expectedFileType)
        {
            findings.Add(new EtherCatFinding(
                EtherCatErrorCodes.HcpRegistration, "warning",
                $"{fileName} is registered as FileType {record.FileType}; expected {expectedFileType}.",
                fileName, null, null));
            return new HcpRegistrationInfo(record.FileType, fileName, "type_mismatch", matches.Count, null);
        }

        return new HcpRegistrationInfo(record.FileType, fileName, "registered", matches.Count, null);
    }

    private static List<string> ExtractPrintableHints(byte[] raw)
    {
        var hints = new List<string>();
        var run = new StringBuilder();
        foreach (byte b in raw)
        {
            if (b >= 0x20 && b < 0x7F)
            {
                run.Append((char)b);
            }
            else
            {
                if (run.Length >= 4) hints.Add(run.ToString());
                run.Clear();
            }
        }
        if (run.Length >= 4) hints.Add(run.ToString());
        return hints.Take(32).ToList();
    }

    private static string Sha256HexFile(string path) => Sha256Hex(File.ReadAllBytes(path));

    private static string Sha256Hex(byte[] raw)
    {
        using var sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(raw).Select(b => b.ToString("x2")));
    }
}

