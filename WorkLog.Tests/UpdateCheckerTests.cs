using WorkLog.Services;

namespace WorkLog.Tests;

/// <summary>
/// UpdateChecker pure-function tests (todo 33 reliability A: silent update check).
/// Only the network-free helpers are tested here — ParseTagVersion / CompareVersions /
/// ParseReleaseJson. No HTTP involved, no real %APPDATA% touched.
/// </summary>
public class UpdateCheckerTests
{
    // ---- ParseTagVersion ----

    [Theory]
    [InlineData("v0.4.0", 0, 4, 0, 0)]        // 规范 tag（v 前缀）
    [InlineData("V1.2.3", 1, 2, 3, 0)]        // 大写 v 容忍
    [InlineData("1.2.3", 1, 2, 3, 0)]         // 无前缀
    [InlineData("v0.4.0.5", 0, 4, 0, 5)]      // 四段版本
    [InlineData("  v0.4.0  ", 0, 4, 0, 0)]    // 首尾空白容忍
    [InlineData("v0.4.0-beta.1", 0, 4, 0, 0)] // 预发布后缀截断
    [InlineData("1.2.3+build7", 1, 2, 3, 0)]  // 构建元数据截断
    public void ParseTagVersion_ValidTags_ParsesToVersion(string tag, int major, int minor, int build, int revision)
    {
        var v = UpdateChecker.ParseTagVersion(tag);
        Assert.NotNull(v);
        // 段数不足时 Revision/Build 可能为 -1（未指定）：按 0 归一化后逐字段比较。
        Assert.Equal(major, v!.Major);
        Assert.Equal(minor, v.Minor);
        Assert.Equal(build, v.Build);
        Assert.Equal(revision, v.Revision == -1 ? 0 : v.Revision);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("v")]
    [InlineData("v-")]
    [InlineData("1.x.3")]
    [InlineData("1.2.3.4.5")]   // 超 4 段（.NET Version 上限）
    public void ParseTagVersion_InvalidTags_ReturnsNull(string? tag)
    {
        Assert.Null(UpdateChecker.ParseTagVersion(tag));
    }

    // ---- CompareVersions ----

    [Theory]
    [InlineData("0.4.0", "0.3.0", true)]       // 新版 → 有更新
    [InlineData("1.0.0", "0.9.9", true)]       // 主版本跃升 → 有更新
    [InlineData("0.3.1", "0.3.0.0", true)]     // 修订级提升 → 有更新
    [InlineData("0.3.0", "0.4.0", false)]      // 旧版 → 无更新
    [InlineData("0.3.0", "0.3.0", false)]      // 相同 → 无更新
    [InlineData("0.3.0.0", "0.3.0", false)]    // 多段同版本（缺段视为 0）→ 无更新
    [InlineData("0.4.0.1", "0.4.0.2", false)]  // 四段比较
    [InlineData(null, "0.3.0", false)]         // latest 缺失 → 无更新
    [InlineData("0.4.0", null, false)]         // current 缺失 → 无更新
    [InlineData(null, null, false)]
    public void CompareVersions_VersionPairs_ReturnsExpected(string? latest, string? current, bool expected)
    {
        var l = latest is null ? null : Version.Parse(latest);
        var c = current is null ? null : Version.Parse(current);
        Assert.Equal(expected, UpdateChecker.CompareVersions(l, c));
    }

    // ---- ParseReleaseJson ----

    [Fact]
    public void ParseReleaseJson_ValidResponse_ExtractsTagAndUrl()
    {
        const string json = """{"tag_name":"v0.4.0","html_url":"https://github.com/RicardoMars/WorkLog/releases/tag/v0.4.0"}""";
        var (tag, url) = UpdateChecker.ParseReleaseJson(json);
        Assert.Equal("v0.4.0", tag);
        Assert.Equal("https://github.com/RicardoMars/WorkLog/releases/tag/v0.4.0", url);
    }

    [Fact]
    public void ParseReleaseJson_MissingFields_ReturnsNulls()
    {
        var (tag, url) = UpdateChecker.ParseReleaseJson("{\"name\":\"some release\"}");
        Assert.Null(tag);
        Assert.Null(url);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json at all")]
    [InlineData("[1,2,3]")]
    public void ParseReleaseJson_InvalidInput_ReturnsNulls(string? json)
    {
        var (tag, url) = UpdateChecker.ParseReleaseJson(json);
        Assert.Null(tag);
        Assert.Null(url);
    }
}
