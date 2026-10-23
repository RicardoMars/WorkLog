using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
// WPF + WinForms 双启用：Application 类型有二义性，按项目约定用 using 别名。
using Application = System.Windows.Application;

namespace WorkLog.Services;

/// <summary>
/// 崩溃日志（可靠性）：未处理异常写入 %APPDATA%\WorkLog\logs\crash-*.log，
/// 包含版本/时间/上下文/异常栈。写日志本身全程 try/catch——绝不能在崩溃路径上二次抛异常。
/// 测试可直接传入 logDir，避免触碰真实 %APPDATA%。
/// </summary>
public static class CrashLog
{
    /// <summary>日志目录：%APPDATA%\WorkLog\logs。</summary>
    public static string LogDir() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WorkLog", "logs");

    /// <summary>
    /// 安装全局异常钩子（App.OnStartup 最先调用）：
    /// UI 线程异常 → 记录后标记已处理（个人小工具优先保持运行，避免一次 UI 异常带走便签）；
    /// 任务调度未观察异常 → 记录并 SetObserved；AppDomain 终局异常 → 记录后进程照常终止。
    /// </summary>
    public static void Install(Application app)
    {
        app.DispatcherUnhandledException += (_, e) =>
        {
            Write(e.Exception, "DispatcherUnhandledException");
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Write(e.ExceptionObject as Exception, "AppDomain.UnhandledException");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Write(e.Exception, "TaskScheduler.UnobservedTaskException");
            e.SetObserved();
        };
    }

    /// <summary>
    /// 写一条崩溃日志，返回文件路径；任何失败返回 null（绝不抛）。
    /// 文件名带毫秒 + 进程号：同秒多次崩溃不会互相覆盖。
    /// </summary>
    public static string? Write(Exception? exception, string context, string? logDir = null)
    {
        try
        {
            var dir = logDir ?? LogDir();
            Directory.CreateDirectory(dir);
            var path = Path.Combine(
                dir,
                $"crash-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}.log");
            var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString()
                          ?? typeof(CrashLog).Assembly.GetName().Version?.ToString()
                          ?? "unknown";

            var sb = new StringBuilder();
            sb.AppendLine($"WorkLog {version} crash at {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
            sb.AppendLine($"context: {context}");
            sb.AppendLine($"os: {Environment.OSVersion}");
            sb.AppendLine($"process: {Environment.ProcessPath}");
            sb.AppendLine();
            sb.AppendLine(exception?.ToString() ?? "(no exception object)");

            File.WriteAllText(path, sb.ToString());
            return path;
        }
        catch
        {
            return null;
        }
    }
}
