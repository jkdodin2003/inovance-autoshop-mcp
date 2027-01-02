namespace InovanceAutoshop.Tests;

using System.Diagnostics;
using System.Text;
using System.Text.Json;

/// <summary>
/// Shared test-host helpers for locating the repository root and the built MCP server
/// executable. Resolution order (both for the repo root and the exe):
/// 1. Explicit environment override (<c>AUTOSHOP_REPO_ROOT</c> / <c>AUTOSHOP_MCP_EXE</c>) —
///    required when tests run from an output redirected outside the repo, e.g.
///    <c>dotnet test --artifacts-path …</c>.
/// 2. Walk up from the test assembly location, then from the current working directory,
///    looking for the <c>InovanceAutoshopMcp.sln</c> marker.
/// The exe default prefers the Release build output and falls back to Debug.
/// </summary>
public static class McpTestHost
{
    public const string RepoRootEnvVar = "AUTOSHOP_REPO_ROOT";
    public const string McpExeEnvVar = "AUTOSHOP_MCP_EXE";

    public static string RepoRoot
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable(RepoRootEnvVar);
            if (!string.IsNullOrWhiteSpace(env) && File.Exists(Path.Combine(env, "InovanceAutoshopMcp.sln")))
                return Path.GetFullPath(env);

            string? root = FindRepoRoot(AppContext.BaseDirectory) ?? FindRepoRoot(Environment.CurrentDirectory);
            if (root is not null) return root;

            throw new DirectoryNotFoundException(
                $"Could not locate InovanceAutoshopMcp.sln ancestor. " +
                $"Set {RepoRootEnvVar} to the repository root when tests run outside the repo tree (e.g. --artifacts-path).");
        }
    }

    public static string ResolveMcpExePath()
    {
        string? env = Environment.GetEnvironmentVariable(McpExeEnvVar);
        if (!string.IsNullOrWhiteSpace(env)) return env;

        string root = RepoRoot;
        string rel = Path.Combine(root, "src", "InovanceAutoshop.McpServer", "bin", "Release", "net8.0", "inovance-autoshop-mcp.exe");
        if (File.Exists(rel)) return rel;
        string dbg = Path.Combine(root, "src", "InovanceAutoshop.McpServer", "bin", "Debug", "net8.0", "inovance-autoshop-mcp.exe");
        return File.Exists(dbg) ? dbg : rel;
    }

    /// <summary>
    /// Runs <c>inovance-autoshop-mcp cli &lt;toolName&gt; @args.json</c> and returns the process exit code and
    /// captured UTF-8 streams. CLI exit code is 0 when the top-level JSON does not report ok=false; a
    /// tool that returns ok=false exits 1 with the JSON on stdout (fatal startup errors go to stdout as well).
    /// </summary>
    public static (int ExitCode, string StdOut, string StdErr) RunCliTool(string toolName, object args, int timeoutMs = 180_000)
    {
        string exe = ResolveMcpExePath();
        if (!File.Exists(exe)) throw new FileNotFoundException("MCP exe not built; build the solution in Release first.", exe);

        string tmpArg = Path.Combine(Path.GetTempPath(), "mcp_cli_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(tmpArg, JsonSerializer.Serialize(args), new UTF8Encoding(false));
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = RepoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("cli");
            psi.ArgumentList.Add(toolName);
            psi.ArgumentList.Add("@" + tmpArg);

            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start MCP exe.");
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException($"{toolName} did not exit within {timeoutMs} ms.");
            }
            p.WaitForExit();
            return (p.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
        }
        finally
        {
            if (File.Exists(tmpArg)) File.Delete(tmpArg);
        }
    }

    private static string? FindRepoRoot(string? start)
    {
        string dir = start ?? "";
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "InovanceAutoshopMcp.sln"))) return dir;
            dir = Path.GetDirectoryName(dir) ?? "";
        }
        return null;
    }
}
