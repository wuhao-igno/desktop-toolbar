using System.Text.Json.Serialization;

namespace Yige;

public sealed record Entry(string Id, string Name, string Kind, string Target, string Key, string? IconPath = null)
{
    // 候选列表显示快捷方式实际指向的程序，存盘后仍由系统解释独立副本。
    [JsonIgnore]
    public string DisplayTarget { get; init; } = Target;
}
