// WPF + WinForms 双启用：Application 有二义性，按项目约定用 using 别名（禁整体 using System.Windows.Forms;）
using Application = System.Windows.Application;

namespace WorkLog;

/// <summary>应用入口。产品逻辑（托盘/热键/单实例等）在后续 todo 中实现。</summary>
public partial class App : Application
{
}
