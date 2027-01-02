using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace InovanceAutoshop.Worker;

// ============================================================================
// P0-A read-only verification toolkit: shared result codes, path guards,
// directory snapshots, semantic diff, static review rules and report builders.
// Everything in this file is pure managed code (no native interop) so it can
// be unit-tested without AutoShop installed and reused by diff/verify/review.
// ============================================================================

public static class ProjectToolCodes
{
    public const string ToolVersion = "1.3.0";
    public const string Ok = "OK";
    public const string InvalidProject = "INVALID_PROJECT";
    public const string BaselineNotFound = "BASELINE_NOT_FOUND";
    public const string OutputExists = "OUTPUT_EXISTS";
    public const string OutputInsideSource = "OUTPUT_INSIDE_SOURCE";
    public const string UnsupportedPath = "UNSUPPORTED_PATH";
    public const string InvalidArgument = "INVALID_ARGUMENT";
    public const string VerificationFailed = "VERIFICATION_FAILED";
    public const string VerificationIncomplete = "VERIFICATION_INCOMPLETE";
    public const string SourceModified = "SOURCE_MODIFIED";
    public const string InternalError = "INTERNAL_ERROR";
}

public sealed record PathCheckResult(
    bool Ok,
    string Code,
    string? Error,
    string FullPath,
    string Kind,       // "directory" | "hcp" | "hcpp" | ""
    string ProjectDir,
    string HcpPath);

// Resolves reparse points (junctions / symlinks) component by component so output/backup policy
// checks compare real filesystem locations, not only lexical paths. Lexically-outside paths that
// resolve inside the source project must not bypass the output rules (task book §3.4/§4.17).
public static class PathEscapeRules
{
    public static string? TryRealPath(string? path) => TryRealPathCore(path, 0);

    private static string? TryRealPathCore(string? path, int depth)
    {
        if (depth > 16 || string.IsNullOrWhiteSpace(path)) return null;
        string full;
        try { full = Path.GetFullPath(path!.Trim()); }
        catch { return null; }
        try
        {
            string root = Path.GetPathRoot(full) ?? "";
            if (root.Length == 0) return full;
            string remainder = full[root.Length..];
            string[] parts = remainder.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            string cur = root;
            foreach (string part in parts)
            {
                string next = Path.Combine(cur, part);
                bool exists = Directory.Exists(next) || File.Exists(next);
                if (exists)
                {
                    FileAttributes attrs;
                    try { attrs = File.GetAttributes(next); }
                    catch { return null; }
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        FileSystemInfo? target = Directory.Exists(next)
                            ? new DirectoryInfo(next).ResolveLinkTarget(returnFinalTarget: true)
                            : new FileInfo(next).ResolveLinkTarget(returnFinalTarget: true);
                        if (target == null) return null;
                        string? resolved = TryRealPathCore(target.FullName, depth + 1);
                        if (resolved == null) return null;
                        cur = resolved;
                        continue;
                    }
                }
                cur = next;
            }
            return cur;
        }
        catch { return null; }
    }

    // True when both paths resolve and the real candidate lies inside the real directory.
    public static bool ResolvesInside(string candidatePath, string directoryPath)
    {
        string? c = TryRealPath(candidatePath);
        string? d = TryRealPath(directoryPath);
        if (c == null || d == null) return false;
        return ProjectPaths.IsInside(c, d);
    }

    public static bool TraversesReparsePoint(string projectDir, string fullPath)
    {
        try
        {
            string root = ProjectPaths.Normalize(projectDir);
            string full = Path.GetFullPath(fullPath);
            if (!ProjectPaths.IsInside(full, root)) return false;
            string? rel = Path.GetRelativePath(root, full);
            if (string.IsNullOrEmpty(rel) || rel == ".") return false;
            string cur = root;
            foreach (string part in rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == "..") return true;
                cur = Path.Combine(cur, part);
                if (!Directory.Exists(cur) && !File.Exists(cur)) break;
                if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0) return true;
            }
            return false;
        }
        catch { return true; }
    }
}

public static class ProjectPaths
{
    public static string Normalize(string path)
    {
        string full = Path.GetFullPath((path ?? "").Trim());
        string root = Path.GetPathRoot(full) ?? "";
        if (full.Length > root.Length)
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full;
    }

    public static bool IsUncOrDevicePath(string raw)
    {
        string s = (raw ?? "").Trim();
        if (s.StartsWith(@"\\?\") || s.StartsWith(@"\\.\")) return true;
        if (s.StartsWith(@"\\") || s.StartsWith("//")) return true;
        return false;
    }

    public static bool HasInvalidPathChars(string raw)
    {
        if (raw.IndexOf('\0') >= 0) return true;
        char[] invalid = Path.GetInvalidPathChars();
        foreach (char c in raw)
        {
            if (Array.IndexOf(invalid, c) >= 0) return true;
        }
        // Characters Windows rejects in any path segment.
        foreach (char c in raw)
        {
            if (c is '<' or '>' or '"' or '|' or '?' or '*') return true;
        }
        return false;
    }

    public static bool IsInside(string candidate, string directory)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(directory)) return false;
        string c = Normalize(candidate);
        string d = Normalize(directory);
        if (c.Equals(d, StringComparison.OrdinalIgnoreCase)) return true;
        string prefix = d.EndsWith(Path.DirectorySeparatorChar) ? d : d + Path.DirectorySeparatorChar;
        return c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static PathCheckResult ValidateProjectPath(string? rawPath, bool isBaseline = false)
    {
        string missingCode = isBaseline ? ProjectToolCodes.BaselineNotFound : ProjectToolCodes.InvalidProject;
        string label = isBaseline ? "baselinePath" : "projectPath";
        if (string.IsNullOrWhiteSpace(rawPath))
            return new PathCheckResult(false, missingCode, $"{missingCode}: '{label}' is required.", "", "", "", "");

        string trimmed = rawPath!.Trim();
        if (IsUncOrDevicePath(trimmed))
            return new PathCheckResult(false, ProjectToolCodes.UnsupportedPath,
                $"UNSUPPORTED_PATH: UNC/device paths are not supported for '{label}': {trimmed}", trimmed, "", "", "");
        if (HasInvalidPathChars(trimmed))
            return new PathCheckResult(false, missingCode,
                $"{missingCode}: '{label}' contains invalid path characters: {trimmed}", trimmed, "", "", "");

        string full;
        try { full = Normalize(trimmed); }
        catch (Exception ex)
        {
            return new PathCheckResult(false, missingCode, $"{missingCode}: '{label}' is not a valid path ({ex.Message}): {trimmed}", trimmed, "", "", "");
        }

        try
        {
            if (File.Exists(full))
            {
                string ext = Path.GetExtension(full);
                if (ext.Equals(".hcpp", StringComparison.OrdinalIgnoreCase))
                {
                    string dir = Path.GetDirectoryName(full) ?? "";
                    return new PathCheckResult(true, ProjectToolCodes.Ok, null, full, "hcpp", dir, "");
                }
                if (ext.Equals(".hcp", StringComparison.OrdinalIgnoreCase))
                {
                    string dir = Path.GetDirectoryName(full) ?? "";
                    return new PathCheckResult(true, ProjectToolCodes.Ok, null, full, "hcp", dir, full);
                }
                return new PathCheckResult(false, missingCode,
                    $"{missingCode}: '{label}' is a file but not an AutoShop project (.hcp/.hcpp): {full}", full, "", "", "");
            }

            if (Directory.Exists(full))
            {
                var hcps = Directory.GetFiles(full, "*.hcp", SearchOption.TopDirectoryOnly)
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
                if (hcps.Count == 0)
                    return new PathCheckResult(false, missingCode,
                        $"{missingCode}: directory contains no .hcp project file: {full}", full, "", "", "");
                return new PathCheckResult(true, ProjectToolCodes.Ok, null, full, "directory", full, hcps[0]);
            }
        }
        catch (Exception ex)
        {
            return new PathCheckResult(false, missingCode, $"{missingCode}: cannot inspect '{label}' ({ex.Message}): {full}", full, "", "", "");
        }

        return new PathCheckResult(false, missingCode, $"{missingCode}: '{label}' does not exist: {full}", full, "", "", "");
    }

    // Validates an output/report path. Returns (ok, code, error, fullPath).
    public static (bool Ok, string Code, string? Error, string FullPath) CheckOutputPath(
        string? rawOutput, string? sourceDir, string? baselineDir, bool overwrite)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
            return (true, ProjectToolCodes.Ok, null, "");
        string trimmed = rawOutput!.Trim();
        if (IsUncOrDevicePath(trimmed))
            return (false, ProjectToolCodes.UnsupportedPath, $"UNSUPPORTED_PATH: UNC/device output paths are not supported: {trimmed}", trimmed);
        if (HasInvalidPathChars(trimmed))
            return (false, ProjectToolCodes.InvalidArgument, $"INVALID_ARGUMENT: outputPath contains invalid path characters: {trimmed}", trimmed);

        string full;
        try { full = Normalize(trimmed); }
        catch (Exception ex)
        {
            return (false, ProjectToolCodes.InvalidArgument, $"INVALID_ARGUMENT: outputPath is not a valid path ({ex.Message}): {trimmed}", trimmed);
        }

        // Reject NTFS alternate data streams (a second colon after the drive letter): a stream
        // target is not a standalone file, exists() checks do not see it, and distinct stream
        // names would defeat duplicate-target and overwrite detection.
        if (full.IndexOf(':', 2) >= 0)
            return (false, ProjectToolCodes.UnsupportedPath,
                $"UNSUPPORTED_PATH: NTFS alternate data stream paths are not supported: {trimmed}", trimmed);

        // Resolve junctions/symlinks: a path that is lexically outside but really resolves inside the
        // source (or baseline) must not bypass the output policy.
        string? realFull = PathEscapeRules.TryRealPath(full);
        if (realFull == null)
            return (false, ProjectToolCodes.InvalidArgument, $"INVALID_ARGUMENT: outputPath could not be resolved safely (link/junction loop or unreadable path): {full}", full);

        if (!string.IsNullOrWhiteSpace(sourceDir) && IsInside(full, sourceDir!))
            return (false, ProjectToolCodes.OutputInsideSource,
                $"OUTPUT_INSIDE_SOURCE: outputPath must be outside the source project directory ({sourceDir}): {full}", full);
        if (!string.IsNullOrWhiteSpace(sourceDir) && PathEscapeRules.ResolvesInside(full, sourceDir!))
            return (false, ProjectToolCodes.OutputInsideSource,
                $"OUTPUT_INSIDE_SOURCE: outputPath resolves inside the source project directory via a link/junction ({realFull}): {full}", full);
        if (!string.IsNullOrWhiteSpace(baselineDir) && IsInside(full, baselineDir!))
            return (false, ProjectToolCodes.OutputInsideSource,
                $"OUTPUT_INSIDE_SOURCE: outputPath must be outside the baseline project directory ({baselineDir}): {full}", full);
        if (!string.IsNullOrWhiteSpace(baselineDir) && PathEscapeRules.ResolvesInside(full, baselineDir!))
            return (false, ProjectToolCodes.OutputInsideSource,
                $"OUTPUT_INSIDE_SOURCE: outputPath resolves inside the baseline project directory via a link/junction ({realFull}): {full}", full);

        if (Directory.Exists(full))
            return (false, ProjectToolCodes.OutputExists, $"OUTPUT_EXISTS: outputPath is an existing directory: {full}", full);
        if (File.Exists(full) && !overwrite)
            return (false, ProjectToolCodes.OutputExists,
                $"OUTPUT_EXISTS: output file already exists: {full}. Pass overwrite=true to replace it.", full);
        return (true, ProjectToolCodes.Ok, null, full);
    }

    public static bool HasOverwriteConflict(string? rawOutput, string? sourceDir, string? baselineDir)
    {
        var check = CheckOutputPath(rawOutput, sourceDir, baselineDir, overwrite: false);
        return check.Code == ProjectToolCodes.OutputExists;
    }
}

// ============================================================================
// Directory snapshots (all files, any extension) + raw file diff
// ============================================================================

public sealed record FileFingerprint(string RelativePath, long SizeBytes, string Sha256, long LastWriteTicksUtc);

public sealed class DirectorySnapshot
{
    public SortedDictionary<string, FileFingerprint> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string Fingerprint { get; set; } = "";
    public long TotalBytes { get; set; }
}

public sealed record FileChange(
    string RelativePath,
    string ChangeType, // "added" | "removed" | "modified"
    long? BeforeSizeBytes,
    long? AfterSizeBytes,
    string? BeforeSha256,
    string? AfterSha256);

public sealed class FileDiff
{
    public List<FileChange> Added { get; } = new();
    public List<FileChange> Removed { get; } = new();
    public List<FileChange> Modified { get; } = new();
    public int UnchangedCount { get; set; }
    public bool HasChanges => Added.Count > 0 || Removed.Count > 0 || Modified.Count > 0;
}

public static class ProjectSnapshotRules
{
    public static string ComputeSha256(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string ComputeSha256(string filePath)
    {
        using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    public static DirectorySnapshot CaptureDirectory(string dir)
    {
        var snap = new DirectorySnapshot();
        string root = ProjectPaths.Normalize(dir);
        if (!Directory.Exists(root))
        {
            snap.Fingerprint = ComputeSha256(Array.Empty<byte>());
            return snap;
        }
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            var fi = new FileInfo(file);
            snap.Files[rel] = new FileFingerprint(rel, fi.Length, ComputeSha256(file), fi.LastWriteTimeUtc.Ticks);
        }
        snap.TotalBytes = snap.Files.Values.Sum(f => f.SizeBytes);
        snap.Fingerprint = ComputeFingerprint(snap);
        return snap;
    }

    public static DirectorySnapshot CaptureFile(string filePath)
    {
        var snap = new DirectorySnapshot();
        string full = ProjectPaths.Normalize(filePath);
        if (!File.Exists(full))
        {
            snap.Fingerprint = ComputeSha256(Array.Empty<byte>());
            return snap;
        }
        var fi = new FileInfo(full);
        string rel = fi.Name;
        snap.Files[rel] = new FileFingerprint(rel, fi.Length, ComputeSha256(full), fi.LastWriteTimeUtc.Ticks);
        snap.TotalBytes = fi.Length;
        snap.Fingerprint = ComputeFingerprint(snap);
        return snap;
    }

    public static string ComputeFingerprint(DirectorySnapshot snap)
    {
        var sb = new StringBuilder();
        foreach (var kv in snap.Files.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append(kv.Key).Append('|').Append(kv.Value.SizeBytes).Append('|').Append(kv.Value.Sha256).Append('\n');
        return ComputeSha256(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    // Full read-only invariance check used by verify/review: identical file list, sizes, SHA-256 AND
    // LastWriteTimeUtc ticks. Fingerprint stays content-only (plans/backups rely on it), so an
    // mtime-only touch is detected here instead of being folded into the content fingerprint.
    public static bool SameSourceState(DirectorySnapshot before, DirectorySnapshot after)
    {
        if (before.Files.Count != after.Files.Count) return false;
        foreach (var kv in before.Files)
        {
            if (!after.Files.TryGetValue(kv.Key, out FileFingerprint? o)) return false;
            if (kv.Value.SizeBytes != o.SizeBytes) return false;
            if (!string.Equals(kv.Value.Sha256, o.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
            if (kv.Value.LastWriteTicksUtc != o.LastWriteTicksUtc) return false;
        }
        return true;
    }

    public static FileDiff Diff(DirectorySnapshot before, DirectorySnapshot after)
    {
        var diff = new FileDiff();
        foreach (var kv in after.Files.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!before.Files.TryGetValue(kv.Key, out var b))
            {
                diff.Added.Add(new FileChange(kv.Key, "added", null, kv.Value.SizeBytes, null, kv.Value.Sha256));
            }
            else if (!string.Equals(b.Sha256, kv.Value.Sha256, StringComparison.OrdinalIgnoreCase) || b.SizeBytes != kv.Value.SizeBytes)
            {
                diff.Modified.Add(new FileChange(kv.Key, "modified", b.SizeBytes, kv.Value.SizeBytes, b.Sha256, kv.Value.Sha256));
            }
            else
            {
                diff.UnchangedCount++;
            }
        }
        foreach (var kv in before.Files.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!after.Files.ContainsKey(kv.Key))
                diff.Removed.Add(new FileChange(kv.Key, "removed", kv.Value.SizeBytes, null, kv.Value.Sha256, null));
        }
        return diff;
    }
}

// ============================================================================
// Project semantic model (populated by the worker through the native engine;
// constructed directly in pure unit tests)
// ============================================================================

public sealed class ParamModel
{
    public string Name { get; set; } = "";
    public string Direction { get; set; } = "VAR";
    public string DataType { get; set; } = "";
    public string InitValue { get; set; } = "";
    public string Comment { get; set; } = "";
}

public sealed class PouModel
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";       // MAIN | SBR | INT | FB | FC
    public string Language { get; set; } = "";   // LD | ST
    public string FileName { get; set; } = "";
    public string Body { get; set; } = "";       // ST code or decompiled Ladder IL
    public List<ParamModel> Parameters { get; set; } = new();
    public int TimerMs { get; set; }
    public bool Exists { get; set; } = true;
}

public sealed class VariableModel
{
    public string Table { get; set; } = "";
    public string Name { get; set; } = "";
    public string DataType { get; set; } = "";
    public string SoftElem { get; set; } = "";
    public string InitValue { get; set; } = "";
    public string Comment { get; set; } = "";
    public bool Retain { get; set; }
    public bool IsFbInstance { get; set; }
    public string? BitAddress { get; set; } // native allocated bit address, e.g. "0x02250480"
}

public sealed class StructMemberModel
{
    public string Name { get; set; } = "";
    public string DataType { get; set; } = "";
    public string InitValue { get; set; } = "";
    public string Comment { get; set; } = "";
}

public sealed class StructModel
{
    public string Name { get; set; } = "";
    public List<StructMemberModel> Members { get; set; } = new();
}

public sealed class EnumeratorModel
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public string Comment { get; set; } = "";
}

public sealed class EnumModel
{
    public string Name { get; set; } = "";
    public List<EnumeratorModel> Members { get; set; } = new();
}

public sealed class ProjectModel
{
    public string ProjectName { get; set; } = "";
    public string Architecture { get; set; } = ""; // H530 | H123U
    public string GcmModal { get; set; } = "";
    public string HardwareFile { get; set; } = "";
    public string Description { get; set; } = "";
    public int CapabilitySteps { get; set; }
    public int MaxMcid { get; set; }
    public List<PouModel> Pous { get; set; } = new();
    public List<VariableModel> Variables { get; set; } = new();
    public List<StructModel> Structs { get; set; } = new();
    public List<EnumModel> Enums { get; set; } = new();
    public List<MotionAxisSpec> Axes { get; set; } = new();
    public int EtherCatCycleUs { get; set; }
    public Dictionary<string, string> ConfigIni { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int Gl20ModuleCount { get; set; }
    public bool FolderTxtFound { get; set; }
    public bool FolderTxtHasVarSection { get; set; }
    public Dictionary<string, List<string>> FolderMap { get; set; } = new(StringComparer.Ordinal);
    public List<string> GvtTablesOnDisk { get; set; } = new();
    public List<string> HcpGvtTables { get; set; } = new();
    public List<string> FilesOnDisk { get; set; } = new();
    public List<string> MissingRequiredFiles { get; set; } = new();
    public List<string> ReadFailures { get; set; } = new();
    public List<HcpFileRecord> HcpFileRecords { get; set; } = new();
}

// ============================================================================
// Semantic snapshot + diff
// ============================================================================

public static class ProjectScopes
{
    public const string Pou = "pou";
    public const string Variables = "variables";
    public const string Structs = "structs";
    public const string Enums = "enums";
    public const string Hardware = "hardware";
    public const string Axes = "axes";
    public const string Folders = "folders";

    public static readonly string[] All = { Pou, Variables, Structs, Enums, Hardware, Axes, Folders };

    public static List<string> NormalizeScopes(IEnumerable<string>? requested, out List<string> unknown)
    {
        unknown = new List<string>();
        if (requested == null) return All.ToList();
        var list = new List<string>();
        foreach (string raw in requested)
        {
            string s = (raw ?? "").Trim().ToLowerInvariant();
            if (s.Length == 0) continue;
            if (Array.IndexOf(All, s) < 0) { unknown.Add(s); continue; }
            if (!list.Contains(s)) list.Add(s);
        }
        return list.Count == 0 ? All.ToList() : list;
    }
}

public sealed class SemanticItem
{
    public string Scope { get; set; } = "";
    public string Key { get; set; } = "";
    public string Kind { get; set; } = "";
    public SortedDictionary<string, string> Fields { get; set; } = new(StringComparer.Ordinal);
}

public sealed class SemanticSnapshot
{
    public string Architecture { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public List<SemanticItem> Items { get; set; } = new();

    public void Add(string scope, string key, string kind, params (string Name, string Value)[] fields)
    {
        var item = new SemanticItem { Scope = scope, Key = key, Kind = kind };
        foreach (var (name, value) in fields)
            item.Fields[name] = value ?? "";
        Items.Add(item);
    }
}

public static class SemanticSnapshotBuilder
{
    public static string NormalizeBody(string? text)
    {
        string s = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = s.Split('\n');
        var sb = new StringBuilder();
        foreach (string line in lines)
            sb.Append(line.TrimEnd()).Append('\n');
        return sb.ToString().TrimEnd('\n');
    }

    private static string Fmt(double v) => v.ToString("R", CultureInfo.InvariantCulture);
    private static string Fmt(float v) => ((double)v).ToString("R", CultureInfo.InvariantCulture);

    public static SemanticSnapshot FromModel(ProjectModel m)
    {
        var snap = new SemanticSnapshot { Architecture = m.Architecture, ProjectName = m.ProjectName };

        foreach (PouModel p in m.Pous.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            string paramText = string.Join("\n", p.Parameters.Select(pa =>
                $"{pa.Name}|{pa.Direction}|{pa.DataType}|{pa.InitValue}"));
            snap.Add(ProjectScopes.Pou, p.Name, $"{p.Kind}/{p.Language}",
                ("name", p.Name), ("kind", p.Kind), ("language", p.Language), ("fileName", p.FileName),
                ("body", NormalizeBody(p.Body)), ("parameters", paramText),
                ("timerMs", p.TimerMs.ToString(CultureInfo.InvariantCulture)),
                ("exists", p.Exists ? "true" : "false"));
        }

        foreach (VariableModel v in m.Variables.OrderBy(v => v.Table, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
        {
            snap.Add(ProjectScopes.Variables, $"{v.Table}.{v.Name}", v.IsFbInstance ? "fbInstance" : "variable",
                ("table", v.Table), ("name", v.Name), ("dataType", v.DataType), ("initValue", v.InitValue),
                ("retain", v.Retain ? "true" : "false"), ("softElem", v.SoftElem), ("comment", v.Comment),
                ("bitAddress", v.BitAddress ?? ""));
        }

        foreach (StructModel st in m.Structs.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
        {
            snap.Add(ProjectScopes.Structs, st.Name, "struct",
                ("name", st.Name), ("memberCount", st.Members.Count.ToString(CultureInfo.InvariantCulture)));
            for (int i = 0; i < st.Members.Count; i++)
            {
                StructMemberModel mem = st.Members[i];
                snap.Add(ProjectScopes.Structs, $"{st.Name}.{mem.Name}", "structMember",
                    ("struct", st.Name), ("name", mem.Name), ("dataType", mem.DataType),
                    ("initValue", mem.InitValue), ("comment", mem.Comment),
                    ("index", i.ToString(CultureInfo.InvariantCulture)));
            }
        }

        foreach (EnumModel en in m.Enums.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            snap.Add(ProjectScopes.Enums, en.Name, "enum",
                ("name", en.Name), ("memberCount", en.Members.Count.ToString(CultureInfo.InvariantCulture)));
            for (int i = 0; i < en.Members.Count; i++)
            {
                EnumeratorModel em = en.Members[i];
                snap.Add(ProjectScopes.Enums, $"{en.Name}.{em.Name}", "enumerator",
                    ("enum", en.Name), ("name", em.Name), ("value", em.Value), ("comment", em.Comment),
                    ("index", i.ToString(CultureInfo.InvariantCulture)));
            }
        }

        snap.Add(ProjectScopes.Hardware, "hcp/GCMModal", "hcpRoot", ("value", m.GcmModal));
        snap.Add(ProjectScopes.Hardware, "hcp/HardwareFile", "hcpRoot", ("value", m.HardwareFile));
        snap.Add(ProjectScopes.Hardware, "hcp/ProjectDescription", "hcpRoot", ("value", m.Description));
        snap.Add(ProjectScopes.Hardware, "hcp/CapabilitySteps", "hcpRoot",
            ("value", m.CapabilitySteps.ToString(CultureInfo.InvariantCulture)));
        snap.Add(ProjectScopes.Hardware, "hcp/MaxMCID", "hcpRoot",
            ("value", m.MaxMcid.ToString(CultureInfo.InvariantCulture)));
        snap.Add(ProjectScopes.Hardware, "gl20/moduleCount", "localModules",
            ("value", m.Gl20ModuleCount.ToString(CultureInfo.InvariantCulture)));
        foreach (var kv in m.ConfigIni.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            snap.Add(ProjectScopes.Hardware, $"config.ini/{kv.Key}", "configEntry", ("value", kv.Value));

        snap.Add(ProjectScopes.Axes, "ethercat/cycleUs", "etherCatCycle",
            ("value", m.EtherCatCycleUs.ToString(CultureInfo.InvariantCulture)));
        foreach (MotionAxisSpec ax in m.Axes.OrderBy(a => a.AxisId))
        {
            snap.Add(ProjectScopes.Axes, $"axis[{ax.AxisId}]", "axis",
                ("axisId", ax.AxisId.ToString(CultureInfo.InvariantCulture)),
                ("name", ax.Name), ("axisType", ax.AxisType),
                ("pulseChannel", ax.PulseChannel.ToString(CultureInfo.InvariantCulture)),
                ("slaveStationId", ax.SlaveStationId.ToString(CultureInfo.InvariantCulture)),
                ("slaveModelName", ax.SlaveModelName),
                ("isLinear", ax.IsLinear ? "true" : "false"),
                ("pulsesPerRev", ax.PulsesPerRev.ToString(CultureInfo.InvariantCulture)),
                ("unitsPerRev", Fmt(ax.UnitsPerRev)), ("moduloPeriod", Fmt(ax.ModuloPeriod)),
                ("gearNumerator", ax.GearNumerator.ToString(CultureInfo.InvariantCulture)),
                ("gearDenominator", ax.GearDenominator.ToString(CultureInfo.InvariantCulture)),
                ("maxVelocity", Fmt(ax.MaxVelocity)), ("maxAcceleration", Fmt(ax.MaxAcceleration)),
                ("emergencyStopDecel", Fmt(ax.EmergencyStopDecel)),
                ("homingMode", ax.HomingMode.ToString(CultureInfo.InvariantCulture)),
                ("homeVelocityHigh", Fmt(ax.HomeVelocityHigh)), ("homeVelocityLow", Fmt(ax.HomeVelocityLow)),
                ("homeAcceleration", ax.HomeAcceleration.ToString(CultureInfo.InvariantCulture)),
                ("enableSoftLimit", ax.EnableSoftLimit ? "true" : "false"),
                ("softLimitPositive", Fmt(ax.SoftLimitPositive)), ("softLimitNegative", Fmt(ax.SoftLimitNegative)));
        }

        snap.Add(ProjectScopes.Folders, "folder.txt", "folderIndex",
            ("present", m.FolderTxtFound ? "true" : "false"),
            ("hasVarSection", m.FolderTxtHasVarSection ? "true" : "false"));
        foreach (var kv in m.FolderMap.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            snap.Add(ProjectScopes.Folders, $"folder/{kv.Key}", "folder",
                ("name", kv.Key), ("tables", string.Join("|", kv.Value)),
                ("tableCount", kv.Value.Count.ToString(CultureInfo.InvariantCulture)));
        }
        var gvtTables = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string t in m.GvtTablesOnDisk) gvtTables.Add(t);
        foreach (string t in m.HcpGvtTables) gvtTables.Add(t);
        foreach (var list in m.FolderMap.Values) foreach (string t in list) gvtTables.Add(t);
        foreach (string t in gvtTables)
        {
            var folders = m.FolderMap.Where(kv => kv.Value.Contains(t, StringComparer.OrdinalIgnoreCase))
                .Select(kv => kv.Key).ToList();
            snap.Add(ProjectScopes.Folders, $"gvt/{t}", "gvtTable",
                ("table", t),
                ("onDisk", m.GvtTablesOnDisk.Contains(t, StringComparer.OrdinalIgnoreCase) ? "true" : "false"),
                ("inHcp", m.HcpGvtTables.Contains(t, StringComparer.OrdinalIgnoreCase) ? "true" : "false"),
                ("folders", string.Join("|", folders)));
        }

        return snap;
    }
}

public sealed record FieldChange(string Field, string? Before, string? After);

public sealed class SemanticChange
{
    public string Scope { get; set; } = "";
    public string Key { get; set; } = "";
    public string Kind { get; set; } = "";
    public string ChangeType { get; set; } = ""; // added | removed | modified
    public List<FieldChange> Changes { get; set; } = new();
    public Dictionary<string, string>? Before { get; set; }
    public Dictionary<string, string>? After { get; set; }
}

public static class SemanticDiffEngine
{
    private static string Identity(SemanticItem i) => i.Scope + "\u0001" + i.Key;

    public static List<SemanticChange> Compare(SemanticSnapshot before, SemanticSnapshot after, IEnumerable<string>? scopes = null)
    {
        var scopeSet = new HashSet<string>((scopes ?? ProjectScopes.All).Select(s => s.ToLowerInvariant()), StringComparer.Ordinal);
        var b = new Dictionary<string, SemanticItem>(StringComparer.Ordinal);
        var a = new Dictionary<string, SemanticItem>(StringComparer.Ordinal);
        foreach (SemanticItem i in before.Items)
            if (scopeSet.Contains(i.Scope)) b[Identity(i)] = i;
        foreach (SemanticItem i in after.Items)
            if (scopeSet.Contains(i.Scope)) a[Identity(i)] = i;

        var result = new List<SemanticChange>();
        foreach (var kv in a.OrderBy(k => k.Value.Scope, StringComparer.Ordinal).ThenBy(k => k.Value.Key, StringComparer.OrdinalIgnoreCase))
        {
            SemanticItem item = kv.Value;
            if (!b.TryGetValue(kv.Key, out SemanticItem? old))
            {
                result.Add(new SemanticChange
                {
                    Scope = item.Scope, Key = item.Key, Kind = item.Kind, ChangeType = "added",
                    After = new Dictionary<string, string>(item.Fields)
                });
                continue;
            }
            var changes = new List<FieldChange>();
            if (!string.Equals(old.Kind, item.Kind, StringComparison.Ordinal))
                changes.Add(new FieldChange("kind", old.Kind, item.Kind));
            foreach (string field in old.Fields.Keys.Union(item.Fields.Keys, StringComparer.Ordinal).OrderBy(f => f, StringComparer.Ordinal))
            {
                string ov = old.Fields.TryGetValue(field, out string? x) ? x : "";
                string nv = item.Fields.TryGetValue(field, out string? y) ? y : "";
                if (!string.Equals(ov, nv, StringComparison.Ordinal))
                    changes.Add(new FieldChange(field, ov, nv));
            }
            if (changes.Count > 0)
            {
                result.Add(new SemanticChange
                {
                    Scope = item.Scope, Key = item.Key, Kind = item.Kind, ChangeType = "modified",
                    Changes = changes,
                    Before = new Dictionary<string, string>(old.Fields),
                    After = new Dictionary<string, string>(item.Fields)
                });
            }
        }
        foreach (var kv in b.OrderBy(k => k.Value.Scope, StringComparer.Ordinal).ThenBy(k => k.Value.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (a.ContainsKey(kv.Key)) continue;
            SemanticItem item = kv.Value;
            result.Add(new SemanticChange
            {
                Scope = item.Scope, Key = item.Key, Kind = item.Kind, ChangeType = "removed",
                Before = new Dictionary<string, string>(item.Fields)
            });
        }
        return result;
    }
}

// ============================================================================
// diff_project result assembly + HTML report
// ============================================================================

public sealed class DiffOutcome
{
    public string ProjectPath { get; set; } = "";
    public string BaselinePath { get; set; } = "";
    public string ProjectKind { get; set; } = "";
    public string BaselineKind { get; set; } = "";
    public List<string> Scopes { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public DirectorySnapshot? ProjectSnapshot { get; set; }
    public DirectorySnapshot? BaselineSnapshot { get; set; }
    public FileDiff Raw { get; set; } = new();
    public List<SemanticChange> Semantic { get; set; } = new();
    public SemanticSnapshot? ProjectSemantic { get; set; }
    public SemanticSnapshot? BaselineSemantic { get; set; }
    public string Architecture { get; set; } = "";
    public string? ReportPath { get; set; }
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
}

public static class ProjectDiffRules
{
    public static JsonObject BuildResult(DiffOutcome o)
    {
        var rawAdded = new JsonArray();
        foreach (FileChange c in o.Raw.Added)
            rawAdded.Add(new JsonObject { ["path"] = c.RelativePath, ["sizeBytes"] = c.AfterSizeBytes, ["sha256"] = c.AfterSha256 });
        var rawRemoved = new JsonArray();
        foreach (FileChange c in o.Raw.Removed)
            rawRemoved.Add(new JsonObject { ["path"] = c.RelativePath, ["sizeBytes"] = c.BeforeSizeBytes, ["sha256"] = c.BeforeSha256 });
        var rawModified = new JsonArray();
        foreach (FileChange c in o.Raw.Modified)
        {
            rawModified.Add(new JsonObject
            {
                ["path"] = c.RelativePath,
                ["before"] = new JsonObject { ["sizeBytes"] = c.BeforeSizeBytes, ["sha256"] = c.BeforeSha256 },
                ["after"] = new JsonObject { ["sizeBytes"] = c.AfterSizeBytes, ["sha256"] = c.AfterSha256 }
            });
        }

        var semAdded = new JsonArray();
        var semRemoved = new JsonArray();
        var semModified = new JsonArray();
        foreach (SemanticChange ch in o.Semantic)
        {
            var node = new JsonObject
            {
                ["scope"] = ch.Scope,
                ["key"] = ch.Key,
                ["kind"] = ch.Kind,
                ["changeType"] = ch.ChangeType
            };
            if (ch.ChangeType == "modified")
            {
                var changesArr = new JsonArray();
                foreach (FieldChange fc in ch.Changes)
                    changesArr.Add(new JsonObject { ["field"] = fc.Field, ["before"] = fc.Before, ["after"] = fc.After });
                node["changes"] = changesArr;
            }
            else if (ch.ChangeType == "added")
            {
                node["fields"] = FieldsToJson(ch.After);
            }
            else
            {
                node["fields"] = FieldsToJson(ch.Before);
            }
            if (ch.ChangeType == "added") semAdded.Add(node);
            else if (ch.ChangeType == "removed") semRemoved.Add(node);
            else semModified.Add(node);
        }

        var byScope = new JsonObject();
        foreach (string scope in o.Scopes)
        {
            var list = o.Semantic.Where(c => c.Scope == scope).ToList();
            byScope[scope] = new JsonObject
            {
                ["added"] = list.Count(c => c.ChangeType == "added"),
                ["removed"] = list.Count(c => c.ChangeType == "removed"),
                ["modified"] = list.Count(c => c.ChangeType == "modified"),
                ["total"] = list.Count
            };
        }

        bool hasDifferences = o.Raw.HasChanges || o.Semantic.Count > 0;

        var summary = new JsonObject
        {
            ["hasDifferences"] = hasDifferences,
            ["rawFileChangeCount"] = o.Raw.Added.Count + o.Raw.Removed.Count + o.Raw.Modified.Count,
            ["rawFilesAdded"] = o.Raw.Added.Count,
            ["rawFilesRemoved"] = o.Raw.Removed.Count,
            ["rawFilesModified"] = o.Raw.Modified.Count,
            ["rawFilesUnchanged"] = o.Raw.UnchangedCount,
            ["semanticChangeCount"] = o.Semantic.Count,
            ["semanticChangesAdded"] = semAdded.Count,
            ["semanticChangesRemoved"] = semRemoved.Count,
            ["semanticChangesModified"] = semModified.Count,
            ["semanticChangesByScope"] = byScope
        };

        var evidence = new JsonObject
        {
            ["tool"] = "autoshop_diff_project",
            ["toolVersion"] = ProjectToolCodes.ToolVersion,
            ["generatedAtUtc"] = o.GeneratedAtUtc.ToString("O", CultureInfo.InvariantCulture),
            ["architecture"] = o.Architecture,
            ["scopes"] = new JsonArray(o.Scopes.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
            ["project"] = new JsonObject
            {
                ["kind"] = o.ProjectKind,
                ["fileCount"] = o.ProjectSnapshot?.Files.Count ?? 0,
                ["totalBytes"] = o.ProjectSnapshot?.TotalBytes ?? 0,
                ["fingerprint"] = o.ProjectSnapshot?.Fingerprint ?? ""
            },
            ["baseline"] = new JsonObject
            {
                ["kind"] = o.BaselineKind,
                ["fileCount"] = o.BaselineSnapshot?.Files.Count ?? 0,
                ["totalBytes"] = o.BaselineSnapshot?.TotalBytes ?? 0,
                ["fingerprint"] = o.BaselineSnapshot?.Fingerprint ?? ""
            },
            ["semanticItemCount"] = o.ProjectSemantic?.Items.Count ?? 0,
            ["baselineSemanticItemCount"] = o.BaselineSemantic?.Items.Count ?? 0
        };

        return new JsonObject
        {
            ["ok"] = true,
            ["code"] = ProjectToolCodes.Ok,
            ["projectPath"] = o.ProjectPath,
            ["baselinePath"] = o.BaselinePath,
            ["warnings"] = StringArray(o.Warnings),
            ["summary"] = summary,
            ["evidence"] = evidence,
            ["reportPath"] = o.ReportPath,
            ["rawFilesChanged"] = new JsonObject
            {
                ["added"] = rawAdded,
                ["removed"] = rawRemoved,
                ["modified"] = rawModified,
                ["unchangedCount"] = o.Raw.UnchangedCount
            },
            ["semanticChanges"] = new JsonObject
            {
                ["added"] = semAdded,
                ["removed"] = semRemoved,
                ["modified"] = semModified,
                ["unchangedCount"] = Math.Max(0, (o.ProjectSemantic?.Items.Count ?? 0) - o.Semantic.Count)
            }
        };
    }

    private static JsonObject FieldsToJson(Dictionary<string, string>? fields)
    {
        var obj = new JsonObject();
        if (fields == null) return obj;
        foreach (var kv in fields.OrderBy(k => k.Key, StringComparer.Ordinal))
            obj[kv.Key] = kv.Value;
        return obj;
    }

    public static JsonObject ErrorResult(string code, string? projectPath, string error, IEnumerable<string>? warnings = null)
    {
        var obj = new JsonObject
        {
            ["ok"] = false,
            ["code"] = code,
            ["projectPath"] = projectPath,
            ["warnings"] = StringArray(warnings ?? Array.Empty<string>()),
            ["summary"] = new JsonObject(),
            ["evidence"] = new JsonObject
            {
                ["toolVersion"] = ProjectToolCodes.ToolVersion,
                ["generatedAtUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            },
            ["reportPath"] = null,
            ["error"] = error
        };
        return obj;
    }

    internal static JsonArray StringArray(IEnumerable<string> items)
    {
        var arr = new JsonArray();
        foreach (string s in items) arr.Add(s);
        return arr;
    }
}

// ============================================================================
// Static review rules
// ============================================================================

public sealed class ReviewFinding
{
    public string RuleId { get; set; } = "";
    public string Severity { get; set; } = "warning"; // error | warning | info
    public string Location { get; set; } = "";        // POU / variable table / file
    public string File { get; set; } = "";
    public int? Line { get; set; }
    public string? Address { get; set; }
    public string Snippet { get; set; } = "";
    public string Message { get; set; } = "";
}

public static class ReviewRuleIds
{
    public const string MultiWrite = "MULTI_WRITE";
    public const string UndefinedVariable = "UNDEFINED_VARIABLE";
    public const string UndefinedFb = "UNDEFINED_FB";
    public const string UndefinedMember = "UNDEFINED_MEMBER";
    public const string CallArgMismatch = "CALL_ARG_MISMATCH";
    public const string AxisMismatch = "AXIS_MISMATCH";
    public const string AxisOutOfRange = "AXIS_OUT_OF_RANGE";
    public const string VarAddrDuplicate = "VAR_ADDR_DUPLICATE";
    public const string VarAddrOverlap = "VAR_ADDR_OVERLAP";
    public const string FolderMismatch = "FOLDER_MISMATCH";
    public const string ExpansionDuplicate = "EXPANSION_DUPLICATE";
    public const string ExpansionAddrConflict = "EXPANSION_ADDR_CONFLICT";
    public const string PouNameDuplicate = "POU_NAME_DUPLICATE";
    public const string PouNodeInvalid = "POU_NODE_INVALID";

    public static readonly string[] All =
    {
        MultiWrite, UndefinedVariable, UndefinedFb, UndefinedMember, CallArgMismatch,
        AxisMismatch, AxisOutOfRange, VarAddrDuplicate, VarAddrOverlap,
        FolderMismatch, ExpansionDuplicate, ExpansionAddrConflict,
        PouNameDuplicate, PouNodeInvalid
    };
}

public static class SoftElemRules
{
    public sealed record ParsedSoftElem(string Area, int Number, bool IsOctal, bool IsBitArea, int BitOffset, int BitWidth, string Normalized);

    public static bool TryParse(string? softElem, string? dataType, out ParsedSoftElem parsed)
    {
        parsed = null!;
        string s = (softElem ?? "").Trim().ToUpperInvariant();
        if (s.Length < 2) return false;
        int i = 0;
        while (i < s.Length && char.IsLetter(s[i])) i++;
        if (i == 0 || i >= s.Length) return false;
        string area = s[..i];
        string digits = s[i..];
        bool octal = area is "X" or "Y";
        int number = 0;
        if (octal)
        {
            foreach (char c in digits)
            {
                if (c < '0' || c > '7') return false;
                number = number * 8 + (c - '0');
            }
        }
        else
        {
            if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number)) return false;
        }

        bool isBitArea = area is "X" or "Y" or "M" or "S" or "SM" or "HM";
        int width = isBitArea ? 1 : TypeBitWidth(dataType);
        int bitOffset = isBitArea ? number : number * 16;
        parsed = new ParsedSoftElem(area, number, octal, isBitArea, bitOffset, Math.Max(1, width), area + digits);
        return true;
    }

    public static int TypeBitWidth(string? dataType)
    {
        string t = (dataType ?? "").Trim();
        if (t.Length == 0) return 16;
        HmiTypeSpec spec = HmiVariableExportRules.ParseTypeSpec(t);
        if (!spec.Valid) return 16;
        int elem = ScalarBitWidth(spec.BaseType);
        if (elem <= 0) return 16;
        if (!spec.IsArray) return elem;
        long total = (long)elem * spec.ArrayLen;
        return total > int.MaxValue ? int.MaxValue : (int)total;
    }

    public static int ScalarBitWidth(string baseType)
    {
        string u = (baseType ?? "").Trim().ToUpperInvariant();
        Match sm = Regex.Match(u, @"^(W?STRING)\s*<(\d+)>$");
        if (sm.Success)
        {
            int n = int.Parse(sm.Groups[2].Value, CultureInfo.InvariantCulture);
            return n * (sm.Groups[1].Value.StartsWith("W", StringComparison.Ordinal) ? 16 : 8);
        }
        return u switch
        {
            "BOOL" => 1,
            "INT" or "UINT" or "WORD" => 16,
            "DINT" or "UDINT" or "DWORD" or "REAL" or "TIME" => 32,
            "LREAL" => 64,
            "STRING" => 128 * 8,
            "WSTRING" => 128 * 16,
            _ => 0
        };
    }
}

public static class StructLayoutRules
{
    public sealed record Leaf(string Path, int BitOffset, int BitWidth);

    public static bool TryFlatten(
        IReadOnlyDictionary<string, StructModel> structs, string structName, out List<Leaf> leaves, out string reason)
    {
        leaves = new List<Leaf>();
        reason = "";
        if (!structs.ContainsKey(structName))
        {
            reason = $"struct '{structName}' is not defined";
            return false;
        }
        bool ok = FlattenRec(structs, structName, 0, "", 0, leaves, ref reason);
        return ok;
    }

    private static bool FlattenRec(IReadOnlyDictionary<string, StructModel> structs, string structName,
        int baseOffset, string prefix, int depth, List<Leaf> leaves, ref string reason)
    {
        if (depth > 16) { reason = "struct nesting too deep"; return false; }
        StructModel def = structs[structName];
        int offset = 0;
        foreach (StructMemberModel m in def.Members)
        {
            HmiTypeSpec spec = HmiVariableExportRules.ParseTypeSpec(m.DataType);
            if (!spec.Valid) { reason = $"unsupported member type '{m.DataType}'"; return false; }
            bool scalarBool = !spec.IsArray && spec.BaseType.Equals("BOOL", StringComparison.OrdinalIgnoreCase);
            if (!scalarBool) offset = AlignUp(offset, 16);

            if (HmiVariableExportRules.IsEasyMonitorPrimitive(spec.BaseType))
            {
                int elemBits = SoftElemRules.ScalarBitWidth(spec.BaseType);
                if (elemBits <= 0) { reason = $"unknown primitive '{spec.BaseType}'"; return false; }
                int n = spec.IsArray ? spec.ArrayLen : 1;
                for (int k = 0; k < n; k++)
                {
                    string nm = spec.IsArray ? $"{prefix}{m.Name}{HmiVariableExportRules.FormatArrayIndex(k, spec.Dimensions)}" : $"{prefix}{m.Name}";
                    leaves.Add(new Leaf(nm, baseOffset + offset + k * elemBits, elemBits));
                }
                offset += spec.IsArray ? AlignUp(elemBits * spec.ArrayLen, 16) : elemBits;
            }
            else
            {
                if (!structs.ContainsKey(spec.BaseType)) { reason = $"nested struct '{spec.BaseType}' is not defined"; return false; }
                if (!TryFlattenInternalSize(structs, spec.BaseType, out int subBits, ref reason)) return false;
                int n = spec.IsArray ? spec.ArrayLen : 1;
                for (int k = 0; k < n; k++)
                {
                    string nm = spec.IsArray ? $"{prefix}{m.Name}{HmiVariableExportRules.FormatArrayIndex(k, spec.Dimensions)}" : $"{prefix}{m.Name}";
                    if (!FlattenRec(structs, spec.BaseType, baseOffset + offset + k * subBits, nm + ".", depth + 1, leaves, ref reason))
                        return false;
                }
                offset += AlignUp(subBits * n, 16);
            }
        }
        return true;
    }

    private static bool TryFlattenInternalSize(IReadOnlyDictionary<string, StructModel> structs, string structName, out int bits, ref string reason)
    {
        bits = 0;
        var tmp = new List<Leaf>();
        if (!FlattenRec(structs, structName, 0, "", 0, tmp, ref reason)) return false;
        int max = 0;
        foreach (Leaf l in tmp) max = Math.Max(max, l.BitOffset + l.BitWidth);
        bits = AlignUp(max, 16);
        return true;
    }

    private static int AlignUp(int value, int align) => (value + align - 1) / align * align;

    public static List<Leaf> ExpandVariable(ProjectModel model, VariableModel v, out bool resolvable)
    {
        resolvable = false;
        var leaves = new List<Leaf>();
        HmiTypeSpec spec = HmiVariableExportRules.ParseTypeSpec(v.DataType);
        if (!spec.Valid) return leaves;
        var structs = model.Structs.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        if (HmiVariableExportRules.IsEasyMonitorPrimitive(spec.BaseType))
        {
            int elemBits = SoftElemRules.ScalarBitWidth(spec.BaseType);
            if (elemBits <= 0) return leaves;
            resolvable = true;
            int n = spec.IsArray ? spec.ArrayLen : 1;
            for (int k = 0; k < n; k++)
            {
                string nm = spec.IsArray ? $"{v.Name}{HmiVariableExportRules.FormatArrayIndex(k, spec.Dimensions)}" : v.Name;
                leaves.Add(new Leaf(nm, k * elemBits, elemBits));
            }
            return leaves;
        }

        if (!StructLayoutRules.TryFlatten(structs, spec.BaseType, out List<Leaf> structLeaves, out _))
            return leaves;
        resolvable = true;
        int structBits = structLeaves.Count == 0 ? 0 : structLeaves.Max(l => l.BitOffset + l.BitWidth);
        structBits = (structBits + 15) / 16 * 16;
        int count = spec.IsArray ? spec.ArrayLen : 1;
        for (int k = 0; k < count; k++)
        {
            string prefix = spec.IsArray ? v.Name + HmiVariableExportRules.FormatArrayIndex(k, spec.Dimensions) : v.Name;
            foreach (Leaf l in structLeaves)
                leaves.Add(new Leaf(prefix + "." + l.Path, k * structBits + l.BitOffset, l.BitWidth));
        }
        return leaves;
    }
}

public static class ProjectReviewRules
{
    public const string StaticReviewDisclaimer =
        "Static review only: it cannot replace native compilation and on-site PLC verification. Findings may include false positives and are reported with ruleId/location for triage; nothing is auto-fixed and the project is never modified.";

    public static JsonObject FindingToJson(ReviewFinding f)
    {
        var obj = new JsonObject
        {
            ["ruleId"] = f.RuleId,
            ["severity"] = f.Severity,
            ["location"] = f.Location,
            ["file"] = f.File,
            ["snippet"] = f.Snippet,
            ["message"] = f.Message
        };
        if (f.Line.HasValue) obj["line"] = f.Line.Value;
        if (!string.IsNullOrEmpty(f.Address)) obj["address"] = f.Address;
        return obj;
    }

    public static List<ReviewFinding> Analyze(ProjectModel model, IEnumerable<string>? onlyRules = null)
    {
        var enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (onlyRules != null)
        {
            foreach (string r in onlyRules)
                if (!string.IsNullOrWhiteSpace(r)) enabled.Add(r.Trim());
        }
        bool On(string rule) => enabled.Count == 0 || enabled.Contains(rule);

        var findings = new List<ReviewFinding>();
        if (On(ReviewRuleIds.MultiWrite)) CheckMultiWrite(model, findings);
        if (On(ReviewRuleIds.UndefinedVariable) || On(ReviewRuleIds.UndefinedMember) || On(ReviewRuleIds.UndefinedFb) || On(ReviewRuleIds.CallArgMismatch))
            CheckStSymbolsAndCalls(model, findings, On(ReviewRuleIds.UndefinedVariable), On(ReviewRuleIds.UndefinedMember), On(ReviewRuleIds.UndefinedFb), On(ReviewRuleIds.CallArgMismatch));
        if (On(ReviewRuleIds.AxisMismatch) || On(ReviewRuleIds.AxisOutOfRange))
            CheckAxisUsage(model, findings, On(ReviewRuleIds.AxisMismatch), On(ReviewRuleIds.AxisOutOfRange));
        if (On(ReviewRuleIds.VarAddrDuplicate) || On(ReviewRuleIds.VarAddrOverlap))
            CheckVariableAddresses(model, findings, On(ReviewRuleIds.VarAddrDuplicate), On(ReviewRuleIds.VarAddrOverlap));
        if (On(ReviewRuleIds.FolderMismatch)) CheckFolderMapping(model, findings);
        if (On(ReviewRuleIds.ExpansionDuplicate) || On(ReviewRuleIds.ExpansionAddrConflict))
            CheckExpansion(model, findings, On(ReviewRuleIds.ExpansionDuplicate), On(ReviewRuleIds.ExpansionAddrConflict));
        if (On(ReviewRuleIds.PouNameDuplicate)) CheckPouNameDuplicates(model, findings);
        if (On(ReviewRuleIds.PouNodeInvalid)) CheckPouNodeIntegrity(model, findings);
        return findings;
    }

    private static void CheckPouNameDuplicates(ProjectModel model, List<ReviewFinding> findings)
    {
        if (model.HcpFileRecords.Count == 0) return;
        var groups = model.HcpFileRecords
            .Where(HcpProjectXml.IsPouFileRecord)
            .Where(r => !string.IsNullOrWhiteSpace(r.Caption))
            .GroupBy(r => r.Caption.Trim(), StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var items = group.ToList();
            if (items.Count < 2) continue;
            findings.Add(new ReviewFinding
            {
                RuleId = ReviewRuleIds.PouNameDuplicate,
                Severity = "error",
                Location = $"POU {group.Key}",
                File = string.Join(", ", items.Select(i => i.FileName)),
                Message = $"POU name '{group.Key}' is used by {items.Count} executable program nodes ({string.Join(", ", items.Select(i => $"{i.FileName}[FileType={i.FileType},ProgType={i.ProgType}]"))}); AutoShop compilation/preprocessing can fail on duplicate POU names."
            });
        }
    }

    private static void CheckPouNodeIntegrity(ProjectModel model, List<ReviewFinding> findings)
    {
        if (model.HcpFileRecords.Count > 0)
        {
            foreach (var group in model.HcpFileRecords.GroupBy(r => r.Id).Where(g => g.Count() > 1))
            {
                var items = group.ToList();
                findings.Add(new ReviewFinding
                {
                    RuleId = ReviewRuleIds.PouNodeInvalid,
                    Severity = "warning",
                    Location = $"file id {group.Key}",
                    File = string.Join(", ", items.Select(i => i.FileName)),
                    Message = $"Duplicate .hcp file id {group.Key} is used by {items.Count} nodes ({string.Join(", ", items.Select(i => $"{i.FileName}[FileType={i.FileType},ProgType={i.ProgType}]"))}); .hcp file records should use unique ids, so duplicate ids make node identity ambiguous. This is invalid for hand-edited .hcp XML and should be fixed in AutoShop."
                });
            }
        }
        var records = model.HcpFileRecords.Where(HcpProjectXml.IsPouFileRecord).ToList();
        if (records.Count == 0) return;
        var mainNodes = records.Where(r => r.ProgType == 0).ToList();
        if (mainNodes.Count == 0)
        {
            findings.Add(new ReviewFinding
            {
                RuleId = ReviewRuleIds.PouNodeInvalid,
                Severity = "error",
                Location = "POU nodes",
                File = "",
                Message = "No main program node (ProgType=0) was found in .hcp POU records; AutoShop compilation may report an empty main program (E0066)."
            });
        }
        else if (mainNodes.Count > 1)
        {
            findings.Add(new ReviewFinding
            {
                RuleId = ReviewRuleIds.PouNodeInvalid,
                Severity = "error",
                Location = "POU nodes",
                File = string.Join(", ", mainNodes.Select(m => m.FileName)),
                Message = $"Multiple main program nodes (ProgType=0) were found: {string.Join(", ", mainNodes.Select(m => m.FileName))}; keep exactly one main program node."
            });
        }
        foreach (HcpFileRecord rec in records)
        {
            string ext = Path.GetExtension(rec.FileName).ToLowerInvariant();
            var problems = new List<string>();
            if (rec.ProgType == 0 && rec.PouId != 0)
                problems.Add($"main program ProgType=0 must use POUID=0 (found {rec.PouId})");
            switch (ext)
            {
                case ".ld":
                    if (rec.FileType != 1) problems.Add($"FileType={rec.FileType} does not match .LD (expected 1)");
                    if (rec.ProgType is not (0 or 1 or 2)) problems.Add($"ProgType={rec.ProgType} does not match .LD (expected 0/1/2)");
                    break;
                case ".st":
                    if (rec.FileType != 80) problems.Add($"FileType={rec.FileType} does not match .ST (expected 80)");
                    if (rec.ProgType is not (0 or 1 or 2)) problems.Add($"ProgType={rec.ProgType} does not match .ST (expected 0/1/2)");
                    break;
                case ".fb":
                    if (rec.FileType is not (45 or 81)) problems.Add($"FileType={rec.FileType} does not match .FB (expected 45 or 81)");
                    if (rec.ProgType != 7) problems.Add($"ProgType={rec.ProgType} does not match .FB (expected 7)");
                    if (rec.PouId != -1) problems.Add($"user FB must use POUID=-1 (found {rec.PouId})");
                    break;
                case ".fc":
                    if (rec.FileType is not (46 or 82)) problems.Add($"FileType={rec.FileType} does not match .FC (expected 46 or 82)");
                    if (rec.ProgType != 8) problems.Add($"ProgType={rec.ProgType} does not match .FC (expected 8)");
                    if (rec.PouId != -1) problems.Add($"user FC must use POUID=-1 (found {rec.PouId})");
                    break;
            }
            if (problems.Count == 0) continue;
            findings.Add(new ReviewFinding
            {
                RuleId = ReviewRuleIds.PouNodeInvalid,
                Severity = "error",
                Location = $"POU {rec.Caption}",
                File = rec.FileName,
                Message = $"Invalid .hcp POU node metadata ({rec.FileName}): {string.Join("; ", problems)}. AutoShop IDE may crash or fail preprocessing when opening/compiling such a node."
            });
        }
    }

    // ---- MULTI_WRITE: duplicate coils / multiple drivers for the same output in Ladder IL ----
    private static readonly HashSet<string> CoilOpcodes = new(StringComparer.OrdinalIgnoreCase) { "OUT", "SET", "RST", "PLS", "PLF" };

    private static void CheckMultiWrite(ProjectModel model, List<ReviewFinding> findings)
    {
        foreach (PouModel pou in model.Pous)
        {
            if (!pou.Language.Equals("LD", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(pou.Body)) continue;
            string[] lines = pou.Body.Replace("\r\n", "\n").Split('\n');
            var firstSeen = new Dictionary<string, (int Line, string Snippet)>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("//")) continue;
                string[] parts = line.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                string op = parts[0].ToUpperInvariant();
                if (!CoilOpcodes.Contains(op)) continue;
                string operand = Regex.Replace(parts[1], @"\s+", "").ToUpperInvariant();
                if (operand.Length == 0) continue;
                if (firstSeen.TryGetValue(operand, out var prev))
                {
                    findings.Add(new ReviewFinding
                    {
                        RuleId = ReviewRuleIds.MultiWrite,
                        Severity = "warning",
                        Location = $"POU {pou.Name}",
                        File = pou.FileName,
                        Line = i + 1,
                        Address = operand,
                        Snippet = line,
                        Message = $"Output '{operand}' is driven more than once in {pou.Name} (first at line {prev.Line}: '{prev.Snippet}'). Duplicate coils / multiple drivers can cause the last write to win."
                    });
                }
                else
                {
                    firstSeen[operand] = (i + 1, line);
                }
            }
        }
    }

    private static string StripStCommentsAndStrings(string code)
    {
        string s = Regex.Replace(code, @"/\*[\s\S]*?\*/", m => new string('\n', m.Value.Count(c => c == '\n')));
        s = Regex.Replace(s, @"\(\*[\s\S]*?\*\)", m => new string('\n', m.Value.Count(c => c == '\n')));
        s = Regex.Replace(s, @"//[^\n]*", "");
        s = Regex.Replace(s, @"'[^'\n]*'", "''");
        return s;
    }

    private static readonly HashSet<string> StKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "IF", "THEN", "ELSE", "ELSIF", "END_IF", "CASE", "OF", "END_CASE", "FOR", "TO", "BY", "DO", "END_FOR",
        "WHILE", "END_WHILE", "REPEAT", "UNTIL", "END_REPEAT", "RETURN", "EXIT", "CONTINUE", "AND", "OR", "XOR",
        "NOT", "MOD", "TRUE", "FALSE", "VAR", "VAR_INPUT", "VAR_OUTPUT", "VAR_IN_OUT", "END_VAR", "ARRAY", "OF",
        "BOOL", "INT", "UINT", "DINT", "UDINT", "WORD", "DWORD", "REAL", "LREAL", "TIME", "STRING", "WSTRING"
    };

    private static readonly Regex StCallRegex = new(@"(?<![\w.])([A-Za-z_]\w*)\s*\(", RegexOptions.Compiled);
    private static readonly Regex StNamedArgRegex = new(@"^\s*([A-Za-z_]\w*)\s*(:=|=>)\s*([\s\S]*)$", RegexOptions.Compiled);
    private static readonly Regex StGVarRegex = new(@"(?<![\w.])((?:g_|hmi_)[A-Za-z0-9_]*)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex StMemberRegex = new(@"(?<![\w.])((?:g_|hmi_)[A-Za-z0-9_]*)\.([A-Za-z_]\w*)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static void CheckStSymbolsAndCalls(ProjectModel model, List<ReviewFinding> findings,
        bool checkUndefinedVar, bool checkUndefinedMember, bool checkUndefinedFb, bool checkCallArgs)
    {
        var variables = new Dictionary<string, VariableModel>(StringComparer.OrdinalIgnoreCase);
        foreach (VariableModel v in model.Variables) variables[v.Name] = v;
        var structs = model.Structs.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var fbNames = new HashSet<string>(model.Pous.Where(p => p.Kind.Equals("FB", StringComparison.OrdinalIgnoreCase) || p.Kind.Equals("FC", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        var pouByName = model.Pous.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var enumMembers = new HashSet<string>(model.Enums.SelectMany(e => e.Members.Select(m => m.Name)), StringComparer.OrdinalIgnoreCase);
        var axisNames = new HashSet<string>(model.Axes.Select(a => a.Name), StringComparer.OrdinalIgnoreCase);

        foreach (PouModel pou in model.Pous)
        {
            if (!pou.Language.Equals("ST", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(pou.Body)) continue;
            string code = StripStCommentsAndStrings(pou.Body);
            string[] lines = code.Split('\n');

            var locals = new HashSet<string>(pou.Parameters.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
            // Simple local VAR declarations inside ST text (VAR ... END_VAR) are treated as defined.
            foreach (Match dm in Regex.Matches(code, @"\bVAR(?:_INPUT|_OUTPUT|_IN_OUT)?\b([\s\S]*?)\bEND_VAR\b", RegexOptions.IgnoreCase))
            {
                foreach (Match nm in Regex.Matches(dm.Groups[1].Value, @"^\s*([A-Za-z_]\w*)\s*(?::|,)", RegexOptions.Multiline))
                    locals.Add(nm.Groups[1].Value);
            }

            if (checkUndefinedVar)
            {
                for (int li = 0; li < lines.Length; li++)
                {
                    foreach (Match m in StGVarRegex.Matches(lines[li]))
                    {
                        string name = m.Groups[1].Value;
                        if (variables.ContainsKey(name) || locals.Contains(name)) continue;
                        // Enum member / axis name collisions are not variables.
                        if (enumMembers.Contains(name) || axisNames.Contains(name)) continue;
                        // Skip named-argument labels inside a call: `Callee(Param := value, ...)`.
                        // Only an identifier directly preceded by '(' or ',' can be a formal label; an
                        // assignment target at statement start (`g_x := ...;`) is a real variable reference.
                        string before = lines[li][..m.Index].TrimEnd();
                        string tail = lines[li][(m.Index + m.Length)..].TrimStart();
                        bool inArgList = before.EndsWith("(", StringComparison.Ordinal) || before.EndsWith(",", StringComparison.Ordinal);
                        bool followedByAssign = tail.StartsWith(":=", StringComparison.Ordinal) || tail.StartsWith("=>", StringComparison.Ordinal);
                        if (inArgList && followedByAssign) continue;
                        findings.Add(new ReviewFinding
                        {
                            RuleId = ReviewRuleIds.UndefinedVariable,
                            Severity = "warning",
                            Location = $"POU {pou.Name}",
                            File = pou.FileName,
                            Line = li + 1,
                            Snippet = lines[li].Trim(),
                            Message = $"Identifier '{name}' is not declared in any variable table, POU parameter or local VAR of {pou.Name}."
                        });
                    }
                }
            }

            if (checkUndefinedMember)
            {
                for (int li = 0; li < lines.Length; li++)
                {
                    foreach (Match m in StMemberRegex.Matches(lines[li]))
                    {
                        string varName = m.Groups[1].Value;
                        string member = m.Groups[2].Value;
                        if (!variables.TryGetValue(varName, out VariableModel? v)) continue;
                        HmiTypeSpec spec = HmiVariableExportRules.ParseTypeSpec(v.DataType);
                        if (!spec.Valid || spec.IsArray) continue;
                        if (!structs.TryGetValue(spec.BaseType, out StructModel? st)) continue;
                        if (st.Members.Any(mm => mm.Name.Equals(member, StringComparison.OrdinalIgnoreCase))) continue;
                        findings.Add(new ReviewFinding
                        {
                            RuleId = ReviewRuleIds.UndefinedMember,
                            Severity = "warning",
                            Location = $"POU {pou.Name}",
                            File = pou.FileName,
                            Line = li + 1,
                            Snippet = lines[li].Trim(),
                            Message = $"Member '{member}' does not exist in struct '{st.Name}' (variable {varName})."
                        });
                    }
                }
            }

            // Calls: `callee(args)`.
            var callMatches = StCallRegex.Matches(code);
            foreach (Match cm in callMatches)
            {
                string callee = cm.Groups[1].Value;
                if (StKeywords.Contains(callee)) continue;
                int open = cm.Index + cm.Length - 1;
                string argText = ExtractBalanced(code, open);
                int line = 1 + code.Take(cm.Index).Count(ch => ch == '\n');
                string snippet = lines[Math.Min(line - 1, lines.Length - 1)].Trim();

                // Resolve the callable signature.
                List<ParamModel>? formals = null;
                string targetLabel = callee;
                if (pouByName.TryGetValue(callee, out PouModel? def) && (def.Kind == "FB" || def.Kind == "FC"))
                {
                    formals = def.Parameters;
                }
                else if (variables.TryGetValue(callee, out VariableModel? inst))
                {
                    string t = (inst.DataType ?? "").Trim();
                    if (pouByName.TryGetValue(t, out PouModel? instDef) && instDef.Kind == "FB")
                    {
                        formals = instDef.Parameters;
                        targetLabel = $"{callee} ({t})";
                    }
                    else if (t.StartsWith("FB_", StringComparison.OrdinalIgnoreCase) && !fbNames.Contains(t))
                    {
                        if (checkUndefinedFb)
                        {
                            findings.Add(new ReviewFinding
                            {
                                RuleId = ReviewRuleIds.UndefinedFb,
                                Severity = "warning",
                                Location = $"POU {pou.Name}",
                                File = pou.FileName,
                                Line = line,
                                Snippet = snippet,
                                Message = $"FB instance '{callee}' has type '{t}' which is not defined in this project."
                            });
                        }
                        continue;
                    }
                }
                else
                {
                    // Call to a name that is neither a project POU nor a declared variable.
                    bool looksLikeProjectFb = callee.StartsWith("FB_", StringComparison.OrdinalIgnoreCase) ||
                                              callee.StartsWith("FC_", StringComparison.OrdinalIgnoreCase);
                    bool knownBuiltin = callee.StartsWith("MC_", StringComparison.OrdinalIgnoreCase) ||
                                        callee.StartsWith("_", StringComparison.Ordinal) ||
                                        IsKnownSystemFb(callee);
                    if (looksLikeProjectFb && !knownBuiltin)
                    {
                        if (checkUndefinedFb)
                        {
                            findings.Add(new ReviewFinding
                            {
                                RuleId = ReviewRuleIds.UndefinedFb,
                                Severity = "warning",
                                Location = $"POU {pou.Name}",
                                File = pou.FileName,
                                Line = line,
                                Snippet = snippet,
                                Message = $"Call target '{callee}' is not defined as a project FB/FC and is not a declared instance variable."
                            });
                        }
                        continue;
                    }
                    continue; // builtin / system FB / instruction: not checked
                }

                if (checkCallArgs && formals != null)
                    CheckCallArguments(pou, callee, targetLabel, formals, argText, line, snippet, findings);
            }
        }
    }

    private static bool IsKnownSystemFb(string name) => name.ToUpperInvariant() switch
    {
        "TON" or "TOF" or "TP" or "TONR" or "CTU" or "CTD" or "CTUD" or "R_TRIG" or "F_TRIG" or "SR" or "RS" or "SEMA" => true,
        _ => false
    };

    private static string ExtractBalanced(string text, int openParenIndex)
    {
        if (openParenIndex < 0 || openParenIndex >= text.Length || text[openParenIndex] != '(') return "";
        int depth = 0;
        for (int i = openParenIndex; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth == 0) return text.Substring(openParenIndex + 1, i - openParenIndex - 1);
            }
        }
        return text.Substring(openParenIndex + 1);
    }

    private static List<string> SplitTopLevelArgs(string argText)
    {
        var args = new List<string>();
        if (string.IsNullOrWhiteSpace(argText)) return args;
        int depth = 0;
        var sb = new StringBuilder();
        foreach (char c in argText)
        {
            if (c == '(' || c == '[') depth++;
            else if (c == ')' || c == ']') depth--;
            if (c == ',' && depth == 0) { args.Add(sb.ToString().Trim()); sb.Clear(); continue; }
            sb.Append(c);
        }
        if (sb.ToString().Trim().Length > 0) args.Add(sb.ToString().Trim());
        return args;
    }

    private static void CheckCallArguments(PouModel pou, string callee, string targetLabel, List<ParamModel> formals,
        string argText, int line, string snippet, List<ReviewFinding> findings)
    {
        List<string> args = SplitTopLevelArgs(argText);
        var formalByName = formals.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var provided = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int positional = 0;
        foreach (string arg in args)
        {
            Match nm = StNamedArgRegex.Match(arg);
            if (nm.Success)
            {
                string name = nm.Groups[1].Value;
                if (!formalByName.ContainsKey(name))
                {
                    findings.Add(new ReviewFinding
                    {
                        RuleId = ReviewRuleIds.CallArgMismatch,
                        Severity = "warning",
                        Location = $"POU {pou.Name}",
                        File = pou.FileName,
                        Line = line,
                        Snippet = snippet,
                        Message = $"Call to '{targetLabel}' passes unknown parameter '{name}'. Known parameters: {string.Join(", ", formals.Select(f => f.Name))}."
                    });
                }
                else if (!provided.Add(name))
                {
                    findings.Add(new ReviewFinding
                    {
                        RuleId = ReviewRuleIds.CallArgMismatch,
                        Severity = "warning",
                        Location = $"POU {pou.Name}",
                        File = pou.FileName,
                        Line = line,
                        Snippet = snippet,
                        Message = $"Call to '{targetLabel}' passes parameter '{name}' more than once."
                    });
                }
            }
            else
            {
                positional++;
            }
        }

        if (positional > 0)
        {
            if (positional > formals.Count)
            {
                findings.Add(new ReviewFinding
                {
                    RuleId = ReviewRuleIds.CallArgMismatch,
                    Severity = "warning",
                    Location = $"POU {pou.Name}",
                    File = pou.FileName,
                    Line = line,
                    Snippet = snippet,
                    Message = $"Call to '{targetLabel}' passes {positional} positional arguments but only {formals.Count} formal parameters are declared."
                });
            }
            else
            {
                // Positional order: argument i maps to formal i (VAR_INPUT/VAR_IN_OUT are usually first).
                for (int i = 0; i < positional && i < formals.Count; i++)
                {
                    string arg = args.Where(a => !StNamedArgRegex.IsMatch(a)).ElementAt(i);
                    string expected = formals[i].Name;
                    if (arg.Contains(':') || arg.Contains('.') || arg.StartsWith("\"", StringComparison.Ordinal)) continue;
                    if (StKeywords.Contains(arg)) continue;
                    // Cannot type-check reliably; only flag clearly suspicious order (identifier that matches another formal name).
                    if (formalByName.ContainsKey(arg) && !arg.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    {
                        findings.Add(new ReviewFinding
                        {
                            RuleId = ReviewRuleIds.CallArgMismatch,
                            Severity = "warning",
                            Location = $"POU {pou.Name}",
                            File = pou.FileName,
                            Line = line,
                            Snippet = snippet,
                            Message = $"Call to '{targetLabel}' passes positional argument '{arg}' at position {i + 1} where formal parameter '{expected}' is expected (possible argument order mismatch)."
                        });
                    }
                }
            }
        }

        foreach (ParamModel f in formals)
        {
            if (provided.Contains(f.Name)) continue;
            bool isInput = f.Direction.Equals("VAR_INPUT", StringComparison.OrdinalIgnoreCase) ||
                           f.Direction.Equals("VAR_IN_OUT", StringComparison.OrdinalIgnoreCase);
            if (!isInput) continue;
            if (!string.IsNullOrWhiteSpace(f.InitValue)) continue;
            if (positional > 0 && formals.IndexOf(f) < positional) continue;
            findings.Add(new ReviewFinding
            {
                RuleId = ReviewRuleIds.CallArgMismatch,
                Severity = "warning",
                Location = $"POU {pou.Name}",
                File = pou.FileName,
                Line = line,
                Snippet = snippet,
                Message = $"Call to '{targetLabel}' does not pass required {f.Direction} parameter '{f.Name}' ({f.DataType})."
            });
        }
    }

    private static readonly Regex AxisArgRegex = new(@"\bAxis\s*:=\s*([A-Za-z_]\w*|\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static void CheckAxisUsage(ProjectModel model, List<ReviewFinding> findings, bool checkMismatch, bool checkOutOfRange)
    {
        var axisNames = new HashSet<string>(model.Axes.Select(a => a.Name), StringComparer.OrdinalIgnoreCase);
        foreach (PouModel pou in model.Pous)
        {
            if (!pou.Language.Equals("ST", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(pou.Body)) continue;
            string code = StripStCommentsAndStrings(pou.Body);
            string[] lines = code.Split('\n');
            for (int li = 0; li < lines.Length; li++)
            {
                foreach (Match m in AxisArgRegex.Matches(lines[li]))
                {
                    string value = m.Groups[1].Value;
                    int endIdx = m.Index + m.Length;
                    char nextChar = endIdx < lines[li].Length ? lines[li][endIdx] : '\0';
                    // Axis := <expr> (e.g. a.fbInput.iAxisNo or _McAxis[i]) is an indirect reference or a variable,
                    // not a literal configured axis name, so it must not be reported as an axis mismatch.
                    bool indirectRef = nextChar == '.' || nextChar == '[' ||
                                       pou.Parameters.Any(prm => prm.Name.Equals(value, StringComparison.OrdinalIgnoreCase));
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int axisNo))
                    {
                        if (checkOutOfRange && (axisNo < 0 || axisNo >= model.Axes.Count))
                        {
                            findings.Add(new ReviewFinding
                            {
                                RuleId = ReviewRuleIds.AxisOutOfRange,
                                Severity = "error",
                                Location = $"POU {pou.Name}",
                                File = pou.FileName,
                                Line = li + 1,
                                Address = $"Axis={axisNo}",
                                Snippet = lines[li].Trim(),
                                Message = $"Axis index {axisNo} is out of range: {model.Axes.Count} motion axes are configured."
                            });
                        }
                    }
                    else if (checkMismatch && !indirectRef && !axisNames.Contains(value))
                    {
                        findings.Add(new ReviewFinding
                        {
                            RuleId = ReviewRuleIds.AxisMismatch,
                            Severity = "error",
                            Location = $"POU {pou.Name}",
                            File = pou.FileName,
                            Line = li + 1,
                            Address = $"Axis={value}",
                            Snippet = lines[li].Trim(),
                            Message = $"MC_* call uses axis '{value}' which is not among the configured axes [{string.Join(", ", model.Axes.Select(a => a.Name))}]."
                        });
                    }
                }
            }
        }
    }

    private static void CheckVariableAddresses(ProjectModel model, List<ReviewFinding> findings, bool checkDuplicate, bool checkOverlap)
    {
        var ranges = new List<(VariableModel Var, SoftElemRules.ParsedSoftElem Parsed)>();
        foreach (VariableModel v in model.Variables)
        {
            if (string.IsNullOrWhiteSpace(v.SoftElem)) continue;
            if (!SoftElemRules.TryParse(v.SoftElem, v.DataType, out SoftElemRules.ParsedSoftElem parsed)) continue;
            ranges.Add((v, parsed));
        }

        for (int i = 0; i < ranges.Count; i++)
        {
            for (int j = i + 1; j < ranges.Count; j++)
            {
                var a = ranges[i];
                var b = ranges[j];
                if (!a.Parsed.Area.Equals(b.Parsed.Area, StringComparison.OrdinalIgnoreCase)) continue;
                bool sameAddr = a.Parsed.Number == b.Parsed.Number;
                int aStart = a.Parsed.BitOffset, aEnd = a.Parsed.BitOffset + a.Parsed.BitWidth;
                int bStart = b.Parsed.BitOffset, bEnd = b.Parsed.BitOffset + b.Parsed.BitWidth;
                bool overlap = aStart < bEnd && bStart < aEnd;
                if (sameAddr && checkDuplicate)
                {
                    findings.Add(new ReviewFinding
                    {
                        RuleId = ReviewRuleIds.VarAddrDuplicate,
                        Severity = "error",
                        Location = $"Variable table {b.Var.Table}",
                        File = b.Var.Table + ".gvt",
                        Address = b.Parsed.Normalized,
                        Snippet = $"{a.Var.Table}.{a.Var.Name} ({a.Var.DataType}) = {a.Var.SoftElem}; {b.Var.Table}.{b.Var.Name} ({b.Var.DataType}) = {b.Var.SoftElem}",
                        Message = $"Duplicate soft-element address '{b.Parsed.Normalized}' used by {a.Var.Table}.{a.Var.Name} and {b.Var.Table}.{b.Var.Name}."
                    });
                }
                else if (overlap && checkOverlap && !sameAddr)
                {
                    findings.Add(new ReviewFinding
                    {
                        RuleId = ReviewRuleIds.VarAddrOverlap,
                        Severity = "error",
                        Location = $"Variable table {b.Var.Table}",
                        File = b.Var.Table + ".gvt",
                        Address = $"{b.Parsed.Normalized}..+{b.Parsed.BitWidth}bit",
                        Snippet = $"{a.Var.Table}.{a.Var.Name} ({a.Var.DataType}) = {a.Var.SoftElem}; {b.Var.Table}.{b.Var.Name} ({b.Var.DataType}) = {b.Var.SoftElem}",
                        Message = $"Address range of {b.Var.Table}.{b.Var.Name} ({b.Var.SoftElem}, {b.Parsed.BitWidth} bit) overlaps {a.Var.Table}.{a.Var.Name} ({a.Var.SoftElem}, {a.Parsed.BitWidth} bit)."
                    });
                }
            }
        }
    }

    private static void CheckFolderMapping(ProjectModel model, List<ReviewFinding> findings)
    {
        if (!model.FolderTxtFound)
        {
            findings.Add(new ReviewFinding
            {
                RuleId = ReviewRuleIds.FolderMismatch,
                Severity = "info",
                Location = "folder.txt",
                File = "folder.txt",
                Snippet = "",
                Message = "folder.txt was not found next to the project; HMI folder mapping could not be verified."
            });
            return;
        }
        var onDisk = new HashSet<string>(model.GvtTablesOnDisk, StringComparer.OrdinalIgnoreCase);
        var inHcp = new HashSet<string>(model.HcpGvtTables, StringComparer.OrdinalIgnoreCase);
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in model.FolderMap)
        {
            foreach (string table in kv.Value)
            {
                if (!listed.Add(table))
                {
                    findings.Add(new ReviewFinding
                    {
                        RuleId = ReviewRuleIds.FolderMismatch,
                        Severity = "warning",
                        Location = $"folder.txt / {kv.Key}",
                        File = "folder.txt",
                        Snippet = $"FOLDER {kv.Key} -> FILE {table}.gvt",
                        Message = $"Variable table '{table}' is assigned to more than one folder in folder.txt."
                    });
                }
                if (!onDisk.Contains(table))
                {
                    findings.Add(new ReviewFinding
                    {
                        RuleId = ReviewRuleIds.FolderMismatch,
                        Severity = "warning",
                        Location = $"folder.txt / {kv.Key}",
                        File = "folder.txt",
                        Snippet = $"FOLDER {kv.Key} -> FILE {table}.gvt",
                        Message = $"folder.txt assigns '{table}.gvt' to folder '{kv.Key}' but the file does not exist in the project directory."
                    });
                }
                else if (!inHcp.Contains(table))
                {
                    findings.Add(new ReviewFinding
                    {
                        RuleId = ReviewRuleIds.FolderMismatch,
                        Severity = "info",
                        Location = $"folder.txt / {kv.Key}",
                        File = "folder.txt",
                        Snippet = $"FOLDER {kv.Key} -> FILE {table}.gvt",
                        Message = $"'{table}.gvt' is listed in folder.txt but is not registered as a variable table in the .hcp project."
                    });
                }
            }
        }
        foreach (string table in model.GvtTablesOnDisk)
        {
            if (listed.Contains(table)) continue;
            findings.Add(new ReviewFinding
            {
                RuleId = ReviewRuleIds.FolderMismatch,
                Severity = "info",
                Location = "folder.txt",
                File = table + ".gvt",
                Snippet = $"{table}.gvt",
                Message = $"Variable table '{table}.gvt' exists on disk but is not assigned to any folder in folder.txt."
            });
        }
    }

    private static void CheckExpansion(ProjectModel model, List<ReviewFinding> findings, bool checkDuplicate, bool checkConflict)
    {
        var leafNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // leafName -> owner
        var bitOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // "AREA:bit" -> owner
        foreach (VariableModel v in model.Variables)
        {
            string owner = $"{v.Table}.{v.Name}";
            List<StructLayoutRules.Leaf> leaves = StructLayoutRules.ExpandVariable(model, v, out bool resolvable);
            bool hasBase = SoftElemRules.TryParse(v.SoftElem, v.DataType, out SoftElemRules.ParsedSoftElem baseAddr);

            foreach (StructLayoutRules.Leaf leaf in leaves)
            {
                if (checkDuplicate)
                {
                    if (leafNames.TryGetValue(leaf.Path, out string? prevOwner))
                    {
                        findings.Add(new ReviewFinding
                        {
                            RuleId = ReviewRuleIds.ExpansionDuplicate,
                            Severity = "error",
                            Location = $"Variable table {v.Table}",
                            File = v.Table + ".gvt",
                            Address = v.SoftElem,
                            Snippet = $"{owner} -> {leaf.Path}",
                            Message = $"Expanded leaf name '{leaf.Path}' collides with a leaf already produced by {prevOwner}."
                        });
                    }
                    else
                    {
                        leafNames[leaf.Path] = owner;
                    }
                }
                if (checkConflict && hasBase && resolvable)
                {
                    long startBit = (long)baseAddr.BitOffset + leaf.BitOffset;
                    for (int b = 0; b < Math.Max(1, leaf.BitWidth); b++)
                    {
                        string bitKey = baseAddr.Area + ":" + (startBit + b).ToString(CultureInfo.InvariantCulture);
                        if (bitOwners.TryGetValue(bitKey, out string? prev))
                        {
                            if (!prev.Equals(owner, StringComparison.OrdinalIgnoreCase))
                            {
                                findings.Add(new ReviewFinding
                                {
                                    RuleId = ReviewRuleIds.ExpansionAddrConflict,
                                    Severity = "error",
                                    Location = $"Variable table {v.Table}",
                                    File = v.Table + ".gvt",
                                    Address = $"{v.SoftElem} + {leaf.BitOffset}bit",
                                    Snippet = $"{owner} -> {leaf.Path}",
                                    Message = $"Expanded leaf '{leaf.Path}' of {owner} overlaps address bits already used by {prev} (bit offset {leaf.BitOffset})."
                                });
                            }
                            break; // one finding per leaf is enough
                        }
                        bitOwners[bitKey] = owner;
                    }
                }
            }
        }
    }
}

// ============================================================================
// verify_project evaluation + result assembly
// ============================================================================

public sealed class CheckResult
{
    public string Id { get; set; } = "";
    public bool Required { get; set; } = true;
    public string Status { get; set; } = "passed"; // passed | failed | skipped
    public string? Reason { get; set; }
    public JsonObject? Details { get; set; }
}

public sealed class VerificationSummary
{
    public bool Passed { get; set; }
    public int RequiredCount { get; set; }
    public int PassedCount { get; set; }
    public int FailedCount { get; set; }
    public int SkippedCount { get; set; }
    public List<string> PassedChecks { get; set; } = new();
    public List<string> FailedChecks { get; set; } = new();
    public List<string> SkippedChecks { get; set; } = new();
}

public sealed class VerifyOutcome
{
    public string ProjectPath { get; set; } = "";
    public string? BaselinePath { get; set; }
    public List<CheckResult> Checks { get; set; } = new();
    public JsonObject? Compile { get; set; }
    public JsonObject? Readback { get; set; }
    public JsonObject? BaselineDiff { get; set; }
    public List<ReviewFinding> Issues { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public JsonObject Evidence { get; set; } = new();
    public string? ReportPath { get; set; }
    public bool SourceUnchanged { get; set; } = true;
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public string Architecture { get; set; } = "";
}

public static class ProjectVerifyRules
{
    public static VerificationSummary Evaluate(IEnumerable<CheckResult> checks)
    {
        var list = checks.ToList();
        var summary = new VerificationSummary();
        foreach (CheckResult c in list)
        {
            if (c.Required) summary.RequiredCount++;
            if (c.Status == "passed")
            {
                summary.PassedCount++;
                summary.PassedChecks.Add(c.Id);
            }
            else if (c.Status == "failed")
            {
                summary.FailedCount++;
                summary.FailedChecks.Add(c.Id);
            }
            else
            {
                summary.SkippedCount++;
                if (c.Required) summary.SkippedChecks.Add(c.Id);
            }
        }
        // Any required check that failed OR was skipped makes the verification fail.
        summary.Passed = summary.FailedCount == 0 && summary.SkippedChecks.Count == 0 && summary.RequiredCount > 0;
        return summary;
    }

    public static JsonObject BuildResult(VerifyOutcome o)
    {
        VerificationSummary v = Evaluate(o.Checks);
        string code;
        if (v.FailedCount > 0) code = ProjectToolCodes.VerificationFailed;
        else if (v.SkippedChecks.Count > 0) code = ProjectToolCodes.VerificationIncomplete;
        else if (!o.SourceUnchanged) code = ProjectToolCodes.SourceModified;
        else code = ProjectToolCodes.Ok;
        bool ok = v.Passed && o.SourceUnchanged;

        var checksArr = new JsonArray();
        foreach (CheckResult c in o.Checks)
        {
            var node = new JsonObject
            {
                ["id"] = c.Id,
                ["required"] = c.Required,
                ["status"] = c.Status
            };
            if (!string.IsNullOrEmpty(c.Reason)) node["reason"] = c.Reason;
            if (c.Details != null) node["details"] = c.Details;
            checksArr.Add(node);
        }

        var issuesArr = new JsonArray();
        foreach (ReviewFinding f in o.Issues) issuesArr.Add(ProjectReviewRules.FindingToJson(f));

        var summary = new JsonObject
        {
            ["passed"] = v.Passed && o.SourceUnchanged,
            ["requiredChecks"] = v.RequiredCount,
            ["passedChecks"] = v.PassedCount,
            ["failedChecks"] = v.FailedCount,
            ["skippedChecks"] = v.SkippedCount,
            ["skippedRequiredChecks"] = v.SkippedChecks.Count,
            ["failedCheckIds"] = ProjectDiffRules.StringArray(v.FailedChecks),
            ["skippedCheckIds"] = ProjectDiffRules.StringArray(v.SkippedChecks),
            ["issueCount"] = o.Issues.Count,
            ["sourceUnchanged"] = o.SourceUnchanged,
            ["architecture"] = o.Architecture
        };

        var verification = new JsonObject
        {
            ["passed"] = v.Passed && o.SourceUnchanged,
            ["requiredCount"] = v.RequiredCount,
            ["passedCount"] = v.PassedCount,
            ["failedCount"] = v.FailedCount,
            ["skippedCount"] = v.SkippedCount,
            ["failedChecks"] = ProjectDiffRules.StringArray(v.FailedChecks),
            ["skippedChecks"] = ProjectDiffRules.StringArray(v.SkippedChecks),
            ["checks"] = checksArr
        };

        var result = new JsonObject
        {
            ["ok"] = ok,
            ["code"] = code,
            ["projectPath"] = o.ProjectPath,
            ["baselinePath"] = o.BaselinePath,
            ["warnings"] = ProjectDiffRules.StringArray(o.Warnings),
            ["summary"] = summary,
            ["evidence"] = o.Evidence,
            ["reportPath"] = o.ReportPath,
            ["verification"] = verification,
            ["compile"] = o.Compile ?? new JsonObject
            {
                ["status"] = "skipped",
                ["passed"] = false,
                ["reason"] = "Compilation was not requested or did not run."
            },
            ["readback"] = o.Readback ?? new JsonObject(),
            ["issues"] = issuesArr
        };
        if (o.BaselineDiff != null) result["baselineDiff"] = o.BaselineDiff;
        return result;
    }
}

// ============================================================================
// review_project result assembly
// ============================================================================

public sealed class ReviewOutcome
{
    public string ProjectPath { get; set; } = "";
    public List<ReviewFinding> Findings { get; set; } = new();
    public List<string> RulesEvaluated { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public JsonObject Evidence { get; set; } = new();
    public string? ReportPath { get; set; }
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public string Architecture { get; set; } = "";
}

public static class ProjectReviewReport
{
    public static JsonObject BuildResult(ReviewOutcome o)
    {
        var findingsArr = new JsonArray();
        foreach (ReviewFinding f in o.Findings) findingsArr.Add(ProjectReviewRules.FindingToJson(f));

        int errors = o.Findings.Count(f => f.Severity == "error");
        int warnings = o.Findings.Count(f => f.Severity == "warning");
        int infos = o.Findings.Count(f => f.Severity == "info");
        var byRule = new JsonObject();
        foreach (var g in o.Findings.GroupBy(f => f.RuleId).OrderBy(g => g.Key, StringComparer.Ordinal))
            byRule[g.Key] = g.Count();

        return new JsonObject
        {
            ["ok"] = true,
            ["code"] = ProjectToolCodes.Ok,
            ["projectPath"] = o.ProjectPath,
            ["warnings"] = ProjectDiffRules.StringArray(o.Warnings),
            ["summary"] = new JsonObject
            {
                ["findingCount"] = o.Findings.Count,
                ["errorCount"] = errors,
                ["warningCount"] = warnings,
                ["infoCount"] = infos,
                ["byRule"] = byRule,
                ["rulesEvaluated"] = ProjectDiffRules.StringArray(o.RulesEvaluated),
                ["architecture"] = o.Architecture,
                ["staticReviewDisclaimer"] = ProjectReviewRules.StaticReviewDisclaimer,
                ["autoFixApplied"] = false,
                ["projectModified"] = false
            },
            ["evidence"] = o.Evidence,
            ["reportPath"] = o.ReportPath,
            ["findings"] = findingsArr
        };
    }
}

// ============================================================================
// Shared HTML report renderer (JSON + HTML outputs for diff/verify/review)
// ============================================================================

public static class ProjectReportHtml
{
    // JsonNode.ToJsonString(options) requires a TypeInfoResolver when custom options are used (.NET 8+).
    private static readonly JsonSerializerOptions InlineJsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    public static string Render(string title, JsonObject result)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
        sb.Append("<title>").Append(H(title)).Append("</title>");
        sb.Append("<style>body{font-family:Segoe UI,Microsoft YaHei,sans-serif;margin:24px;color:#1f2937;background:#f8fafc}");
        sb.Append("h1{font-size:20px}h2{font-size:16px;margin-top:24px;border-bottom:1px solid #cbd5e1;padding-bottom:4px}");
        sb.Append("table{border-collapse:collapse;width:100%;margin:8px 0;background:#fff;font-size:12px}");
        sb.Append("th,td{border:1px solid #d1d5db;padding:4px 6px;text-align:left;vertical-align:top;word-break:break-all}");
        sb.Append("th{background:#e2e8f0}.kv td:first-child{width:260px;font-weight:600}");
        sb.Append(".err{color:#b91c1c}.warn{color:#b45309}.ok{color:#15803d}code{font-family:Consolas,monospace}");
        sb.Append("details{margin-top:16px}pre{background:#0f172a;color:#e2e8f0;padding:12px;overflow:auto;font-size:11px;border-radius:6px}</style></head><body>");
        sb.Append("<h1>").Append(H(title)).Append("</h1>");
        sb.Append("<p>generatedAtUtc: <code>").Append(H(DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)))
          .Append("</code> | toolVersion: <code>").Append(H(ProjectToolCodes.ToolVersion)).Append("</code></p>");

        if (result["ok"] is JsonNode okNode)
            sb.Append("<p>ok: <b class=\"").Append(okNode.GetValue<bool>() ? "ok" : "err").Append("\">").Append(okNode.GetValue<bool>() ? "true" : "false").Append("</b> | code: <code>").Append(H(result["code"]?.ToString() ?? "")).Append("</code></p>");

        if (result["summary"] is JsonObject summary)
        {
            sb.Append("<h2>Summary</h2><table class=\"kv\">");
            foreach (var kv in summary)
                sb.Append("<tr><td>").Append(H(kv.Key)).Append("</td><td>").Append(H(FormatNode(kv.Value))).Append("</td></tr>");
            sb.Append("</table>");
        }
        if (result["warnings"] is JsonArray warns && warns.Count > 0)
        {
            sb.Append("<h2>Warnings</h2><ul>");
            foreach (JsonNode? w in warns) sb.Append("<li>").Append(H(w?.ToString() ?? "")).Append("</li>");
            sb.Append("</ul>");
        }

        if (result["rawFilesChanged"] is JsonObject raw)
        {
            sb.Append("<h2>Raw file changes</h2>");
            AppendChangeTable(sb, "Added", raw["added"] as JsonArray);
            AppendChangeTable(sb, "Removed", raw["removed"] as JsonArray);
            AppendChangeTable(sb, "Modified", raw["modified"] as JsonArray);
        }
        if (result["semanticChanges"] is JsonObject sem)
        {
            sb.Append("<h2>Semantic changes</h2>");
            foreach (string kind in new[] { "added", "removed", "modified" })
            {
                if (sem[kind] is not JsonArray arr || arr.Count == 0) continue;
                sb.Append("<h3>").Append(H(kind)).Append(" (").Append(arr.Count).Append(")</h3>");
                sb.Append("<table><tr><th>scope</th><th>key</th><th>kind</th><th>changes</th></tr>");
                foreach (JsonNode? n in arr)
                {
                    if (n is not JsonObject o) continue;
                    sb.Append("<tr><td>").Append(H(o["scope"]?.ToString() ?? "")).Append("</td><td>").Append(H(o["key"]?.ToString() ?? ""))
                      .Append("</td><td>").Append(H(o["kind"]?.ToString() ?? "")).Append("</td><td>");
                    if (o["changes"] is JsonArray changes)
                    {
                        foreach (JsonNode? c in changes)
                        {
                            if (c is not JsonObject co) continue;
                            sb.Append("<div><code>").Append(H(co["field"]?.ToString() ?? ""))
                              .Append("</code>: <span class=\"err\">").Append(H(Trunc(co["before"]?.ToString(), 600)))
                              .Append("</span> &rarr; <span class=\"ok\">").Append(H(Trunc(co["after"]?.ToString(), 600))).Append("</span></div>");
                        }
                    }
                    else if (o["fields"] is JsonObject fields)
                    {
                        foreach (var f in fields)
                            sb.Append("<div><code>").Append(H(f.Key)).Append("</code> = ").Append(H(Trunc(f.Value?.ToString(), 600))).Append("</div>");
                    }
                    sb.Append("</td></tr>");
                }
                sb.Append("</table>");
            }
        }
        if (result["verification"] is JsonObject ver && ver["checks"] is JsonArray checks)
        {
            sb.Append("<h2>Verification checks</h2><table><tr><th>id</th><th>required</th><th>status</th><th>reason</th></tr>");
            foreach (JsonNode? n in checks)
            {
                if (n is not JsonObject c) continue;
                string status = c["status"]?.ToString() ?? "";
                string cls = status == "passed" ? "ok" : (status == "failed" ? "err" : "warn");
                sb.Append("<tr><td>").Append(H(c["id"]?.ToString() ?? "")).Append("</td><td>")
                  .Append(H(c["required"]?.ToString() ?? "")).Append("</td><td class=\"").Append(cls).Append("\">")
                  .Append(H(status)).Append("</td><td>").Append(H(c["reason"]?.ToString() ?? "")).Append("</td></tr>");
            }
            sb.Append("</table>");
        }
        if (result["compile"] is JsonObject comp)
        {
            sb.Append("<h2>Compile</h2><table class=\"kv\">");
            foreach (var kv in comp)
            {
                if (kv.Key == "diagnostics" && kv.Value is JsonArray) continue;
                sb.Append("<tr><td>").Append(H(kv.Key)).Append("</td><td>").Append(H(Trunc(FormatNode(kv.Value), 2000))).Append("</td></tr>");
            }
            sb.Append("</table>");
            if (comp["diagnostics"] is JsonArray diags && diags.Count > 0)
            {
                sb.Append("<table><tr><th>diagnostics</th></tr>");
                foreach (JsonNode? d in diags) sb.Append("<tr><td>").Append(H(d?.ToString() ?? "")).Append("</td></tr>");
                sb.Append("</table>");
            }
        }
        if (result["findings"] is JsonArray findings)
        {
            sb.Append("<h2>Findings (").Append(findings.Count).Append(")</h2>");
            sb.Append("<table><tr><th>ruleId</th><th>severity</th><th>location</th><th>file</th><th>line</th><th>address</th><th>snippet</th><th>message</th></tr>");
            foreach (JsonNode? n in findings)
            {
                if (n is not JsonObject f) continue;
                string sev = f["severity"]?.ToString() ?? "";
                string cls = sev == "error" ? "err" : (sev == "warning" ? "warn" : "");
                sb.Append("<tr><td>").Append(H(f["ruleId"]?.ToString() ?? "")).Append("</td><td class=\"").Append(cls).Append("\">")
                  .Append(H(sev)).Append("</td><td>").Append(H(f["location"]?.ToString() ?? "")).Append("</td><td>")
                  .Append(H(f["file"]?.ToString() ?? "")).Append("</td><td>").Append(H(f["line"]?.ToString() ?? ""))
                  .Append("</td><td>").Append(H(f["address"]?.ToString() ?? "")).Append("</td><td><code>")
                  .Append(H(Trunc(f["snippet"]?.ToString(), 300))).Append("</code></td><td>").Append(H(f["message"]?.ToString() ?? "")).Append("</td></tr>");
            }
            sb.Append("</table>");
        }

        sb.Append("<details><summary>Full JSON</summary><pre>")
          .Append(H(result.ToJsonString(IndentedJsonOptions)))
          .Append("</pre></details>");
        sb.Append("</body></html>");
        return sb.ToString();
    }

    private static void AppendChangeTable(StringBuilder sb, string label, JsonArray? arr)
    {
        if (arr == null || arr.Count == 0) return;
        sb.Append("<h3>").Append(H(label)).Append(" (").Append(arr.Count).Append(")</h3>");
        sb.Append("<table><tr><th>path</th><th>before</th><th>after</th></tr>");
        foreach (JsonNode? n in arr)
        {
            if (n is not JsonObject o) continue;
            string before = o["before"] is JsonObject b ? $"{b["sizeBytes"]} bytes / {b["sha256"]}" : (o["sha256"]?.ToString() ?? "");
            string after = o["after"] is JsonObject a ? $"{a["sizeBytes"]} bytes / {a["sha256"]}" : (o["sha256"]?.ToString() ?? "");
            sb.Append("<tr><td>").Append(H(o["path"]?.ToString() ?? "")).Append("</td><td>").Append(H(Trunc(before, 120)))
              .Append("</td><td>").Append(H(Trunc(after, 120))).Append("</td></tr>");
        }
        sb.Append("</table>");
    }

    private static string FormatNode(JsonNode? n)
    {
        if (n == null) return "";
        if (n is JsonValue v && v.TryGetValue<string>(out string? s)) return s;
        return n.ToJsonString(InlineJsonOptions);
    }

    private static string Trunc(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : s[..max] + "…";
    }

    private static string H(string? s) => (s ?? "")
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}
