using WorkLog.Services;

namespace WorkLog.Tests;

/// <summary>CrashLog 写盘/失败路径测试：全部使用临时目录，绝不写真实 %APPDATA%。</summary>
public class CrashLogTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "worklog-log-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Write_CreatesLogWithContextAndStackTrace()
    {
        var dir = NewTempDir();
        try
        {
            var path = CrashLog.Write(new InvalidOperationException("boom-测试"), "unit-test", dir);

            Assert.NotNull(path);
            Assert.True(File.Exists(path!), "crash log file must exist");
            var text = File.ReadAllText(path!);
            Assert.Contains("context: unit-test", text);
            Assert.Contains("InvalidOperationException", text);
            Assert.Contains("boom-测试", text);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void Write_NullException_StillCreatesLog()
    {
        var dir = NewTempDir();
        try
        {
            var path = CrashLog.Write(null, "no-object", dir);

            Assert.NotNull(path);
            Assert.Contains("(no exception object)", File.ReadAllText(path!));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void Write_UnwritableDir_ReturnsNull_DoesNotThrow()
    {
        var dir = NewTempDir();
        try
        {
            // 用文件占住目录路径：CreateDirectory 必失败 → 必须静默返回 null。
            File.WriteAllText(dir, "i-am-a-file-not-a-dir");
            var blockedDir = Path.Combine(dir, "logs");

            var ex = Record.Exception(() =>
                Assert.Null(CrashLog.Write(new Exception("x"), "blocked", blockedDir)));

            Assert.Null(ex);
        }
        finally
        {
            if (File.Exists(dir))
            {
                File.Delete(dir);
            }
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
