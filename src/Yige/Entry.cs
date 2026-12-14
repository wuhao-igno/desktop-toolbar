using System.Text.Json.Serialization;

namespace Yige;

public sealed record Entry(string Id, string Name, string Kind, string Target, string Key, string? IconPath = null)
{
    // 候选列表显示快捷方式实际指向的程序；独立副本用于导入校验、图标缓存和读取启动信息。
    [JsonIgnore]
    public string DisplayTarget { get; init; } = Target;
}
