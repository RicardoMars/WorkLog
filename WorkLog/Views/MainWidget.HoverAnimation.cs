using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using WorkLog.Services;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace WorkLog.Views;

/// <summary>
/// MainWidget 分块：悬停展开/收起两阶段抽屉动画、双状态高度缓存、内容区显隐。
/// 字段与生命周期仍在 MainWidget.xaml.cs（partial 共享）。
/// </summary>
public partial class MainWidget : Window
{
    // ---------------- 悬停展开/收起（todo 11 / todo 19） ----------------
    // 双状态固定高度 + Height DoubleAnimation：SizeToContent=Height 与高度动画冲突，
    // 故窗口为 Manual，展开/收起高度分别在 OnLoaded/RefreshAll 后以"临时 SizeToContent=Height
    // 测 ActualHeight"方式缓存。
    // todo 19 两阶段抽屉动画：收起 = 内容区 60ms 淡出 → 折叠 → 高度动画（期间仅标题行+
    // 背景布局，成本极低）；展开 = 高度动画（内容仍 Collapsed）→ 内容区一次性布局 +
    // 60ms 淡入。淡出/淡入/高度动画全程临时移除投影（DropShadowEffect 软件渲染最贵），
    // 链完成/取消时恢复。链被中断（展开中再收起/收起中再展开）由代际令牌保证最终态一致。
    // 键盘焦点在窗口内（正在输入）时绝不收起。

    /// <summary>鼠标移入窗口 → 立即展开（取消待收起的延时）。</summary>
    private void OnWindowMouseEnter(object sender, MouseEventArgs e)
    {
        RequestExpand();
    }

    /// <summary>鼠标移出窗口 → 武装 0.8s 收起定时器（焦点守卫：正在输入不武装）。
    /// 守卫只看输入框：窗口因启动/唤起被激活而持有键盘焦点（焦点在窗口根/ScrollViewer）
    /// 不算"正在输入"，鼠标移出照常收起。todo 15：自动收缩开关关闭时永不武装。</summary>
    private void OnWindowMouseLeave(object sender, MouseEventArgs e)
    {
        if (!_settings.AutoCollapse)
        {
            _collapseTimer.Stop();
            return;
        }
        // 启动前检查：正在输入（输入框有内容）时，即使鼠标移出也不启动收起。
        // todo 28：守卫从"输入框持有键盘焦点"改为"输入框文本非空"——回车保存后
        // 输入框已清空，用户移开鼠标即可正常收起（焦点在输入框内不等于正在输入）。
        // 行内编辑同样视为"正在输入"：编辑中鼠标移出绝不收起（否则正在改的内容被折叠）。
        if (_editingId is not null || !string.IsNullOrWhiteSpace(InputBox.Text))
        {
            _collapseTimer.Stop();
            return;
        }
        _collapseTimer.Stop();
        _collapseTimer.Start();
    }

    /// <summary>0.8s 延时到 → 再查一次焦点守卫后收起（期间鼠标移回则已被取消）。</summary>
    private void OnCollapseTimerTick()
    {
        _collapseTimer.Stop();
        // 触发时再检查一次：延时期间用户可能已重新开始输入（输入框有内容 = 正在输入）。
        // todo 28：守卫改为文本非空，回车保存后输入框已清空 → 允许收起。
        if (!_settings.AutoCollapse || _editingId is not null || !string.IsNullOrWhiteSpace(InputBox.Text) || !IsVisible)
        {
            return;
        }
        Collapse();
    }

    /// <summary>用户主动唤起（热键/单实例，经 FocusInput）→ 取消待收起并强制展开。</summary>
    private void RequestExpand()
    {
        _collapseTimer.Stop();
        Expand();
    }

    /// <summary>
    /// 展开（todo 19 两阶段抽屉动画）：阶段 1 先动画窗口高度到展开自然高——内容区保持
    /// Collapsed，高度动画期间窗口内仅标题行+背景层参与布局，成本极低（不再逐帧重排
    /// 列表/统计/输入框/按钮）；阶段 2 高度到位后内容区一次性布局 + 60ms 淡入，再恢复
    /// 滚动条与投影。全程临时移除投影（DropShadowEffect 在分层窗口=软件渲染下逐帧重算
    /// 最贵），链完成/取消时恢复。被打断（收起中重进、收起中热键唤起）时由代际令牌
    /// 保证旧链收尾不执行、新链从稳定中间态接管。
    /// </summary>
    private void Expand()
    {
        if (!IsLoaded || _isExpanded)
        {
            return;
        }
        CancelCurrentAnimation();   // 打断进行中的链（收起淡出/高度动画等），复位到稳定中间态
        _isExpanded = true;
        _animStage = AnimStage.ExpandHeight;
        int token = _animToken;     // 本链令牌（CancelCurrentAnimation 已自增，对本链唯一）
        // 阶段 1 前置：内容区必须折叠（打断收起淡出时内容仍可见——折叠后高度动画期间
        // 只剩标题行+背景，绝无压缩重排）。
        SetContentVisibility(false);
        // todo 18：展开链开始时恢复完整图片/渐变 + 遮罩（Apply 重设各层透明度并输出
        // 顶部色），动画全程要么纯单色要么纯图片，绝不出现挤压变形的中间态。
        // 丙烯酸分支（分层已清空、由 DWM 模糊承载）不参与。
        if (!Dwm.IsAcrylicActive)
        {
            CardBackground.Apply(CardImageLayer, CardShadeLayer, _settings, out _collapsedTopBrush);
        }
        HideScrollBarsForAnimation();   // 动画期间不弹滚动条（todo 11 follow-up）
        RemoveShadow();                 // 高度动画全程无投影（最贵的逐帧重算）
        if (_expandedHeight <= 0)
        {
            CacheExpandedHeight();
        }

        // 阶段 1：高度动画到展开自然高（内容仍 Collapsed，仅标题行+背景布局）。
        var heightAnim = new DoubleAnimation(_expandedHeight, TimeSpan.FromMilliseconds(ExpandAnimMilliseconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        heightAnim.Completed += (_, _) =>
        {
            if (token != _animToken)
            {
                return;   // 链已被打断：收尾由新链负责
            }
            // 阶段 2：内容区一次性布局 + 60ms 淡入。
            _animStage = AnimStage.ExpandFadeIn;
            SetContentVisibility(true);
            // todo 33：收起态收到的更新提示，此刻内容与提示条已可见——重测含提示条的
            // 展开高度并应用（否则提示条会把底行内容挤出窗口）。
            if (_bannerHeightPending)
            {
                _bannerHeightPending = false;
                CacheExpandedHeight();
            }
            TitleText.Text = _fullTitle;
            AnimateContentOpacity(0, 1, ContentFadeMilliseconds, () =>
            {
                if (token != _animToken)
                {
                    return;
                }
                _animStage = AnimStage.None;
                ResetContentOpacity();
                RestoreScrollBars();
                RestoreShadow();
                if (_pendingFocusRequest)
                {
                    _pendingFocusRequest = false;
                    FocusInputNow();
                }
            });
        };
        BeginAnimation(HeightProperty, heightAnim);
    }

    /// <summary>
    /// 收起（todo 19 两阶段抽屉动画）：阶段 1 内容区 60ms 淡出（纯 Opacity 动画，无任何
    /// 重排）→ 阶段 2 折叠内容区（Collapsed，彻底退出布局）后再动画窗口高度到标题行——
    /// 高度动画期间仅标题行+背景层布局，成本极低 → 完成后标题切回收起态并恢复投影。
    /// 被打断（鼠标移回 RequestExpand / 热键唤起）时新链接管，最终态保证一致。
    /// todo 15：自动收缩开关关闭时永不收起（常驻展开）。
    /// </summary>
    private void Collapse()
    {
        if (!_isExpanded || !_settings.AutoCollapse)
        {
            return;
        }
        CancelCurrentAnimation();   // 打断进行中的链（展开高度动画/淡入等），复位到稳定中间态
        _isExpanded = false;
        _pendingFocusRequest = false;   // 收起链不会聚焦：作废任何待聚焦请求
        int token = _animToken;
        // todo 18：收起链开始时把背景切为图片顶部提取的单一过渡色（SolidColorBrush，
        // 随高度收缩无任何挤压变形）；无背景图（渐变可自由收缩）或丙烯酸生效时不切换。
        // 单色同样经 CardShadeLayer 遮罩（CardOpacity 语义不变），收起态标题文字可读。
        if (!Dwm.IsAcrylicActive && _collapsedTopBrush != null)
        {
            CardImageLayer.Background = _collapsedTopBrush;
        }
        HideScrollBarsForAnimation();
        RemoveShadow();

        if (ContentZone.Visibility == Visibility.Visible)
        {
            // 阶段 1：内容区 60ms 淡出（纯 Opacity，无重排）。
            _animStage = AnimStage.CollapseFadeOut;
            AnimateContentOpacity(1, 0, ContentFadeMilliseconds, () =>
            {
                if (token != _animToken)
                {
                    return;
                }
                CollapseContentAndShrink(token);
            });
        }
        else
        {
            // 内容已折叠（打断展开链的高度动画阶段时）→ 跳过淡出直接进入高度动画。
            CollapseContentAndShrink(token);
        }
    }

    /// <summary>收起链阶段 2：折叠内容区后动画窗口高度到收起高；完成后收尾（标题/投影）。</summary>
    private void CollapseContentAndShrink(int token)
    {
        _animStage = AnimStage.CollapseHeight;
        SetContentVisibility(false);
        ResetContentOpacity();   // 折叠后透明度复位为 1，下次展开链淡入从 0 重新开始
        var anim = new DoubleAnimation(_collapsedHeight, TimeSpan.FromMilliseconds(ExpandAnimMilliseconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
        };
        anim.Completed += (_, _) =>
        {
            if (token != _animToken)
            {
                return;
            }
            _animStage = AnimStage.None;
            TitleText.Text = _collapsedTitle;
            RestoreShadow();
        };
        BeginAnimation(HeightProperty, anim);
    }

    /// <summary>
    /// 取消进行中的动画链（todo 19）：自增代际令牌（使旧链所有已排队/待执行的 Completed
    /// 收尾失效）、停掉高度与内容透明度动画、内容透明度复位为 1（链取消后内容若可见立即
    /// 回到不透明，绝不半透明悬空）、恢复投影。不触碰 _isExpanded——由发起新链的
    /// Expand/Collapse 各自设置目标态。
    /// </summary>
    private void CancelCurrentAnimation()
    {
        _animToken++;
        _animStage = AnimStage.None;
        BeginAnimation(HeightProperty, null);
        ResetContentOpacity();
        RestoreShadow();
    }

    /// <summary>动画期间临时移除卡片投影（todo 19）：软件渲染下 24px DropShadowEffect
    /// 逐帧重算是全树最贵的部分，淡出/淡入/高度动画全程不渲染它。</summary>
    private void RemoveShadow()
    {
        if (_shadowRemoved)
        {
            return;
        }
        _shadowRemoved = true;
        CardBorder.Effect = null;
    }

    /// <summary>动画链结束/取消后恢复投影（幂等：仅当移除过才恢复一次）。</summary>
    private void RestoreShadow()
    {
        if (!_shadowRemoved)
        {
            return;
        }
        _shadowRemoved = false;
        CardBorder.Effect = (System.Windows.Media.Effects.Effect)FindResource("CardShadowEffect");
    }

    /// <summary>内容区四元素统一透明度动画（todo 19）：各自 BeginAnimation，全部 Completed
    /// 后调用回调（任一中途被取消则回调不触发——由调用方代际令牌兜底）。</summary>
    private void AnimateContentOpacity(double from, double to, double milliseconds, Action? completed)
    {
        int remaining = ContentElements.Length;
        foreach (var element in ContentElements)
        {
            var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(milliseconds));
            anim.Completed += (_, _) =>
            {
                remaining--;
                if (remaining == 0)
                {
                    completed?.Invoke();
                }
            };
            element.BeginAnimation(UIElement.OpacityProperty, anim);
        }
    }

    /// <summary>清除内容区透明度动画并复位为 1（折叠后/链取消后调用，展开淡入从头开始）。</summary>
    private void ResetContentOpacity()
    {
        foreach (var element in ContentElements)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1;
        }
    }

    /// <summary>
    /// 展开/收起动画期间隐藏所有滚动条（外层 CardScroll + 内部 ListScroll）：动画中途窗口
    /// 高度小于内容自然高时 Auto 会弹出原生滚动条、动画结束才消失（todo 11 follow-up 缺陷）。
    /// Hidden 下滚轮仍可滚动（ScrollViewer 仅隐藏条，不禁止滚动）。
    /// </summary>
    private void HideScrollBarsForAnimation()
    {
        CardScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        ListScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
    }

    /// <summary>展开动画完成后恢复 Auto：外层仅内容超高时出条，内部今日列表滚动提示回归。</summary>
    private void RestoreScrollBars()
    {
        CardScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        ListScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
    }

    /// <summary>内容区（列表/统计/输入框/按钮行）显隐；标题行始终保留（收起态拖动区）。
    /// 更新提示条（todo 33）单独按 _bannerShown 门控：仅检测到新版后随内容展开可见，
    /// 无新版保持 Collapsed（不占空间、不影响展开高度缓存）。</summary>
    private void SetContentVisibility(bool visible)
    {
        var v = visible ? Visibility.Visible : Visibility.Collapsed;
        ContentZone.Visibility = v;
        StatsText.Visibility = v;
        InputBox.Visibility = v;
        ButtonsRow.Visibility = v;
        UpdateBanner.Visibility = visible && _bannerShown ? Visibility.Visible : Visibility.Collapsed;
    }


    /// <summary>
    /// 双状态高度缓存（OnLoaded 后调用）：临时 SizeToContent=Height 分别测内容自然高
    /// （展开态）与仅标题行高（收起态），再恢复 Manual 并停靠收起态。
    /// </summary>
    private void CacheHeights()
    {
        SetContentVisibility(true);
        SizeToContent = SizeToContent.Height;
        UpdateLayout();
        _expandedHeight = ActualHeight;

        SetContentVisibility(false);
        UpdateLayout();
        _collapsedHeight = ActualHeight;

        SizeToContent = SizeToContent.Manual;
        Height = _collapsedHeight;
        _isExpanded = false;
        TitleText.Text = _collapsedTitle;
        // todo 18：启动即停靠收起态——背景同步切为顶部过渡色，避免启动瞬间窗口以收起
        // 高度显示被挤压的背景图（与 Collapse() 同一语义；无背景图/丙烯酸时不切换）。
        if (!Dwm.IsAcrylicActive && _collapsedTopBrush != null)
        {
            CardImageLayer.Background = _collapsedTopBrush;
        }
        // todo 15：自动收缩开关关闭 → 启动即常驻展开。
        if (!_settings.AutoCollapse)
        {
            Expand();
        }
    }

    /// <summary>
    /// 刷新展开高度缓存（内容变化后）：重新测自然高并直接应用（窗口已展开，无跳变）；
    /// 先停掉进行中的高度动画，避免动画值与新测量值互相覆盖。
    /// </summary>
    private void CacheExpandedHeight()
    {
        if (!IsLoaded || !IsVisible || !_isExpanded)
        {
            return;
        }
        BeginAnimation(HeightProperty, null);
        SizeToContent = SizeToContent.Height;
        UpdateLayout();
        _expandedHeight = ActualHeight;
        SizeToContent = SizeToContent.Manual;
        Height = _expandedHeight;
    }

}
