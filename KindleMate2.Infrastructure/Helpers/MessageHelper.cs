using KindleMate2.Shared;
using KindleMate2.Shared.Diagnostics;
using KindleMate2.Shared.Errors;
using Microsoft.Data.Sqlite;

namespace KindleMate2.Infrastructure.Helpers {
    public static class MessageHelper {
        /// <summary>
        /// 把异常转换成可以展示给用户的友好提示，并把完整异常写入日志。
        /// 绝不直接返回 <see cref="Exception.Message"/>，除非它是明确标记过的
        /// <see cref="UserFacingException"/>（消息本身已本地化且面向用户）。
        /// </summary>
        public static string ToUserMessage(Exception? exception, string? fallback = null) {
            if (exception is not null) {
                AppLog.Write(exception);
            }
            return Describe(exception, fallback);
        }

        /// <summary>
        /// 只做映射、不写日志。供日志已在别处记录的调用方使用。
        /// 沿 <see cref="Exception.InnerException"/> 链匹配，兼容「把底层异常包一层再抛」的
        /// 既有写法（如 <c>DatabaseHelper</c> 的 <c>InvalidOperationException(..., e)</c>）。
        /// </summary>
        public static string Describe(Exception? exception, string? fallback = null) {
            for (var current = exception; current is not null; current = current.InnerException) {
                switch (current) {
                    case UserFacingException:
                        return current.Message;
                    case UnauthorizedAccessException:
                        return Strings.Error_AccessDenied;
                    case SqliteException:
                        return Strings.Error_DatabaseAccess;
                    case IOException:
                        return Strings.Error_FileAccess;
                    case HttpRequestException or TimeoutException or TaskCanceledException:
                        return Strings.Error_Network;
                }
            }
            return fallback ?? Strings.Ui_Error_Unexpected;
        }

        /// <summary>
        /// 把正文与异常拼成一条提示（正文 + 换行 + 友好详情），异常原文只进日志。
        /// </summary>
        public static string BuildMessage(string content, Exception? exception) =>
            exception is null ? content : BuildMessage(content, ToUserMessage(exception));

        /// <summary>
        /// 把正文与一段**已经是用户友好文案**的详情拼成一条提示。
        /// </summary>
        public static string BuildMessage(string content, string? detail) =>
            string.IsNullOrEmpty(detail) ? content : content + Environment.NewLine + detail;
    }
}
