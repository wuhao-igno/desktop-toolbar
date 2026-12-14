using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;

namespace Yige;

static class ShellTests
{
    public static void Run(string tempDir)
    {
        string root = Directory.CreateDirectory(Path.Combine(tempDir, "Shell")).FullName;
        var launcher = new Launcher(root);
        string exe = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        Entry app = launcher.FromFile(exe);
        Check(app.Kind == "exe", "应识别可执行文件");
        Check(app.Key == launcher.FromFile(exe.ToUpperInvariant()).Key, "路径大小写应去重");
        Reject(() => launcher.FromFile("https://example.invalid/test.exe"));
        Reject(() => launcher.FromFile(@"\\not-a-local-host\test\x.exe"));
        Reject(() => launcher.FromFile(Path.Combine(root, "missing.exe")));
        Reject(() => launcher.FromFile(root));
        string script = Path.Combine(root, "测试.cmd");
        File.WriteAllText(script, "rem 仅用于文件类型校验");
        Reject(() => launcher.FromFile(script));
        Reject(() => launcher.FromFile(Link("脚本", script, "")));
        Reject(() => launcher.FromFile(Link("失效", Path.Combine(root, "missing.exe"), "")));
        string corrupt = Path.Combine(root, "损坏.lnk");
        File.WriteAllText(corrupt, "无效快捷方式");
        Reject(() => launcher.FromFile(corrupt));
        string fake = Path.Combine(root, "非可执行文件.exe");
        File.WriteAllText(fake, "此文件仅有扩展名");
        Reject(() => launcher.FromFile(fake));
        string elevated = Link("需要提权", exe, "");
        var bytes = File.ReadAllBytes(elevated);
        bytes[21] |= 0x20; // SLDF_RUNAS_USER
        File.WriteAllBytes(elevated, bytes);
        Reject(() => launcher.FromFile(elevated));

        string source = Link("带参数的快捷方式", exe, "a b");
        Entry link = launcher.FromFile(source);
        Check(link.Kind == "lnk" && link.Name == "带参数的快捷方式", "快捷方式名称解析错误");
        Check(link.Key == launcher.FromFile(Link("同目标", exe, "a b")).Key, "同一快捷方式未去重");
        Check(link.Key != launcher.FromFile(Link("不同参数", exe, "A B")).Key, "参数大小写不可忽略");
        Check(link.Key != launcher.FromFile(Link("不同目录", exe, "a b", tempDir)).Key, "需保留工作目录差异");
        Entry saved = launcher.Import(link);
        Check(saved.Target != source && File.ReadAllBytes(saved.Target).SequenceEqual(File.ReadAllBytes(source)),
            "未按原样保存独立快捷方式");
        File.Delete(source);
        Check(launcher.FromFile(saved.Target).Key == link.Key, "删除测试源后副本应保持有效");
        Check(saved.IconPath != null && File.ReadAllBytes(saved.IconPath).Take(8)
            .SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "Shell 图标未保存为 PNG");
        Check(VisibleIcon(saved.IconPath), "图标不应为全透明");
        Check(launcher.GetIcon(saved) == saved.IconPath, "无法复用图标缓存");
        LaunchPlan plan = launcher.ResolveLaunch(saved);
        Check(plan.Target.Equals(exe, StringComparison.OrdinalIgnoreCase), "启动应直接指向目标程序而不是快捷方式副本");
        Check(plan.Arguments == "a b", "启动参数未保留");
        Check(plan.WorkingDirectory == root, "启动工作目录未保留");
        Check(plan.WindowStyle == System.Diagnostics.ProcessWindowStyle.Normal, "默认窗口状态解析错误");
        Entry maximized = launcher.Import(launcher.FromFile(Link("最大化快捷方式", exe, "x", root, 3)));
        Check(launcher.ResolveLaunch(maximized).WindowStyle == System.Diagnostics.ProcessWindowStyle.Maximized,
            "最大化窗口状态未保留");
        Entry minimized = launcher.Import(launcher.FromFile(Link("最小化快捷方式", exe, "y", root, 7)));
        Check(launcher.ResolveLaunch(minimized).WindowStyle == System.Diagnostics.ProcessWindowStyle.Minimized,
            "最小化窗口状态未保留");
        Reject(() => launcher.Import(link));
        Reject(() => launcher.Import(app with { Target = script }));
        Reject(() => launcher.Import(app with { Kind = "app", Target = "bad/path" }));
        Console.WriteLine("Shell 校验、独立副本、去重及图标测试通过");

        // 选择性检查当前用户的真实目录，只写测试临时目录，不输出个人条目或启动程序。
        if (Environment.GetEnvironmentVariable("YIGE_TEST_DISCOVERY") == "1")
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var pinned = launcher.Discover(true);
            var library = launcher.Discover(false);
            var packaged = library.Where(e => e.Kind == "app").ToList();
            Console.WriteLine($"发现任务栏候选 {pinned.Count} 项，应用库 {library.Count} 项，含应用包 {packaged.Count} 项，耗时 {watch.ElapsedMilliseconds} ms");
            var imports = pinned.Select(launcher.Import).ToList();
            var icons = imports.Count(e => VisibleIcon(e.IconPath));
            int appIcons = packaged.Count(e => VisibleIcon(launcher.GetIcon(e)));
            Console.WriteLine($"任务栏候选导入 {imports.Count} 项，获取图标 {icons} 个，应用包图标 {appIcons} 个");
            Check(icons > 0 || imports.Count == 0, "无法提取已导入的图标");
            Check(appIcons > 0 || packaged.Count == 0, "无法提取应用包图标");
        }

        string Link(string name, string target, string args, string? work = null, int windowStyle = 1)
        {
            string path = Path.Combine(root, name + ".lnk");
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
            dynamic shortcut = shell.CreateShortcut(path);
            try
            {
                shortcut.TargetPath = target;
                shortcut.Arguments = args;
                shortcut.WorkingDirectory = work ?? root;
                shortcut.WindowStyle = windowStyle;
                shortcut.Save();
                return path;
            }
            finally
            {
                Marshal.ReleaseComObject(shortcut);
                Marshal.ReleaseComObject(shell);
            }
        }
    }

    private static bool VisibleIcon(string? path) => path != null && Task.Run(async () =>
    {
        using var file = File.OpenRead(path);
        using var stream = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var provider = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        return provider.DetachPixelData().Where((_, i) => i % 4 == 3).Any(alpha => alpha > 0);
    }).GetAwaiter().GetResult();

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidOperationException) { return; }
        throw new Exception("无效入口应当被拒绝");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }
}
