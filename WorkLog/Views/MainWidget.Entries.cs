using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WorkLog.Models;
using WorkLog.Services;
using Button = System.Windows.Controls.Button;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using TextBox = System.Windows.Controls.TextBox;

namespace WorkLog.Views;

/// <summary>
/// MainWidget 分块：今日条目列表（回车即存/删除确认/行内编辑/统计刷新）。
/// </summary>
public partial class MainWidget : Window
{
    // ---------------- 今日记录视图（todo 6） ----------------

    /// <summary>回车即存：trim 后非空才写入 → 清空输入框 → 120ms 缩放反馈 → 刷新列表与统计 → 保持焦点。</summary>
    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }
        e.Handled = true;
        var text = InputBox.Text.Trim();
        if (text.Length == 0)
        {
            return;   // 空内容（含纯空白）回车不保存、无任何操作
        }
        _store.AddEntry(text);
        InputBox.Clear();
        AnimateSaveFeedback();
        RefreshAll();
        FocusInput();   // 保持焦点以支持连续记录
    }

    /// <summary>120ms 缩放反馈：卡片 ScaleTransform 1 → 0.97 → 1（保存成功的轻量动效）。</summary>
    private void AnimateSaveFeedback()
    {
        var scale = new ScaleTransform(1, 1, CardBorder.ActualWidth / 2, CardBorder.ActualHeight / 2);
        CardBorder.RenderTransform = scale;
        var anim = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(120),
        };
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.97, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(60))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    /// <summary>刷新今日列表/空态/标题/统计——全部经 EntryStore 查询，不做内存缓存以保一致。</summary>
    private void RefreshAll()
    {
        var today = _store.GetToday();
        TodayList.ItemsSource = today;

        // 删光全部 → 不可能再有行处于确认态，清空集合（todo 13 边界：无幽灵确认态残留）。
        if (today.Count == 0)
        {
            _confirmingIds.Clear();
        }
        // ItemsSource 重建会丢弃所有行容器的内联确认态，这里按 Id 恢复（todo 13）。
        RestoreConfirmStates();

        bool empty = today.Count == 0;
        EmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ListScroll.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

        var now = DateTime.Now;
        var week = WeekRange.Get(now);
        var month = MonthRange.Get(now);
        // 完整标题只在展开态显示；收起态保持短标题（todo 11）。
        // todo 15：标题前缀取自定义标题（默认 📋 工作日志）。
        _fullTitle = $"{_collapsedTitle} · {now:M月d日} 周{WeekdayCn(now)} · {today.Count} 条";
        TitleText.Text = _isExpanded ? _fullTitle : _collapsedTitle;
        StatsTodayRun.Text = $"今日 {today.Count} 条";
        StatsWeekRun.Text = $"本周 {_store.CountRange(week.Start, week.End)} 条";
        StatsMonthRun.Text = $"本月 {_store.CountRange(month.Start, month.End)} 条";

        // 内容变化（新增/删除）后重测展开高度并应用（仅展开态：收起态无内容变化入口）。
        if (_isExpanded)
        {
            CacheExpandedHeight();
        }
    }

    /// <summary>
    /// 外部修改数据（汇总窗口编辑历史条目）后刷新今日列表/统计。
    /// 正行内编辑时跳过——重建 ItemsSource 会销毁编辑容器、打断用户输入。
    /// </summary>
    public void RefreshFromStore()
    {
        if (_editingId is not null)
        {
            return;
        }
        RefreshAll();
    }

    private static string WeekdayCn(DateTime d) => "日一二三四五六日"[(int)d.DayOfWeek].ToString();

    // ---- 删除（行内联确认：删除？[删除][取消]，不弹原生 MessageBox）----

    /// <summary>行悬停 → 显示 ✎ 与 ×（两按钮常驻可视树，仅透明度由 hover 控制）。</summary>
    private void OnRowMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not Border row)
        {
            return;
        }
        if (row.FindName("EditButton") is Button edit)
        {
            edit.Opacity = 1;
        }
        if (row.FindName("DeleteButton") is Button del)
        {
            del.Opacity = 1;
        }
    }

    /// <summary>行离开 → 隐藏 ✎ 与 ×。</summary>
    private void OnRowMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not Border row)
        {
            return;
        }
        if (row.FindName("EditButton") is Button edit)
        {
            edit.Opacity = 0;
        }
        if (row.FindName("DeleteButton") is Button del)
        {
            del.Opacity = 0;
        }
    }

    /// <summary>点击 × → 该行内联切换为 删除？[删除][取消]，并登记到确认态集合（todo 13）。</summary>
    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: long id } btn)
        {
            _confirmingIds.Add(id);
            ShowConfirmRow(btn, confirm: true);
        }
    }

    /// <summary>[删除] → 从确认态集合移除该行后 DeleteEntry 并刷新（列表重建后
    /// RefreshAll → RestoreConfirmStates 恢复其他行的确认态，todo 13）。</summary>
    private void OnDeleteConfirmClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: long id })
        {
            return;
        }
        _confirmingIds.Remove(id);
        _store.DeleteEntry(id);
        RefreshAll();
    }

    /// <summary>[取消] → 该行还原为正常态，并从确认态集合移除（todo 13）。</summary>
    private void OnDeleteCancelClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: long id } btn)
        {
            _confirmingIds.Remove(id);
            ShowConfirmRow(btn, confirm: false);
        }
    }

    /// <summary>切换某行的"正常 / 删除？[删除][取消]"两态（DataTemplate 内按模板 namescope 查找）。</summary>
    private static void ShowConfirmRow(Button anchor, bool confirm)
    {
        if (FindAncestor<Border>(anchor) is not { } row)
        {
            return;
        }
        if (row.FindName("NormalContent") is UIElement normal)
        {
            normal.Visibility = confirm ? Visibility.Collapsed : Visibility.Visible;
        }
        if (row.FindName("DeleteButton") is Button del)
        {
            del.Visibility = confirm ? Visibility.Collapsed : Visibility.Visible;
            if (!confirm)
            {
                del.Opacity = 1;   // 取消时鼠标仍在行上，直接恢复可见
            }
        }
        if (row.FindName("ConfirmContent") is UIElement confirmPanel)
        {
            confirmPanel.Visibility = confirm ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>
    /// 重建列表后恢复仍在删除确认态的行（todo 13）：ItemsSource 重建会让所有行容器
    /// 丢失内联确认态，此处按 Id 在 _confirmingIds 中找出仍存在的行并重新 ShowConfirmRow(true)。
    /// ItemsControl 默认 StackPanel 面板无虚拟化，UpdateLayout 后容器必已生成；仍加一次
    /// Loaded 优先级兜底重试（防极端时序下容器未就绪），重试仅排队一次避免无限循环。
    /// </summary>
    private void RestoreConfirmStates()
    {
        if (_confirmingIds.Count == 0)
        {
            return;
        }
        TodayList.UpdateLayout();
        bool pending = false;
        foreach (var entry in TodayList.Items.OfType<Entry>())
        {
            if (!_confirmingIds.Contains(entry.Id))
            {
                continue;
            }
            if (TodayList.ItemContainerGenerator.ContainerFromItem(entry) is not { } container
                || FindVisualChild<Border>(container) is not { } row
                || row.FindName("DeleteButton") is not Button btn)
            {
                pending = true;   // 容器尚未生成：兜底重试
                continue;
            }
            ShowConfirmRow(btn, confirm: true);
        }
        if (pending && !_restoreRetryScheduled)
        {
            _restoreRetryScheduled = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                _restoreRetryScheduled = false;
                RestoreConfirmStates();
            });
        }
    }

    // ---- 行内编辑（双击行或点 ✎；回车保存、Esc 取消、失焦保存，时间戳不变）----

    /// <summary>双击条目行进入编辑；点在行内按钮上时按钮已处理鼠标事件，不会走到这里。</summary>
    private void OnRowMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not Border row || row.DataContext is not Entry entry)
        {
            return;
        }
        BeginEdit(entry.Id);
        e.Handled = true;
    }

    /// <summary>点击 ✎ → 进入该行编辑态（若该行正在删除确认态，先还原）。</summary>
    private void OnEditClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Entry entry })
        {
            BeginEdit(entry.Id);
        }
    }

    /// <summary>
    /// 进入行内编辑：同一时刻只允许一行——切到另一行前先把上一行改动落库。
    /// 编辑态隐藏正常内容与 ✎/×，显示预填当前内容的 EditBox 并全选（便于整行重打或改错字）。
    /// </summary>
    private void BeginEdit(long id)
    {
        if (_editingId == id)
        {
            return;
        }
        if (_editingId is not null)
        {
            CommitEdit(focusInput: false);   // 切换行：先保存上一行（空内容视为取消）
        }
        if (FindRowById(id) is not { } row || row.DataContext is not Entry entry)
        {
            return;
        }
        // 删除确认态与编辑态互斥：进入编辑先把该行从确认态集合移除并还原。
        if (_confirmingIds.Remove(id) && row.FindName("DeleteButton") is Button del)
        {
            ShowConfirmRow(del, confirm: false);
        }
        _editingId = id;
        SetRowEditState(row, editing: true);
        if (row.FindName("EditBox") is TextBox box)
        {
            box.Tag = id;
            box.Text = entry.Content;
            // 显示后再聚焦：Collapsed 元素无法获得键盘焦点（等布局完成，Input 优先级足够）。
            box.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (_editingId == id && box.IsVisible)
                {
                    box.Focus();
                    box.SelectAll();
                }
            });
        }
    }

    /// <summary>回车保存 / Esc 取消（都在编辑框内拦住，避免回车落到别处）。</summary>
    private void OnEditKeyDown(object sender, KeyEventArgs e)
    {
        if (_editingId is null)
        {
            return;
        }
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitEdit(focusInput: true);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelEdit(focusInput: true);
        }
    }

    /// <summary>失焦（点窗口别处）视为提交：非空且改过就落库，空内容回退原值。
    /// 提交在行内就地更新文本、不重建列表，避免 RefreshAll 销毁容器引发的焦点/点击时序问题。</summary>
    private void OnEditLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_editingId is null)
        {
            return;
        }
        CommitEdit(focusInput: false);
    }

    /// <summary>
    /// 提交当前编辑：trim 后为空 = 取消（绝不删除条目）；更新成功时就地刷新行文本，
    /// 失败保留原文本（数据库层已容错，UI 不谎报成功）。先清 _editingId 再隐藏编辑框：
    /// 隐藏会触发 LostKeyboardFocus，清空后不会二次提交。
    /// </summary>
    private void CommitEdit(bool focusInput)
    {
        if (_editingId is not long id)
        {
            return;
        }
        var row = FindRowById(id);
        var text = (row?.FindName("EditBox") as TextBox)?.Text.Trim() ?? string.Empty;
        _editingId = null;
        if (row is not null)
        {
            if (text.Length > 0 && _store.UpdateEntry(id, text) && row.DataContext is Entry entry)
            {
                entry.Content = text;
                if (row.FindName("ContentText") is TextBlock contentText)
                {
                    contentText.Text = text;   // 就地更新，不重建 ItemsSource
                }
            }
            SetRowEditState(row, editing: false);
        }
        if (focusInput)
        {
            FocusInput();
        }
    }

    /// <summary>取消当前编辑（Esc）：丢弃编辑框文本，正常内容仍显示数据库中的原值。</summary>
    private void CancelEdit(bool focusInput)
    {
        if (_editingId is not long id)
        {
            return;
        }
        _editingId = null;
        if (FindRowById(id) is { } row)
        {
            SetRowEditState(row, editing: false);
        }
        if (focusInput)
        {
            FocusInput();
        }
    }

    /// <summary>切换某行的"正常态 / 编辑态"：编辑态显示 EditBox，隐藏内容与 ✎/×；
    /// 退出时按鼠标是否仍在行上决定操作按钮透明度（避免鼠标未移动导致按钮不出现）。</summary>
    private static void SetRowEditState(Border row, bool editing)
    {
        if (row.FindName("NormalContent") is UIElement normal)
        {
            normal.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
        }
        if (row.FindName("EditBox") is TextBox box)
        {
            box.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        }
        if (row.FindName("ConfirmContent") is UIElement confirm)
        {
            confirm.Visibility = Visibility.Collapsed;
        }
        double actionsOpacity = !editing && row.IsMouseOver ? 1 : 0;
        if (row.FindName("EditButton") is Button edit)
        {
            edit.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
            edit.Opacity = actionsOpacity;
        }
        if (row.FindName("DeleteButton") is Button del)
        {
            del.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
            del.Opacity = actionsOpacity;
        }
    }

    /// <summary>按条目 Id 找到当前可视行容器（ItemsControl 无虚拟化，容器必已生成）。</summary>
    private Border? FindRowById(long id)
    {
        foreach (var item in TodayList.Items.OfType<Entry>())
        {
            if (item.Id != id)
            {
                continue;
            }
            if (TodayList.ItemContainerGenerator.ContainerFromItem(item) is { } container
                && FindVisualChild<Border>(container) is { } row)
            {
                return row;
            }
        }
        return null;
    }

    /// <summary>深度优先查找可视子树中第一个 T（容器 → DataTemplate 根 RowRoot Border）。</summary>
    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }
            if (FindVisualChild<T>(child) is { } deeper)
            {
                return deeper;
            }
        }
        return null;
    }

    private static T? FindAncestor<T>(DependencyObject node) where T : DependencyObject
    {
        while (node is not null and not T)
        {
            node = VisualTreeHelper.GetParent(node);
        }
        return node as T;
    }

}
