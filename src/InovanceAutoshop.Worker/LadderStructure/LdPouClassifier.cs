namespace InovanceAutoshop.Worker.LadderStructure;

/// <summary>Outcome of classifying an HCP POU record by its authoritative FileType / ProgType / extension.</summary>
public sealed record LdPouClassification(string Language, string Kind, bool IsLadder, string? ErrorCode);

/// <summary>
/// POU language/kind classification driven by the HCP <c>FileType</c>/<c>ProgType</c> record, not by the
/// file extension alone. FileType 1 = LD program (ProgType 0 MAIN / 2 INT / else SBR), 45 = LD FB,
/// 46 = LD FC; 80/81/82 are ST / ST FB / ST FC.
/// </summary>
public static class LdPouClassifier
{
    public static LdPouClassification Classify(int fileType, int progType, string? fileName)
    {
        string ext = (Path.GetExtension(fileName ?? string.Empty) ?? string.Empty).TrimStart('.').ToLowerInvariant();

        switch (fileType)
        {
            case 1:
                if (ext == "ld")
                {
                    string kind = progType == 0 ? "MAIN" : progType == 2 ? "INT" : "SBR";
                    return new LdPouClassification("LD", kind, true, null);
                }
                return new LdPouClassification("LD", ProgTypeKind(progType), false, LadderStructureErrorCodes.NotLadder);

            case 45:
                return ext == "fb"
                    ? new LdPouClassification("LD", "FB", true, null)
                    : new LdPouClassification("LD", "FB", false, LadderStructureErrorCodes.NotLadder);

            case 46:
                return ext == "fc"
                    ? new LdPouClassification("LD", "FC", true, null)
                    : new LdPouClassification("LD", "FC", false, LadderStructureErrorCodes.NotLadder);

            case 80:
                return new LdPouClassification("ST", progType == 2 ? "INT" : "SBR", false, LadderStructureErrorCodes.NotLadder);

            case 81:
                return new LdPouClassification("ST", "FB", false, LadderStructureErrorCodes.NotLadder);

            case 82:
                return new LdPouClassification("ST", "FC", false, LadderStructureErrorCodes.NotLadder);

            default:
                return new LdPouClassification("UNKNOWN", "UNKNOWN", false, LadderStructureErrorCodes.NotLadder);
        }
    }

    /// <summary>
    /// HCP FileType 45/46 records are LD FB/FC on standard projects, but the authoritative runtime
    /// language is stored inside the CH530UDTypeData wrapper (<c>pInner+0x70</c>: 0 = LD, non-zero = ST).
    /// If the native wrapper reports ST, downgrade the record to a non-ladder diagnostic instead of
    /// trying to open the envelope as a raw LD archive.
    /// </summary>
    public static LdPouClassification ApplyNativeEditType(LdPouClassification basis, int editType)
    {
        if (basis.Kind is "FB" or "FC" && basis.IsLadder && editType != 0)
            return new LdPouClassification("ST", basis.Kind, false, LadderStructureErrorCodes.NotLadder);
        return basis;
    }

    private static string ProgTypeKind(int progType) =>
        progType == 0 ? "MAIN" : progType == 2 ? "INT" : "SBR";
}
