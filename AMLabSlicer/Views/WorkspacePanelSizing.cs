namespace AMLabSlicer.Views;

internal readonly record struct PanelWidths(double Left, double Right, double LeftMinimum, double RightMinimum);

internal static class WorkspacePanelSizing
{
    public static PanelWidths Fit(double total, double left, double right, bool leftOpen, bool rightOpen,
        double? leftMaximum = null, double viewportMinimum = 300, double leftMinimum = 280,
        double rightMinimum = 300, double rightMaximum = 600)
    {
        var budget = Math.Max(0, total - viewportMinimum - (leftOpen ? 4 : 0) - (rightOpen ? 4 : 0));
        var leftMin = leftOpen ? leftMinimum : 0;
        var rightMin = rightOpen ? rightMinimum : 0;
        if (leftMin + rightMin > budget)
        {
            var factor = budget / (leftMin + rightMin);
            leftMin *= factor; rightMin *= factor;
        }
        var leftLimit = leftMaximum ?? Math.Min(640, total * .5);
        left = leftOpen ? Math.Clamp(left, leftMin, Math.Max(leftMin, leftLimit)) : 0;
        right = rightOpen ? Math.Clamp(right, rightMin, Math.Max(rightMin, rightMaximum)) : 0;
        var excess = left + right - budget;
        if (excess > 0)
        {
            var adjustable = left + right - leftMin - rightMin;
            var factor = adjustable > 0 ? Math.Max(0, (adjustable - excess) / adjustable) : 0;
            left = leftMin + (left - leftMin) * factor;
            right = rightMin + (right - rightMin) * factor;
        }
        return new(left, right, leftMin, rightMin);
    }
}
