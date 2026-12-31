using KindleMate2.Domain.Entities.KM2DB;

namespace KindleMate2.Application.Services.KM2DB;

/// <summary>先按源库的最终名称识别别名组，再统一应用目标库的整理选择。</summary>
internal sealed class BookNameMappingMerge {
    public List<BookNameMapping> NewMappings { get; } = [];
    public BookNameMappingResolver Resolver { get; }

    public BookNameMappingMerge(IEnumerable<BookNameMapping> targetMappings, IEnumerable<BookNameMapping> sourceMappings) {
        var local = targetMappings.ToDictionary(m => (m.SourceTitle, m.SourceAuthor));
        var merged = new Dictionary<(string, string), BookNameMapping>(local);
        var localDestinations = local.Values.Select(Destination).ToHashSet();
        var source = sourceMappings.ToDictionary(m => (m.SourceTitle, m.SourceAuthor));
        var displayMappings = new List<BookNameMapping>();
        foreach (var group in source.Values.GroupBy(Destination)) {
            var choices = new HashSet<(string Title, string Author)>();
            foreach (var mapping in group) {
                if (local.TryGetValue((mapping.SourceTitle, mapping.SourceAuthor), out var existing)) {
                    choices.Add(Destination(existing));
                }
                // 已整理后的显示名也是目标库选择，不能被源库当成新来源再次改走。
                if (localDestinations.Contains((mapping.SourceTitle, mapping.SourceAuthor))) {
                    choices.Add((mapping.SourceTitle, mapping.SourceAuthor));
                }
            }
            // 目标库也可能已将源库当前显示名再次改名。
            if (local.TryGetValue(group.Key, out var displayChoice)) choices.Add(Destination(displayChoice));
            if (localDestinations.Contains(group.Key)) choices.Add(group.Key);
            if (choices.Count > 1) {
                throw new InvalidOperationException($"Cannot import book aliases for '{group.Key.Title}': conflicting names already exist in the target database.");
            }
            var destination = choices.Count == 1 ? choices.Single() : group.Key;
            foreach (var mapping in group) {
                var resolved = choices.Count == 0 ? mapping : mapping with {
                    TargetTitle = destination.Title, TargetAuthor = destination.Author
                };
                if (merged.TryAdd((mapping.SourceTitle, mapping.SourceAuthor), resolved)) NewMappings.Add(resolved);
            }
            // 即使源标注没有原始行，也可用源库最终显示名找回该别名组的目标。
            displayMappings.Add(new BookNameMapping(group.Key.Title, group.Key.Author, destination.Title, destination.Author));
        }
        Resolver = new BookNameMappingResolver(merged.Values, displayMappings);
    }

    public List<Clipping> ReconcileExisting(IEnumerable<Clipping> clippings) {
        var changed = new List<Clipping>();
        foreach (var clipping in clippings) {
            var before = (clipping.BookName, clipping.AuthorName);
            // 只处理当前名称精确命中的记录，不猜测修复前任意改名的数据。
            Resolver.Apply(clipping, clipping.BookName, clipping.AuthorName);
            if (before != (clipping.BookName, clipping.AuthorName)) changed.Add(clipping);
        }
        return changed;
    }

    private static (string Title, string Author) Destination(BookNameMapping mapping) =>
        (mapping.TargetTitle, mapping.TargetAuthor ?? mapping.SourceAuthor);
}
