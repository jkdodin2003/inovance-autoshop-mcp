using System.Collections.Generic;
using System.Text.Json;
using InovanceAutoshop.Worker.EtherCat;

namespace InovanceAutoshop.Worker;

partial class AutoshopEngine
{
    private object HandleDiagnoseEtherCat(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        List<string> esiDirs = GetOptionalStringList(args, "esiDirs");
        return EtherCatDiagnosticService.Diagnose(projectPath, esiDirs);
    }
}
