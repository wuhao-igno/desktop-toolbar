using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yige;

public sealed class Section
{
    public string Name { get; }
    public IReadOnlyList<Entry> Items { get; }

    [JsonConstructor]
    internal Section(string name, IReadOnlyList<Entry> items)
    {
        Name = name;
        Items = Array.AsReadOnly((items ?? throw new JsonException()).ToArray());
    }
}

// 由界面线程串行修改。分组与入口均为快照，只有配置成功落盘后才切换当前版本。
public sealed class Library
{
    private const int Version = 1;
    private const string Home = "常用";
    private sealed record Config(int Version, IReadOnlyList<Section> Groups);
    private readonly string _path;
    private readonly List<IReadOnlyList<Section>> _history = [];
    private byte[]? _lastRead;
    private bool _damaged;
    private bool _damagedBackup;
    private bool _readOnly;

    public string? Warning { get; }
    public bool CanUndo => _history.Count > 0;
    public IReadOnlyList<Section> Groups { get; private set; } =
        [new Section(Home, []), new Section("开发", []), new Section("工具", [])];

    public Library(string dataDir)
    {
        _path = Path.Combine(dataDir, "library.json");
        try
        {
            _lastRead = ReadFile(_path);
            if (_lastRead != null && TryLoad(_lastRead)) return;

            _damaged = _lastRead != null;
            var backup = ReadFile(_path + ".bak");
            if (backup != null && TryLoad(backup))
                Warning = "主配置缺失或损坏，已恢复上一次保存的分组。";
            else if (_damaged || backup != null)
            {
                _damagedBackup = backup != null;
                Warning = "无法恢复分组，已显示默认分组。损坏的文件将保留在数据目录。";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _readOnly = true;
            Warning = ex is NotSupportedException
                ? "配置由更高版本的一格创建，请升级后再编辑。"
                : "配置暂时不可读取，请检查文件权限或占用情况后重启一格。";
        }
    }

    public int Add(int group, IEnumerable<Entry> entries)
    {
        var section = Get(group);
        var keys = Groups.SelectMany(g => g.Items).Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        var added = entries.Where(e => keys.Add(e.Key)).ToArray();
        if (added.Length == 0) return 0;
        var next = Groups.ToList();
        next[group] = new Section(section.Name, [.. section.Items, .. added]);
        Commit(next);
        return added.Length;
    }

    public void Move(string id, int toGroup, int index)
    {
        Get(toGroup);
        var (from, oldIndex) = Find(id);
        var next = Groups.ToList();
        var source = next[from].Items.ToList();
        var entry = source[oldIndex];
        source.RemoveAt(oldIndex);
        next[from] = new Section(next[from].Name, source);
        // 先移除再计算最终插入点，同组后移时无需再减一。
        var target = next[toGroup].Items.ToList();
        index = Math.Clamp(index, 0, target.Count);
        if (from == toGroup && oldIndex == index) return;
        target.Insert(index, entry);
        next[toGroup] = new Section(next[toGroup].Name, target);
        Commit(next);
    }

    public void Remove(string id) => Edit(id, null);
    public void Replace(string id, Entry entry) => Edit(id, entry with { Id = id });

    private void Edit(string id, Entry? replacement)
    {
        var (group, index) = Find(id);
        var next = Groups.ToList();
        var items = next[group].Items.ToList();
        if (replacement == null) items.RemoveAt(index);
        else items[index] = replacement;
        next[group] = new Section(next[group].Name, items);
        Commit(next);
    }

    public void AddGroup(string name) => Commit([.. Groups, new Section(name.Trim(), [])]);

    public void RenameGroup(int group, string name)
    {
        if (group == 0) throw new InvalidOperationException("常用分组不能重命名。");
        var current = Get(group);
        if (name.Trim() == current.Name) return;
        var next = Groups.ToList();
        next[group] = new Section(name.Trim(), current.Items);
        Commit(next);
    }

    public void RemoveGroup(int group)
    {
        if (group == 0) throw new InvalidOperationException("常用分组不能删除。");
        if (Get(group).Items.Count > 0) throw new InvalidOperationException("请先移出分组内的应用。");
        var next = Groups.ToList();
        next.RemoveAt(group);
        Commit(next);
    }

    public void Undo()
    {
        if (!CanUndo) return;
        Persist(_history[^1]);
        Groups = _history[^1];
        _history.RemoveAt(_history.Count - 1);
    }

    private Section Get(int group) => group >= 0 && group < Groups.Count
        ? Groups[group] : throw new InvalidOperationException("分组不存在，请重新选择。");

    private (int Group, int Index) Find(string id)
    {
        for (int g = 0; g < Groups.Count; g++)
            for (int i = 0; i < Groups[g].Items.Count; i++)
                if (Groups[g].Items[i].Id == id) return (g, i);
        throw new InvalidOperationException("找不到该入口，请重新选择。");
    }

    private static void Validate(IReadOnlyList<Section> groups)
    {
        if (groups is not { Count: > 0 } || groups[0]?.Name != Home)
            throw new InvalidOperationException("首个分组必须是常用。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            if (string.IsNullOrWhiteSpace(group?.Name) || group.Name.Any(char.IsControl))
                throw new InvalidOperationException("请输入有效的分组名称。");
            if (!names.Add(group.Name.Trim())) throw new InvalidOperationException("已存在同名分组。");
            foreach (var entry in group.Items)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.Kind)
                    || string.IsNullOrWhiteSpace(entry.Target) || string.IsNullOrWhiteSpace(entry.Key)
                    || string.IsNullOrWhiteSpace(entry.Id) || !ids.Add(entry.Id))
                    throw new InvalidOperationException("应用信息不完整或标识重复，请重新选择。");
                if (!keys.Add(entry.Key)) throw new InvalidOperationException("该应用已收纳，请选择其他入口。");
            }
        }
    }

    private bool TryLoad(byte[] bytes)
    {
        try
        {
            var config = JsonSerializer.Deserialize<Config>(bytes);
            if (config?.Version > Version) throw new NotSupportedException();
            if (config?.Version != Version) return false;
            Validate(config.Groups);
            Groups = Array.AsReadOnly(config.Groups.ToArray());
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
    }

    private void Commit(List<Section> next)
    {
        Validate(next);
        Persist(next);
        _history.Add(Groups);
        if (_history.Count > 20) _history.RemoveAt(0);
        Groups = next.AsReadOnly();
    }

    private static byte[]? ReadFile(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private void Persist(IReadOnlyList<Section> next)
    {
        if (_readOnly) throw new InvalidOperationException(Warning);
        var temp = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Config(Version, next));
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            var current = ReadFile(_path);
            if ((_lastRead == null) != (current == null) || !_lastRead.AsSpan().SequenceEqual(current))
                throw new InvalidOperationException("配置已被其他程序更改，请重启一格后重试。");
            if (_damagedBackup)
            {
                File.Move(_path + ".bak", $"{_path}.bak.broken-{Guid.NewGuid():N}");
                _damagedBackup = false;
            }
            if (_lastRead == null) File.Move(temp, _path);
            else
            {
                // 从备份恢复时，原来的损坏文件不能覆盖最后一份有效备份。
                string backup = _damaged ? $"{_path}.broken-{Guid.NewGuid():N}" : _path + ".bak";
                File.Replace(temp, _path, backup);
            }
            _lastRead = bytes;
            _damaged = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("未能保存分组，请检查数据目录权限、文件占用和可用空间。", ex);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
