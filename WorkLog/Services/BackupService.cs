using System.IO;

namespace WorkLog.Services;

/// <summary>
/// 数据自动备份（todo 34 可靠性B）：启动时把 worklog.db 备份为轮转副本（保留最近
/// KeepCount 份：worklog.db.bak 最新 → .bak.1 → ... → .bak.{KeepCount-1} 最旧，
/// 新→旧滚动，超限删除最旧）；设置中心提供手动"立即备份"与"导出…"（复制
/// worklog.db + settings.json 到用户选目录）。
/// 契约（可靠性优先）：任何失败（源缺失/磁盘/权限）一律返回失败标记而非抛异常，
/// 调用方（启动流程/设置窗口）可完全静默——备份失败绝不影响启动、绝不崩溃。
/// 核心 Rotate/ExportTo 接收显式路径，纯文件操作、可单测；AutoBackup/BackupNow
/// 是面向真实环境的薄封装（解析实际库路径 + 写 LastBackupAt 到 settings）。
/// </summary>
public static class BackupService
{
    /// <summary>轮转副本保留份数（含 .bak 本体，共 KeepCount 份）。</summary>
    public const int KeepCount = 5;

    /// <summary>备份目录：%APPDATA%\WorkLog\backups\。
    /// 测试钩子（验收专用，正常用户不设置）：WORKLOG_BACKUP_DIR 环境变量覆盖目录
    /// （与 UpdateChecker 的 WORKLOG_RELEASE_URL 同一模式，使 AutoBackup 可单测、
    /// 失败路径可在不影响真实数据的目录上模拟）。</summary>
    public static string BackupDir() =>
        Environment.GetEnvironmentVariable("WORKLOG_BACKUP_DIR") is { Length: > 0 } overrideDir
            ? overrideDir
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "WorkLog",
                "backups");

    /// <summary>
    /// 轮转备份核心：把 dbPath 复制为 backupDir\worklog.db.bak（新副本），旧副本滚动
    /// （.bak → .bak.1 → .bak.2 → ...），保留最多 KeepCount 份、最旧删除。
    /// 源文件不存在或任何 IO 失败（目录不可建/权限/磁盘）→ 返回 false，绝不抛异常。
    /// </summary>
    public static bool Rotate(string dbPath, string backupDir)
    {
        try
        {
            if (!File.Exists(dbPath))
            {
                return false;   // 无库（冷启动/库被删）：无可备份，静默
            }
            Directory.CreateDirectory(backupDir);
            // 滚动：先删最旧（.bak.{KeepCount-1}），再逐级前移（.bak.{i-1} → .bak.{i}，
            // i=1 时前一位是 .bak 本体、无序号后缀），最后复制新库到 .bak。
            // 降序遍历保证每一步的目标位都已被清空/移走。
            for (int i = KeepCount - 1; i >= 1; i--)
            {
                string older = Path.Combine(backupDir, $"worklog.db.bak.{i}");
                string newer = i == 1
                    ? Path.Combine(backupDir, "worklog.db.bak")
                    : Path.Combine(backupDir, $"worklog.db.bak.{i - 1}");
                if (File.Exists(older))
                {
                    File.Delete(older);
                }
                if (File.Exists(newer))
                {
                    File.Move(newer, older);
                }
            }
            File.Copy(dbPath, Path.Combine(backupDir, "worklog.db.bak"), overwrite: true);
            return true;
        }
        catch
        {
            return false;   // 磁盘/权限失败：静默（本方法绝不上抛）
        }
    }

    /// <summary>
    /// 启动时自动备份（App ApplicationIdle 调用）：轮转备份实际库（settings 解析的
    /// ResolveDbPath，默认 %APPDATA%\WorkLog\worklog.db），成功后把时间写入 settings
    /// 的 LastBackupAt 字段。任何失败完全静默——绝不影响启动。
    /// 返回本次备份时间；未执行/失败返回 null。
    /// </summary>
    public static DateTime? AutoBackup(SettingsService? settingsService = null)
    {
        try
        {
            var svc = settingsService ?? new SettingsService();
            var data = svc.Load();
            if (!Rotate(data.ResolveDbPath(), BackupDir()))
            {
                return null;
            }
            data.LastBackupAt = DateTime.Now;
            svc.Save(data);
            return data.LastBackupAt;
        }
        catch
        {
            return null;   // 设置读写失败：静默
        }
    }

    /// <summary>
    /// 立即备份（设置中心"立即备份"）：与 AutoBackup 同一逻辑，返回是否成功 + 备份时间
    /// （成功时 settings.LastBackupAt 已写入）。失败返回 (false, null)，调用方 Toast 提示。
    /// </summary>
    public static (bool Ok, DateTime? Time) BackupNow(SettingsService settingsService)
    {
        var time = AutoBackup(settingsService);
        return (time is not null, time);
    }

    /// <summary>
    /// 导出（设置中心"导出…"）：把 dbPath 与 settingsPath 两个文件复制到目标目录
    /// （目录不存在则创建；文件名保持原名）。源文件缺失跳过（不视为失败）；任何
    /// IO 失败返回 false，绝不抛异常。
    /// </summary>
    public static bool ExportTo(string destDir, string dbPath, string settingsPath)
    {
        try
        {
            Directory.CreateDirectory(destDir);
            if (File.Exists(dbPath))
            {
                File.Copy(dbPath, Path.Combine(destDir, Path.GetFileName(dbPath)), overwrite: true);
            }
            if (File.Exists(settingsPath))
            {
                File.Copy(settingsPath, Path.Combine(destDir, Path.GetFileName(settingsPath)), overwrite: true);
            }
            return true;
        }
        catch
        {
            return false;   // 目录不可建/不可写：调用方 Toast 提示，不崩溃
        }
    }
}
