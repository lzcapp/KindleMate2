namespace KindleMate2.Domain.Entities.KM2DB;

/// <summary>来源书名/作者到用户整理名称的直接映射；TargetAuthor 为空时保留来源作者。</summary>
public sealed record BookNameMapping(string SourceTitle, string SourceAuthor, string TargetTitle, string? TargetAuthor);
