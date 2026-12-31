using KindleMate2.Domain.Entities.KM2DB;
using KindleMate2.Domain.Entities.MyClippings;
using KindleMate2.Infrastructure.Helpers;

namespace KindleMate2.Application.Services.KM2DB;

/// <summary>剪藏解析与跨库导入共用的精确来源匹配；未命中时保留现有显示信息。</summary>
internal sealed class BookNameMappingResolver(IEnumerable<BookNameMapping> mappings,
    IEnumerable<BookNameMapping>? displayMappings = null) {
    private readonly Dictionary<(string, string), BookNameMapping> _mappings = mappings
        .ToDictionary(m => (m.SourceTitle, m.SourceAuthor));
    private readonly Dictionary<(string, string), BookNameMapping> _displayMappings = (displayMappings ?? [])
        .ToDictionary(m => (m.SourceTitle, m.SourceAuthor));

    public bool Apply(Clipping clipping, string? sourceTitle, string? sourceAuthor) {
        if (!_mappings.TryGetValue((sourceTitle ?? string.Empty, sourceAuthor ?? string.Empty), out var mapping)) return false;
        clipping.BookName = mapping.TargetTitle;
        clipping.AuthorName = mapping.TargetAuthor ?? sourceAuthor;
        return true;
    }

    public void ApplyImported(Clipping clipping, IReadOnlyDictionary<string, Header> headers) {
        if (headers.TryGetValue(clipping.Key, out var header) && Apply(clipping, header.Title, header.Author)) return;
        if (_displayMappings.TryGetValue((clipping.BookName ?? string.Empty, clipping.AuthorName ?? string.Empty), out var display)) {
            clipping.BookName = display.TargetTitle;
            clipping.AuthorName = display.TargetAuthor ?? clipping.AuthorName;
            return;
        }
        Apply(clipping, clipping.BookName, clipping.AuthorName);
    }

    public void ApplyImported(Lookup lookup) {
        var identity = (lookup.Title ?? string.Empty, lookup.Authors ?? string.Empty);
        if (_displayMappings.TryGetValue(identity, out var mapping) || _mappings.TryGetValue(identity, out mapping)) {
            lookup.Title = mapping.TargetTitle;
            lookup.Authors = mapping.TargetAuthor ?? lookup.Authors;
        }
    }

    public static Dictionary<string, Header> ReadHeaders(IEnumerable<OriginalClippingLine> lines) => lines
        .Where(line => !string.IsNullOrWhiteSpace(line.Line1))
        .GroupBy(line => line.Key)
        .ToDictionary(group => group.Key, group => MyClippingsHelper.ParseTitleAndAuthor(group.First().Line1!));

    /// <summary>KMate 没有来源映射表；仅从同 key 原始行中已命中的目标规则恢复显示名关联。</summary>
    public static BookNameMappingResolver ForImportedClippings(IReadOnlyList<BookNameMapping> mappings,
        IEnumerable<Clipping> clippings, IReadOnlyDictionary<string, Header> headers) {
        var known = mappings.ToDictionary(m => (m.SourceTitle, m.SourceAuthor));
        var choices = new Dictionary<(string Title, string Author), HashSet<(string Title, string Author)>>();
        foreach (var clipping in clippings) {
            if (string.IsNullOrWhiteSpace(clipping.BookName)) continue;
            var display = (clipping.BookName ?? string.Empty, clipping.AuthorName ?? string.Empty);
            if (!choices.TryGetValue(display, out var destinations)) choices[display] = destinations = [];
            if (known.TryGetValue(display, out var current)) {
                destinations.Add((current.TargetTitle, current.TargetAuthor ?? current.SourceAuthor));
            }
            if (headers.TryGetValue(clipping.Key, out var header) && known.TryGetValue((header.Title, header.Author), out var original)) {
                destinations.Add((original.TargetTitle, original.TargetAuthor ?? original.SourceAuthor));
            }
        }
        var displays = new List<BookNameMapping>();
        foreach (var (display, destinations) in choices) {
            if (destinations.Count > 1) throw new InvalidOperationException($"Cannot import KMate book '{display.Title}': conflicting target book names.");
            if (destinations.Count == 0) continue;
            var destination = destinations.Single();
            displays.Add(new BookNameMapping(display.Title, display.Author, destination.Title, destination.Author));
        }
        return new BookNameMappingResolver(mappings, displays);
    }
}
