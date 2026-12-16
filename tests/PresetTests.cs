using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yige;

internal static class PresetTests
{
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static void Run(string tempDir)
    {
        PatchSharedPreferences();
        AtomicWrite(tempDir);
        ControllerFlow(tempDir);
        BackgroundLaunch();
        Runner();
        Candidates(tempDir);
        Registry();
        Console.WriteLine("FlClash 配置修补、原子写入、预设执行与注册表测试通过");
    }

    // 尽量贴近真实文件：外层是对象，内层 flutter.config 是序列化后的 JSON 字符串。
    private static string Inner(bool autoRun = false, bool systemProxy = false,
        string portFields = "\"mixed-port\": 7890, \"port\": 7891") => $$"""
        {
          "appSettingProps": { "autoRun": {{(autoRun ? "true" : "false")}}, "silentStart": true, "minimizeOnExit": true },
          "networkProps": { "systemProxy": {{(systemProxy ? "true" : "false")}}, "bypassDomain": ["localhost", "*.local"] },
          "patchClashConfig": { {{portFields}}, "mode": "rule" },
          "currentProfileId": "订阅-主用",
          "filters": [
            { "name": "规则😀", "regex": "^https?://.*\\.example\\.com/.*$", "enabled": true }
          ],
          "windowGeometry": { "x": 100, "y": 200, "width": 800, "height": 600 }
        }
        """;

    private static string Outer(string inner) => new JsonObject
    {
        ["flutter.config"] = inner,
        ["flutter.version"] = "3.35.0",
        ["flutter.upgradeVersion"] = "1"
    }.ToJsonString(Readable);

    private static JsonObject Unwrap(string raw) =>
        JsonNode.Parse(JsonNode.Parse(raw)!.AsObject()["flutter.config"]!.GetValue<string>())!.AsObject();

    private static void PatchSharedPreferences()
    {
        var patch = FlClashProxyController.PatchSharedPreferences(Outer(Inner()));
        Check(patch.Changed, "未开启 autoRun 时应报告 Changed");
        Check(patch.Port == 7890, $"端口解析错误：{patch.Port}");
        // UnsafeRelaxedJsonEscaping 保留中文原样；Emoji 会被编码成代理对，但解析后必须无损。
        Check(patch.UpdatedJson.Contains("规则"), "中文不应被转义");

        var config = Unwrap(patch.UpdatedJson);
        var app = config["appSettingProps"]!.AsObject();
        var network = config["networkProps"]!.AsObject();
        Check(app["autoRun"]!.GetValue<bool>(), "autoRun 未开启");
        Check(!network["systemProxy"]!.GetValue<bool>(), "不应改动 networkProps.systemProxy");
        Check(app["silentStart"]!.GetValue<bool>() && app["minimizeOnExit"]!.GetValue<bool>(), "appSettingProps 其他字段丢失");
        Check(config["currentProfileId"]!.GetValue<string>() == "订阅-主用", "currentProfileId 丢失");
        Check(config["windowGeometry"]!.AsObject()["height"]!.GetValue<int>() == 600, "windowGeometry 丢失");
        var filter = config["filters"]!.AsArray()[0]!.AsObject();
        Check(filter["name"]!.GetValue<string>() == "规则😀", "filters 中的中文与 Emoji 丢失");
        Check(filter["regex"]!.GetValue<string>() == "^https?://.*\\.example\\.com/.*$", "filters 中的正则丢失");
        Check(filter["enabled"]!.GetValue<bool>(), "filters 其他字段丢失");
        var outer = JsonNode.Parse(patch.UpdatedJson)!.AsObject();
        Check(outer["flutter.version"]!.GetValue<string>() == "3.35.0", "外层 flutter.version 丢失");
        Check(outer["flutter.upgradeVersion"]!.GetValue<string>() == "1", "外层 flutter.upgradeVersion 丢失");
        Check(outer["flutter.config"] is JsonValue, "flutter.config 应保持为字符串");

        // autoRun 已开启时不应再报告变更，且仍保持 systemProxy 原状（false）。
        var enabled = FlClashProxyController.PatchSharedPreferences(Outer(Inner(autoRun: true, systemProxy: false)));
        Check(!enabled.Changed, "autoRun 已开启时 Changed 应为 false");
        var enabledConfig = Unwrap(enabled.UpdatedJson);
        Check(enabledConfig["appSettingProps"]!.AsObject()["autoRun"]!.GetValue<bool>(), "已开启时 autoRun 被改写");
        Check(!enabledConfig["networkProps"]!.AsObject()["systemProxy"]!.GetValue<bool>(), "不应开启 systemProxy");

        Check(FlClashProxyController.PatchSharedPreferences(Outer(Inner(portFields: "\"mixed-port\": 17890"))).Port == 17890,
            "自定义 mixed-port 解析错误");
        Check(FlClashProxyController.PatchSharedPreferences(Outer(Inner(portFields: "\"mixed-port\": 0, \"port\": 17891"))).Port == 17891,
            "mixed-port 为 0 时应回退 port");
        Check(FlClashProxyController.PatchSharedPreferences(Outer(Inner(portFields: "\"mixed-port\": 0, \"port\": 0"))).Port == 7890,
            "无效端口应回退 7890");

        // 缺少 appSettingProps / patchClashConfig 时自动补齐，不强行创建或开启 systemProxy。
        var sparse = new JsonObject
        {
            ["currentProfileId"] = "只有配置",
            ["filters"] = new JsonArray()
        };
        var sparsePatch = FlClashProxyController.PatchSharedPreferences(Outer(sparse.ToJsonString(Readable)));
        var sparseConfig = Unwrap(sparsePatch.UpdatedJson);
        Check(sparsePatch.Port == 7890, "缺少 patchClashConfig 时应使用默认端口");
        Check(sparseConfig["appSettingProps"]!.AsObject()["autoRun"]!.GetValue<bool>(), "缺少 appSettingProps 时未补齐");
        Check(sparseConfig["networkProps"] == null, "不应无故写入 networkProps");
        Check(sparseConfig["currentProfileId"]!.GetValue<string>() == "只有配置", "补齐时丢失原有字段");

        Throws(() => FlClashProxyController.PatchSharedPreferences("{ 不是 JSON"), "JSON");
        Throws(() => FlClashProxyController.PatchSharedPreferences("""{"flutter.version":"3.35.0"}"""), "flutter.config");
        Throws(() => FlClashProxyController.PatchSharedPreferences("""{"flutter.config":"{ 不是 JSON"}"""), "JSON");
    }

    private static void AtomicWrite(string tempDir)
    {
        var dir = Directory.CreateDirectory(Path.Combine(tempDir, "flclash")).FullName;
        var path = Path.Combine(dir, "shared_preferences.json");
        var patch = FlClashProxyController.PatchSharedPreferences(Outer(Inner()));
        FlClashProxyController.WriteSharedPreferences(path, patch.UpdatedJson);
        Check(File.ReadAllText(path) == patch.UpdatedJson, "写入内容与返回值不一致");
        Check(!File.Exists(path + ".tmp"), "写入后残留 .tmp 文件");
        var bytes = File.ReadAllBytes(path);
        Check(bytes.Length > 3 && !(bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF), "不应写入 BOM");
        var reloaded = FlClashProxyController.ReadSharedPreferences(File.ReadAllText(path));
        Check(reloaded is { AutoRun: true, SystemProxy: false, Port: 7890 }, "写回后无法重新读取或误改 systemProxy");
    }

    private static void ControllerFlow(string tempDir)
    {
        var dir = Directory.CreateDirectory(Path.Combine(tempDir, "flclash-flow")).FullName;
        var prefs = Path.Combine(dir, "shared_preferences.json");
        var fakeExe = Path.Combine(dir, "FlClash.exe");
        File.WriteAllText(fakeExe, "");

        // 1. 幂等快路径：运行中 + 端口已监听（即使 systemProxy=false）-> 不停不启不改文件。
        File.WriteAllText(prefs, Outer(Inner(autoRun: false, systemProxy: false)));
        var fastHost = new FakeFlClashHost { IsRunning = true, IsListening = true };
        var fast = new FlClashProxyController(fastHost, prefs, fakeExe)
            .EnsureRunningWithProxyEnabledAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check(fast.Succeeded, "幂等快路径应成功：" + fast.Message);
        Check(fastHost.Stopped.Count == 0 && fastHost.Started.Count == 0 && fastHost.Trayed.Count == 0,
            "幂等快路径不应重启 FlClash 或收起用户已打开的窗口");

        // 2. 重启生效路径：运行中但端口未监听 -> 停进程、仅开启 autoRun（保持 systemProxy=false）、启动并等待端口就绪。
        File.WriteAllText(prefs, Outer(Inner(autoRun: false, systemProxy: false)));
        var restartHost = new FakeFlClashHost { IsRunning = true, IsListening = false };
        var restarted = new FlClashProxyController(restartHost, prefs, fakeExe)
            .EnsureRunningWithProxyEnabledAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check(restarted.Succeeded, "重启生效路径应成功：" + restarted.Message);
        Check(restartHost.Stopped.Contains(FlClashProxyController.ProcessName), "应先停止旧 FlClash 进程");
        Check(restartHost.Started.SequenceEqual([fakeExe]), "应重新启动 FlClash");
        Check(restartHost.Trayed.SequenceEqual([FlClashProxyController.ProcessName]), "重启后的 FlClash 应自动收起到托盘");
        var updated = FlClashProxyController.ReadSharedPreferences(File.ReadAllText(prefs));
        Check(updated is { AutoRun: true, SystemProxy: false }, "应仅开启 autoRun，保持 systemProxy 为 false");

        // 3. 已监听端口但窗口没能收起：应明确报告失败，而不是假装后台启动成功。
        File.WriteAllText(prefs, Outer(Inner(autoRun: true, systemProxy: false)));
        var stuckHost = new FakeFlClashHost { IsRunning = false, IsListening = false, TrayResult = false };
        var stuck = new FlClashProxyController(stuckHost, prefs, fakeExe)
            .EnsureRunningWithProxyEnabledAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check(!stuck.Succeeded && stuck.Message.Contains("未能"), "窗口未收起时应报告未完成");
    }

    private static void BackgroundLaunch()
    {
        var path = @"C:\Program Files\Clash Verge\clash-verge.exe";
        var step = new LaunchAppStep("Clash Verge", [path], processes: ["clash-verge"], startInBackground: true);

        // 冷启动：启动后等待主窗口并收起到托盘。
        var cold = new FakeEnvironment();
        cold.Existing.Add(path);
        var started = step.ExecuteAsync(cold, CancellationToken.None).GetAwaiter().GetResult();
        Check(started.Succeeded && cold.Started.SequenceEqual([path]), "后台启动应启动程序");
        Check(cold.Trayed.SequenceEqual(["clash-verge"]), "后台启动后应把主窗口收起到托盘");

        // 托盘中已运行：再次 Shell 启动会显示窗口，所以必须跳过启动。
        var warm = new FakeEnvironment();
        warm.Existing.Add(path);
        warm.Running.Add("clash-verge");
        var skipped = step.ExecuteAsync(warm, CancellationToken.None).GetAwaiter().GetResult();
        Check(skipped.Succeeded && warm.Started.Count == 0 && warm.Trayed.Count == 0,
            "已运行的后台代理不应被再次启动或唤起窗口");

        // 隐藏失败应显式报错。
        var stuck = new FakeEnvironment();
        stuck.Existing.Add(path);
        stuck.TrayResult = false;
        var failed = step.ExecuteAsync(stuck, CancellationToken.None).GetAwaiter().GetResult();
        Check(!failed.Succeeded && failed.Message.Contains("未能"), "窗口未能收起时应报告失败");
    }

    private sealed class FakeFlClashHost : IFlClashHost
    {
        public bool IsRunning;
        public bool IsListening;
        public List<string> Stopped { get; } = [];
        public List<string> Started { get; } = [];
        public List<string> Trayed { get; } = [];
        public bool TrayResult = true;

        public bool Running(string process) => IsRunning;
        public void Stop(string process) { Stopped.Add(process); IsRunning = false; IsListening = false; }
        public void Start(string path)
        {
            Started.Add(path);
            IsRunning = true;
            IsListening = true;
        }
        public Task<bool> SendToTrayWhenReadyAsync(string process, CancellationToken ct)
        {
            Trayed.Add(process);
            return Task.FromResult(TrayResult);
        }
        public Task<bool> ListeningAsync(int port, CancellationToken ct) => Task.FromResult(IsListening);
    }

    private static void Runner()
    {
        var env = new FakeEnvironment();
        var ran = new ConcurrentBag<string>();
        var preset = new PresetDefinition("case", "测试预设", "说明", "\uE945",
        [
            new FakeStep("第一步", _ => { ran.Add("第一步"); return Task.FromResult(StepOutcome.Ok()); }),
            new FakeStep("第二步", _ => { ran.Add("第二步"); return Task.FromResult(StepOutcome.Ok()); }),
            new FakeStep("第三步", _ => { ran.Add("第三步"); return Task.FromResult(StepOutcome.Fail("第三步：找不到程序")); })
        ]);
        var runner = new PresetRunner(env);
        var result = runner.RunAsync(preset).GetAwaiter().GetResult();
        Check(!result.Succeeded, "部分失败时不应报告成功");
        Check(ran.Count == 3, "某一步失败后其余步骤应继续执行");
        Check(result.Errors.Count == 1 && result.Errors[0].Contains("找不到程序"), "失败汇总缺少中文原因");
        Check(result.Summary.Contains("未完成"), "失败摘要不明确");

        var success = runner.RunAsync(new PresetDefinition("ok", "全成功", "说明", "\uE945",
        [
            new FakeStep("第一步", _ => Task.FromResult(StepOutcome.Ok())),
            new FakeStep("第二步", _ => Task.FromResult(StepOutcome.Ok()))
        ])).GetAwaiter().GetResult();
        Check(success.Succeeded && success.Errors.Count == 0, "全部成功时结果错误");
        Check(success.Summary.Contains("全部就绪"), "成功摘要不明确");

        var crash = new PresetRunner(env).RunAsync(new PresetDefinition("crash", "异常", "说明", "\uE945",
        [
            new FakeStep("异常步骤", _ => throw new InvalidOperationException("意外崩溃"))
        ])).GetAwaiter().GetResult();
        Check(!crash.Succeeded && crash.Errors[0].Contains("异常步骤") && crash.Errors[0].Contains("意外崩溃"),
            "步骤异常应转为中文错误");

        var slow = new FakeStep("慢步骤", async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return StepOutcome.Ok();
        });
        var quick = new FakeStep("快步骤", _ => Task.FromResult(StepOutcome.Ok()));
        var timed = new PresetRunner(env, TimeSpan.FromMilliseconds(150)).RunAsync(
            new PresetDefinition("slow", "超时", "说明", "\uE945", [slow, quick])).GetAwaiter().GetResult();
        Check(!timed.Succeeded, "超时不应报告成功");
        Check(timed.Errors.Any(e => e.Contains("超时")), "超时未转换为中文提示");
    }

    private static void Candidates(string tempDir)
    {
        var root = Path.Combine(tempDir, "t3code");
        var env = new FakeEnvironment();
        env.Folders[@"C:\Users\测试\AppData\Local\Programs\t3code"] =
        [
            root + @"\T3 Code (Nightly).exe",
            root + @"\T3 Code.exe",
            root + @"\Uninstall T3 Code.exe"
        ];
        var step = new LaunchAppStep("T3 Code",
        [
            @"C:\Users\测试\AppData\Local\Programs\t3code\T3 Code (Nightly).exe",
            @"C:\Users\测试\AppData\Local\Programs\t3code\T3 Code*.exe"
        ], processes: ["T3 Code (Nightly)", "T3 Code"], activateIfRunning: true);

        var resolved = step.Resolve(env);
        Check(resolved.Count == 2, $"通配候选解析数量错误：{resolved.Count}");
        Check(resolved.All(path => !Path.GetFileName(path).StartsWith("Uninstall", StringComparison.OrdinalIgnoreCase)),
            "通配结果未排除 Uninstall*");

        // 已运行且有主窗口：只激活，不重复启动。
        env.Existing.Add(root + @"\T3 Code (Nightly).exe");
        env.Running.Add("T3 Code (Nightly)");
        var active = step.ExecuteAsync(env, CancellationToken.None).GetAwaiter().GetResult();
        Check(active.Succeeded, "激活已运行程序失败：" + active.Message);
        Check(env.Activated.SequenceEqual(["T3 Code (Nightly)"]), "未按优先级激活已运行窗口");
        Check(env.Started.Count == 0, "已运行程序不应重复启动");

        // 未运行：按候选优先级启动第一个存在的路径。
        env.Running.Clear();
        var start = step.ExecuteAsync(env, CancellationToken.None).GetAwaiter().GetResult();
        Check(start.Succeeded && env.Started.Count == 1, "未运行时应启动程序");
        Check(env.Started[0].EndsWith(@"\T3 Code (Nightly).exe", StringComparison.OrdinalIgnoreCase), "未按候选优先级启动");

        var missing = new LaunchAppStep("缺失应用", [@"C:\不存在\缺失应用.exe"]);
        var failed = missing.ExecuteAsync(new FakeEnvironment(), CancellationToken.None).GetAwaiter().GetResult();
        Check(!failed.Succeeded && failed.Message.Contains("未找到"), "缺少程序时应给出中文提示");
    }

    private static void Registry()
    {
        var all = PresetRegistry.All;
        Check(all.Count == 1 && all[0].Id == "dev-workspace", "内置预设缺失");
        var preset = all[0];
        Check(preset.Name == "开发工作台", "预设标题错误");
        Check(preset.Glyph == "\uE945", "预设图标错误");
        Check(preset.Description.Contains("FlClash 代理服务"), "预设说明错误");
        Check(preset.Steps.Count == 3, $"预设步骤数量错误：{preset.Steps.Count}");

        var clash = (LaunchAppStep)preset.Steps[0];
        Check(clash.Candidates.Any(path => path.Contains(@"\Clash Verge\clash-verge.exe")), "Clash Verge 候选路径缺失");
        Check(clash.Candidates.Any(path => path.EndsWith("Clash Verge.lnk")), "Clash Verge 快捷方式候选缺失");
        Check(clash.StartInBackground, "Clash Verge 应在后台启动");
        Check(clash.Processes.Contains("clash-verge"), "Clash Verge 进程名缺失");
        Check(!clash.ActivateIfRunning, "Clash Verge 不应激活已有窗口");

        var t3 = (LaunchAppStep)preset.Steps[1];
        Check(t3.ActivateIfRunning, "T3 Code 应优先激活已运行窗口");
        Check(t3.Processes.Contains("T3 Code (Nightly)") && t3.Processes.Contains("T3 Code"), "T3 Code 进程名缺失");
        Check(t3.Candidates.Any(path => path.Contains("T3 Code*.exe")), "T3 Code 目录通配候选缺失");
        Check(t3.Candidates.Any(path => path.Contains(@"\t3code\T3 Code (Nightly).exe")), "T3 Code 精确候选缺失");

        Check(preset.Steps[2] is FlClashProxyStep, "FlClash 步骤缺失");
    }

    private sealed class FakeStep(string name, Func<CancellationToken, Task<StepOutcome>> run) : IPresetStep
    {
        public string Name => name;
        public Task<StepOutcome> ExecuteAsync(IPresetEnvironment env, CancellationToken ct) => run(ct);
    }

    private sealed class FakeEnvironment : IPresetEnvironment
    {
        public Dictionary<string, string[]> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Existing { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Running { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Started { get; } = [];
        public List<string> Activated { get; } = [];
        public List<string> Trayed { get; } = [];
        public bool TrayResult = true;

        public string Expand(string value) => value;
        public bool Exists(string path) => Existing.Contains(path);
        public IReadOnlyList<string> Find(string directory, string pattern) => Folders.GetValueOrDefault(directory) ?? [];
        public bool IsRunning(string process) => Running.Contains(process);
        public bool Activate(string process) { Activated.Add(process); return true; }
        public void Start(string path) => Started.Add(path);
        public Task<bool> SendToTrayWhenReadyAsync(string process, CancellationToken ct)
        {
            Trayed.Add(process);
            return Task.FromResult(TrayResult);
        }
        public Task<StepOutcome> EnsureFlClashProxyAsync(CancellationToken ct) => Task.FromResult(StepOutcome.Ok("系统代理已开启"));
    }

    private static void Throws(Action action, string expected)
    {
        try { action(); }
        catch (InvalidOperationException e)
        {
            Check(e.Message.Contains(expected), $"中文错误提示缺少「{expected}」：{e.Message}");
            return;
        }
        throw new Exception("非法配置应抛出 InvalidOperationException");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }
}
