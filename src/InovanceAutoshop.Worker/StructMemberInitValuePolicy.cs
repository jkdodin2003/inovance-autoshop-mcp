using System.Text.Json;

namespace InovanceAutoshop.Worker;

/// <summary>
/// AutoShop 4.12 .stru files have no field for a STRUCT member default value (verified across real
/// projects: only type, name and comment are persisted). <c>upsert_structs</c> therefore accepts
/// member <c>initValue</c> for caller compatibility but ignores it and reports every non-empty
/// value in the top-level <c>warnings</c> array with code <c>STRUCT_MEMBER_INIT_VALUE_IGNORED</c>.
/// </summary>
public static class StructMemberInitValuePolicy
{
    public const string WarningCode = "STRUCT_MEMBER_INIT_VALUE_IGNORED";

    /// <summary>Returns the warning for one member, or null when initValue is missing/blank.</summary>
    public static string? BuildWarning(string structName, string memberName, string? rawInitValue)
    {
        string value = (rawInitValue ?? "").Trim();
        if (value.Length == 0) return null;
        return $"{WarningCode}: struct '{structName}' member '{memberName}' initValue '{value}' is ignored because AutoShop .stru has no member default-value field; set the initial value on the variable/FB instance instead.";
    }

    /// <summary>Collects warnings for every non-empty member initValue in a <c>structs</c> JSON array.</summary>
    public static List<string> CollectWarnings(JsonElement structsElem)
    {
        var warnings = new List<string>();
        if (structsElem.ValueKind != JsonValueKind.Array) return warnings;

        foreach (JsonElement st in structsElem.EnumerateArray())
        {
            string structName = ReadText(st, "name");
            if (!st.TryGetProperty("members", out JsonElement members) || members.ValueKind != JsonValueKind.Array)
                continue;
            foreach (JsonElement m in members.EnumerateArray())
            {
                string memberName = ReadText(m, "name");
                string? warning = BuildWarning(structName, memberName, ReadText(m, "initValue"));
                if (warning != null) warnings.Add(warning);
            }
        }
        return warnings;
    }

    // Mirrors the worker's GetStr coercion: strings as-is, numbers/booleans as raw JSON text.
    private static string ReadText(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out JsonElement p))
            return "";
        return p.ValueKind switch
        {
            JsonValueKind.String => p.GetString() ?? "",
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => p.GetRawText(),
            _ => ""
        };
    }
}
