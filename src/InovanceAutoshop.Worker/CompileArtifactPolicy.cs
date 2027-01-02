namespace InovanceAutoshop.Worker;

// Pure-managed policy shared by autoshop_compile_project:
//  - keepArtifacts retention folder (default "B_AI", renamable, must stay a single safe folder name)
//  - which compiler outputs count as kept artifacts
//  - ST model series whitelist that RegisterStModelSeries knows how to register
public static class CompileArtifactPolicy
{
    public const string DefaultArtifactFolder = "B_AI";

    public const string StSeriesNotSupported = "ST_SERIES_NOT_SUPPORTED";
    public const string StModelNotFound = "ST_MODEL_NOT_FOUND";

    public static readonly string[] SupportedStSeries =
    {
        "Easy500Series", "Easy300Series", "H5USeries", "ITU7000Series"
    };

    // Folder names already owned by AutoShop's project layout; reusing them would mix kept
    // artifacts with compiler working directories.
    private static readonly string[] ReservedFolderNames = { "Compile", "Temp", "STTemp" };

    // Compiler root outputs that are worth keeping; anything under Compile/ is kept as well.
    private static readonly string[] RootArtifactFileNames = { "Output.prg", "userprog.prg" };

    private static readonly string[] ReservedDeviceNames =
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static bool IsSupportedStSeries(string? series) =>
        !string.IsNullOrWhiteSpace(series) &&
        SupportedStSeries.Contains(series, StringComparer.Ordinal);

    public static bool TryNormalizeFolderName(string? raw, out string folderName, out string? error)
    {
        folderName = DefaultArtifactFolder;
        error = null;
        string name = (raw ?? "").Trim();
        if (name.Length == 0) return true;
        if (name.Length > 64)
        {
            error = $"INVALID_ARGUMENT: artifactFolder '{name}' is too long (max 64 characters).";
            return false;
        }
        if (name is "." or ".." ||
            name.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0 ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.EndsWith(' ') || name.EndsWith('.'))
        {
            error = $"INVALID_ARGUMENT: artifactFolder '{raw}' must be a single folder name (no path separators, drive or UNC prefix, wildcard, trailing dot/space, or '.'/'..').";
            return false;
        }
        if (ReservedFolderNames.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            error = $"INVALID_ARGUMENT: artifactFolder '{name}' is reserved by AutoShop's project layout (Compile/Temp/STTemp).";
            return false;
        }
        string stem = name.Split('.')[0].TrimEnd();
        if (ReservedDeviceNames.Contains(stem, StringComparer.OrdinalIgnoreCase))
        {
            error = $"INVALID_ARGUMENT: artifactFolder '{name}' is a reserved Windows device name.";
            return false;
        }
        folderName = name;
        return true;
    }

    // True when a top-level project folder must not be copied into the shadow compile copy:
    // compiler working directories plus the kept-artifact folder (default and configured names).
    public static bool IsShadowSkippedDirectory(string dirName, string? artifactFolder)
    {
        if (string.IsNullOrEmpty(dirName)) return true;
        if (dirName.Equals("Compile", StringComparison.OrdinalIgnoreCase) ||
            dirName.Equals("Temp", StringComparison.OrdinalIgnoreCase) ||
            dirName.Equals("STTemp", StringComparison.OrdinalIgnoreCase) ||
            dirName.Equals(DefaultArtifactFolder, StringComparison.OrdinalIgnoreCase))
            return true;
        return !string.IsNullOrEmpty(artifactFolder) &&
               dirName.Equals(artifactFolder, StringComparison.OrdinalIgnoreCase);
    }

    // relativePath uses '/' separators. Kept artifacts are the root .prg outputs and everything under Compile/.
    public static bool IsKeptArtifactPath(string? relativePath)
    {
        string rel = (relativePath ?? "").Replace('\\', '/');
        if (rel.Length == 0 || rel.StartsWith('/')) return false;
        string[] segments = rel.Split('/');
        if (segments.Any(s => s.Length == 0 || s == "." || s == "..")) return false;
        if (segments.Length == 1)
            return RootArtifactFileNames.Contains(rel, StringComparer.OrdinalIgnoreCase);
        return segments[0].Equals("Compile", StringComparison.OrdinalIgnoreCase);
    }

    // Lists the kept artifacts currently present in a project directory, relative to it, '/' separated.
    public static List<string> CollectArtifactRelativePaths(string projectDir)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(projectDir) || !Directory.Exists(projectDir)) return list;
        foreach (string name in RootArtifactFileNames)
        {
            if (File.Exists(Path.Combine(projectDir, name))) list.Add(name);
        }
        string compileDir = Path.Combine(projectDir, "Compile");
        if (Directory.Exists(compileDir))
        {
            foreach (string file in Directory.EnumerateFiles(compileDir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(compileDir, file).Replace('\\', '/');
                string full = "Compile/" + rel;
                if (IsKeptArtifactPath(full)) list.Add(full);
            }
        }
        return list.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
