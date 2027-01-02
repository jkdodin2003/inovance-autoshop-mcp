using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace InovanceAutoshop.Worker;

// ============================================================================
// P0-B transaction layer (pure managed code, unit-testable without AutoShop):
//  - error codes / tool write metadata (writeMode, allowed scopes, confirm)
//  - project scope resolution (.hcp file, project dir, .hcpp archive scope)
//  - change classification (source mutation vs artifact vs unexpected)
//  - per-project write lock, full backup + manifest + restore, plan store
//  - staged clone + file-level commit with rollback (no multi-file atomicity claim)
// ============================================================================

public static class TransactionCodes
{
    public const string ToolVersion = "1.4.0";
    public const string Ok = "OK";
    public const string InvalidProject = "INVALID_PROJECT";
    public const string InvalidArgument = "INVALID_ARGUMENT";
    public const string UnsupportedPath = "UNSUPPORTED_PATH";
    public const string ProjectLocked = "PROJECT_LOCKED";
    public const string ProjectInUse = "PROJECT_IN_USE_BY_AUTOSHOP";
    public const string PouNameConflict = "POU_NAME_CONFLICT";
    public const string ReplaceParametersRequired = "REPLACE_PARAMETERS_REQUIRED";
    public const string PlanNotFound = "PLAN_NOT_FOUND";
    public const string PlanExpired = "PLAN_EXPIRED";
    public const string PlanStale = "PLAN_STALE";
    public const string PlanAlreadyApplied = "PLAN_ALREADY_APPLIED";
    public const string ConfirmRequired = "CONFIRM_REQUIRED";
    public const string PrepareFailed = "PREPARE_FAILED";
    public const string UnexpectedSourceMutation = "UNEXPECTED_SOURCE_MUTATION";
    public const string VerificationFailed = "VERIFICATION_FAILED";
    public const string ApplyFailedRolledBack = "APPLY_FAILED_ROLLED_BACK";
    public const string ApplyFailedRollbackFailed = "APPLY_FAILED_ROLLBACK_FAILED";
    public const string BackupNotFound = "BACKUP_NOT_FOUND";
    public const string BackupMismatch = "BACKUP_MISMATCH";
    public const string BackupInsideSource = "BACKUP_INSIDE_SOURCE";
    public const string OutputExists = "OUTPUT_EXISTS";
    public const string OverwriteBackupFailed = "OVERWRITE_BACKUP_FAILED";
    public const string ArtifactWriteFailed = "ARTIFACT_WRITE_FAILED";
    public const string InternalError = "INTERNAL_ERROR";
}

public sealed class TransactionException : Exception
{
    public string Code { get; }
    public TransactionException(string code, string message) : base(message) { Code = code; }
}

// Tool-level failure with a machine-readable code that the worker dispatch surfaces as
// { ok:false, code, error } in addition to the plain error string.
public sealed class ToolErrorException : Exception
{
    public string Code { get; }
    public ToolErrorException(string code, string message) : base(message) { Code = code; }
}

// Opt-in backward compatibility for callers written against main before PR #2.
// With AUTOSHOP_LEGACY_COMPAT set to 1/true/yes/on (default off), the four tools that already
// existed on main (delete_variables, delete_pou, rename_pou, build_project on an existing target)
// accept an omitted `confirm` as confirmed. An explicit confirm=false is still rejected, and every
// tool introduced by PR #2 (convert_ladder_inplace, restore_backup, destructive apply_edit) keeps
// requiring confirm=true. compile_project and ST model series registration are not affected.
public static class LegacyCompatPolicy
{
    public const string EnvVar = "AUTOSHOP_LEGACY_COMPAT";

    private static readonly string[] ConfirmExemptTools =
    {
        "delete_variables", "delete_pou", "rename_pou", "build_project"
    };

    public static bool IsConfirmCompatEnabled() =>
        ParseEnabled(Environment.GetEnvironmentVariable(EnvVar));

    public static bool ParseEnabled(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string value = raw.Trim().ToLowerInvariant();
        return value is "1" or "true" or "yes" or "on";
    }

    public static bool IsLegacyConfirmExempt(string? tool) =>
        !string.IsNullOrEmpty(tool) &&
        ConfirmExemptTools.Contains(tool, StringComparer.OrdinalIgnoreCase);

    // Reads the `confirm` argument without conflating "omitted"/JSON null with a malformed value.
    // Missing or JSON null -> null (omitted); valid bool or "true"/"false" string -> the value;
    // any other type or string is an explicit reject (false), never a silent pass-through.
    public static bool? ParseConfirmArgument(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) return false;
        if (!args.TryGetProperty("confirm", out JsonElement arg)) return null;
        if (arg.ValueKind == JsonValueKind.Null) return null;
        return arg.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse((arg.GetString() ?? "").Trim(), out bool parsed) => parsed,
            _ => false
        };
    }

    // explicitConfirm is null when the caller omitted `confirm`; otherwise it is the parsed value.
    public static bool ResolveConfirm(string? tool, bool? explicitConfirm, bool compatEnabled)
    {
        if (explicitConfirm.HasValue) return explicitConfirm.Value;
        return compatEnabled && IsLegacyConfirmExempt(tool);
    }
}

// ---------------------------------------------------------------------------
// Machine-readable write metadata per tool (task book §3.4)
// ---------------------------------------------------------------------------

public sealed record WriteToolMeta(
    string Tool,
    string WriteMode,                 // sourceMutation | artifactOutput | newProject | buildOutput
    string AllowedInsideProject,      // never | conditional | always
    string[] AllowedArtifactGlobs,
    string[] AllowedSourceGlobs,
    bool RequiresConfirm);

public static class WriteToolCatalog
{
    // Project-domain files a source-mutating tool may touch. Temp/log/backup leftovers (.tmp, .bak, .log)
    // and files outside the project domain are intentionally absent -> UNEXPECTED_SOURCE_MUTATION.
    // AutoShop native-engine shapes: per-domain .data (EIP/etherCat/GL20/moduleCfg/dataLog), .svt system
    // variable tables (_SYS_*), .eipgvt, .qmt multi-axis cam table, .mon monitor, .tr trace, .cfg port/
    // modbus config, .idx instruction indexes, .crs cross table, .prg program, plus cross-ref metadata.
    public static readonly string[] SourceGlobs =
    {
        "*.hcp", "*.hcpp", "*.gvt", "*.gdt", "*.fbi", "*.fci", "*.stru", "*.enum",
        "*.ld", "*.st", "*.fb", "*.fc", "*.flib", "*.libtemp",
        "*.xml", "*.sdt", "*.ini", "*.csv", "*.am", "*.ab", "*.bin", "*.dat", "*.txt",
        "*.vi", "*.foid", "*.vid", "*.ecgvt",
        // Native cross-reference data the engine rewrites when variables/addresses change.
        "*.gdtx", "*.esi",
        // Native project-domain data files the engine creates/updates on open/save.
        "*.data", "*.svt", "*.eipgvt", "*.qmt", "*.mon", "*.tr", "*.cfg", "*.idx", "*.crs", "*.prg"
    };

    public static readonly string[] ArtifactGlobs = HmiOutputPolicy.AllowedArtifactGlobs;

    private static readonly string[] ConfirmTools =
    {
        "delete_variables", "delete_pou", "rename_pou", "convert_ladder_inplace"
    };

    private static readonly string[] SourceMutators =
    {
        "upsert_enums", "upsert_structs", "upsert_variables", "upsert_variable_data_values",
        "delete_variables", "write_ladder_il", "convert_ladder_inplace", "upsert_st_pou",
        "delete_pou", "rename_pou", "import_library", "configure_motion_axes", "configure_hardware"
    };

    private static readonly Dictionary<string, WriteToolMeta> Map = SourceMutators.ToDictionary(
        t => t,
        t => new WriteToolMeta(t, "sourceMutation", "never", Array.Empty<string>(), SourceGlobs, ConfirmTools.Contains(t)),
        StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyCollection<string> SourceMutatingTools => SourceMutators;
    public static IReadOnlyCollection<string> ConfirmRequiredTools => ConfirmTools;

    public static bool IsSourceMutator(string tool) => Map.ContainsKey(tool);

    public static WriteToolMeta Get(string tool)
    {
        if (!Map.TryGetValue(tool ?? "", out WriteToolMeta? meta))
            throw new TransactionException(TransactionCodes.InvalidArgument,
                $"INVALID_ARGUMENT: tool '{tool}' is not an allowed transactional write tool. Allowed: {string.Join(", ", SourceMutators)}.");
        return meta;
    }
}

public static class TransactionRules
{
    public static bool GlobMatch(string glob, string relPath) => HmiOutputPolicy.GlobMatch(glob, relPath);

    // Plans that consist only of convert_ladder_inplace operations can use the managed-only
    // readback on the long-lived worker (the isolated conversion child already verified each POU).
    public static bool PlanUsesManagedConvertReadback(IReadOnlyCollection<PlanOperation>? operations) =>
        operations != null && operations.Count > 0 &&
        operations.All(o => string.Equals(o.Tool, "convert_ladder_inplace", StringComparison.Ordinal));

    // Patterns without '/' match the file name at any depth; patterns with '/' match the relative path.
    public static bool MatchesAny(IEnumerable<string> globs, string relPath)
    {
        string rel = (relPath ?? "").Replace('\\', '/');
        int slash = rel.LastIndexOf('/');
        string name = slash >= 0 ? rel[(slash + 1)..] : rel;
        foreach (string g in globs)
        {
            if (string.IsNullOrWhiteSpace(g)) continue;
            if (g.Contains('/') ? GlobMatch(g, rel) : GlobMatch(g, name)) return true;
        }
        return false;
    }

    // ---- change classification ----
    public sealed class ChangeClassification
    {
        public List<FileChange> SourceChanged { get; } = new();
        public List<FileChange> ArtifactsCreated { get; } = new();
        public List<FileChange> ArtifactsOverwritten { get; } = new();
        public List<FileChange> ArtifactsDeleted { get; } = new();
        public List<FileChange> Unexpected { get; } = new();
        public List<FileChange> All { get; } = new();
        public bool HasUnexpected => Unexpected.Count > 0;
    }

    public static ChangeClassification Classify(FileDiff diff, IEnumerable<string> sourceGlobs, IEnumerable<string> artifactGlobs)
    {
        string[] sg = sourceGlobs.Where(g => !string.IsNullOrWhiteSpace(g)).ToArray();
        string[] ag = artifactGlobs.Where(g => !string.IsNullOrWhiteSpace(g)).ToArray();
        var cls = new ChangeClassification();
        void Handle(FileChange c)
        {
            cls.All.Add(c);
            bool isArtifact = MatchesAny(ag, c.RelativePath);
            bool isSource = MatchesAny(sg, c.RelativePath);
            switch (c.ChangeType)
            {
                case "added":
                    if (isArtifact) cls.ArtifactsCreated.Add(c);
                    else if (isSource) cls.SourceChanged.Add(c);
                    else cls.Unexpected.Add(c);
                    break;
                case "modified":
                    if (isArtifact) cls.ArtifactsOverwritten.Add(c);
                    else if (isSource) cls.SourceChanged.Add(c);
                    else cls.Unexpected.Add(c);
                    break;
                case "removed":
                    if (isArtifact) cls.ArtifactsDeleted.Add(c);
                    else if (isSource) cls.SourceChanged.Add(c);
                    else cls.Unexpected.Add(c);
                    break;
                default:
                    cls.Unexpected.Add(c);
                    break;
            }
        }
        foreach (var c in diff.Added) Handle(c);
        foreach (var c in diff.Modified) Handle(c);
        foreach (var c in diff.Removed) Handle(c);
        return cls;
    }

    // ---- expected vs actual comparison (apply_edit) ----
    public sealed class ChangeComparison
    {
        public List<FileChange> Extra { get; } = new();
        public List<FileChange> Missing { get; } = new();
        public List<FileChange> Mismatched { get; } = new();
        public bool IsExact => Extra.Count == 0 && Missing.Count == 0 && Mismatched.Count == 0;
    }

    public static ChangeComparison CompareExpected(IEnumerable<FileChange> expected, IEnumerable<FileChange> actual)
    {
        var cmp = new ChangeComparison();
        var exp = expected.ToList();
        var act = actual.ToList();
        string Key(FileChange c) => c.RelativePath.ToLowerInvariant() + "|" + c.ChangeType.ToLowerInvariant();
        var expByKey = exp.GroupBy(Key).ToDictionary(g => g.Key, g => g.First());
        var actByKey = act.GroupBy(Key).ToDictionary(g => g.Key, g => g.First());
        foreach (var c in act)
        {
            if (!expByKey.TryGetValue(Key(c), out FileChange? e)) { cmp.Extra.Add(c); continue; }
            if (!string.Equals(e.BeforeSha256 ?? "", c.BeforeSha256 ?? "", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(e.AfterSha256 ?? "", c.AfterSha256 ?? "", StringComparison.OrdinalIgnoreCase))
                cmp.Mismatched.Add(c);
        }
        foreach (var c in exp)
            if (!actByKey.ContainsKey(Key(c))) cmp.Missing.Add(c);
        return cmp;
    }

    // ---- scoped snapshots ----
    public static DirectorySnapshot FilterSnapshot(DirectorySnapshot full, Func<string, bool> include)
    {
        var snap = new DirectorySnapshot();
        foreach (var kv in full.Files)
            if (include(kv.Key)) snap.Files[kv.Key] = kv.Value;
        snap.TotalBytes = snap.Files.Values.Sum(f => f.SizeBytes);
        snap.Fingerprint = ProjectSnapshotRules.ComputeFingerprint(snap);
        return snap;
    }

    public static DirectorySnapshot CaptureScope(TransactionProjectScope scope, string dir)
    {
        DirectorySnapshot full = ProjectSnapshotRules.CaptureDirectory(dir);
        if (scope.Kind != "hcpp") return full;
        return FilterSnapshot(full, scope.MatchesScope);
    }

    // Resolves the staged .hcp inside a copied staging tree and returns the directory that really
    // holds the project. For a ".hcpp" scope the staged copy normally carries only the archive (the
    // "<stem>_project/" work dir is transient), so unpack the archive under the scope prefix first.
    // Callers must pass Path.GetDirectoryName(hcpPath) as ProjectDir -- not the copy root.
    public static string EnsureStagedHcp(TransactionProjectScope scope, string copyRoot)
    {
        string hcpRel = scope.StagedHcpRelativePath();
        string hcpPath = Path.Combine(copyRoot, hcpRel.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(hcpPath)) return hcpPath;
        if (scope.Kind == "hcpp")
        {
            string archive = Path.Combine(copyRoot, scope.HcppFileName);
            if (File.Exists(archive))
            {
                string workDir = Path.Combine(copyRoot, scope.ScopePrefix.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar));
                HcppContainer.Unpack(archive, workDir, out string? mainHcp, out _, out _);
                if (!string.IsNullOrEmpty(mainHcp) && File.Exists(mainHcp)) return mainHcp;
                string? anyHcp = Directory.Exists(workDir)
                    ? Directory.GetFiles(workDir, "*.hcp", SearchOption.TopDirectoryOnly).FirstOrDefault()
                    : null;
                if (anyHcp != null) return anyHcp;
            }
        }
        return hcpPath;
    }

    // When a ".hcpp" scope had no "<stem>_project/" work dir in the source, the staged tool run
    // unpacks the archive into that work dir and repacks the archive. The work dir is a transient
    // engine artifact of staging: if the archive was repacked, drop it so the transaction only
    // commits the archive instead of materialising ~200 work-dir files next to the source archive.
    public static void DropTransientHcppWorkDir(TransactionProjectScope scope, string stagingDir, DirectorySnapshot baseline)
    {
        if (scope.Kind != "hcpp") return;
        string prefix = scope.ScopePrefix;
        bool baselineHasWorkDir = baseline.Files.Keys.Any(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        if (baselineHasWorkDir) return;
        string workDir = Path.Combine(stagingDir, prefix.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(workDir)) return;
        string stagingArchive = Path.Combine(stagingDir, scope.HcppFileName);
        baseline.Files.TryGetValue(scope.HcppFileName, out FileFingerprint? oldArchive);
        bool archiveRepacked = oldArchive != null && File.Exists(stagingArchive) &&
            !string.Equals(ProjectSnapshotRules.ComputeSha256(stagingArchive), oldArchive.Sha256, StringComparison.OrdinalIgnoreCase);
        if (!archiveRepacked) return;
        StagingWorkspace.DeleteRoot(workDir);
    }

    public static string FingerprintOfFiles(IEnumerable<(string Rel, long Size, string Sha)> files)
    {
        var sb = new StringBuilder();
        foreach (var f in files.OrderBy(f => f.Rel, StringComparer.OrdinalIgnoreCase))
            sb.Append(f.Rel).Append('|').Append(f.Size).Append('|').Append(f.Sha).Append('\n');
        return ProjectSnapshotRules.ComputeSha256(Encoding.UTF8.GetBytes(sb.ToString()));
    }
}

// ---------------------------------------------------------------------------
// Project scope resolution
// ---------------------------------------------------------------------------

public sealed class TransactionProjectScope
{
    public string InputPath { get; init; } = "";
    public string RootDir { get; init; } = "";
    public string Kind { get; init; } = "";           // "hcp" | "directory" | "hcpp"
    public string HcpFileName { get; init; } = "";
    public string HcppFileName { get; init; } = "";
    public string ScopePrefix { get; init; } = "";     // hcpp: "<stem>_project/"

    public bool MatchesScope(string relPath)
    {
        if (Kind != "hcpp") return true;
        string rel = (relPath ?? "").Replace('\\', '/');
        return rel.Equals(HcppFileName, StringComparison.OrdinalIgnoreCase) ||
               rel.StartsWith(ScopePrefix, StringComparison.OrdinalIgnoreCase);
    }

    // Project path to hand to the worker handlers when running against a staging clone.
    public string StagedProjectPath(string stagingDir) => Kind == "hcpp"
        ? Path.Combine(stagingDir, HcppFileName)
        : Path.Combine(stagingDir, HcpFileName);

    // Relative location of the unpacked .hcp inside a staging/verify clone.
    public string StagedHcpRelativePath() => Kind == "hcpp"
        ? ScopePrefix + Path.GetFileNameWithoutExtension(HcppFileName) + ".hcp"
        : HcpFileName;
}

public static class TransactionScopeRules
{
    public static TransactionProjectScope Resolve(string? rawProjectPath)
    {
        PathCheckResult pc = ProjectPaths.ValidateProjectPath(rawProjectPath);
        if (!pc.Ok)
        {
            string code = pc.Code == ProjectToolCodes.UnsupportedPath ? TransactionCodes.UnsupportedPath : TransactionCodes.InvalidProject;
            throw new TransactionException(code, pc.Error ?? "INVALID_PROJECT: projectPath is not a valid AutoShop project.");
        }
        if (pc.Kind == "hcpp")
        {
            string file = Path.GetFileName(pc.FullPath);
            string stem = Path.GetFileNameWithoutExtension(file);
            return new TransactionProjectScope
            {
                InputPath = pc.FullPath,
                RootDir = pc.ProjectDir,
                Kind = "hcpp",
                HcppFileName = file,
                ScopePrefix = stem + "_project/"
            };
        }
        return new TransactionProjectScope
        {
            InputPath = pc.FullPath,
            RootDir = pc.ProjectDir,
            Kind = pc.Kind,
            HcpFileName = Path.GetFileName(pc.HcpPath)
        };
    }
}

// ---------------------------------------------------------------------------
// Staging workspace helpers
// ---------------------------------------------------------------------------

public static class StagingWorkspace
{
    public static string CreateRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "inovance-tx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    public static void DeleteRoot(string? root)
    {
        if (string.IsNullOrEmpty(root)) return;
        string full;
        try { full = Path.GetFullPath(root); }
        catch { return; }
        // Windows cannot delete a directory tree that contains the process current directory.
        // Native project sessions switch cwd into the staging clone, so step out before deleting;
        // otherwise files are removed but empty "project"/root shells stay behind (leftover temp dirs).
        try
        {
            string cur = Directory.GetCurrentDirectory();
            if (ProjectPaths.IsInside(cur, full))
                Directory.SetCurrentDirectory(Path.GetTempPath());
        }
        catch { }
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!Directory.Exists(full)) return;
                Directory.Delete(full, recursive: true);
                return;
            }
            catch
            {
                if (attempt < 2) Thread.Sleep(60);
            }
        }
        // Last resort: remove empty shells bottom-up so no empty "<temp>/inovance-tx-*" dirs linger.
        try
        {
            if (!Directory.Exists(full)) return;
            foreach (string dir in Directory.GetDirectories(full, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
            {
                try { Directory.Delete(dir, recursive: false); } catch { }
            }
            Directory.Delete(full, recursive: false);
        }
        catch { }
    }

    // Enumerates files without descending into junctions / symlinked directories.
    public static IEnumerable<string> EnumerateFilesNoLinks(string rootDir)
    {
        string root = ProjectPaths.Normalize(rootDir);
        if (!Directory.Exists(root)) yield break;
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly).ToList(); }
            catch { continue; }
            foreach (string f in files) yield return f;
            IEnumerable<string> subs;
            try { subs = Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly).ToList(); }
            catch { continue; }
            foreach (string sub in subs)
            {
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }
                stack.Push(sub);
            }
        }
    }

    public static void CopyDirectory(string srcDir, string dstDir, Func<string, bool>? includeRel = null)
    {
        string srcRoot = ProjectPaths.Normalize(srcDir);
        Directory.CreateDirectory(dstDir);
        foreach (string file in EnumerateFilesNoLinks(srcRoot))
        {
            string rel = Path.GetRelativePath(srcRoot, file).Replace('\\', '/');
            if (rel.StartsWith("../", StringComparison.Ordinal) || rel.Equals("..", StringComparison.Ordinal)) continue;
            if (includeRel != null && !includeRel(rel)) continue;
            string target = Path.Combine(dstDir, rel.Replace('/', Path.DirectorySeparatorChar));
            string? parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.Copy(file, target, overwrite: true);
        }
    }

    public static string CloneScope(TransactionProjectScope scope, string stagingRoot, string subDirName = "project")
    {
        string dst = Path.Combine(stagingRoot, subDirName);
        CopyDirectory(scope.RootDir, dst, scope.MatchesScope);
        return dst;
    }
}

// ---------------------------------------------------------------------------
// Per-project write lock (lock file keyed by canonical project root)
// ---------------------------------------------------------------------------

public sealed class ProjectWriteLock : IDisposable
{
    public string LockPath { get; }
    private FileStream? _stream;

    private ProjectWriteLock(string lockPath, FileStream stream)
    {
        LockPath = lockPath;
        _stream = stream;
    }

    // Lock identity must be the real (link/junction-resolved) canonical project directory so that a
    // junction alias and the real path contend for the same lock.
    public static string LockKey(string projectRootDir)
    {
        string norm = ProjectPaths.Normalize(projectRootDir);
        string real = PathEscapeRules.TryRealPath(norm) ?? norm;
        return ProjectSnapshotRules.ComputeSha256(Encoding.UTF8.GetBytes(real.ToLowerInvariant()))[..16];
    }

    public static TimeSpan DefaultStaleAfter => TimeSpan.FromMinutes(10);

    public static ProjectWriteLock? TryAcquire(string locksDir, string projectRootDir, string owner, out string? error, TimeSpan? staleAfter = null) =>
        TryAcquireEx(locksDir, projectRootDir, owner, probeFiles: null, out error, out _, staleAfter);

    // Same as TryAcquire, but also probes project files (.hcp/.hcpp) for an external exclusive lock
    // (for example AutoShop IDE holding the project open) and reports a machine-readable errorCode.
    public static ProjectWriteLock? TryAcquireEx(
        string locksDir,
        string projectRootDir,
        string owner,
        IEnumerable<string>? probeFiles,
        out string? error,
        out string? errorCode,
        TimeSpan? staleAfter = null)
    {
        error = null;
        errorCode = null;
        if (TryDetectExternalLock(probeFiles, out string? lockedFile))
        {
            errorCode = TransactionCodes.ProjectInUse;
            error = $"PROJECT_IN_USE_BY_AUTOSHOP: project file '{lockedFile}' is exclusively locked by another process (AutoShop IDE is likely open on this project). Close the project in AutoShop and retry; no source file was modified.";
            return null;
        }

        string locksRoot = Path.GetFullPath(locksDir);
        Directory.CreateDirectory(locksRoot);
        string projectKey = ProjectPaths.Normalize(projectRootDir);
        string path = Path.Combine(locksRoot, LockKey(projectKey) + ".lock");
        TimeSpan stale = staleAfter ?? DefaultStaleAfter;
        error = null;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                try
                {
                    var payload = JsonSerializer.Serialize(new
                    {
                        pid = Environment.ProcessId,
                        createdAtUtc = DateTime.UtcNow.ToString("o"),
                        owner,
                        projectDir = projectKey
                    });
                    byte[] bytes = Encoding.UTF8.GetBytes(payload);
                    fs.SetLength(0);
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush();
                }
                catch
                {
                    try { fs.Dispose(); } catch { }
                    throw;
                }
                return new ProjectWriteLock(path, fs);
            }
            catch (IOException)
            {
                bool staleLock = false;
                try
                {
                    if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > stale)
                        staleLock = true;
                }
                catch { }
                if (staleLock)
                {
                    try { File.Delete(path); } catch { }
                    continue;
                }
                if (attempt < 2)
                {
                    Thread.Sleep(30);
                    continue;
                }
                errorCode = TransactionCodes.ProjectLocked;
                error = $"PROJECT_LOCKED: project '{projectKey}' is locked by another write transaction (lock file: {path}). Retry after it finishes; stale locks older than {stale.TotalMinutes:0} minutes are cleaned automatically.";
                return null;
            }
            catch (UnauthorizedAccessException ex)
            {
                errorCode = TransactionCodes.ProjectLocked;
                error = $"PROJECT_LOCKED: cannot acquire write lock '{path}': {ex.Message}";
                return null;
            }
        }
        errorCode = TransactionCodes.ProjectLocked;
        error = $"PROJECT_LOCKED: could not acquire write lock for '{projectKey}'.";
        return null;
    }

    private static bool TryDetectExternalLock(IEnumerable<string>? probeFiles, out string? lockedFile)
    {
        lockedFile = null;
        if (probeFiles == null) return false;
        foreach (string raw in probeFiles.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string path;
            try { path = Path.GetFullPath(raw); }
            catch { continue; }
            if (!File.Exists(path)) continue;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            catch (IOException) when (File.Exists(path))
            {
                lockedFile = path;
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                // Permission problems are not IDE locks; let the normal write path report them.
            }
        }
        return false;
    }

    public void Dispose()
    {
        try { _stream?.Dispose(); } catch { }
        _stream = null;
        try { if (File.Exists(LockPath)) File.Delete(LockPath); } catch { }
    }
}

// ---------------------------------------------------------------------------
// Backup store: full scoped copy + manifest (hashes) + verify + restore
// ---------------------------------------------------------------------------

public sealed class BackupFileInfo
{
    public string RelativePath { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = "";
}

public sealed class BackupManifest
{
    public string BackupId { get; set; } = "";
    public string BackupPath { get; set; } = "";
    public string ProjectDir { get; set; } = "";
    public string Label { get; set; } = "";
    public string Tool { get; set; } = "";
    public string ToolVersion { get; set; } = "";
    public string CreatedUtc { get; set; } = "";
    public string ProjectFingerprint { get; set; } = "";
    public int FileCount { get; set; }
    public long TotalBytes { get; set; }
    public List<BackupFileInfo> Files { get; set; } = new();
}

public static class ProjectBackupStore
{
    public const string ManifestFileName = "manifest.json";

    public static BackupManifest Create(string backupsRoot, string sourceRootDir, Func<string, bool>? includeRel, string label, string tool, string? manifestProjectDir = null)
    {
        string srcRoot = ProjectPaths.Normalize(sourceRootDir);
        var files = new List<string>();
        foreach (string file in StagingWorkspace.EnumerateFilesNoLinks(srcRoot))
        {
            string rel = Path.GetRelativePath(srcRoot, file).Replace('\\', '/');
            if (includeRel != null && !includeRel(rel)) continue;
            files.Add(file);
        }
        return CreateCore(backupsRoot, srcRoot, files, label, tool, manifestProjectDir ?? srcRoot);
    }

    // Backs up exactly the transaction scope of a project: for ".hcpp" that is the archive file at
    // the scope root plus the sibling "<stem>_project/" work directory (if present); for .hcp /
    // directory scopes it is the whole project directory. The manifest ProjectDir is scope.RootDir,
    // i.e. the same value restore_backup resolves from the projectPath, so a build pre-backup can
    // be restored through the normal restore path.
    public static BackupManifest CreateScope(string backupsRoot, TransactionProjectScope scope, string label, string tool)
    {
        string root = ProjectPaths.Normalize(scope.RootDir);
        var files = new List<string>();
        if (scope.Kind == "hcpp")
        {
            string archive = Path.Combine(root, scope.HcppFileName);
            if (File.Exists(archive)) files.Add(archive);
            string prefix = scope.ScopePrefix.TrimEnd('/');
            string workDir = Path.Combine(root, prefix.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(workDir))
            {
                foreach (string f in StagingWorkspace.EnumerateFilesNoLinks(workDir))
                {
                    string rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                    if (scope.MatchesScope(rel)) files.Add(f);
                }
            }
        }
        else
        {
            files.AddRange(StagingWorkspace.EnumerateFilesNoLinks(root));
        }
        return CreateCore(backupsRoot, root, files, label, tool, root);
    }

    private static BackupManifest CreateCore(string backupsRoot, string srcRoot, IEnumerable<string> files, string label, string tool, string manifestProjectDir)
    {
        string root = Path.GetFullPath(backupsRoot);
        Directory.CreateDirectory(root);
        string id = "bk-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8];
        string dir = Path.Combine(root, id);
        Directory.CreateDirectory(dir);

        var manifest = new BackupManifest
        {
            BackupId = id,
            BackupPath = dir,
            ProjectDir = ProjectPaths.Normalize(manifestProjectDir),
            Label = label,
            Tool = tool,
            ToolVersion = TransactionCodes.ToolVersion,
            CreatedUtc = DateTime.UtcNow.ToString("o")
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            string rel = Path.GetRelativePath(srcRoot, file).Replace('\\', '/');
            if (!seen.Add(rel)) continue;
            string target = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
            string? parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.Copy(file, target, overwrite: true);
            var fi = new FileInfo(target);
            manifest.Files.Add(new BackupFileInfo
            {
                RelativePath = rel,
                SizeBytes = fi.Length,
                Sha256 = ProjectSnapshotRules.ComputeSha256(target)
            });
        }
        manifest.Files = manifest.Files.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
        manifest.FileCount = manifest.Files.Count;
        manifest.TotalBytes = manifest.Files.Sum(f => f.SizeBytes);
        manifest.ProjectFingerprint = TransactionRules.FingerprintOfFiles(manifest.Files.Select(f => (f.RelativePath, f.SizeBytes, f.Sha256)));
        File.WriteAllText(Path.Combine(dir, ManifestFileName), JsonSerializer.Serialize(manifest, StoreJson.Options), new UTF8Encoding(false));
        return manifest;
    }

    public static BackupManifest LoadManifestAt(string backupDir)
    {
        string manifestPath = Path.Combine(backupDir, ManifestFileName);
        if (!File.Exists(manifestPath))
            throw new TransactionException(TransactionCodes.BackupNotFound, $"BACKUP_NOT_FOUND: backup manifest missing: {manifestPath}");
        try
        {
            BackupManifest? m = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(manifestPath), StoreJson.Options);
            if (m == null || string.IsNullOrWhiteSpace(m.BackupId) || m.Files == null)
                throw new TransactionException(TransactionCodes.BackupMismatch, $"BACKUP_MISMATCH: invalid backup manifest: {manifestPath}");
            m.BackupPath = backupDir;
            return m;
        }
        catch (TransactionException) { throw; }
        catch (Exception ex)
        {
            throw new TransactionException(TransactionCodes.BackupMismatch, $"BACKUP_MISMATCH: cannot read backup manifest '{manifestPath}': {ex.Message}");
        }
    }

    public static (string Dir, BackupManifest Manifest) FindAndVerify(string backupsRoot, string backupId)
    {
        string bid = (backupId ?? "").Trim();
        if (bid.Length == 0 || bid is "." or ".." || !Regex.IsMatch(bid, "^[A-Za-z0-9._-]+$"))
            throw new TransactionException(TransactionCodes.BackupNotFound, $"BACKUP_NOT_FOUND: invalid backupId '{backupId}'.");
        string root = Path.GetFullPath(backupsRoot);
        string candidate = Path.Combine(root, bid);
        string dir = File.Exists(Path.Combine(candidate, ManifestFileName)) ? candidate : "";
        if (dir.Length == 0 && Directory.Exists(root))
        {
            foreach (string sub in Directory.EnumerateDirectories(root))
            {
                string mp = Path.Combine(sub, ManifestFileName);
                if (!File.Exists(mp)) continue;
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(mp));
                    if (doc.RootElement.TryGetProperty("BackupId", out JsonElement id) && string.Equals(id.GetString(), bid, StringComparison.OrdinalIgnoreCase))
                    {
                        dir = sub;
                        break;
                    }
                }
                catch { }
            }
        }
        if (dir.Length == 0)
            throw new TransactionException(TransactionCodes.BackupNotFound, $"BACKUP_NOT_FOUND: no backup '{backupId}' under {root}.");
        BackupManifest manifest = LoadManifestAt(dir);
        VerifyBackupIntegrity(dir, manifest);
        return (dir, manifest);
    }

    public static void VerifyBackupIntegrity(string backupDir, BackupManifest manifest)
    {
        var problems = new List<string>();
        foreach (BackupFileInfo f in manifest.Files)
        {
            string p = Path.Combine(backupDir, f.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(p)) { problems.Add($"missing:{f.RelativePath}"); continue; }
            var fi = new FileInfo(p);
            if (fi.Length != f.SizeBytes) { problems.Add($"size:{f.RelativePath}"); continue; }
            if (!string.Equals(ProjectSnapshotRules.ComputeSha256(p), f.Sha256, StringComparison.OrdinalIgnoreCase))
                problems.Add($"sha256:{f.RelativePath}");
        }
        string recomputed = TransactionRules.FingerprintOfFiles(manifest.Files.Select(f => (f.RelativePath, f.SizeBytes, f.Sha256)));
        if (!string.Equals(recomputed, manifest.ProjectFingerprint, StringComparison.OrdinalIgnoreCase))
            problems.Add("fingerprint");
        if (manifest.Files.Count != manifest.FileCount)
            problems.Add("fileCount");
        if (problems.Count > 0)
            throw new TransactionException(TransactionCodes.BackupMismatch,
                $"BACKUP_MISMATCH: backup '{manifest.BackupId}' failed integrity check ({string.Join(", ", problems.Take(8))}{(problems.Count > 8 ? ", ..." : "")}).");
    }

    // Restores the target root to exactly the manifest file set (files in scope only).
    public sealed class RestoreOutcome
    {
        public List<string> Restored { get; } = new();
        public List<string> Removed { get; } = new();
        public List<string> Added { get; } = new();
    }

    public static RestoreOutcome RestoreInto(string backupDir, BackupManifest manifest, string targetRootDir, DirectorySnapshot currentScopeSnapshot)
    {
        string targetRoot = TransactionPathUtil.Normalize(targetRootDir);
        var outcome = new RestoreOutcome();
        var desired = manifest.Files.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);

        // 1) remove files that are not part of the backup (files created after the backup).
        foreach (var kv in currentScopeSnapshot.Files)
        {
            if (desired.ContainsKey(kv.Key)) continue;
            string p = Path.Combine(targetRoot, kv.Key.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(p))
            {
                File.Delete(p);
                outcome.Removed.Add(kv.Key);
            }
            TryRemoveEmptyParents(targetRoot, Path.GetDirectoryName(p));
        }

        // 2) restore missing / changed files from backup.
        foreach (BackupFileInfo f in manifest.Files)
        {
            string target = Path.Combine(targetRoot, f.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            currentScopeSnapshot.Files.TryGetValue(f.RelativePath, out FileFingerprint? cur);
            bool missing = cur == null || !File.Exists(target);
            bool changed = cur != null && !string.Equals(cur.Sha256, f.Sha256, StringComparison.OrdinalIgnoreCase);
            if (!missing && !changed) continue;
            string src = Path.Combine(backupDir, f.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(src))
                throw new TransactionException(TransactionCodes.BackupMismatch, $"BACKUP_MISMATCH: backup file missing during restore: {f.RelativePath}");
            string? parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            AtomicCopy(src, target);
            if (missing) outcome.Added.Add(f.RelativePath);
            else outcome.Restored.Add(f.RelativePath);
        }
        return outcome;
    }

    public static void AtomicCopy(string srcFile, string dstFile)
    {
        string? parent = Path.GetDirectoryName(dstFile);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        string tmp = dstFile + ".tx-tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.Copy(srcFile, tmp, overwrite: true);
            File.Move(tmp, dstFile, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static void TryRemoveEmptyParents(string rootDir, string? dir)
    {
        try
        {
            string root = TransactionPathUtil.Normalize(rootDir);
            string cur = dir ?? "";
            while (!string.IsNullOrEmpty(cur) && cur.Length > root.Length && Directory.Exists(cur))
            {
                if (Directory.EnumerateFileSystemEntries(cur).Any()) break;
                Directory.Delete(cur);
                cur = Path.GetDirectoryName(cur) ?? "";
            }
        }
        catch { }
    }
}

public static class TransactionPathUtil
{
    public static string Normalize(string path)
    {
        string full = System.IO.Path.GetFullPath((path ?? "").Trim());
        string root = System.IO.Path.GetPathRoot(full) ?? "";
        if (full.Length > root.Length)
            full = full.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        return full;
    }
}

// ---------------------------------------------------------------------------
// Plan store + transaction paths
// ---------------------------------------------------------------------------

public static class StoreJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };
}

public sealed class PlanOperation
{
    public string Tool { get; set; } = "";
    public string ArgsJson { get; set; } = "{}";
}

public sealed class TransactionPlan
{
    public string PlanId { get; set; } = "";
    public string State { get; set; } = "prepared"; // prepared | applied
    public string CreatedUtc { get; set; } = "";
    public string ExpiresAtUtc { get; set; } = "";
    public string ToolVersion { get; set; } = TransactionCodes.ToolVersion;
    public string ProjectPath { get; set; } = "";
    public string ProjectDir { get; set; } = "";
    public string ProjectKind { get; set; } = "";
    public string WriteMode { get; set; } = "sourceMutation";
    public List<PlanOperation> Operations { get; set; } = new();
    public List<string> AllowedSourceGlobs { get; set; } = new();
    public List<string> AllowedArtifactGlobs { get; set; } = new();
    public List<FileChange> ExpectedChanges { get; set; } = new();
    public List<string> ExpectedChangedFiles { get; set; } = new();
    public List<string> ExpectedArtifacts { get; set; } = new();
    public string? BackupId { get; set; }
    public string? BackupPath { get; set; }
    public string? BackupRoot { get; set; }
    public string BaseFingerprint { get; set; } = "";
    public int BaseFileCount { get; set; }
    public bool Destructive { get; set; }
    public bool RequiresConfirm { get; set; }
    public bool AllowDestructive { get; set; }
    public bool Verify { get; set; } = true;
    public bool Compile { get; set; }
    public string? SemanticChangesJson { get; set; }
    public string? VerificationSummary { get; set; }
    public List<string> Warnings { get; set; } = new();
    public string? AppliedUtc { get; set; }
    public string? AfterFingerprint { get; set; }
    public string? CommitLogPath { get; set; }
    public string? ApplyChangedFilesJson { get; set; }
}

public sealed class TransactionStore
{
    public string RootDir { get; }
    public string PlansDir => System.IO.Path.Combine(RootDir, "plans");
    public string BackupsDir => System.IO.Path.Combine(RootDir, "backups");
    public string LocksDir => System.IO.Path.Combine(RootDir, "locks");
    public string CommitsDir => System.IO.Path.Combine(RootDir, "commits");

    public TransactionStore(string? rootDir = null)
    {
        if (!string.IsNullOrWhiteSpace(rootDir))
        {
            RootDir = System.IO.Path.GetFullPath(rootDir!);
        }
        else
        {
            string? env = Environment.GetEnvironmentVariable("AUTOSHOP_TX_HOME");
            RootDir = !string.IsNullOrWhiteSpace(env)
                ? System.IO.Path.GetFullPath(env!.Trim())
                : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InovanceAutoshopMcp");
        }
    }

    // Backup root must stay outside the source project root (task book §3.4).
    public string ResolveBackupRoot(string? requested, string projectRootDir)
    {
        string root;
        if (string.IsNullOrWhiteSpace(requested))
        {
            root = BackupsDir;
        }
        else
        {
            string raw = requested!.Trim();
            if (ProjectPaths.IsUncOrDevicePath(raw))
                throw new TransactionException(TransactionCodes.UnsupportedPath, $"UNSUPPORTED_PATH: UNC/device backupRoot is not supported: {raw}");
            if (ProjectPaths.HasInvalidPathChars(raw))
                throw new TransactionException(TransactionCodes.InvalidArgument, $"INVALID_ARGUMENT: backupRoot contains invalid path characters: {raw}");
            try { root = System.IO.Path.GetFullPath(raw); }
            catch (Exception ex)
            {
                throw new TransactionException(TransactionCodes.InvalidArgument, $"INVALID_ARGUMENT: backupRoot is not a valid path ({ex.Message}): {raw}");
            }
        }
        if (ProjectPaths.IsInside(root, projectRootDir) || PathEscapeRules.ResolvesInside(root, projectRootDir))
            throw new TransactionException(TransactionCodes.BackupInsideSource, $"BACKUP_INSIDE_SOURCE: backupRoot must be outside the source project directory ({projectRootDir}): {root}");
        Directory.CreateDirectory(root);
        return root;
    }

    public void SavePlan(TransactionPlan plan)
    {
        Directory.CreateDirectory(PlansDir);
        string path = PlanPath(plan.PlanId);
        string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, JsonSerializer.Serialize(plan, StoreJson.Options), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    public TransactionPlan LoadPlan(string planId)
    {
        if (string.IsNullOrWhiteSpace(planId) || !Regex.IsMatch(planId.Trim(), "^plan-[A-Za-z0-9-]+$"))
            throw new TransactionException(TransactionCodes.PlanNotFound, $"PLAN_NOT_FOUND: invalid planId '{planId}'.");
        string path = PlanPath(planId.Trim());
        if (!File.Exists(path))
            throw new TransactionException(TransactionCodes.PlanNotFound, $"PLAN_NOT_FOUND: plan '{planId}' was not found (cancelled, applied or never created).");
        try
        {
            TransactionPlan? plan = JsonSerializer.Deserialize<TransactionPlan>(File.ReadAllText(path), StoreJson.Options);
            if (plan == null) throw new TransactionException(TransactionCodes.PlanNotFound, $"PLAN_NOT_FOUND: unreadable plan '{planId}'.");
            return plan;
        }
        catch (TransactionException) { throw; }
        catch (Exception ex)
        {
            throw new TransactionException(TransactionCodes.PlanNotFound, $"PLAN_NOT_FOUND: unreadable plan '{planId}': {ex.Message}");
        }
    }

    public void DeletePlan(string planId)
    {
        string path = PlanPath(planId.Trim());
        if (File.Exists(path)) File.Delete(path);
    }

    public string WriteCommitLog(string prefix, object payload)
    {
        Directory.CreateDirectory(CommitsDir);
        string id = prefix + "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8];
        string path = System.IO.Path.Combine(CommitsDir, id + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(payload, StoreJson.Options), new UTF8Encoding(false));
        return path;
    }

    private string PlanPath(string planId) => System.IO.Path.Combine(PlansDir, planId + ".json");
}

// ---------------------------------------------------------------------------
// File-level commit from staging to target with rollback from backup
// ---------------------------------------------------------------------------

public sealed class CommitResult
{
    public bool Ok { get; set; }
    public List<string> AppliedFiles { get; set; } = new();
    public bool RolledBack { get; set; }
    public bool RollbackFailed { get; set; }
    public string? Error { get; set; }
    public string? FailedStep { get; set; }
    public string? FailedFile { get; set; }
}

public static class TransactionCommitter
{
    // Applies planned changes (diff between baseline and staging) to targetRoot with per-file temp+replace.
    // No multi-file atomicity is claimed: on any failure the target is restored from backupDir and compared
    // against baselineSnapshot.
    public static CommitResult Commit(
        TransactionProjectScope scope,
        string stagingDir,
        string targetRootDir,
        string backupDir,
        DirectorySnapshot baselineSnapshot,
        FileDiff diff,
        Action<string, string>? faultInjector = null)
    {
        string stagingRoot = TransactionPathUtil.Normalize(stagingDir);
        string targetRoot = TransactionPathUtil.Normalize(targetRootDir);
        string backupRoot = TransactionPathUtil.Normalize(backupDir);
        var res = new CommitResult();
        var ops = new List<(string Kind, string Rel)>();
        foreach (var c in diff.Added) ops.Add(("added", c.RelativePath));
        foreach (var c in diff.Modified) ops.Add(("modified", c.RelativePath));
        foreach (var c in diff.Removed) ops.Add(("removed", c.RelativePath));

        foreach (var op in ops)
        {
            try
            {
                faultInjector?.Invoke(op.Kind, op.Rel);
                string targetPath = Path.Combine(targetRoot, op.Rel.Replace('/', Path.DirectorySeparatorChar));
                if (!ProjectPaths.IsInside(targetPath, targetRoot))
                    throw new IOException($"Refusing to write outside the project root: {op.Rel}");
                switch (op.Kind)
                {
                    case "removed":
                        if (File.Exists(targetPath)) File.Delete(targetPath);
                        ProjectBackupStore.TryRemoveEmptyParents(targetRoot, Path.GetDirectoryName(targetPath));
                        break;
                    default:
                        string srcPath = Path.Combine(stagingRoot, op.Rel.Replace('/', Path.DirectorySeparatorChar));
                        if (!File.Exists(srcPath))
                            throw new FileNotFoundException($"Staged file missing: {op.Rel}");
                        ProjectBackupStore.AtomicCopy(srcPath, targetPath);
                        break;
                }
                res.AppliedFiles.Add(op.Rel);
            }
            catch (Exception ex)
            {
                res.Error = ex.Message;
                res.FailedStep = op.Kind;
                res.FailedFile = op.Rel;
                Rollback(res, ops, targetRoot, backupRoot, baselineSnapshot, scope);
                return res;
            }
        }
        res.Ok = true;
        return res;
    }

    private static void Rollback(CommitResult res, List<(string Kind, string Rel)> ops, string targetRoot, string backupRoot, DirectorySnapshot baseline, TransactionProjectScope scope)
    {
        try
        {
            var applied = new HashSet<string>(res.AppliedFiles, StringComparer.OrdinalIgnoreCase);
            // Reverse order: undoes creates/moves before deletes.
            for (int i = ops.Count - 1; i >= 0; i--)
            {
                var op = ops[i];
                if (!applied.Contains(op.Rel)) continue;
                string targetPath = Path.Combine(targetRoot, op.Rel.Replace('/', Path.DirectorySeparatorChar));
                if (op.Kind == "added")
                {
                    if (File.Exists(targetPath)) File.Delete(targetPath);
                    ProjectBackupStore.TryRemoveEmptyParents(targetRoot, Path.GetDirectoryName(targetPath));
                }
                else
                {
                    string bakPath = Path.Combine(backupRoot, op.Rel.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(bakPath))
                        throw new FileNotFoundException($"Backup file missing during rollback: {op.Rel}");
                    ProjectBackupStore.AtomicCopy(bakPath, targetPath);
                }
            }
            DirectorySnapshot after = TransactionRules.CaptureScope(scope, targetRoot);
            bool same = string.Equals(after.Fingerprint, baseline.Fingerprint, StringComparison.OrdinalIgnoreCase)
                        && after.Files.Count == baseline.Files.Count;
            res.RolledBack = same;
            res.RollbackFailed = !same;
        }
        catch (Exception ex)
        {
            res.RolledBack = false;
            res.RollbackFailed = true;
            res.Error = (res.Error ?? "") + " | rollback failed: " + ex.Message;
        }
    }
}

// ---------------------------------------------------------------------------
// Artifact output helper (artifactOutput tools: export_hmi_variables / reports)
// - existing target requires overwrite=true (OUTPUT_EXISTS otherwise)
// - overwriting backs up the old artifact first (OVERWRITE_BACKUP_FAILED if that fails)
// - atomic temp+replace, before/after sha256 + size recorded in an artifact manifest
// ---------------------------------------------------------------------------

public sealed class ArtifactWriteRecord
{
    public string Path { get; set; } = "";
    public string ChangeType { get; set; } = "created"; // created | overwritten
    public bool Overwritten { get; set; }
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = "";
    public string? Sha256Before { get; set; }
    public long? SizeBeforeBytes { get; set; }
    public string? BackupId { get; set; }
    public string? BackupPath { get; set; }
}

public sealed class ArtifactWriteResult
{
    public bool Ok { get; set; }
    public string Code { get; set; } = TransactionCodes.Ok;
    public string? Error { get; set; }
    public ArtifactWriteRecord Record { get; set; } = new();
}

public static class ArtifactOutputs
{
    public static string BackupRoot(TransactionStore store) => System.IO.Path.Combine(store.RootDir, "artifact-backups");

    public static string? BackupExisting(TransactionStore store, string fullPath, out long sizeBefore, out string? backupId, out string? backupPath)
    {
        sizeBefore = 0; backupId = null; backupPath = null;
        if (!File.Exists(fullPath)) return null;
        try
        {
            byte[] prev = File.ReadAllBytes(fullPath);
            sizeBefore = prev.LongLength;
            string shaBefore = Convert.ToHexString(SHA256.HashData(prev)).ToLowerInvariant();
            string dir = BackupRoot(store);
            Directory.CreateDirectory(dir);
            backupId = "art-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8];
            string safeName = System.IO.Path.GetFileName(fullPath);
            backupPath = System.IO.Path.Combine(dir, backupId + "_" + safeName);
            File.WriteAllBytes(backupPath, prev);
            return shaBefore;
        }
        catch
        {
            backupId = null; backupPath = null;
            return null;
        }
    }

    public static ArtifactWriteResult WriteBytes(TransactionStore store, string fullPath, byte[] bytes, bool overwrite)
    {
        string full = TransactionPathUtil.Normalize(fullPath);
        var res = new ArtifactWriteResult();
        ArtifactWriteRecord rec = res.Record;
        rec.Path = full;
        rec.SizeBytes = bytes.LongLength;
        rec.Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        bool existed = File.Exists(full);
        if (existed && !overwrite)
        {
            res.Ok = false;
            res.Code = TransactionCodes.OutputExists;
            res.Error = $"OUTPUT_EXISTS: output file already exists: {full}. Pass overwrite=true to replace it.";
            return res;
        }
        if (existed)
        {
            string? shaBefore = BackupExisting(store, full, out long sizeBefore, out string? bid, out string? bpath);
            if (shaBefore == null || bpath == null)
            {
                res.Ok = false;
                res.Code = TransactionCodes.OverwriteBackupFailed;
                res.Error = $"OVERWRITE_BACKUP_FAILED: could not back up the existing target '{full}' before overwriting it; nothing was written.";
                return res;
            }
            rec.Overwritten = true;
            rec.ChangeType = "overwritten";
            rec.Sha256Before = shaBefore;
            rec.SizeBeforeBytes = sizeBefore;
            rec.BackupId = bid;
            rec.BackupPath = bpath;
        }
        try
        {
            string? parent = System.IO.Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            string tmp = full + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, full, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
        catch (Exception ex)
        {
            res.Ok = false;
            res.Code = TransactionCodes.ArtifactWriteFailed;
            res.Error = $"ARTIFACT_WRITE_FAILED: could not write artifact '{full}': {ex.Message}";
            return res;
        }
        res.Ok = true;
        return res;
    }

    public static JsonObject BuildManifest(ArtifactWriteRecord rec, bool allowInsideProject)
    {
        var created = new JsonArray();
        var overwritten = new JsonArray();
        if (rec.Overwritten)
        {
            overwritten.Add(new JsonObject
            {
                ["path"] = rec.Path,
                ["sha256Before"] = rec.Sha256Before,
                ["sha256After"] = rec.Sha256,
                ["sizeBeforeBytes"] = rec.SizeBeforeBytes,
                ["sizeBytes"] = rec.SizeBytes,
                ["backupId"] = rec.BackupId,
                ["backupPath"] = rec.BackupPath
            });
        }
        else
        {
            created.Add(new JsonObject
            {
                ["path"] = rec.Path,
                ["sha256"] = rec.Sha256,
                ["sizeBytes"] = rec.SizeBytes
            });
        }
        return new JsonObject
        {
            ["writeMode"] = "artifactOutput",
            ["allowedInsideProject"] = allowInsideProject,
            ["artifactsCreated"] = created,
            ["artifactsOverwritten"] = overwritten,
            ["artifactsDeleted"] = new JsonArray(),
            ["rolledBack"] = false,
            ["rollbackAvailable"] = false
        };
    }

    public static JsonObject BuildManifest(IEnumerable<ArtifactWriteRecord> records, bool allowInsideProject)
    {
        var created = new JsonArray();
        var overwritten = new JsonArray();
        foreach (ArtifactWriteRecord rec in records)
        {
            if (rec.Overwritten)
            {
                overwritten.Add(new JsonObject
                {
                    ["path"] = rec.Path,
                    ["sha256Before"] = rec.Sha256Before,
                    ["sha256After"] = rec.Sha256,
                    ["sizeBeforeBytes"] = rec.SizeBeforeBytes,
                    ["sizeBytes"] = rec.SizeBytes,
                    ["backupId"] = rec.BackupId,
                    ["backupPath"] = rec.BackupPath
                });
            }
            else
            {
                created.Add(new JsonObject
                {
                    ["path"] = rec.Path,
                    ["sha256"] = rec.Sha256,
                    ["sizeBytes"] = rec.SizeBytes
                });
            }
        }
        return new JsonObject
        {
            ["writeMode"] = "artifactOutput",
            ["allowedInsideProject"] = allowInsideProject,
            ["artifactsCreated"] = created,
            ["artifactsOverwritten"] = overwritten,
            ["artifactsDeleted"] = new JsonArray(),
            ["rolledBack"] = false,
            ["rollbackAvailable"] = false
        };
    }

    public static string WriteLedger(TransactionStore store, string tool, ArtifactWriteRecord rec, bool allowInsideProject)
    {
        return store.WriteCommitLog("artifact", new
        {
            kind = "artifact-write",
            tool,
            writeMode = "artifactOutput",
            allowInsideProject,
            record = rec,
            writtenUtc = DateTime.UtcNow.ToString("o")
        });
    }
}

// ---------------------------------------------------------------------------
// New-project / build target declaration rules (task book §3.4 item 3 & 4):
//  - create_project (writeMode = newProject) may only create into a target that
//    does not exist or is completely empty; it is never an overwrite channel.
//  - build_project (writeMode = buildOutput) rebuilds its target from scratch;
//    when the target already holds project content it must be declared and
//    confirmed, fully backed up first, and the replaced files listed.
// ---------------------------------------------------------------------------

public sealed class NewProjectTargetProbe
{
    public string Kind { get; init; } = "";            // "hcp" | "hcpp" | "directory"
    public string InputPath { get; init; } = "";
    public string TargetDir { get; init; } = "";        // directory that receives the project files
    public string TargetHcpPath { get; init; } = "";    // .hcp path (hcp / directory targets)
    public string WorkDir { get; init; } = "";          // hcpp: "<stem>_project"
    public string HcppPath { get; init; } = "";         // hcpp: archive path
    public bool TargetFileExists { get; init; }         // .hcp or .hcpp file already exists
    public bool TargetDirExists { get; init; }
    public bool TargetDirEmpty { get; init; } = true;
    public bool WorkDirExists { get; init; }
    public bool WorkDirEmpty { get; init; } = true;

    // True only when nothing exists in the target yet (no project file, empty dirs).
    public bool IsClear => !TargetFileExists && TargetDirEmpty && WorkDirEmpty;

    public IEnumerable<string> ExistingPaths()
    {
        if (!string.IsNullOrEmpty(TargetHcpPath) && File.Exists(TargetHcpPath)) yield return TargetHcpPath;
        if (!string.IsNullOrEmpty(HcppPath) && File.Exists(HcppPath)) yield return HcppPath;
        if (TargetDirExists && !TargetDirEmpty) yield return TargetDir;
        if (WorkDirExists && !WorkDirEmpty && !string.Equals(WorkDir, TargetDir, StringComparison.OrdinalIgnoreCase)) yield return WorkDir;
    }
}

public static class NewProjectTargetRules
{
    public static NewProjectTargetProbe Probe(string? rawProjectPath)
    {
        if (string.IsNullOrWhiteSpace(rawProjectPath))
            throw new TransactionException(TransactionCodes.InvalidArgument, "INVALID_ARGUMENT: projectPath is required.");
        string raw = rawProjectPath!.Trim();
        string full;
        try { full = Path.GetFullPath(raw); }
        catch (Exception ex)
        {
            throw new TransactionException(TransactionCodes.InvalidArgument, $"INVALID_ARGUMENT: projectPath is not a valid path ({ex.Message}): {raw}");
        }
        string ext = Path.GetExtension(full);

        bool DirExists(string d) => Directory.Exists(d);
        bool DirEmpty(string d) => !Directory.Exists(d) || !Directory.EnumerateFileSystemEntries(d).Any();

        if (string.Equals(ext, ".hcpp", StringComparison.OrdinalIgnoreCase))
        {
            string parent = Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory();
            string stem = Path.GetFileNameWithoutExtension(full);
            string workDir = Path.Combine(parent, stem + "_project");
            return new NewProjectTargetProbe
            {
                Kind = "hcpp",
                InputPath = full,
                TargetDir = workDir,
                WorkDir = workDir,
                HcppPath = full,
                TargetFileExists = File.Exists(full),
                TargetDirExists = DirExists(workDir),
                TargetDirEmpty = DirEmpty(workDir),
                WorkDirExists = DirExists(workDir),
                WorkDirEmpty = DirEmpty(workDir)
            };
        }

        if (string.Equals(ext, ".hcp", StringComparison.OrdinalIgnoreCase))
        {
            string dir = Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory();
            return new NewProjectTargetProbe
            {
                Kind = "hcp",
                InputPath = full,
                TargetDir = dir,
                TargetHcpPath = full,
                TargetFileExists = File.Exists(full),
                TargetDirExists = DirExists(dir),
                TargetDirEmpty = DirEmpty(dir),
                WorkDirExists = false,
                WorkDirEmpty = true
            };
        }

        // Directory / extension-less path: <dir>/<dirName>.hcp
        string trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string dirName = Path.GetFileName(trimmed);
        return new NewProjectTargetProbe
        {
            Kind = "directory",
            InputPath = full,
            TargetDir = trimmed,
            TargetHcpPath = Path.Combine(trimmed, dirName + ".hcp"),
            TargetFileExists = false,
            TargetDirExists = DirExists(trimmed),
            TargetDirEmpty = DirEmpty(trimmed),
            WorkDirExists = false,
            WorkDirEmpty = true
        };
    }
}

public sealed class BuildOverwriteDiff
{
    public List<string> Created { get; } = new();
    public List<string> Modified { get; } = new();
    public List<string> Removed { get; } = new();
    public bool HasChanges => Created.Count > 0 || Modified.Count > 0 || Removed.Count > 0;
}

public static class BuildOverwriteRules
{
    // Compares the current directory content against a pre-build backup manifest.
    // manifestPrefix restricts the manifest to one subtree (e.g. "<stem>_project/" for a .hcpp scope,
    // whose manifest also holds the archive file at the scope root); entries outside the prefix are
    // ignored, and prefix-relative paths are compared with currentDir.
    public static BuildOverwriteDiff CompareWithManifest(BackupManifest manifest, string currentDir, string? manifestPrefix = null)
    {
        var diff = new BuildOverwriteDiff();
        string prefix = (manifestPrefix ?? "").Replace('\\', '/');
        if (prefix.Length > 0 && !prefix.EndsWith('/')) prefix += "/";
        var before = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (BackupFileInfo f in manifest.Files)
        {
            string rel = f.RelativePath.Replace('\\', '/');
            if (prefix.Length > 0)
            {
                if (!rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                rel = rel[prefix.Length..];
            }
            before[rel] = f.Sha256;
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(currentDir))
        {
            foreach (string file in StagingWorkspace.EnumerateFilesNoLinks(currentDir))
            {
                string rel = Path.GetRelativePath(currentDir, file).Replace('\\', '/');
                seen.Add(rel);
                if (!before.TryGetValue(rel, out string? oldSha))
                {
                    diff.Created.Add(rel);
                    continue;
                }
                string newSha = ProjectSnapshotRules.ComputeSha256(file);
                if (!string.Equals(oldSha, newSha, StringComparison.OrdinalIgnoreCase))
                    diff.Modified.Add(rel);
            }
        }
        foreach (string rel in before.Keys)
            if (!seen.Contains(rel)) diff.Removed.Add(rel);
        diff.Created.Sort(StringComparer.OrdinalIgnoreCase);
        diff.Modified.Sort(StringComparer.OrdinalIgnoreCase);
        diff.Removed.Sort(StringComparer.OrdinalIgnoreCase);
        return diff;
    }
}
