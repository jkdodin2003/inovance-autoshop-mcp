namespace InovanceAutoshop.Worker.LadderStructure;

/// <summary>
/// Read-only structure error codes for the LD-A ladder structure tool. Codes mirror the
/// existing <c>LadderInplaceException</c> style; read-only inspection never mutates the source
/// project, the POU file, or the native session.
/// </summary>
public static class LadderStructureErrorCodes
{
    /// <summary>The requested POU name is not present in the project HCP record list.</summary>
    public const string PouNotFound = "E_POU_NOT_FOUND";

    /// <summary>The POU is not a ladder (.LD/.FB/.FC) record for this inspection.</summary>
    public const string NotLadder = "E_NOT_LADDER";

    /// <summary>The on-disk POU file is missing.</summary>
    public const string FileNotFound = "E_FILE_NOT_FOUND";

    /// <summary>The on-disk POU file is held exclusively by another process.</summary>
    public const string FileLocked = "E_FILE_LOCKED";

    /// <summary>Native BaseDataOpen failed to open the ladder data object.</summary>
    public const string OpenFailed = "E_OPEN_FAILED";

    /// <summary>Unrecognized element type / vtable RVA / layout; the element is reported as unknown.</summary>
    public const string FormatUnsupported = "E_LADDER_FORMAT_UNSUPPORTED";

    /// <summary>A ladder POU opened and traversed successfully but contains zero observed elements.</summary>
    public const string EmptyPou = "E_LADDER_EMPTY_POU";
}
