using System.Text.Encodings.Web;
using System.Text.Json;

namespace InovanceAutoshop.Worker.LadderStructure;

/// <summary>
/// Dedicated JSON contract for the LD-A ladder structure tool. Uses camelCase property names and
/// relaxed escaping; this options set is local to this tool and does not change the global
/// <see cref="Program.WireJson"/> contract used by other tools.
/// </summary>
public static class LdStructureJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
