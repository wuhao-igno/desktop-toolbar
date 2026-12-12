using System;
using System.IO;
using System.Linq;

namespace Yige;

static class LibraryTests
{
    public static void Run(string tempDir)
    {
        var dir = Path.Combine(tempDir, "分组与备份");
        var library = new Library(dir);
        var path = Path.Combine(dir, "library.json");
        var a = new Entry("a", "终端", "exe", "wt.exe", "key1");
        var b = new Entry("b", "终端", "link", "工作.lnk", "key2");
        var c = new Entry("c", "画图", "exe", "paint.exe", "key3");

        Check(library.Warning is null && !library.CanUndo, "首次打开应干净且无告警");
        Check(library.Groups.Select(g => g.Name).SequenceEqual(["常用", "开发", "工具"]), "默认分组不匹配");
        Check(library.Add(0, [a, b, c, a with { Id = "d" }]) == 3, "批量添加应按启动键去重，保留同名项");
        Check(library.Add(1, [a]) == 0, "同一目标不能跨组重复添加");
        library.Move("a", 0, 2);
        Check(library.Groups[0].Items.SequenceEqual([b, c, a]), "同组后移应使用最终下标");
        library.Move("c", 1, int.MaxValue);
        library.Move("b", 1, 0);
        library.Move("b", 1, int.MaxValue);
        var loaded = new Library(dir);
        Check(loaded.Groups[0].Items.SequenceEqual([a]) && loaded.Groups[1].Items.SequenceEqual([c, b]),
            "跨组移动和排序应在重启后保留");

        loaded.AddGroup("  办公 ");
        Check(loaded.Groups[3].Name == "办公", "组名应去掉首尾空格");
        Reject(() => loaded.RenameGroup(3, " 工具 "), "重复组名");
        Reject(() => loaded.AddGroup("  "), "空组名");
        Reject(() => loaded.RemoveGroup(1), "删除非空分组");
        Reject(() => loaded.RenameGroup(0, "首页"), "修改常用组名");
        loaded.RenameGroup(3, "设计");
        loaded.RemoveGroup(3);
        loaded.Undo();
        Check(loaded.Groups[3].Name == "设计", "撤销删除分组应恢复组名");
        Reject(() => loaded.Replace("b", c), "修复为已收纳目标");
        loaded.Replace("b", b with { Id = "new", Target = "新.lnk", Key = "new" });
        Check(loaded.Groups[1].Items[1] is { Id: "b", Target: "新.lnk" }, "修复后应保留原位置和标识");
        loaded.Remove("a");
        Reject(() => loaded.RemoveGroup(0), "删除空常用组");
        loaded.Undo();
        Check(new Library(dir).Groups[0].Items.Single() == a, "移除后撤销应立即持久化");
        loaded.Undo();
        Check(loaded.Groups[1].Items[1] == b, "连续撤销应恢复修复前的入口");
        Reject(() => library.Remove("a"), "过期配置覆盖新写入内容");

        // 打开文件并禁止替换，模拟同步盘或防病毒程序暂时锁住配置。
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Reject(() => loaded.Remove("a"), "配置被锁定时写入");
        Check(loaded.Groups[0].Items.Single() == a && new Library(dir).Groups[0].Items.Single() == a,
            "保存失败不能改变内存和磁盘内容");
        Check(!Directory.EnumerateFiles(dir, "*.tmp").Any(), "写入失败后应清理临时文件");

        loaded.AddGroup("备份前");
        loaded.AddGroup("模拟断电");
        File.WriteAllText(path, "{");
        var recovered = new Library(dir);
        Check(recovered.Warning != null && recovered.Groups[^1].Name == "备份前", "主文件损坏后应自动回退");
        recovered.AddGroup("已恢复");
        Check(new Library(dir).Groups[^1].Name == "已恢复", "从备份恢复后应能继续保存");
        Check(Directory.EnumerateFiles(dir, "library.json.broken-*").Any(f => File.ReadAllText(f) == "{"),
            "修复不应销毁原始损坏文件");

        const string future = """{"Version":99,"Groups":[]}""";
        File.WriteAllText(path, future);
        var oldClient = new Library(dir);
        Check(oldClient.Warning != null, "新版数据需要提示升级");
        Reject(() => oldClient.Add(0, [a]), "以旧客户端覆盖新版配置");
        Check(File.ReadAllText(path) == future, "不支持的格式必须保留原始内容");

        // 主文件与备份均不可用时，允许从空库重建，后续轮换备份也不能覆盖原始证据。
        File.WriteAllText(path, """{"Version":1,"Groups":[{"Name":"常用","Items":[null]}]}""");
        File.WriteAllText(path + ".bak", "无效备份");
        var reset = new Library(dir);
        Check(reset.Warning != null && reset.Groups.All(g => g.Items.Count == 0), "无有效配置时应安全回退");
        reset.Add(0, [a]);
        reset.Add(1, [b]);
        Check(Directory.EnumerateFiles(dir, "library.json.bak.broken-*").Any(f => File.ReadAllText(f) == "无效备份"),
            "备份轮换不能销毁原始损坏备份");
        Console.WriteLine("分组、排序、修复、撤销及配置异常恢复测试通过");
    }

    private static void Reject(Action operation, string description)
    {
        try { operation(); }
        catch (InvalidOperationException ex) when (ex.Message.Any(ch => ch is >= '一' and <= '龥')) { return; }
        throw new Exception($"应拒绝并给出中文提示：{description}");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }
}
