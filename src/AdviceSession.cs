using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarmonyLib;

namespace SpireDuel;

internal sealed class AdviceSession : IDisposable
{
    private static readonly string AdvisorDirectory = SelectAdvisorDirectory();
    private static AdviceSession? bundledSession;
    private readonly string runtime;
    private string GuideDirectory => Path.Combine(runtime, AdvisorDirectory == "advisor" ? "guide" : "guide-v1.9.0");
    private Type? entry;
    private MethodInfo? labelAction;
    private object? loop;
    private Process? server;
    private int port;
    private bool ownsAdvisor;
    internal bool AllowFrames { get; set; }

    internal AdviceSession(string runtimeRoot) => runtime = runtimeRoot;

    internal static bool IsBundledReady(string runtimeRoot)
    {
        string engine = Path.Combine(runtimeRoot, "engine-v1");
        return File.Exists(Path.Combine(engine, "ready")) &&
            (AdvisorDirectory == "advisor" || File.Exists(Path.Combine(engine, AdvisorDirectory, "ready")));
    }

    internal bool TryConnect()
    {
        string engine = Path.Combine(runtime, "engine-v1");
        if (entry == null)
        {
            var existing = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(assembly => assembly.GetName().Name == "SpireAdvisor");
            if (existing?.GetType("SpireAdvisor.Entry") is { } external &&
                external.GetField("Loop")?.GetValue(null) != null)
            {
                Bind(existing);
            }
            else
            {
                if (!IsBundledReady(runtime)) return false;
                StartBundledAdvisor(engine, existing);
            }
        }
        if (ownsAdvisor && server?.HasExited == true) StartServer(engine);
        loop = entry!.GetField("Loop")?.GetValue(null);
        return loop != null;
    }

    internal long ScanGeneration => Property("ScanGeneration") is long generation ? generation : -1;
    internal ulong DecisionHash => Property("DecisionHash") is ulong hash ? hash : 0;
    internal bool HasDecision => Property("AskDecision") != null || AutomaticDecision(out _) != null;

    internal void Refresh() => loop?.GetType().GetMethod("RequestImmediateScan")?.Invoke(loop, null);

    internal string? GetAdvice()
    {
        var decision = AutomaticDecision(out int row);
        if (decision == null)
        {
            decision = Property("AskDecision");
            if (decision == null || Property("AskReply") is not JsonObject reply ||
                reply["actions"] is not JsonArray actions || actions.Count == 0 ||
                actions[0]?["row"] is not JsonValue value || !value.TryGetValue<int>(out row)) return null;
        }
        if (row < 0) return null;
        if (decision.GetType().GetProperty("Actions")?.GetValue(decision) is
                System.Collections.ICollection legal && row >= legal.Count) return null;
        return labelAction?.Invoke(null, new[] { decision, (object)row }) as string;
    }

    private object? AutomaticDecision(out int row)
    {
        row = -1;
        var scan = Property("LastScan");
        var type = scan?.GetType();
        if (type?.GetField("State")?.GetValue(scan)?.ToString() != "Auto" ||
            type.GetField("AutoIndex")?.GetValue(scan) is not int automatic || automatic < 0) return null;
        row = automatic;
        return type.GetField("Decision")?.GetValue(scan);
    }

    private object? Property(string name) => loop?.GetType().GetProperty(name)?.GetValue(loop);

    private void Bind(Assembly assembly)
    {
        entry = assembly.GetType("SpireAdvisor.Entry", throwOnError: true);
        labelAction = assembly.GetType("SpireAdvisor.Decisions.Labels", throwOnError: true)!.GetMethod("Of");
        DuelReview.Bind(assembly);
    }

    private void StartBundledAdvisor(string engine, Assembly? existing)
    {
        string data = GuideDirectory;
        string source = Path.Combine(engine, AdvisorDirectory);
        string dll = Path.Combine(data, "SpireAdvisor.dll");
        Directory.CreateDirectory(data);
        if (existing == null)
        {
            File.Copy(Path.Combine(source, "SpireAdvisor.dll"), dll, overwrite: true);
            string vocabulary = Path.Combine(source, "vocab");
            foreach (var file in Directory.EnumerateFiles(vocabulary, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(data, "vocab", Path.GetRelativePath(vocabulary, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        var config = new
        {
            server_port = port, auto_manage_server = false, language = "en", top_n = 3,
            models_dir = Path.Combine(engine, "models"),
            start_visible = false, highlight_enabled = false, show_topbar_winrate = false,
            assist_click_enabled = false, autoplay_enabled = false, background_keep_alive = false,
            highlight_key = "F19", detail_key = "F20", toggle_key = "F21", assist_key = "F22",
            autoplay_key = "F23", settings_key = "F24",
        };
        var assembly = existing ?? (AssemblyLoadContext.GetLoadContext(typeof(DuelMod).Assembly) ??
            AssemblyLoadContext.Default).LoadFromAssemblyPath(dll);
        string adapter = Path.GetDirectoryName(assembly.Location)!;
        if (!string.Equals(adapter, data, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(DuelText.Get("설치된 SpireAdvisor의 준비가 아직 끝나지 않았습니다.", "The installed SpireAdvisor is still preparing.", "SpireAdvisor 尚未准备就绪。"));
        File.WriteAllText(Path.Combine(adapter, "SpireAdvisor.config.json"), JsonSerializer.Serialize(config));
        var readOnly = new Harmony("local.spire.duel.advice");
        var blockInput = new HarmonyMethod(typeof(AdviceSession), nameof(BlockGameInput));
        foreach (var (type, method) in new[] { ("AutoPlay", "Tick"), ("Assist", "Apply") })
            readOnly.Patch(AccessTools.Method(assembly.GetType("SpireAdvisor.Game." + type), method), prefix: blockInput);
        var advisorLoop = assembly.GetType("SpireAdvisor.Advisor.AdvisorLoop", throwOnError: true);
        readOnly.Patch(AccessTools.Method(advisorLoop, "OnFrame"),
            prefix: new HarmonyMethod(typeof(AdviceSession), nameof(BeforeBundledFrame)));
        StartServer(engine);
        Bind(assembly);
        ownsAdvisor = true;
        bundledSession = this;
        const string logVariable = "SPIRE_ADVISOR_LOG_DIR";
        string? previous = Environment.GetEnvironmentVariable(logVariable);
        Environment.SetEnvironmentVariable(logVariable, data);
        try { entry!.GetMethod("Init")!.Invoke(null, null); }
        finally { Environment.SetEnvironmentVariable(logVariable, previous); }
    }

    private static string SelectAdvisorDirectory()
    {
        string? gameFolder = Path.GetDirectoryName(Environment.ProcessPath);
        if (gameFolder != null)
        {
            string releasePath = Path.Combine(gameFolder, "release_info.json");
            if (File.Exists(releasePath))
            {
                var release = JsonNode.Parse(File.ReadAllText(releasePath));
                if (release?["version"]?.GetValue<string>() == "v0.115.0" &&
                    release["commit"]?.GetValue<string>() == "5b7e59a8")
                    return "advisor-v1.9.0";
            }
        }
        return "advisor";
    }

    private static bool BlockGameInput() => false;
    private static bool BeforeBundledFrame() => bundledSession?.AllowFrames == true;

    private void StartServer(string engine)
    {
        server?.Dispose();
        server = null;
        string advisor = Path.Combine(engine, AdvisorDirectory);
        string log = Path.Combine(GuideDirectory, "server.log");
        var info = new ProcessStartInfo(Path.Combine(engine, "python", "python.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = advisor,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (string argument in new[] {
            "-B", "-X", "utf8", Path.Combine(advisor, "server", "advisor_server.py"),
            "--models-dir", Path.Combine(engine, "models"), "--vocab-dir", Path.Combine(advisor, "vocab"),
            "--host", "127.0.0.1", "--port", port.ToString(), "--device", "cpu", "--parent-pid", Environment.ProcessId.ToString(),
        }) info.ArgumentList.Add(argument);
        var process = new Process { StartInfo = info };
        process.ErrorDataReceived += (_, line) =>
        {
            if (line.Data == null) return;
            try { File.AppendAllText(log, line.Data + "\n"); } catch (IOException) { }
        };
        try
        {
            if (!process.Start()) throw new InvalidOperationException(DuelText.Get("조언용 AI 프로세스를 열지 못했습니다.", "Could not start the advice AI process.", "无法启动建议 AI 进程。"));
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            server = process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (ReferenceEquals(bundledSession, this)) bundledSession = null;
        if (server == null) return;
        try { if (!server.HasExited) server.Kill(); } catch (InvalidOperationException) { }
        finally { server.Dispose(); server = null; }
    }
}
