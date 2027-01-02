namespace InovanceAutoshop.Worker.LadderStructure;

// ---------------------------------------------------------------------------
// Plain managed snapshot records built by the Engine partial from the native
// LadderSnapshot / LadderStbSnap / LadderElementRef objects. They carry no unsafe
// pointers, so the mapping / classification / clustering logic below is unit
// testable without launching AutoShop or loading native DLLs.
// ---------------------------------------------------------------------------

/// <summary>One observed ladder element (connector membership + geometry + text).</summary>
public sealed record LdRawElement(
    int Conn,
    int Elem,
    string VtRva,
    int Type,
    int X,
    int Y,
    int Width,
    int Height,
    string Text,
    string Caption);

/// <summary>One observed EXECUTE / STB object, including protected code/geometry/signature fields.</summary>
public sealed record LdRawStb(
    string Caption,
    bool Found,
    int Conn,
    int Elem,
    string VtRva,
    int Type,
    int X,
    int Y,
    int Width,
    int Height,
    int WidthFloatBits,
    int HeightFloatBits,
    float WidthFloat,
    float HeightFloat,
    int CodeLen,
    string CodeSha256,
    string CodeHead,
    string Signature,
    string DataSignature);

/// <summary>One observed rectangle-overlap pair (heuristic, regression comparison only).</summary>
public sealed record LdRawOverlap(string A, string B);

/// <summary>Read-only snapshot of one ladder POU as observed from the native data object.</summary>
public sealed record LdRawSnapshot(
    int ConnectorCount,
    string IlLength,
    string IlSha256,
    IReadOnlyDictionary<string, int> VtCounts,
    int TwoDBlocks,
    int CompareContacts,
    IReadOnlyList<LdRawElement> Elements,
    IReadOnlyList<LdRawStb> Stbs,
    IReadOnlyList<LdRawOverlap> Overlaps);

// ---------------------------------------------------------------------------
// Output DTO records (read-only derived observation; not a logic/semantic/compile/
// online-state verdict).
// ---------------------------------------------------------------------------

/// <summary>POU identity taken from the HCP record (FileType / ProgType are authoritative, not the extension).</summary>
public sealed record LdPouIdentity(
    string Name,
    string FileName,
    string Language,
    string Kind,
    int FileType,
    int ProgType,
    int PouId,
    int? TimerMs);

/// <summary>Decompiled IL linkage; status is unavailable when the native decompile failed.</summary>
public sealed record LdIlInfo(string Status, int? Length, string? Sha256);

/// <summary>One reported ladder element. Pin direction (left/right contact/coil) is not resolved.</summary>
public sealed record LdElementDto(
    string ElementId,
    int Conn,
    int Elem,
    string VtRva,
    int Type,
    string Kind,
    string Text,
    string? Caption,
    int X,
    int Y,
    int Width,
    int Height,
    string? Warning);

/// <summary>Connector membership group. Only cluster membership is observed; left/right pins are not parsed.</summary>
public sealed record LdConnectorDto(
    int ConnectorId,
    IReadOnlyList<string> MemberElementIds,
    int ObservedMemberCount,
    string EndpointModel,
    IReadOnlyList<string> UnsupportedNotes);

/// <summary>One reported EXECUTE / STB object. CodeHead/raw detail is gated by includeRawElements; length/hash/geometry/signatures are always reported.</summary>
public sealed record LdStbDto(
    string Caption,
    bool Found,
    int Conn,
    int Elem,
    string VtRva,
    int Type,
    int X,
    int Y,
    int Width,
    int Height,
    int WidthFloatBits,
    int HeightFloatBits,
    float WidthFloat,
    float HeightFloat,
    int CodeLen,
    string CodeSha256,
    string? CodeHead,
    string Signature,
    string DataSignature);

/// <summary>
/// A connector / y-overlap inferred group. There is no native network ordinal accessor, so
/// <see cref="Ordinal"/> is always null and <see cref="Uncertain"/> is true; this is a cluster id, not a network number.
/// </summary>
public sealed record LdNetworkClusterDto(
    string ClusterId,
    int? Ordinal,
    string OrdinalSource,
    string InferenceBasis,
    string Confidence,
    bool Uncertain,
    IReadOnlyList<string> MemberConnectors,
    IReadOnlyList<string> MemberElementIds,
    int YMin,
    int YMax,
    IReadOnlyList<string> AmbiguityReasons);

/// <summary>Result for one POU. A per-POU failure never drops the other POU results.</summary>
public sealed record LdPouResult(
    string Status,
    LdPouIdentity Identity,
    string? FileSha256,
    LdIlInfo Il,
    int ConnectorCount,
    IReadOnlyList<LdElementDto> Elements,
    IReadOnlyList<LdConnectorDto> Connectors,
    IReadOnlyList<LdStbDto> Stbs,
    IReadOnlyList<LdNetworkClusterDto> NetworkClusters,
    IReadOnlyDictionary<string, int> VtCounts,
    int TwoDBlocks,
    int CompareContacts,
    int RectOverlapPairs,
    IReadOnlyList<LdRawOverlap> RectOverlapSample,
    IReadOnlyList<string> Findings,
    IReadOnlyList<string> Unverified,
    string? ErrorCode,
    string? Error);

/// <summary>Aggregate counts for one structure response. <c>not_ladder</c>/<c>empty</c> are normal diagnostics, not errors.</summary>
public sealed record LdStructureSummary(
    int PouCount,
    int OkCount,
    int EmptyCount,
    int NotLadderCount,
    int NotFoundCount,
    int ErrorCount,
    int ElementCount,
    int ConnectorCount,
    int StbCount)
{
    public static LdStructureSummary Compute(IReadOnlyList<LdPouResult> pous)
    {
        int ok = 0, empty = 0, notLadder = 0, notFound = 0, error = 0;
        int elements = 0, connectors = 0, stbs = 0;
        foreach (var p in pous)
        {
            switch (p.Status)
            {
                case "ok": ok++; break;
                case "empty": empty++; break;
                case "not_ladder": notLadder++; break;
                case "not_found": notFound++; break;
                default: error++; break;
            }
            elements += p.Elements.Count;
            connectors += p.ConnectorCount;
            stbs += p.Stbs.Count;
        }
        return new LdStructureSummary(pous.Count, ok, empty, notLadder, notFound, error, elements, connectors, stbs);
    }
}
