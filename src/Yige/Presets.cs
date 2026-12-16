using System.ComponentModel;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace Yige;

// 预设与 library.json 完全独立：动作组合直接写在本文件里，便于后续快速新增高频场景。

public sealed record StepOutcome(bool Succeeded, string Message)
{
    public static StepOutcome Ok(string message = "已就绪") => new(true, message);
    public static StepOutcome Fail(string message) => new(false, message);
}

// 预设步骤只通过该接口触碰系统，单元测试可替换为假实现。
public interface IPresetEnvironment
{
    string Expand(string value);
    bool Exists(string path);
    IReadOnlyList<string> Find(string directory, string pattern);
    bool IsRunning(string process);
    bool Activate(string process);
    void Start(string path);
    Task<bool> SendToTrayWhenReadyAsync(string process, CancellationToken ct);
    Task<StepOutcome> EnsureFlClashProxyAsync(CancellationToken ct);
}

public interface IPresetStep
{
    string Name { get; }
    Task<StepOutcome> ExecuteAsync(IPresetEnvironment env, CancellationToken ct);
}

public sealed record PresetDefinition(string Id, string Name, string Description, string Glyph, IReadOnlyList<IPresetStep> Steps);

public sealed record PresetRunResult(bool Succeeded, string Summary, IReadOnlyList<string> Errors);

// 按候选顺序定位程序文件；带 * 或 ? 的候选会作为目录通配符回退。
public sealed class LaunchAppStep : IPresetStep
{
    public string Name { get; }
    public IReadOnlyList<string> Candidates { get; }
    public IReadOnlyList<string> Processes { get; }
    public bool ActivateIfRunning { get; }
    public bool StartInBackground { get; }
    public IReadOnlyList<string> Excludes { get; }

    public LaunchAppStep(string name, IReadOnlyList<string> candidates, IReadOnlyList<string>? processes = null,
        bool activateIfRunning = false, IReadOnlyList<string>? excludes = null, bool startInBackground = false)
    {
        Name = name;
        Candidates = candidates;
        Processes = processes ?? [];
        ActivateIfRunning = activateIfRunning;
        StartInBackground = startInBackground;
        if (startInBackground && Processes.Count == 0)
            throw new ArgumentException("后台启动需要提供进程名。", nameof(processes));
        // 目录通配常常会碰到卸载程序，默认排除。
        Excludes = excludes ?? ["Uninstall*"];
    }

    public IReadOnlyList<string> Resolve(IPresetEnvironment env)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in Candidates)
        {
            var expanded = env.Expand(candidate);
            int slash = Math.Max(expanded.LastIndexOf('\\'), expanded.LastIndexOf('/'));
            var file = slash >= 0 ? expanded[(slash + 1)..] : expanded;
            IReadOnlyList<string> matches;
            if (file.Contains('*') || file.Contains('?'))
            {
                var directory = slash > 0 ? expanded[..slash] : Environment.CurrentDirectory;
                matches = env.Find(directory, file);
            }
            else matches = env.Exists(expanded) ? new[] { expanded } : Array.Empty<string>();
            foreach (var match in matches)
                if (!Excluded(match) && seen.Add(match)) found.Add(match);
        }
        return found;
    }

    bool Excluded(string path)
    {
        var file = Path.GetFileName(path);
        foreach (var pattern in Excludes)
            if (FileSystemName.MatchesSimpleExpression(pattern, file, ignoreCase: true)) return true;
        return false;
    }

    public async Task<StepOutcome> ExecuteAsync(IPresetEnvironment env, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = Resolve(env).FirstOrDefault();
        if (path == null) return StepOutcome.Fail($"未找到{Name}，请确认已安装，或在 Presets.cs 中补充候选路径。");
        if (ActivateIfRunning)
            foreach (var process in Processes)
            {
                ct.ThrowIfCancellationRequested();
                if (env.IsRunning(process) && env.Activate(process))
                    return StepOutcome.Ok($"已切换到正在运行的{Name}。");
            }
        // 已在托盘中运行的代理不能再次 Shell 启动：单实例应用会把主窗口重新显示出来。
        if (StartInBackground && Processes.Any(env.IsRunning))
            return StepOutcome.Ok($"{Name}已在后台运行。");
        try
        {
            env.Start(path);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return StepOutcome.Fail($"无法启动{Name}：{e.Message}");
        }
        if (StartInBackground)
        {
            if (!await env.SendToTrayWhenReadyAsync(Processes[0], ct))
                return StepOutcome.Fail($"{Name} 已启动，但窗口未能自动收起，请手动关闭一次或检查其关闭到托盘设置。");
            return StepOutcome.Ok($"已在后台启动{Name}。");
        }
        return StepOutcome.Ok($"已启动{Name}。");
    }
}

// FlClash 需要「启动 + 确保自动运行代理核心 + 等待本地端口就绪」，不接管系统代理，单独交给控制器。
public sealed class FlClashProxyStep : IPresetStep
{
    public string Name => "FlClash 代理服务";
    public Task<StepOutcome> ExecuteAsync(IPresetEnvironment env, CancellationToken ct) => env.EnsureFlClashProxyAsync(ct);
}

public sealed class PresetRunner
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);
    private readonly IPresetEnvironment _environment;
    private readonly TimeSpan _timeout;

    public PresetRunner(IPresetEnvironment? environment = null, TimeSpan? timeout = null)
    {
        _environment = environment ?? new PresetEnvironment();
        _timeout = timeout ?? DefaultTimeout;
    }

    // 所有步骤同时触发，单步失败或超时都不影响其他步骤继续完成。
    public async Task<PresetRunResult> RunAsync(PresetDefinition preset, CancellationToken ct = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_timeout);
        var outcomes = await Task.WhenAll(preset.Steps.Select(step => Run(step, deadline.Token)));
        var errors = outcomes.Where(o => !o.Succeeded).Select(o => o.Message).ToArray();
        var summary = errors.Length == 0
            ? $"「{preset.Name}」已全部就绪。"
            : $"「{preset.Name}」有 {errors.Length} 项未完成。";
        return new PresetRunResult(errors.Length == 0, summary, errors);
    }

    private async Task<StepOutcome> Run(IPresetStep step, CancellationToken ct)
    {
        try { return await step.ExecuteAsync(_environment, ct); }
        catch (OperationCanceledException) { return StepOutcome.Fail($"{step.Name}：执行超时（超过 {_timeout.TotalSeconds:0} 秒）。"); }
        catch (Exception e) { return StepOutcome.Fail($"{step.Name}：{e.Message}"); }
    }
}

// 真实系统实现：只在这里触碰进程、文件与注册表。
public sealed class PresetEnvironment : IPresetEnvironment
{
    private readonly Lazy<FlClashProxyController> _flclash = new(() => new FlClashProxyController());

    public string Expand(string value) => Environment.ExpandEnvironmentVariables(value);

    public bool Exists(string path) => File.Exists(path);

    public IReadOnlyList<string> Find(string directory, string pattern)
    {
        if (!Directory.Exists(directory)) return [];
        try
        {
            return Directory.EnumerateFiles(directory, pattern, new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    public bool IsRunning(string process)
    {
        var items = Process.GetProcessesByName(process);
        try
        {
            foreach (var item in items)
            {
                // 进程可能在枚举与查询窗口之间退出。
                try { if (item.MainWindowHandle != 0) return true; }
                catch (InvalidOperationException) { }
            }
            return false;
        }
        finally
        {
            foreach (var item in items) item.Dispose();
        }
    }

    public bool Activate(string process)
    {
        var items = Process.GetProcessesByName(process);
        try
        {
            foreach (var item in items)
            {
                try
                {
                    if (item.MainWindowHandle == 0) continue;
                    // 仅在最小化时还原，避免把用户已最大化的窗口取消最大化。
                    if (PresetNative.IsIconic(item.MainWindowHandle))
                        PresetNative.ShowWindow(item.MainWindowHandle, 9); // SW_RESTORE
                    PresetNative.SetForegroundWindow(item.MainWindowHandle);
                    return true;
                }
                catch (InvalidOperationException) { }
            }
            return false;
        }
        finally
        {
            foreach (var item in items) item.Dispose();
        }
    }

    public void Start(string path) => _ = Process.Start(new ProcessStartInfo(path)
    {
        UseShellExecute = true,
        WorkingDirectory = Path.GetDirectoryName(path)!
    });

    public Task<bool> SendToTrayWhenReadyAsync(string process, CancellationToken ct) =>
        PresetWindow.SendToTrayWhenReadyAsync(process, ct);

    public Task<StepOutcome> EnsureFlClashProxyAsync(CancellationToken ct) => _flclash.Value.EnsureRunningWithProxyEnabledAsync(ct);
}

internal static class PresetNative
{
    [DllImport("user32.dll")]
    internal static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")]
    internal static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")]
    internal static extern bool SetForegroundWindow(nint hwnd);
}

public static class PresetRegistry
{
    private const string ProgramData = @"%ProgramData%\Microsoft\Windows\Start Menu\Programs";
    private const string UserPrograms = @"%APPDATA%\Microsoft\Windows\Start Menu\Programs";

    public static IReadOnlyList<PresetDefinition> All { get; } =
    [
        new PresetDefinition(
            "dev-workspace",
            "开发工作台",
            "后台启动 Clash Verge、FlClash，打开 T3 Code，并启动 FlClash 代理服务（7890）",
            "\uE945",
            [
                // 已在托盘中运行时不重复唤起；冷启动后自动收起到托盘。
                new LaunchAppStep("Clash Verge",
                [
                    @"%ProgramFiles%\Clash Verge\clash-verge.exe",
                    ProgramData + @"\Clash Verge.lnk",
                    UserPrograms + @"\Clash Verge.lnk"
                ], processes: ["clash-verge"], startInBackground: true),
                new LaunchAppStep("T3 Code",
                [
                    @"%LOCALAPPDATA%\Programs\t3code\T3 Code (Nightly).exe",
                    @"%LOCALAPPDATA%\Programs\t3code\T3 Code*.exe",
                    UserPrograms + @"\T3 Code (Nightly).lnk",
                    ProgramData + @"\T3 Code*.lnk",
                    UserPrograms + @"\T3 Code*.lnk"
                ], processes: ["T3 Code (Nightly)", "T3 Code"], activateIfRunning: true),
                new FlClashProxyStep()
            ])
    ];
}
