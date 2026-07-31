using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using WorkLog.Services;

namespace WorkLog.Views;

/// <summary>
/// 便签卡片窗口（视觉层）：透明无边框圆角半透明卡片 + 200ms 淡入淡出。
/// 钉底 / 拖动 / 记录逻辑在后续 todo 中实现。
/// </summary>
public partial class MainWidget : Window
{
    private bool _allowDirectClose;

    public MainWidget()
    {
        InitializeComponent();

        // 默认停靠主屏工作区右上角（位置记忆由后续 todo 实现，先给确定性落点）。
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - Width - 12;
        Top = wa.Top + 12;
    }

    /// <summary>丙烯酸生效状态（程序化判定，供验收分支判断）。</summary>
    public bool IsAcrylicActive => Dwm.IsAcrylicActive;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        FadeIn();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        bool acrylic = Dwm.TryEnableAcrylic(hwnd);
        if (acrylic)
        {
            // 丙烯酸生效：以深色 tint 叠加替换渐变背景，让模糊桌面透出。
            CardBorder.Background = (System.Windows.Media.Brush)FindResource("AcrylicTintBrush");
        }

        // 把丙烯酸状态暴露给自动化，供 smoke.ps1 分支断言（uia 报告 HelpText）。
        AutomationProperties.SetHelpText(this, acrylic ? "acrylic:1" : "acrylic:0");
    }

    /// <summary>200ms Opacity 0->1 淡入（窗口 Loaded 后调用）。</summary>
    public void FadeIn()
    {
        Opacity = 0;
        var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200));
        BeginAnimation(OpacityProperty, anim);
    }

    /// <summary>200ms Opacity 1->0 淡出后再 Hide()（todo 5 显隐切换使用）。</summary>
    public void FadeOutAndHide()
    {
        FadeOut(() => Hide());
    }

    /// <summary>200ms Opacity 1->0 淡出后再 Close()。</summary>
    public void FadeOutAndClose()
    {
        FadeOut(() => Close());
    }

    private void FadeOut(Action done)
    {
        var anim = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200))
        {
            FillBehavior = FillBehavior.HoldEnd,
        };
        anim.Completed += (_, _) => done();
        BeginAnimation(OpacityProperty, anim);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_allowDirectClose)
        {
            base.OnClosing(e);
            return;
        }
        e.Cancel = true;
        _allowDirectClose = true;
        FadeOut(() => Close());
    }
}
