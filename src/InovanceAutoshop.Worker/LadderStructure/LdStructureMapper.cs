using System.Security.Cryptography;
using System.Text;

namespace InovanceAutoshop.Worker.LadderStructure;

/// <summary>
/// Pure mapping / classification / clustering from the native read-only snapshot into the DTO model.
/// No native calls, no file I/O, no unsafe code: the Engine partial builds <see cref="LdRawSnapshot"/>
/// and this layer projects it for the response and for unit tests.
/// </summary>
public static class LdStructureMapper
{
    /// <summary>Classify an observed element type code. Unknown codes/vtables are reported as unknown, never guessed as contact/coil.</summary>
    public static (string Kind, string? Warning) ClassifyElement(int type, string vtRva)
    {
        switch (type)
        {
            case LadderNativeConstants.StbElementType: return ("stb", null);
            case LadderNativeConstants.InstanceElementType: return ("instance", null);
            case LadderNativeConstants.CompareContactElementType: return ("compare", null);
            default:
                return ("unknown", $"element_type_unclassified:type={type},vtRva={vtRva}");
        }
    }

    public static IReadOnlyList<LdElementDto> MapElements(IReadOnlyList<LdRawElement> elements, bool includeRaw)
    {
        var result = new List<LdElementDto>(elements.Count);
        foreach (var e in elements)
        {
            var (kind, warning) = ClassifyElement(e.Type, e.VtRva);
            result.Add(new LdElementDto(
                ElementId: $"c{e.Conn}e{e.Elem}",
                Conn: e.Conn,
                Elem: e.Elem,
                VtRva: e.VtRva,
                Type: e.Type,
                Kind: kind,
                Text: e.Text,
                Caption: e.Caption,
                X: e.X,
                Y: e.Y,
                Width: e.Width,
                Height: e.Height,
                Warning: includeRaw ? warning : (warning is null ? null : "element_type_unclassified")));
        }
        return result;
    }

    public static IReadOnlyList<LdConnectorDto> MapConnectors(IReadOnlyList<LdRawElement> elements, int nativeConnectorCount)
    {
        var byConn = elements
            .GroupBy(e => e.Conn)
            .OrderBy(g => g.Key)
            .ToList();

        var unsupported = new List<string>
        {
            "endpoint_pin_direction_not_resolved",
            "left/right_connection_pins_not_parsed"
        };
        if (nativeConnectorCount > byConn.Count)
        {
            unsupported.Add("empty_connector_has_no_member_group");
        }

        var result = new List<LdConnectorDto>(byConn.Count);
        foreach (var g in byConn)
        {
            var ids = g.Select(e => $"c{e.Conn}e{e.Elem}").OrderBy(s => s).ToList();
            result.Add(new LdConnectorDto(
                ConnectorId: g.Key,
                MemberElementIds: ids,
                ObservedMemberCount: ids.Count,
                EndpointModel: "cluster_membership_only",
                UnsupportedNotes: unsupported));
        }
        return result;
    }

    public static IReadOnlyList<LdStbDto> MapStbs(IReadOnlyList<LdRawStb> stbs, bool includeRaw)
    {
        var result = new List<LdStbDto>(stbs.Count);
        foreach (var s in stbs)
        {
            result.Add(new LdStbDto(
                Caption: s.Caption,
                Found: s.Found,
                Conn: s.Conn,
                Elem: s.Elem,
                VtRva: s.VtRva,
                Type: s.Type,
                X: s.X,
                Y: s.Y,
                Width: s.Width,
                Height: s.Height,
                WidthFloatBits: s.WidthFloatBits,
                HeightFloatBits: s.HeightFloatBits,
                WidthFloat: s.WidthFloat,
                HeightFloat: s.HeightFloat,
                CodeLen: s.CodeLen,
                CodeSha256: s.CodeSha256,
                CodeHead: includeRaw ? s.CodeHead : null,
                Signature: s.Signature,
                DataSignature: s.DataSignature));
        }
        return result;
    }

    /// <summary>
    /// Cluster elements into connector groups merged by y-overlap. There is no native network ordinal:
    /// every cluster reports <see cref="LdNetworkClusterDto.Ordinal"/> = null and <see cref="LdNetworkClusterDto.Uncertain"/>
    /// = true. The cluster id is a content-derived hash, never a sequential network number. All clusters
    /// carry <see cref="LdNetworkClusterDto.Confidence"/> = "low": a y-overlap merge is an inference, not a
    /// proven same-network boundary.
    /// </summary>
    public static IReadOnlyList<LdNetworkClusterDto> Cluster(IReadOnlyList<LdRawElement> elements)
    {
        var connectors = elements
            .GroupBy(e => e.Conn)
            .Select(g => new
            {
                Conn = g.Key,
                Elements = g.OrderBy(e => e.Elem).ToList(),
                YMin = g.Min(e => e.Y),
                YMax = g.Max(e => e.Y + e.Height)
            })
            .OrderBy(c => c.Conn)
            .ToList();

        int n = connectors.Count;
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int x) => parent[x] == x ? x : parent[x] = Find(parent[x]);
        void Union(int a, int b) { parent[Find(a)] = Find(b); }

        // Merge connector groups whose y intervals overlap (parallel branches on the same inferred network).
        for (int i = 0; i < n; i++)
        {
            for (int j = i + 1; j < n; j++)
            {
                if (connectors[i].YMin <= connectors[j].YMax && connectors[j].YMin <= connectors[i].YMax)
                    Union(i, j);
            }
        }

        var clusters = Enumerable.Range(0, n)
            .GroupBy(i => Find(i))
            .Select(g => g.Select(i => connectors[i]).OrderBy(c => c.Conn).ToList())
            .OrderBy(c => c.Min(c => c.YMin))
            .ThenBy(c => c.Min(c => c.Conn))
            .ToList();

        var result = new List<LdNetworkClusterDto>(clusters.Count);
        foreach (var group in clusters)
        {
            var memberConnectors = group.Select(c => c.Conn.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
            var memberElements = group
                .SelectMany(c => c.Elements)
                .OrderBy(e => e.Conn)
                .ThenBy(e => e.Elem)
                .Select(e => $"c{e.Conn}e{e.Elem}")
                .ToList();

            var yMin = group.Min(c => c.YMin);
            var ambiguity = new List<string> { "native_network_ordinal_unavailable", "endpoint_pin_direction_not_resolved" };
            if (group.Count > 1) ambiguity.Add("connector_groups_overlap_y");

            result.Add(new LdNetworkClusterDto(
                ClusterId: MakeClusterId(yMin, memberElements),
                Ordinal: null,
                OrdinalSource: "unavailable",
                InferenceBasis: "connector-membership+y-overlap",
                Confidence: "low",
                Uncertain: true,
                MemberConnectors: memberConnectors,
                MemberElementIds: memberElements,
                YMin: yMin,
                YMax: group.Max(c => c.YMax),
                AmbiguityReasons: ambiguity));
        }
        return result;
    }

    private static string MakeClusterId(int yMin, IReadOnlyList<string> memberElementIds)
    {
        string seed = yMin + "|" + string.Join(",", memberElementIds);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        var sb = new StringBuilder(16);
        foreach (byte b in hash[..6]) sb.Append(b.ToString("x2"));
        return "inferred-" + sb.ToString();
    }

    /// <summary>Project a raw snapshot into the DTO. IncludeRawElements gates codeHead/raw detail only; protected STB length/hash/geometry/signatures are always retained.</summary>
    public static LdPouResult MapPou(
        LdPouIdentity identity,
        string? fileSha256,
        LdIlInfo il,
        LdRawSnapshot? snapshot,
        bool includeRawElements,
        IReadOnlyList<string> findings,
        IReadOnlyList<string> unverified,
        string? errorCode,
        string? error)
    {
        if (snapshot is null)
        {
            return new LdPouResult(
                Status: DeriveStatus(null, errorCode, 0),
                Identity: identity,
                FileSha256: fileSha256,
                Il: il,
                ConnectorCount: 0,
                Elements: Array.Empty<LdElementDto>(),
                Connectors: Array.Empty<LdConnectorDto>(),
                Stbs: Array.Empty<LdStbDto>(),
                NetworkClusters: Array.Empty<LdNetworkClusterDto>(),
                VtCounts: new Dictionary<string, int>(),
                TwoDBlocks: 0,
                CompareContacts: 0,
                RectOverlapPairs: 0,
                RectOverlapSample: Array.Empty<LdRawOverlap>(),
                Findings: findings,
                Unverified: unverified,
                ErrorCode: errorCode,
                Error: error);
        }

        var elements = MapElements(snapshot.Elements, includeRawElements);
        var connectors = MapConnectors(snapshot.Elements, snapshot.ConnectorCount);
        var stbs = MapStbs(snapshot.Stbs, includeRawElements);
        var clusters = Cluster(snapshot.Elements);

        var derivedFindings = new List<string>(findings);
        var status = DeriveStatus(snapshot, errorCode, snapshot.Elements.Count);
        var effectiveCode = errorCode;
        if (status == "empty")
        {
            effectiveCode ??= LadderStructureErrorCodes.EmptyPou;
            derivedFindings.Add("LD 打开并遍历成功，但未观察到任何梯形图元素。");
        }

        return new LdPouResult(
            Status: status,
            Identity: identity,
            FileSha256: fileSha256,
            Il: il,
            ConnectorCount: snapshot.ConnectorCount,
            Elements: elements,
            Connectors: connectors,
            Stbs: stbs,
            NetworkClusters: clusters,
            VtCounts: snapshot.VtCounts,
            TwoDBlocks: snapshot.TwoDBlocks,
            CompareContacts: snapshot.CompareContacts,
            RectOverlapPairs: snapshot.Overlaps.Count,
            RectOverlapSample: snapshot.Overlaps.Take(10).ToList(),
            Findings: derivedFindings,
            Unverified: unverified,
            ErrorCode: effectiveCode,
            Error: error);
    }

    private static string DeriveStatus(LdRawSnapshot? snapshot, string? errorCode, int elementCount)
    {
        if (errorCode == LadderStructureErrorCodes.PouNotFound) return "not_found";
        if (errorCode == LadderStructureErrorCodes.NotLadder) return "not_ladder";
        if (snapshot is null) return "failed";
        return elementCount == 0 ? "empty" : "ok";
    }
}
