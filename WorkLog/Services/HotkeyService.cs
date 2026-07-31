using System.Runtime.InteropServices;
using System.Windows.Interop;
using WorkLog.Views;

namespace WorkLog.Services;

/// <summary>
/// 全局热键服务（todo 9）：Ctrl+Alt+L 唤起便签并聚焦输入框。
/// P/Invoke RegisterHotKey(id=0x0001, MOD_CONTROL|MOD_ALT, vk=0x4C)，经
/// HwndSource.AddHook 处理 WM_HOTKEY。注册失败 → 通知 TrayService 气泡
/// （全应用唯一通知场景），不崩溃，其余功能正常。
/// 唤起行为（Metis F3）：用户主动唤起是"不置顶"的唯一例外——Hidden → Show()，
/// SetForegroundWindow + Activate，聚焦输入框；随后 Deactivated 事件自动重钉回底。
/// 契约（Metis F9）：热键修改在 settings.json 后下次启动生效，无热重载。
/// </summary>
public sealed class HotkeyService : IDisposable
{
    // 计划常量：RegisterHotKey 修饰键/虚拟键、WM_HOTKEY 消息。
    private const int HotkeyId = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModAlt = 0x0001;
    private const uint VkL = 0x4C;          // 'L'：Ctrl+Alt+L
    private const int WmHotkey = 0x0312;

    private readonly MainWidget _widget;
    private readonly TrayService _tray;
    private IntPtr _hwnd;
    private HwndSource? _source;
    private bool _registered;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    public HotkeyService(MainWidget widget, TrayService tray)
    {
        _widget = widget;
        _tray = tray;
    }

    /// <summary>
    /// 注册全局热键并挂 WM_HOTKEY 钩子。调用时机：MainWidget 的 hWnd 已可用
    /// （SourceInitialized 之后）。注册失败 → TrayService 失败气泡，不崩溃。
    /// </summary>
    public void Register()
    {
        _hwnd = new WindowInteropHelper(_widget).Handle;
        _source = HwndSource.FromHwnd(_hwnd);
        _registered = _source is not null && RegisterHotKey(_hwnd, HotkeyId, ModControl | ModAlt, VkL);
        if (_registered)
        {
            _source!.AddHook(WndProc);
        }
        else
        {
            // 全应用唯一通知场景（Metis F14）：热键被占用/系统拒绝时提示一次。
            _tray.ShowHotkeyFailureBalloon();
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            WakeUp();
            handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// 唤起行为：Hidden → Show()；SetForegroundWindow + Activate 前置；
    /// 聚焦输入框。随后窗口 Deactivated（用户切走）自动重钉回底（todo 5）。
    /// 单实例信号线程（App.xaml.cs）也复用此方法唤起首实例。
    /// 窗口激活是异步完成的（Show/Activate 排队）：同步 Focus 可能落在激活完成前
    /// 而丢失，故在 ApplicationIdle 补一次聚焦（幂等，无副作用）。
    /// </summary>
    public void WakeUp()
    {
        if (!_widget.IsVisible)
        {
            _widget.Show();
            _widget.FadeIn();
        }

        if (_hwnd != IntPtr.Zero)
        {
            SetForegroundWindow(_hwnd);
        }
        _widget.Activate();
        _widget.FocusInput();
        _widget.Dispatcher.BeginInvoke(_widget.FocusInput, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    public void Dispose()
    {
        if (_registered)
        {
            UnregisterHotKey(_hwnd, HotkeyId);
            _registered = false;
        }
        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }
    }
}
