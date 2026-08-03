using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace WorkLog.Services;

/// <summary>
/// 自动更新检查（todo 33 可靠性A）：启动后静默检查 GitHub Releases 最新版。
/// 契约（可靠性优先）：任何失败——网络异常/超时/非 200/JSON 解析失败/版本解析失败——
/// 一律返回"无更新"元组，调用方完全静默；绝不对调用方抛异常、绝不影响应用其他功能。
/// 纯函数 ParseTagVersion/CompareVersions/ParseReleaseJson 无网络依赖、可单测。
/// 测试钩子（验收专用，正常用户不设置）：WORKLOG_CURRENT_VERSION 环境变量覆盖当前
/// 版本号（模拟"当前已是旧版"场景）；WORKLOG_RELEASE_URL 覆盖检查地址（模拟离线/失败）。
/// </summary>
public static class UpdateChecker
{
    /// <summary>GitHub Releases latest API（返回最新非草稿、非预发布 release）。</summary>
    private const string DefaultReleaseUrl = "https://api.github.com/repos/RicardoMars/WorkLog/releases/latest";
    /// <summary>releases 页面兜底地址（响应缺 html_url 时用于打开浏览器）。</summary>
    public const string DefaultReleasesPage = "https://github.com/RicardoMars/WorkLog/releases";

    /// <summary>单例 HttpClient（复用连接池；短超时 5s——后台静默任务，绝不拖住用户）。</summary>
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        // GitHub API 无 User-Agent 返回 403；Accept 指定 GitHub JSON 媒体类型。
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WorkLog-UpdateChecker/0.3");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    /// <summary>
    /// 解析 Release tag 为版本号："v0.4.0"→0.4.0、"1.2.3"→1.2.3；容忍前导 'v'/'V' 与
    /// 首尾空白；预发布/构建元数据后缀（"1.2.3-beta"、"1.2.3+build7"）截断忽略；
    /// 非法输入（空/非版本/超 4 段）返回 null。
    /// </summary>
    public static Version? ParseTagVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return null;
        }
        var s = tag.Trim();
        if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V'))
        {
            s = s[1..];
        }
        // 截掉预发布/构建元数据后缀：Version.TryParse 只吃纯数字段。
        int cut = s.IndexOfAny(new[] { '-', '+' });
        if (cut >= 0)
        {
            s = s[..cut];
        }
        return Version.TryParse(s, out var v) ? v : null;
    }

    /// <summary>
    /// 最新版比当前版新返回 true；任一为 null 返回 false（无更新——静默语义）。
    /// 尾段未指定的版本（Build/Revision == -1，如 "0.4.0"）按 0 参与比较：
    /// v0.3.0 与 0.3.0.0 视为相同版本（不算更新）——直接 Version.CompareTo 会把
    /// -1 与 0 判为不等，导致 tag v0.3.0 对当前 0.3.0.0 误报"有新版"。
    /// </summary>
    public static bool CompareVersions(Version? latest, Version? current)
    {
        if (latest is null || current is null)
        {
            return false;
        }
        int aBuild = latest.Build == -1 ? 0 : latest.Build;
        int aRev = latest.Revision == -1 ? 0 : latest.Revision;
        int bBuild = current.Build == -1 ? 0 : current.Build;
        int bRev = current.Revision == -1 ? 0 : current.Revision;
        if (latest.Major != current.Major)
        {
            return latest.Major > current.Major;
        }
        if (latest.Minor != current.Minor)
        {
            return latest.Minor > current.Minor;
        }
        if (aBuild != bBuild)
        {
            return aBuild > bBuild;
        }
        if (aRev != bRev)
        {
            return aRev > bRev;
        }
        return false;
    }

    /// <summary>
    /// 解析 GitHub Releases API 响应 JSON：取 tag_name 与 html_url。
    /// 非法 JSON/非对象/字段缺失 → (null, null)——调用方静默。
    /// </summary>
    public static (string? tag, string? htmlUrl) ParseReleaseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return (null, null);
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }
            string? tag = TryGetString(doc.RootElement, "tag_name");
            string? url = TryGetString(doc.RootElement, "html_url");
            return (tag, url);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static string? TryGetString(JsonElement obj, string name)
    {
        return obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;
    }

    /// <summary>
    /// 静默检查最新版：GET releases/latest → 解析 tag_name → 与当前版本比较。
    /// 任何失败返回 (false, null, null)；成功但无新版同样返回 (false, null, null)
    /// （latestVersion/releaseUrl 仅供"有新版"分支展示用，随 updateAvailable=true 一起返回）。
    /// </summary>
    public static async Task<(bool updateAvailable, string? latestVersion, string? releaseUrl)> CheckAsync()
    {
        try
        {
            string url = Environment.GetEnvironmentVariable("WORKLOG_RELEASE_URL") is { Length: > 0 } u
                ? u
                : DefaultReleaseUrl;
            using var resp = await Http.GetAsync(url).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, null, null);   // 非 200（含 403 限流/404）：静默
            }
            string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            var (tag, htmlUrl) = ParseReleaseJson(json);
            var latest = ParseTagVersion(tag);
            if (latest is null)
            {
                return (false, null, null);   // 版本解析失败：静默
            }
            var current = GetCurrentVersion();
            return (CompareVersions(latest, current), tag,
                string.IsNullOrWhiteSpace(htmlUrl) ? DefaultReleasesPage : htmlUrl);
        }
        catch (Exception)
        {
            return (false, null, null);   // 网络异常/超时/限流：完全静默，绝不向上抛
        }
    }

    /// <summary>
    /// 当前应用版本（AssemblyVersion，由 csproj Version 派生，当前 0.3.0.0）。
    /// 测试钩子：WORKLOG_CURRENT_VERSION 环境变量可覆盖（验收模拟"当前已是旧版"场景）。
    /// </summary>
    public static Version GetCurrentVersion()
    {
        if (Environment.GetEnvironmentVariable("WORKLOG_CURRENT_VERSION") is { Length: > 0 } s
            && Version.TryParse(s, out var v))
        {
            return v;
        }
        return Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
    }
}
