namespace KindleMate2.Shared.Errors;

/// <summary>
/// 标记「<see cref="Exception.Message"/> 本身就是面向用户的友好提示（已本地化）」的异常。
///
/// 界面层统一通过 <c>MessageHelper.ToUserMessage</c> 把异常转成可见文案：
/// 只有这类异常会直接展示其 Message；SQLite / 文件系统 / 网络等技术异常原文只写入日志，
/// 界面改为按异常类别给出易懂的提示，避免把「SQLite Error 1: 'no such table: ...'」之类的
/// 开发者信息暴露给普通用户。
/// </summary>
public sealed class UserFacingException : Exception {
    public UserFacingException(string message) : base(message) { }

    public UserFacingException(string message, Exception innerException) : base(message, innerException) { }
}
