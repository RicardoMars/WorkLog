using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
// WPF + WinForms 双启用：TabControl 有二义性，按项目约定用 using 别名消歧。
using TabControl = System.Windows.Controls.TabControl;

namespace WorkLog.Views;

/// <summary>
/// 可被 uia -Invoke 驱动的 TabControl。背景：WPF 的 TabControlAutomationPeer 经
/// CreateItemAutomationPeer 为每个 TabItem 创建 TabItemAutomationPeer，这个 item peer
/// 才是 UIA 树中的节点（TabItem 元素级的 OnCreateAutomationPeer 在此场景被完全绕过，
/// 实测节点只暴露 SelectionItem 模式），而 smoke.ps1 的 `uia -Invoke` 需要
/// InvokePattern。因此在 TabControl 层替换 item peer：继承 TabItemAutomationPeer
/// 补充 IInvokeProvider（Invoke 语义 = 选中该 Tab），SelectionItem 模式原样保留。
/// 选中切换仍走 TabControl 常规路径，SelectionChanged 数据刷新逻辑不受影响。
/// </summary>
public class InvokableTabControl : TabControl
{
    protected override AutomationPeer OnCreateAutomationPeer() => new InvokableTabControlAutomationPeer(this);
}

/// <summary>InvokableTabControl 的对等：为每个 item 创建可 Invoke 的 TabItem peer。</summary>
public class InvokableTabControlAutomationPeer : TabControlAutomationPeer
{
    public InvokableTabControlAutomationPeer(InvokableTabControl owner)
        : base(owner)
    {
    }

    protected override ItemAutomationPeer CreateItemAutomationPeer(object item) =>
        new InvokableTabItemAutomationPeer(item, this);
}

/// <summary>TabItem item peer：保留 SelectionItem，补充 IInvokeProvider。</summary>
public class InvokableTabItemAutomationPeer : TabItemAutomationPeer, IInvokeProvider
{
    public InvokableTabItemAutomationPeer(object owner, TabControlAutomationPeer tabControlAutomationPeer)
        : base(owner, tabControlAutomationPeer)
    {
    }

    public override object GetPattern(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.Invoke ? this : base.GetPattern(patternInterface);

    public void Invoke()
    {
        // 语义：选中对应 Tab（IsSelected → TabControl 常规选中路径 → SelectionChanged 刷新）。
        if (Item is TabItem tabItem)
        {
            tabItem.IsSelected = true;
        }
    }
}
