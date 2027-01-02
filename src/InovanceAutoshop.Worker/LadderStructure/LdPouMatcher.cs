namespace InovanceAutoshop.Worker.LadderStructure;

/// <summary>
/// Case-insensitive POU name matching against the HCP caption / file name / file stem, mirroring the
/// existing read_pou record lookup. Pure and unit-testable.
/// </summary>
public static class LdPouMatcher
{
    public static bool Matches(string? caption, string? fileName, string requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return false;
        return OrdinalIgnoreCase(caption, requested) ||
               OrdinalIgnoreCase(fileName, requested) ||
               OrdinalIgnoreCase(Path.GetFileNameWithoutExtension(fileName ?? string.Empty), requested);
    }

    private static bool OrdinalIgnoreCase(string? a, string b) =>
        string.Equals(a?.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
