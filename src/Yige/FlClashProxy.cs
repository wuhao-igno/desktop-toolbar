using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yige;

// FlClash 把全部设置塞进 shared_preferences.json 的 flutter.config 字符串里。
// 只控制自动运行代理内核（autoRun）并确认本地端口就绪，不接管 Windows 系统代理。
public sealed record FlClashSettings(bool AutoRun, bool SystemProxy, int Port);

public sealed record SharedPreferencesPatch(string UpdatedJson, int Port, bool Changed);

// 进程与端口探测的可注入接口，测试不会触碰真实环境。
public interface IFlClashHost
{
    bool Running(string process);
    void Stop(string process);
    void Start(string path);
    Task<bool> SendToTrayWhenReadyAsync(string process, CancellationToken ct);
    Task<bool> ListeningAsync(int port, CancellationToken ct);
}

public sealed class FlClashProxyController
{
    public const string ProcessName = "FlClash";
    public const string CoreProcessName = "FlClashCore";
    public const int DefaultPort = 7890;
    public static IReadOnlyList<string> ExecutableCandidates { get; } =
    [
        @"%ProgramFiles%\FlClash\FlClash.exe",
        @"%LOCALAPPDATA%\Programs\FlClash\FlClash.exe",
        @"%ProgramData%\Microsoft\Windows\Start Menu\Programs\FlClash.lnk",
        @"%APPDATA%\Microsoft\Windows\Start Menu\Programs\FlClash.lnk"
    ];

    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(12);
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly IFlClashHost _host;
    private readonly string _preferences;
    private readonly string? _executable;

    public FlClashProxyController(IFlClashHost? host = null, string? preferencesPath = null, string? executablePath = null)
    {
        _host = host ?? new WindowsFlClashHost();
        _preferences = preferencesPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "com.follow", "clash", "shared_preferences.json");
        _executable = executablePath;
    }

    public string PreferencesPath => _preferences;

    public string? LocateExecutable() =>
        _executable ?? ExecutableCandidates.Select(Environment.ExpandEnvironmentVariables).FirstOrDefault(File.Exists);

    // ---- 纯配置解析与修补 ----

    public static FlClashSettings ReadSharedPreferences(string rawJson)
    {
        var (_, config) = Parse(rawJson);
        var app = Child(config, "appSettingProps", false);
        var network = Child(config, "networkProps", false);
        return new FlClashSettings(Flag(app, "autoRun"), Flag(network, "systemProxy"), Port(config));
    }

    public static SharedPreferencesPatch PatchSharedPreferences(string rawJson)
    {
        var (root, config) = Parse(rawJson);
        var app = Child(config, "appSettingProps", true)!;
        var changed = !Flag(app, "autoRun");
        // 仅开启启动时自动运行代理核心，绝不修改 networkProps.systemProxy。
        app["autoRun"] = true;
        var port = Port(config);
        // 只替换 flutter.config 字符串，外层与其他内层字段原样保留。
        root["flutter.config"] = config.ToJsonString(Json);
        return new SharedPreferencesPatch(root.ToJsonString(Json), port, changed);
    }

    private static (JsonObject Root, JsonObject Config) Parse(string rawJson)
    {
        JsonObject root;
        try
        {
            if (JsonNode.Parse(rawJson) is not JsonObject parsed)
                throw new InvalidOperationException("FlClash 配置文件格式不正确，无法启动代理服务。");
            root = parsed;
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException("FlClash 配置文件不是有效的 JSON，无法启动代理服务。", e);
        }
        var node = root["flutter.config"];
        if (node == null) throw new InvalidOperationException("FlClash 配置缺少 flutter.config，无法启动代理服务。");
        if (node is not JsonValue value || !value.TryGetValue<string>(out var inner) || string.IsNullOrWhiteSpace(inner))
            throw new InvalidOperationException("FlClash 配置的 flutter.config 不是有效的 JSON 字符串，无法启动代理服务。");
        JsonObject config;
        try
        {
            if (JsonNode.Parse(inner) is not JsonObject parsed)
                throw new InvalidOperationException("FlClash 配置的 flutter.config 不是 JSON 对象，无法启动代理服务。");
            config = parsed;
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException("FlClash 配置的 flutter.config 不是有效的 JSON，无法启动代理服务。", e);
        }
        return (root, config);
    }

    private static JsonObject? Child(JsonObject parent, string name, bool create)
    {
        var node = parent[name];
        if (node is JsonObject obj) return obj;
        if (node != null)
            throw new InvalidOperationException($"FlClash 配置的 {name} 不是有效对象，无法启动代理服务。");
        if (!create) return null;
        var created = new JsonObject();
        parent[name] = created;
        return created;
    }

    private static bool Flag(JsonObject? obj, string name) =>
        obj?[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    private static int Number(JsonObject? obj, string name) =>
        obj?[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;

    private static int Port(JsonObject config)
    {
        var clash = Child(config, "patchClashConfig", false);
        var port = Number(clash, "mixed-port");
        if (port <= 0) port = Number(clash, "port");
        return port > 0 ? port : DefaultPort;
    }

    // ---- 原子写入 ----

    public static void WriteSharedPreferences(string path, string json)
    {
        var temp = path + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            // UTF-8 无 BOM，先落临时文件并刷盘，再整体替换，异常时不破坏原文件。
            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // ---- 运行时启动代理服务流程 ----

    public async Task<StepOutcome> EnsureRunningWithProxyEnabledAsync(CancellationToken ct)
    {
        SharedPreferencesPatch? patch = null;
        FlClashSettings? settings = null;
        if (File.Exists(_preferences))
        {
            try
            {
                var raw = File.ReadAllText(_preferences);
                settings = ReadSharedPreferences(raw);
                patch = PatchSharedPreferences(raw);
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return StepOutcome.Fail("FlClash 配置读取失败：" + e.Message);
            }
        }

        var port = patch?.Port ?? settings?.Port ?? DefaultPort;
        var running = _host.Running(ProcessName);
        var listening = await _host.ListeningAsync(port, ct);

        // 幂等快路径：FlClash 已在运行且本地代理端口已监听，不重启、不断流。
        if (running && listening)
            return StepOutcome.Ok($"FlClash 代理服务已在运行（127.0.0.1:{port}）。");

        var executable = LocateExecutable();
        if (executable == null) return StepOutcome.Fail("未找到 FlClash，请确认已安装 FlClash。");

        if (running)
        {
            _host.Stop(ProcessName);
            _host.Stop(CoreProcessName);
            if (!await WaitExitAsync(ct))
                return StepOutcome.Fail("未能退出正在运行的 FlClash，请手动退出 FlClash 后重试。");
        }

        if (patch is { Changed: true })
        {
            try { WriteSharedPreferences(_preferences, patch.UpdatedJson); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return StepOutcome.Fail("无法写入 FlClash 配置：" + e.Message);
            }
        }

        try { _host.Start(executable); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return StepOutcome.Fail("无法启动 FlClash：" + e.Message);
        }

        // 启动后马上等主窗口出现并收起到托盘；等待端口就绪期间不再弹出前台窗口。
        var hide = _host.SendToTrayWhenReadyAsync(ProcessName, ct);
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < ReadyTimeout)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(250, ct);
            if (!await _host.ListeningAsync(port, ct)) continue;
            if (!await hide)
                return StepOutcome.Fail("FlClash 已启动并监听端口，但窗口未能自动收起，请手动关闭一次或检查其关闭到托盘设置。");
            return StepOutcome.Ok($"FlClash 代理服务已启动（127.0.0.1:{port}）。");
        }

        await hide;
        return StepOutcome.Fail($"FlClash 已启动，但代理端口 {port} 未就绪，请检查 FlClash 订阅配置。");
    }

    private async Task<bool> WaitExitAsync(CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < ExitTimeout)
        {
            if (!_host.Running(ProcessName) && !_host.Running(CoreProcessName)) return true;
            ct.ThrowIfCancellationRequested();
            await Task.Delay(100, ct);
        }
        return !_host.Running(ProcessName);
    }

    internal static async Task<bool> ListeningAsync(int port, CancellationToken ct)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(300));
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
        catch (SocketException) { return false; }
    }
}

public sealed class WindowsFlClashHost : IFlClashHost
{
    public bool Running(string process)
    {
        var items = Process.GetProcessesByName(process);
        try { return items.Length > 0; }
        finally { foreach (var item in items) item.Dispose(); }
    }

    public void Stop(string process)
    {
        foreach (var item in Process.GetProcessesByName(process))
        {
            try { item.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException) { }
            finally { item.Dispose(); }
        }
    }

    public void Start(string path) => _ = Process.Start(new ProcessStartInfo(path)
    {
        UseShellExecute = true,
        WorkingDirectory = Path.GetDirectoryName(path)!
    });

    public Task<bool> SendToTrayWhenReadyAsync(string process, CancellationToken ct) =>
        PresetWindow.SendToTrayWhenReadyAsync(process, ct);

    public Task<bool> ListeningAsync(int port, CancellationToken ct) => FlClashProxyController.ListeningAsync(port, ct);
}
