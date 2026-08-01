using System.Windows;

namespace WorkLog.Views;

/// <summary>
/// 窗口级联偏移（todo 16）：SummaryWindow/SettingsWindow 打开时不再 CenterOwner 完全重叠——
/// 每次打开新窗口定位到 owner + Step*_active（向右下偏移 28px/窗口），越界回绕到
/// 起点+Step，最后钳制在主屏工作区内保证窗口完整在屏；窗口关闭时 Release 递减计数。
/// MainWidget（便签本体）不参与级联（保持自己的位置记忆/钉底逻辑）。
/// </summary>
public static class WindowCascade
{
    /// <summary>当前打开的级联窗口数（Next 递增、Release 递减）。</summary>
    private static int _active;

    /// <summary>每窗口偏移量（px）。</summary>
    private const int Step = 28;

    /// <summary>
    /// 返回新窗口应定位的 (Left, Top)：owner 位置 + 右下 Step*_active 偏移。
    /// 起点预钳制：留出一个 Step 余量（SummaryWindow/SettingsWindow 均为单例，
    /// 最多 2 个级联窗口同时打开，origin 处 + 下一个窗口 origin+Step 都必须完整
    /// 在屏内——owner 贴屏幕右缘时仅钳到 wa.Right-w 会把第 2 个窗口的偏移钳没）；
    /// 级联位置越界时回绕到起点+Step；最后再钳制一次保证完全在屏内。
    /// width/height 为被定位窗口的尺寸（SizeToContent 窗口在 SourceInitialized 时
    /// 可能尚未布局，NaN 按 0 处理，随后窗口自己的 ClampToWorkArea 兜底）。
    /// </summary>
    public static (double Left, double Top) Next(Window owner, double width, double height)
    {
        var wa = SystemParameters.WorkArea;
        double w = double.IsFinite(width) ? width : 0;
        double h = double.IsFinite(height) ? height : 0;

        double originX = Clamp(owner.Left, wa.Left, Math.Max(wa.Left, wa.Right - w - Step));
        double originY = Clamp(owner.Top, wa.Top, Math.Max(wa.Top, wa.Bottom - h - Step));

        double x = originX + Step * _active;
        double y = originY + Step * _active;
        if (x + w > wa.Right || y + h > wa.Bottom || x < wa.Left || y < wa.Top)
        {
            // 越界回绕：回到起点 + Step。
            x = originX + Step;
            y = originY + Step;
        }

        _active++;
        return (Clamp(x, wa.Left, wa.Right - w), Clamp(y, wa.Top, wa.Bottom - h));
    }

    /// <summary>窗口关闭时调用：递减级联计数（不小于 0）。</summary>
    public static void Release()
    {
        if (_active > 0)
        {
            _active--;
        }
    }

    private static double Clamp(double value, double min, double max) =>
        value < min ? min : value > max ? max : value;
}
