using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using System.Xml;

namespace InovanceAutoshop.Worker.EtherCat;

/// <summary>
/// Read-only ESI catalog loader. Scans only the directories explicitly passed by the caller; it never
/// probes the host installation or copies ESI files. XML resources without an EtherCATInfo root are
/// skipped as non-ESI; malformed or identity-incomplete ESI files are reported as unrecognized.
/// </summary>
public static class EsiCatalog
{
    private static readonly Regex EsiRootTag = new("<(?:[\\w.-]+:)?EtherCATInfo\\b", RegexOptions.IgnoreCase);

    /// <summary>Parse every .xml file in the explicit catalog directories.</summary>
    public static IReadOnlyList<EsiDeviceInfo> Load(
        IEnumerable<string> directories,
        List<EtherCatFinding> findings,
        out IReadOnlyList<string> unrecognizedSources)
    {
        var catalog = new List<EsiDeviceInfo>();
        var unrecognized = new List<string>();

        foreach (string dir in directories)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                findings.Add(new EtherCatFinding(
                    EtherCatErrorCodes.InvalidArgument, "warning",
                    $"ESI catalog directory is unavailable: '{dir}'.", dir, null, null));
                continue;
            }

            foreach (string path in Directory.EnumerateFiles(dir, "*.xml", SearchOption.TopDirectoryOnly))
            {
                byte[] raw = File.ReadAllBytes(path);
                string sha256 = Sha256Hex(raw);
                if (!LooksLikeEsi(raw))
                {
                    continue; // Non-ESI system XML in the same directory: not an error.
                }

                try
                {
                    foreach (EsiDeviceInfo device in ParseFile(raw, path, sha256))
                    {
                        catalog.Add(device);
                    }
                }
                catch (Exception ex) when (ex is FormatException or XmlException or InvalidOperationException)
                {
                    unrecognized.Add(path);
                    findings.Add(new EtherCatFinding(
                        EtherCatErrorCodes.EsiUnrecognized, "warning",
                        $"Unrecognized ESI XML: {ex.Message}", Path.GetFileName(path), null, path));
                }
            }
        }

        unrecognizedSources = unrecognized;
        return catalog;
    }

    /// <summary>Match station identities against the catalog, mirroring the external status machine.</summary>
    public static IReadOnlyList<EsiMatchInfo> Match(
        IReadOnlyList<EtherCatStationInfo> stations,
        IReadOnlyList<EsiDeviceInfo> catalog,
        bool catalogHasErrors)
    {
        var matches = new List<EsiMatchInfo>();
        foreach (EtherCatStationInfo station in stations)
        {
            if (station.VendorId is null || station.ProductCode is null || station.Revision is null)
            {
                matches.Add(new EsiMatchInfo(station.Station, "esi_missing", Array.Empty<EsiDeviceInfo>(), Array.Empty<EsiDeviceInfo>()));
                continue;
            }

            IReadOnlyList<EsiDeviceInfo> sameProduct = catalog
                .Where(d => d.VendorId == station.VendorId && d.ProductCode == station.ProductCode)
                .ToList();
            IReadOnlyList<EsiDeviceInfo> exact = sameProduct
                .Where(d => d.Revision == station.Revision)
                .ToList();

            var distinct = exact.Select(d => (d.Sha256, d.DeviceIndex)).ToHashSet();
            string status;
            if (distinct.Count > 1)
            {
                status = "ambiguous_esi";
            }
            else if (distinct.Count == 1)
            {
                status = "exact_esi_present";
            }
            else if (catalogHasErrors)
            {
                status = "esi_catalog_incomplete";
            }
            else if (sameProduct.Count > 0)
            {
                status = "esi_revision_mismatch";
            }
            else
            {
                status = "esi_missing";
            }

            IReadOnlyList<EsiDeviceInfo> otherRevisions = sameProduct
                .Where(d => d.Revision != station.Revision)
                .ToList();
            matches.Add(new EsiMatchInfo(station.Station, status, exact, otherRevisions));
        }

        return matches;
    }

    private static IEnumerable<EsiDeviceInfo> ParseFile(byte[] raw, string path, string sha256)
    {
        XDocument doc;
        using (var reader = XmlReader.Create(new MemoryStream(raw), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        }))
        {
            doc = XDocument.Load(reader);
        }

        XElement? root = doc.Root;
        if (root is null || !string.Equals(root.Name.LocalName, "EtherCATInfo", StringComparison.Ordinal))
        {
            throw new FormatException("Missing EtherCATInfo root element.");
        }

        var vendors = root.Elements("Vendor").ToList();
        if (vendors.Count != 1)
        {
            throw new FormatException("Expected one ESI Vendor definition.");
        }

        long vendorId = ParseU32(ElementText(vendors[0], "Id"));
        var deviceNodes = root.Element("Descriptions")?.Element("Devices")?.Elements("Device").ToList() ?? new List<XElement>();
        if (deviceNodes.Count == 0)
        {
            throw new FormatException("No ESI device identity was found.");
        }

        var result = new List<EsiDeviceInfo>();
        for (int i = 0; i < deviceNodes.Count; i++)
        {
            XElement device = deviceNodes[i];
            var types = device.Elements("Type").ToList();
            if (types.Count != 1)
            {
                throw new FormatException("Expected one ESI Type per device.");
            }

            XElement type = types[0];
            long productCode = ParseU32(type.Attribute("ProductCode")?.Value);
            long revision = ParseU32(type.Attribute("RevisionNo")?.Value);
            string deviceType = (type.Value ?? string.Empty).Trim();
            string? name = device.Elements("Name")
                .Select(n => (n.Value ?? string.Empty).Trim())
                .FirstOrDefault(n => n.Length > 0);

            result.Add(new EsiDeviceInfo(
                i + 1, vendorId, productCode, revision, deviceType, name,
                Path.GetFileName(path), sha256));
        }

        return result;
    }

    private static bool LooksLikeEsi(byte[] raw)
    {
        if (raw.Length == 0) return false;
        byte[] stripped = raw.Where(b => b != 0).ToArray();
        return EsiRootTag.IsMatch(Encoding.ASCII.GetString(stripped));
    }

    private static string? ElementText(XElement parent, string name) =>
        parent.Element(name)?.Value?.Trim();

    private static long ParseU32(string? text)
    {
        text = (text ?? string.Empty).Trim();
        if (text.Length == 0) throw new FormatException("Missing ESI identity number.");
        if (text.StartsWith("#x", StringComparison.OrdinalIgnoreCase) || text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!long.TryParse(text[2..], System.Globalization.NumberStyles.HexNumber, null, out long hexValue))
            {
                throw new FormatException("Invalid ESI identity number.");
            }
            return hexValue;
        }
        if (!long.TryParse(text, out long value) || value is < 0 or > 0xFFFFFFFF)
        {
            throw new FormatException("Invalid ESI identity number.");
        }
        return value;
    }

    private static string Sha256Hex(byte[] raw)
    {
        using var sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(raw).Select(b => b.ToString("x2")));
    }
}
