namespace Yige;

// 不依赖 WinUI 的排序与滚动计算，便于单元测试。
internal static class ReorderMath
{
    public const int Columns = 5;

    public static (double X, double Y) SlotPosition(int index, double cellWidth, double cellHeight, double tileWidth, double tileHeight)
    {
        int col = index % Columns;
        int row = index / Columns;
        double x = col * cellWidth + (cellWidth - tileWidth) / 2.0;
        double y = row * cellHeight;
        return (x, y);
    }

    // 与 Library.Move 的移除再插入语义保持一致；拖动项自身不使用该结果。
    public static int VisualIndex(int originalIndex, int fromIndex, int targetIndex)
    {
        if (fromIndex < targetIndex && originalIndex > fromIndex && originalIndex <= targetIndex)
            return originalIndex - 1;
        if (fromIndex > targetIndex && originalIndex >= targetIndex && originalIndex < fromIndex)
            return originalIndex + 1;
        return originalIndex;
    }

    public static int HitTestSlot(double centerX, double centerY, double cellWidth, double cellHeight, int count, int currentTarget, double hysteresisMargin = 8.0)
    {
        if (count <= 1 || cellWidth <= 0 || cellHeight <= 0) return 0;
        int col = Math.Clamp((int)Math.Floor(centerX / cellWidth), 0, Columns - 1);
        int row = Math.Max(0, (int)Math.Floor(centerY / cellHeight));
        int cand = Math.Clamp(row * Columns + col, 0, count - 1);
        if (cand == currentTarget) return currentTarget;
        if (currentTarget >= 0 && currentTarget < count && hysteresisMargin > 0)
        {
            int curCol = currentTarget % Columns;
            int curRow = currentTarget / Columns;
            double curLeft = curCol * cellWidth;
            double curRight = curLeft + cellWidth;
            double curTop = curRow * cellHeight;
            double curBottom = curTop + cellHeight;
            bool outsideCurrent = centerX < curLeft - hysteresisMargin || centerX > curRight + hysteresisMargin
                || centerY < curTop - hysteresisMargin || centerY > curBottom + hysteresisMargin;
            int candCol = cand % Columns;
            int candRow = cand / Columns;
            double candLeft = candCol * cellWidth + hysteresisMargin;
            double candRight = candLeft + cellWidth - 2 * hysteresisMargin;
            double candTop = candRow * cellHeight + hysteresisMargin;
            double candBottom = candTop + cellHeight - 2 * hysteresisMargin;
            bool insideCandidate = centerX >= candLeft && centerX <= candRight
                && centerY >= candTop && centerY <= candBottom;
            if (outsideCurrent || insideCandidate) return cand;
            return currentTarget;
        }
        return cand;
    }

    public static double AutoScrollDelta(double pointerY, double viewportHeight, double edgeZone = 36.0, double maxStep = 14.0)
    {
        if (edgeZone <= 0 || maxStep <= 0) return 0;
        if (pointerY < edgeZone)
        {
            double factor = Math.Clamp((edgeZone - pointerY) / edgeZone, 0.0, 1.0);
            return -factor * maxStep;
        }
        if (viewportHeight > 0 && pointerY > viewportHeight - edgeZone)
        {
            double factor = Math.Clamp((pointerY - (viewportHeight - edgeZone)) / edgeZone, 0.0, 1.0);
            return factor * maxStep;
        }
        return 0;
    }
}
