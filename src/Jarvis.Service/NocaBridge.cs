using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Jarvis.Core.Store;

namespace Jarvis.Service;

/// <summary>
/// Optional integration with NVIDIA Open Computer Agent (NVIDIA/NOCA) CLI when installed on this machine or WSL.
/// Note: JARVIS already runs NOCA-style visual grid grounding, region zoom, and pointer control natively on Windows 11;
/// this bridge delegates to external `noca` only when the owner explicitly has NOCA configured for sandboxed VM workflows.
/// </summary>
public static class NocaBridge
{
    public static string? ResolveCommand(Settings settings)
    {
        var configured = settings.Get("noca.command")?.Trim();
        if (!string.IsNullOrEmpty(configured)) return configured;

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var exe in new[] { "noca.exe", "noca.cmd", "noca" })
            {
                var full = Path.Combine(dir.Trim(), exe);
                if (File.Exists(full)) return full;
            }
        }
        return null;
    }

    public static bool Available(Settings settings) => ResolveCommand(settings) != null;

    public static async Task<string> RunAsync(Settings settings, string query, string mode = "sequential", CancellationToken c = default)
    {
        var cmd = ResolveCommand(settings);
        if (cmd == null)
            return "NVIDIA NOCA CLI is not installed on this PC. JARVIS already runs built-in visual grounding (vision_look, zoom_look, click_at, drag_at) directly on Windows.";

        var parts = SplitCommand(cmd);
        var psi = new ProcessStartInfo(parts.Exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in parts.Args) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add("--mode");
        psi.ArgumentList.Add(string.Equals(mode, "parallel", StringComparison.OrdinalIgnoreCase) ? "parallel" : "sequential");
        psi.ArgumentList.Add(query);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start noca process.");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(c);
        cts.CancelAfter(TimeSpan.FromMinutes(3));
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var outTask = Task.Run(async () => stdout.Append(await p.StandardOutput.ReadToEndAsync(cts.Token)), cts.Token);
        var errTask = Task.Run(async () => stderr.Append(await p.StandardError.ReadToEndAsync(cts.Token)), cts.Token);

        await p.WaitForExitAsync(cts.Token);
        await Task.WhenAll(outTask, errTask);

        var text = stdout.ToString().Trim();
        if (p.ExitCode != 0)
        {
            var err = stderr.ToString().Trim();
            return $"NOCA exited with code {p.ExitCode}: {(err.Length > 0 ? err : text)}";
        }
        return FormatResult(text);
    }

    internal static (string Exe, string[] Args) SplitCommand(string cmd)
    {
        var tokens = new List<string>();
        var cur = new StringBuilder();
        bool q = false;
        foreach (var ch in cmd)
        {
            if (ch == '"') { q = !q; continue; }
            if (char.IsWhiteSpace(ch) && !q)
            {
                if (cur.Length > 0) { tokens.Add(cur.ToString()); cur.Clear(); }
            }
            else cur.Append(ch);
        }
        if (cur.Length > 0) tokens.Add(cur.ToString());
        return tokens.Count == 0 ? ("noca", []) : (tokens[0], [.. tokens.Skip(1)]);
    }

    static string FormatResult(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "NOCA completed with no output.";
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var status = doc.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;
                var summary = doc.RootElement.TryGetProperty("summary", out var sm) ? sm.GetString()
                    : doc.RootElement.TryGetProperty("result", out var r) ? r.ToString() : null;
                if (!string.IsNullOrWhiteSpace(summary))
                    return $"[NOCA {(status ?? "done")}] {summary}";
            }
        }
        catch (JsonException) { }
        return raw.Length > 1500 ? raw[..1500] + "…" : raw;
    }
}
