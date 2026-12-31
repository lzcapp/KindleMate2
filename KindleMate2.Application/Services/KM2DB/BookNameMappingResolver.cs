using KindleMate2.Domain.Entities.KM2DB;

namespace KindleMate2.Application.Services.KM2DB;

/// <summary>剪藏解析与跨库导入共用的精确来源匹配；未命中时保留现有显示信息。</summary>
internal sealed class BookNameMappingResolver(IEnumerable<BookNameMapping> mappings) {
    private readonly Dictionary<(string, string), BookNameMapping> _mappings = mappings
        .ToDictionary(m => (m.SourceTitle, m.SourceAuthor));

    public bool Apply(Clipping clipping, string? sourceTitle, string? sourceAuthor) {
        if (!_mappings.TryGetValue((sourceTitle ?? string.Empty, sourceAuthor ?? string.Empty), out var mapping)) {
            return false;
        }
        clipping.BookName = mapping.TargetTitle;
        clipping.AuthorName = mapping.TargetAuthor ?? sourceAuthor;
        return true;
    }
}
