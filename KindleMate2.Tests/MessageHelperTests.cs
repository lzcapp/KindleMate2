using KindleMate2.Infrastructure.Helpers;
using KindleMate2.Shared;
using KindleMate2.Shared.Errors;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KindleMate2.Tests;

/// <summary>
/// 界面错误提示的统一出口：技术异常原文只进日志，展示给用户的必须是本地化友好文案。
/// </summary>
public sealed class MessageHelperTests {
    [Fact]
    public void Describe_UserFacingException_ReturnsItsLocalizedMessage() {
        var ex = new UserFacingException("请先连接 Kindle 设备");

        Assert.Equal("请先连接 Kindle 设备", MessageHelper.Describe(ex));
    }

    [Fact]
    public void Describe_TechnicalExceptions_MapToLocalizedCategories() {
        Assert.Equal(Strings.Error_AccessDenied, MessageHelper.Describe(new UnauthorizedAccessException("Access to the path is denied.")));
        Assert.Equal(Strings.Error_DatabaseAccess, MessageHelper.Describe(new SqliteException("SQLite Error 1: 'no such table'", 1)));
        Assert.Equal(Strings.Error_FileAccess, MessageHelper.Describe(new IOException("No such file or directory")));
        Assert.Equal(Strings.Error_Network, MessageHelper.Describe(new HttpRequestException("Connection refused")));
        Assert.Equal(Strings.Error_Network, MessageHelper.Describe(new TaskCanceledException("The request timed out.")));
    }

    [Fact]
    public void Describe_NeverReturnsRawTechnicalMessage_ForUnknownExceptions() {
        const string raw = "SQLite Error 1: 'no such table: clippings'";

        var message = MessageHelper.Describe(new InvalidOperationException(raw));

        Assert.Equal(Strings.Ui_Error_Unexpected, message);
        Assert.DoesNotContain(raw, message);
    }

    [Fact]
    public void Describe_WalksInnerExceptionChain() {
        var wrapped = new InvalidOperationException("Failed to migrate schema", new IOException("disk full"));

        Assert.Equal(Strings.Error_FileAccess, MessageHelper.Describe(wrapped));
    }

    [Fact]
    public void Describe_UsesCallerFallback_ForUnknownExceptions() {
        Assert.Equal("打开失败", MessageHelper.Describe(new InvalidOperationException("raw"), "打开失败"));
    }

    [Fact]
    public void BuildMessage_WithException_UsesFriendlyDetail_NotRawMessage() {
        var message = MessageHelper.BuildMessage("导入失败", new IOException("ENOENT /secret/path"));

        Assert.Contains("导入失败", message);
        Assert.Contains(Strings.Error_FileAccess, message);
        Assert.DoesNotContain("ENOENT", message);
    }

    [Fact]
    public void BuildMessage_WithFriendlyDetail_AppendsItDirectly() {
        Assert.Equal("打开失败" + Environment.NewLine + "文件不存在", MessageHelper.BuildMessage("打开失败", "文件不存在"));
        Assert.Equal("打开失败", MessageHelper.BuildMessage("打开失败", string.Empty));
    }
}
