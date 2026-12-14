namespace Yige;

internal readonly record struct Placement(int X, int Y, int Width, int Height)
{
    public static Placement Fit(int left, int top, int right, int bottom, int anchor, int width, int height, int gap)
    {
        width = Math.Clamp(width, 1, Math.Max(1, right - left - 2 * gap));
        height = Math.Clamp(height, 1, Math.Max(1, bottom - top - 2 * gap));
        var x = Math.Clamp(anchor - width / 2, left + gap, Math.Max(left + gap, right - gap - width));
        return new(x, bottom - height - gap, width, height);
    }

    public static int TabArea(int count) => count == 0 ? 168 : Math.Clamp((count + 4) / 5, 1, 4) * 84;

    public static int HomeArea(IEnumerable<int> counts) => counts.Select(TabArea).DefaultIfEmpty(168).Max();
}
