using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace WorkLog.Services;

/// <summary>
/// 崩溃容错（todo 35 可靠性C）：启动时对数据库执行 PRAGMA quick_check 校验；
/// 损坏（或读不了——保守视同损坏）→ 先把坏档**改名备份**为 <库名>.corrupt-&lt;yyyyMMddHHmmss&gt;
/// （绝不覆盖原坏档，为恢复保留一手材料）→ 删除原档 → 重建新库（复用 EntryStore 建表逻辑）→
/// 返回 (repaired=true, corruptBackupPath) 供调用方提示"近期数据可能丢失"。
/// 契约（可靠性优先）：校验/备份/重建任何一步失败都返回 (false, null) 而非抛异常——
/// 校验绝不能拖垮启动流程；EntryStore 容错层（todo 35）在后续操作中继续兜底。
/// 容错范围：只处理 DB 损坏/IO 类异常（SqliteException/IOException）；不吞其他异常。
/// </summary>
public static class DbIntegrity
{
    /// <summary>重建后展示给用户的非侵入提示文案（UI 层使用，简体中文）。</summary>
    public const string CorruptionMessage = "检测到数据文件异常，已备份坏档并重建，近期数据可能丢失";

    /// <summary>
    /// 校验并（必要时）修复数据库。返回 (repaired, corruptBackupPath)：
    /// repaired=true 表示检测到损坏且已备份坏档并重建成功（corruptBackupPath 为坏档备份路径）；
    /// repaired=false 表示库完好、或文件不存在、或修复本身失败（此时保持静默，不抛异常）。
    /// </summary>
    public static (bool Repaired, string? CorruptBackupPath) CheckAndRepair(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
        {
            return (false, null);
        }

        if (!File.Exists(dbPath))
        {
            // 冷启动/库被删：EntryStore 首次打开会建表，无需处理。
            return (false, null);
        }

        bool corrupt;
        try
        {
            corrupt = !QuickCheckOk(dbPath);
        }
        catch
        {
            // 校验本身失败（文件读不了、SQLite 视为非法库、被占用等）——保守视同损坏，
            // 走备份 + 重建流程；即使误判，坏档也有 .corrupt-* 备份可人工恢复。
            corrupt = true;
        }

        if (!corrupt)
        {
            return (false, null);   // 库完好：正常启动，无任何副作用。
        }

        try
        {
            var backupPath = BackupCorrupt(dbPath);
            Rebuild(dbPath);
            return (true, backupPath);
        }
        catch
        {
            // 备份/重建失败（磁盘/权限/文件被占用）：静默兜底，绝不抛给启动流程。
            // 若备份失败则不删除原档（BackupCorrupt 抛在 File.Delete 之前，坏档仍在原处）。
            return (false, null);
        }
    }

    /// <summary>
    /// 快速判定一个库文件是否健康（PRAGMA quick_check == "ok"）。文件缺失、非法库、
    /// 读取失败一律返回 false，绝不抛异常——供"恢复备份"在覆盖前校验备份可用性。
    /// </summary>
    public static bool IsHealthy(string? dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
        {
            return false;
        }
        try
        {
            return QuickCheckOk(dbPath);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>PRAGMA quick_check：结果恰为 "ok" 返回 true；非 "ok"（损坏）或抛异常返回 false。</summary>
    private static bool QuickCheckOk(string dbPath)
    {
        // 短生命周期独立连接（同 EntryStore 模式，Pooling=False）——校验完即释放文件句柄，
        // 后续 EntryStore 操作/重建不会与校验连接互相锁死。
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check;";
        var result = Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        return string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 坏档改名备份：File.Copy 到 <dbPath>.corrupt-&lt;yyyyMMddHHmmss&gt;（同秒撞名时追加 -2/-3…，
    /// 绝不覆盖既有坏档备份）。返回备份路径。
    /// </summary>
    private static string BackupCorrupt(string dbPath)
    {
        var basePath = dbPath + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var backupPath = basePath;
        var suffix = 2;
        while (File.Exists(backupPath))
        {
            backupPath = basePath + "-" + suffix;
            suffix++;
        }
        File.Copy(dbPath, backupPath, overwrite: false);
        return backupPath;
    }

    /// <summary>
    /// 重建新库：删除坏档（副本已存在于 .corrupt-*）→ 复用 EntryStore 构造（建目录 + 建表）
    /// 立即生成可用新库，无需等首次打开。
    /// </summary>
    private static void Rebuild(string dbPath)
    {
        File.Delete(dbPath);
        _ = new EntryStore(dbPath);   // 构造即 InitializeSchema：建表 + 索引，与产品 DDL 一致
    }
}
