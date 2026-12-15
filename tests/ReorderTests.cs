using System;
using System.IO;
using System.Linq;

namespace Yige;

static class ReorderTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static void Run(string tempDir)
    {
        Check(ReorderMath.Columns == 5, "网格列数应为 5");

        // SlotPosition：五列换行与水平居中。
        var (x0, y0) = ReorderMath.SlotPosition(0, 80, 83, 77, 79);
        Check(x0 == 1.5 && y0 == 0, $"槽位 0 位置错误：({x0},{y0})");
        var (x4, y4) = ReorderMath.SlotPosition(4, 80, 83, 77, 79);
        Check(x4 == 4 * 80 + 1.5 && y4 == 0, $"槽位 4 位置错误：({x4},{y4})");
        var (x5, y5) = ReorderMath.SlotPosition(5, 80, 83, 77, 79);
        Check(x5 == 1.5 && y5 == 83, $"槽位 5 位置错误：({x5},{y5})");
        var (x8, y8) = ReorderMath.SlotPosition(8, 80, 83, 77, 79);
        Check(x8 == 3 * 80 + 1.5 && y8 == 83, $"槽位 8 位置错误：({x8},{y8})");

        // VisualIndex：基础前移、后移、不变。
        Check(ReorderMath.VisualIndex(2, 0, 3) == 1, "前移区间应左移一位");
        Check(ReorderMath.VisualIndex(0, 0, 3) == 0, "拖动项自身不参与避让");
        Check(ReorderMath.VisualIndex(4, 0, 3) == 4, "前移区间外保持不变");
        Check(ReorderMath.VisualIndex(1, 4, 1) == 2, "后移区间应右移一位");
        Check(ReorderMath.VisualIndex(4, 4, 1) == 4, "拖动项自身不参与避让");
        Check(ReorderMath.VisualIndex(0, 4, 1) == 0, "后移区间外保持不变");
        Check(ReorderMath.VisualIndex(3, 3, 3) == 3, "原地不动");
        Check(ReorderMath.VisualIndex(3, 0, 0) == 3, "目标为 0 时其它项不动");

        // VisualIndex 与 Library.Move 的多组样本逐一对照。
        foreach (int n in new[] { 1, 2, 3, 5, 6, 7, 11 })
        {
            var dir = Path.Combine(tempDir, $"library-{n}");
            var library = new Library(dir);
            var entries = Enumerable.Range(0, n)
                .Select(i => new Entry($"id-{i}", $"应用{i}", "exe", $"app{i}.exe", $"key-{i}"))
                .ToArray();
            library.Add(0, entries);
            var original = library.Groups[0].Items.Select(e => e.Id).ToArray();
            for (int from = 0; from < n; from++)
            {
                for (int to = 0; to < n; to++)
                {
                    library.Move(original[from], 0, to);
                    var after = library.Groups[0].Items.Select(e => e.Id).ToArray();
                    Check(after[to] == original[from], $"n={n} {from}->{to} 拖动项落点错误");
                    for (int i = 0; i < n; i++)
                    {
                        if (i == from) continue;
                        int expected = ReorderMath.VisualIndex(i, from, to);
                        int actual = Array.IndexOf(after, original[i]);
                        Check(actual == expected, $"n={n} {from}->{to} 第 {i} 项期望 {expected}，实际 {actual}");
                    }
                    if (from != to)
                    {
                        library.Undo();
                        Check(library.Groups[0].Items.Select(e => e.Id).SequenceEqual(original), "撤销后应恢复原顺序");
                    }
                }
            }
        }

        // HitTestSlot：五列换行、越界吸附、末尾空位、边界滞回。
        const double cw = 80, ch = 83;
        Check(ReorderMath.HitTestSlot(40, 41, cw, ch, 1, 0) == 0, "单个图标始终返回 0");
        Check(ReorderMath.HitTestSlot(40, 41, 0, ch, 5, 2) == 0, "无效尺寸返回 0");
        Check(ReorderMath.HitTestSlot(40, 41, cw, 0, 5, 2) == 0, "无效高度返回 0");
        Check(ReorderMath.HitTestSlot(3 * 80 + 40, 41, cw, ch, 12, 0) == 3, "第一行换列命中错误");
        Check(ReorderMath.HitTestSlot(40, 83 + 41, cw, ch, 12, 0) == 5, "第二行换行命中错误");
        Check(ReorderMath.HitTestSlot(1 * 80 + 40, 2 * 83 + 41, cw, ch, 12, 0) == 11, "第三行中间命中错误");
        Check(ReorderMath.HitTestSlot(4 * 80 + 40, 2 * 83 + 41, cw, ch, 12, 0) == 11, "末行空白列应吸附到最后一个槽位");
        Check(ReorderMath.HitTestSlot(-50, -50, cw, ch, 12, 0) == 0, "负坐标应吸附到 0");
        Check(ReorderMath.HitTestSlot(4 * 80 + 40, 5 * 83 + 40, cw, ch, 7, 0) == 6, "越界应吸附到末尾");
        Check(ReorderMath.HitTestSlot(2 * 80 + 40, 83 + 40, cw, ch, 7, 0) == 6, "末尾部分行应吸附到最后一个槽位");

        // 当前槽位 2（x 160..240），候选 3（x 240..320）：进入右侧 8px 内仍保持，达到内缩边界才切换。
        Check(ReorderMath.HitTestSlot(244, 41, cw, ch, 12, 2) == 2, "越过当前格边界不足滞回应保持");
        Check(ReorderMath.HitTestSlot(247, 41, cw, ch, 12, 2) == 2, "接近滞回边界应保持");
        Check(ReorderMath.HitTestSlot(248, 41, cw, ch, 12, 2) == 3, "达到候选格内缩边界应切换");
        Check(ReorderMath.HitTestSlot(249, 41, cw, ch, 12, 2) == 3, "超出滞回边界应切换");
        Check(ReorderMath.HitTestSlot(80 + 40, 83 + 2, cw, ch, 12, 1) == 1, "纵向边界滞回应保持");
        Check(ReorderMath.HitTestSlot(80 + 40, 83 + 7, cw, ch, 12, 1) == 1, "纵向接近滞回边界应保持");
        Check(ReorderMath.HitTestSlot(80 + 40, 83 + 8, cw, ch, 12, 1) == 6, "纵向达到候选内缩边界应切换");
        Check(ReorderMath.HitTestSlot(80 + 40, 83 + 9, cw, ch, 12, 1) == 6, "纵向超出滞回边界应切换");
        Check(ReorderMath.HitTestSlot(244, 41, cw, ch, 12, 2, 0) == 3, "零滞回应对边界立即切换");
        // 候选与当前槽位相同直接返回当前。
        Check(ReorderMath.HitTestSlot(2 * 80 + 40, 41, cw, ch, 12, 2) == 2, "同槽位保持当前");
        // 越界当前槽位按候选处理。
        Check(ReorderMath.HitTestSlot(41, 41, cw, ch, 12, 99) == 0, "当前槽位越界应按候选返回");

        // AutoScrollDelta：顶部、底部热区与中间区。
        Check(ReorderMath.AutoScrollDelta(0, 200) == -14, "顶部边缘应最大向上滚动");
        Check(ReorderMath.AutoScrollDelta(18, 200) == -7, "顶部热区应线性衰减");
        Check(ReorderMath.AutoScrollDelta(36, 200) == 0, "顶部热区边界归零");
        Check(ReorderMath.AutoScrollDelta(100, 200) == 0, "中间区不滚动");
        Check(ReorderMath.AutoScrollDelta(164, 200) == 0, "底部热区边界归零");
        Check(ReorderMath.AutoScrollDelta(182, 200) == 7, "底部热区应线性加速");
        Check(ReorderMath.AutoScrollDelta(200, 200) == 14, "底部边缘应最大向下滚动");
        Check(ReorderMath.AutoScrollDelta(260, 200) == 14, "超出底部应限制最大步长");
        Check(ReorderMath.AutoScrollDelta(-40, 200) == -14, "超出顶部应限制最小步长");
        Check(ReorderMath.AutoScrollDelta(0, 100, 0, 14) == 0, "零热区不滚动");

        Console.WriteLine("排序数学、滞回落点与自动滚动全部通过");
    }
}
