using System.Text.Json;
using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

public class StructMemberInitValueTests
{
    [Fact]
    public void CollectWarnings_ReportsOnlyNonEmptyMemberInitValues()
    {
        using JsonDocument doc = JsonDocument.Parse("""
        {
          "structs": [
            {
              "name": "ST_Recipe",
              "members": [
                { "name": "iCount", "dataType": "INT", "initValue": "50" },
                { "name": "rSpeed", "dataType": "REAL", "initValue": 18.5 },
                { "name": "bEnable", "dataType": "BOOL", "initValue": "TRUE" },
                { "name": "iZero", "dataType": "INT", "initValue": "0" },
                { "name": "sBlank", "dataType": "STRING", "initValue": "" },
                { "name": "sSpaces", "dataType": "STRING", "initValue": "   " },
                { "name": "sMissing", "dataType": "STRING" }
              ]
            },
            {
              "name": "ST_Empty",
              "members": [
                { "name": "bFlag", "dataType": "BOOL", "initValue": "" }
              ]
            }
          ]
        }
        """);

        List<string> warnings = StructMemberInitValuePolicy.CollectWarnings(doc.RootElement.GetProperty("structs"));

        Assert.Equal(4, warnings.Count);
        Assert.All(warnings, w => Assert.StartsWith(StructMemberInitValuePolicy.WarningCode + ":", w));
        Assert.Contains(warnings, w => w.Contains("struct 'ST_Recipe'") && w.Contains("member 'iCount'") && w.Contains("initValue '50'"));
        Assert.Contains(warnings, w => w.Contains("member 'rSpeed'") && w.Contains("initValue '18.5'"));
        Assert.Contains(warnings, w => w.Contains("member 'bEnable'") && w.Contains("initValue 'TRUE'"));
        Assert.Contains(warnings, w => w.Contains("member 'iZero'") && w.Contains("initValue '0'"));
        Assert.DoesNotContain(warnings, w => w.Contains("sBlank") || w.Contains("sSpaces") || w.Contains("sMissing") || w.Contains("ST_Empty"));
    }

    [Fact]
    public void CollectWarnings_ReturnsEmptyForNonArrayAndEmptyStructs()
    {
        using JsonDocument doc = JsonDocument.Parse("""{"structs": []}""");
        Assert.Empty(StructMemberInitValuePolicy.CollectWarnings(doc.RootElement.GetProperty("structs")));

        using JsonDocument nonArray = JsonDocument.Parse("""{"structs": {"name": "ST_X"}}""");
        Assert.Empty(StructMemberInitValuePolicy.CollectWarnings(nonArray.RootElement.GetProperty("structs")));
    }

    [Fact]
    public void ToolCatalog_DocumentsStructMemberInitValueAsIgnored()
    {
        var upsert = InovanceAutoshop.McpServer.McpToolCatalog.FindTool("autoshop_upsert_structs");
        Assert.NotNull(upsert);
        string toolDescription = upsert!.Description;
        Assert.Contains("STRUCT_MEMBER_INIT_VALUE_IGNORED", toolDescription);
        Assert.Contains("ignored", toolDescription, StringComparison.OrdinalIgnoreCase);

        var memberSchema = upsert.InputSchema["properties"]!["structs"]!["items"]!["properties"]!["members"]!["items"]!["properties"]!.AsObject();
        string initValueDescription = memberSchema["initValue"]!["description"]!.GetValue<string>();
        Assert.Contains("STRUCT_MEMBER_INIT_VALUE_IGNORED", initValueDescription);
        Assert.Contains("ignored", initValueDescription, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("variables/FB instances", initValueDescription);

        var build = InovanceAutoshop.McpServer.McpToolCatalog.FindTool("autoshop_build_project");
        Assert.NotNull(build);
        string buildStructsDescription = build!.InputSchema["properties"]!["structs"]!["description"]!.GetValue<string>();
        Assert.Contains("initValue", buildStructsDescription);
        Assert.Contains("ignored", buildStructsDescription, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("warnings", buildStructsDescription, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("STRUCT_MEMBER_INIT_VALUE_IGNORED", buildStructsDescription);
    }
}
