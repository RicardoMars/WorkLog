using System.Diagnostics;
using System.Windows;
using WorkLog.Services;

namespace WorkLog.Views;

/// <summary>
/// MainWidget 分块：更新提示条 / 数据库损坏提示（复用同一元素，互斥显示）。
/// </summary>
public partial class MainWidget : Window
{
    // ---------------- 更新提示条（todo 33 可靠性A） ----------------

    /// <summary>
    /// 显示非侵入更新提示条：标题行下方细提示条"✨ 发现新版本 vX.Y.Z · 点击下载"，点击用
    /// 系统默认浏览器打开 GitHub Releases 页。由 App 后台更新检查完成后经 Dispatcher 调用；
    /// 无新版/网络失败时从不调用。当前收起态则标记待显示——下一轮展开自动可见（含高度重测）。
    /// </summary>
    public void ShowUpdateBanner(string? latestVersion, string? releaseUrl)
    {
        if (_bannerShown)
        {
            return;   // 只显示一次（单次会话内重复检查不重复提示）
        }
        _bannerShown = true;
        _updateReleaseUrl = string.IsNullOrWhiteSpace(releaseUrl) ? DefaultUpdateReleaseUrl : releaseUrl;
        ShowBanner($"✨ 发现新版本 {latestVersion ?? ""} · 点击下载");
    }

    /// <summary>
    /// 数据库损坏提示（todo 35 可靠性C）：启动时 DbIntegrity 检测到坏库并已备份重建后，
    /// 由 App 经 Dispatcher 调用。复用更新提示条元素（与更新提示互斥显示，损坏提示优先
    /// ——更严重的信息先到先占位）；不可点击（无跳转目标）。收起态同样标记待显示。
    /// </summary>
    public void ShowCorruptionNotice()
    {
        _bannerShown = true;                       // 占住提示条（更新提示不再显示）
        _updateReleaseUrl = "";                    // 损坏提示无跳转目标：点击无操作
        ShowBanner($"⚠ {DbIntegrity.CorruptionMessage}");
    }

    /// <summary>
    /// 提示条显示公共路径：内容可见且无动画 → 直接显示并重测高度；展开动画进行中 →
    /// 立即显示 + 标记链阶段 2 重测；收起态 → 仅标记待显示（下一轮展开自动可见）。
    /// </summary>
    private void ShowBanner(string text)
    {
        UpdateBanner.Content = text;
        if (_isExpanded && _animStage == AnimStage.None)
        {
            UpdateBanner.Visibility = Visibility.Visible;
            CacheExpandedHeight();   // 重测含提示条的自然高并应用（防内容被滚动裁切）
        }
        else if (_isExpanded)
        {
            // 展开动画进行中：先显示，高度由链阶段 2 的 _bannerHeightPending 路径重测收尾。
            UpdateBanner.Visibility = Visibility.Visible;
            _bannerHeightPending = true;
        }
        else
        {
            // 收起态：提示条随内容折叠隐藏（SetContentVisibility 按 _bannerShown 恢复），
            // 展开高度留给下一轮展开链阶段 2 重测。
            _bannerHeightPending = true;
        }
    }

    /// <summary>点击更新提示条 → 系统默认浏览器打开 GitHub Releases 页（失败静默）；
    /// 损坏提示（_updateReleaseUrl 为空）点击无操作。</summary>
    private void OnUpdateBannerClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_updateReleaseUrl))
        {
            return;   // 损坏提示条不可点击
        }
        try
        {
            Process.Start(new ProcessStartInfo(_updateReleaseUrl) { UseShellExecute = true });
        }
        catch
        {
            // 打开浏览器失败（无默认浏览器/策略限制）：提示条已足够非侵入，静默即可。
        }
    }

}
