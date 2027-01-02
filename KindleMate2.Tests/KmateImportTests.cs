using Microsoft.Data.Sqlite;
using Xunit;
using KindleMate2.Application.Models;
using KindleMate2.Application.Services.KM2DB;
using KindleMate2.Domain.Entities.KM2DB;
using KindleMate2.Infrastructure.Helpers;
using KindleMate2.Infrastructure.Repositories.KM2DB;

namespace KindleMate2.Tests;

/// <summary>
/// Tests for importing a KMate (kmate.io) km3.dat database into the current KM2 database
/// via <see cref="KmateDatabaseService"/> / <see cref="KmateSourceReader"/>.
/// The km3 source database is synthesized with its real-world schema shape
/// (extra columns, INTEGER vocab.id, TEXT colorRGB, no settings table).
/// </summary>
public sealed class KmateImportTests : IDisposable {
    private readonly string _dir;

    public KmateImportTests() {
        _dir = Path.Combine(Path.GetTempPath(), "kmate-import-tests-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose() {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private string NewDb(string name) {
        var path = Path.Combine(_dir, name);
        Assert.True(DatabaseHelper.CreateDatabase(path, out var ex), "CreateDatabase failed: " + ex.Message);
        return path;
    }

    /// <summary>Creates an empty KMate-shaped km3 database and returns its path.</summary>
    private string NewKmateDb(string name) {
        var path = Path.Combine(_dir, name);
        using (var conn = new SqliteConnection($"Data Source={path};Mode=ReadWriteCreate;")) {
            conn.Open();
            foreach (var ddl in KmateSampleDdl) {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = ddl;
                cmd.ExecuteNonQuery();
            }
        }
        return path;
    }

    private static readonly string[] KmateSampleDdl = [
        """
        CREATE TABLE clippings (
            key TEXT PRIMARY KEY, content TEXT, bookname TEXT, authorname TEXT,
            brieftype INTEGER, clippingdate TEXT, read INT DEFAULT 0, tag TEXT,
            sync INT DEFAULT 0, newbookname TEXT, colorRGB TEXT DEFAULT '',
            pagenumber INT DEFAULT 0, source TEXT DEFAULT 'Kindle',
            note_parent_key TEXT, ck_synced INT DEFAULT 0, created_at TEXT, updated_at TEXT)
        """,
        """
        CREATE TABLE original_clipping_lines (
            key TEXT PRIMARY KEY, line1 TEXT, line2 TEXT, line3 TEXT, line4 TEXT, line5 TEXT,
            created_at TEXT, updated_at TEXT)
        """,
        """
        CREATE TABLE lookups (
            id INTEGER PRIMARY KEY AUTOINCREMENT, word_key TEXT, usage TEXT, title TEXT,
            authors TEXT, timestamp TEXT, ck_synced INT DEFAULT 0)
        """,
        """
        CREATE TABLE vocab (
            id INTEGER PRIMARY KEY AUTOINCREMENT, word_key TEXT, word TEXT, stem TEXT,
            category INTEGER DEFAULT 0, translation TEXT, translation_plain TEXT,
            dict_source TEXT, timestamp TEXT, frequency INT DEFAULT 0, sync INT DEFAULT 0,
            ck_synced INT DEFAULT 0, colorRGB TEXT DEFAULT '', last_reviewed TEXT,
            review_count INT DEFAULT 0, word_level INT DEFAULT 0, created_at TEXT, updated_at TEXT)
        """,
        "CREATE TABLE books (id INTEGER PRIMARY KEY, title TEXT, author TEXT)",
        "CREATE TABLE tags_clippings (id INTEGER PRIMARY KEY, name TEXT)",
        "CREATE TABLE pending_deletions (record_name TEXT PRIMARY KEY, record_type TEXT)"
    ];

    private static void Execute(SqliteConnection conn, string sql) {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void ImportKmateDatabase_MapsClippingsLinesLookupsVocab_AndSkipsOrphansAndEmptyContent() {
        var targetDb = NewDb("kt-target.db");
        var kmateDb = NewKmateDb("kt-kmate.db");

        using (var conn = new SqliteConnection($"Data Source={kmateDb};Mode=ReadWrite;")) {
            conn.Open();
            // Two valid clippings (highlight + note) with matching raw lines…
            Execute(conn, "INSERT INTO clippings (key, content, bookname, authorname, brieftype, clippingdate, colorRGB, pagenumber, source) VALUES ('a1b2c3d4e5f60718293a4b5c6d7e8f90', 'first highlight', 'Book A', 'Author A', 0, '2026-08-20 10:00:00', '', 12, 'Kindle')");
            Execute(conn, "INSERT INTO clippings (key, content, bookname, authorname, brieftype, clippingdate, colorRGB, pagenumber, source) VALUES ('b2c3d4e5f60718293a4b5c6d7e8f90a1', 'a note text', 'Book A', 'Author A', 1, '2026-08-20 10:05:00', '', 12, 'Kindle')");
            // …an empty-content row (skipped by the service)…
            Execute(conn, "INSERT INTO clippings (key, content, bookname, brieftype, clippingdate, source) VALUES ('c3d4e5f60718293a4b5c6d7e8f90a1b2', '', 'Book A', 0, '2026-08-20 10:10:00', 'Kindle')");
            // …one orphan line whose key no longer exists in clippings (KMate cleanup residue)…
            Execute(conn, "INSERT INTO original_clipping_lines (key, line1) VALUES ('ffffffffffffffffffffffffffffffff', 'orphan line')");
            Execute(conn, "INSERT INTO original_clipping_lines (key, line1, line2, line3) VALUES ('a1b2c3d4e5f60718293a4b5c6d7e8f90', 'Book A (Author A)', '', 'first highlight')");
            Execute(conn, "INSERT INTO original_clipping_lines (key, line1) VALUES ('b2c3d4e5f60718293a4b5c6d7e8f90a1', 'Book A (Author A)')");
            // lookups (zh: prefix on word_key) and vocab (INTEGER id identity)
            Execute(conn, "INSERT INTO lookups (word_key, usage, title, authors, timestamp) VALUES ('zh:测试', 'usage one', 'Book A', 'Author A', '2026-08-20 10:00:00')");
            Execute(conn, "INSERT INTO lookups (word_key, usage, title, authors, timestamp) VALUES ('en:apple', 'usage two', 'Book A', 'Author A', '2026-08-20 10:01:00')");
            Execute(conn, "INSERT INTO vocab (word_key, word, stem, category, translation, timestamp, frequency, colorRGB) VALUES ('zh:测试', '测试', '测', 0, 'test', '2026-08-20 10:00:00', 1, '-1')");
            Execute(conn, "INSERT INTO vocab (word_key, word, stem, category, translation, timestamp, frequency, colorRGB) VALUES ('en:apple', 'apple', 'appl', 0, '', '2026-08-20 10:01:00', 2, '')");
        }

        var targetClipRepo = new ClippingRepository(DatabaseHelper.GetConnectionString(targetDb));
        var targetLineRepo = new OriginalClippingLineRepository(DatabaseHelper.GetConnectionString(targetDb));
        var targetLookupRepo = new LookupRepository(DatabaseHelper.GetConnectionString(targetDb));
        var targetVocabRepo = new VocabRepository(DatabaseHelper.GetConnectionString(targetDb));
        var svc = new KmateDatabaseService(targetClipRepo, targetLookupRepo, targetLineRepo, targetVocabRepo, kmateDb, DatabaseHelper.GetConnectionString(targetDb));

        Assert.True(svc.ImportFromKmateDatabase(), "import should succeed");

        Assert.Equal(2, targetClipRepo.GetAll().Count); // empty-content row skipped
        Assert.Equal(2, targetLineRepo.GetAllKeys().Count); // orphan line filtered
        Assert.Equal(2, targetLookupRepo.GetAll().Count);
        Assert.Equal(2, targetVocabRepo.GetAll().Count);

        // vocab id must be the word_key-derived TEXT id, not the source INTEGER id
        Assert.NotNull(targetVocabRepo.GetAll().SingleOrDefault(v => v.Id == "zh:测试"));
        Assert.NotNull(targetVocabRepo.GetAll().SingleOrDefault(v => v.Id == "en:apple"));
        // colorRGB/category normalization applied
        var apple = targetVocabRepo.GetAll().Single(v => v.Id == "en:apple");
        Assert.Equal(-1L, apple.ColorRgb);
    }

    [Fact]
    public void ImportKmateDatabase_CrossBookSameContent_KeepsBothRows() {
        var targetDb = NewDb("kt-crossbook.db");
        var kmateDb = NewKmateDb("kt-crossbook-kmate.db");

        using (var conn = new SqliteConnection($"Data Source={kmateDb};Mode=ReadWrite;")) {
            conn.Open();
            // Identical sentence highlighted in TWO different books: both are distinct highlights
            // and must be kept (dedup scope is per book+author+content, not global content).
            Execute(conn, "INSERT INTO clippings (key, content, bookname, authorname, brieftype, clippingdate, source) VALUES ('aaaa1111222233334444555566667777', 'a shared quote', 'Book A', 'Author A', 0, '2026-08-21 09:00:00', 'Kindle')");
            Execute(conn, "INSERT INTO clippings (key, content, bookname, authorname, brieftype, clippingdate, source) VALUES ('bbbb1111222233334444555566667777', 'a shared quote', 'Book B', 'Author B', 0, '2026-08-21 09:00:05', 'Kindle')");
            // …and a genuine duplicate within the SAME book (same key, same content) stays skipped.
            Execute(conn, "INSERT INTO clippings (key, content, bookname, authorname, brieftype, clippingdate, source) VALUES ('cccc1111222233334444555566667777', 'unique line', 'Book A', 'Author A', 0, '2026-08-21 09:00:10', 'Kindle')");
            Execute(conn, "INSERT INTO original_clipping_lines (key, line1) VALUES ('aaaa1111222233334444555566667777', 'Book A (Author A)')");
            Execute(conn, "INSERT INTO original_clipping_lines (key, line1) VALUES ('bbbb1111222233334444555566667777', 'Book B (Author B)')");
            Execute(conn, "INSERT INTO original_clipping_lines (key, line1) VALUES ('cccc1111222233334444555566667777', 'Book A (Author A)')");
        }

        var clipRepo = new ClippingRepository(DatabaseHelper.GetConnectionString(targetDb));
        var lineRepo = new OriginalClippingLineRepository(DatabaseHelper.GetConnectionString(targetDb));
        var svc = new KmateDatabaseService(clipRepo,
            new LookupRepository(DatabaseHelper.GetConnectionString(targetDb)),
            lineRepo,
            new VocabRepository(DatabaseHelper.GetConnectionString(targetDb)),
            kmateDb,
            DatabaseHelper.GetConnectionString(targetDb));

        Assert.True(svc.ImportFromKmateDatabase());
        Assert.Equal(3, clipRepo.GetAll().Count); // cross-book same content kept (2) + unique (1)
        Assert.Equal(3, lineRepo.GetAllKeys().Count);

        Assert.True(svc.ImportFromKmateDatabase()); // idempotent
        Assert.Equal(3, clipRepo.GetAll().Count);
    }

    [Fact]
    public void ImportKmateDatabase_SecondRun_IsIdempotent() {
        var targetDb = NewDb("kt-target2.db");
        var kmateDb = NewKmateDb("kt-kmate2.db");

        using (var conn = new SqliteConnection($"Data Source={kmateDb};Mode=ReadWrite;")) {
            conn.Open();
            Execute(conn, "INSERT INTO clippings (key, content, bookname, authorname, brieftype, clippingdate, source) VALUES ('11112222333344445555666677778888', 'same highlight', 'Book X', 'Author X', 0, '2026-08-21 09:00:00', 'Kindle')");
            Execute(conn, "INSERT INTO original_clipping_lines (key, line1) VALUES ('11112222333344445555666677778888', 'Book X (Author X)')");
            Execute(conn, "INSERT INTO lookups (word_key, usage, title, timestamp) VALUES ('en:word', 'usage', 'Book X', '2026-08-21 09:00:00')");
            Execute(conn, "INSERT INTO vocab (word_key, word, translation, timestamp, frequency) VALUES ('en:word', 'word', '', '2026-08-21 09:00:00', 1)");
        }

        var clipRepo = new ClippingRepository(DatabaseHelper.GetConnectionString(targetDb));
        var lineRepo = new OriginalClippingLineRepository(DatabaseHelper.GetConnectionString(targetDb));
        var lookupRepo = new LookupRepository(DatabaseHelper.GetConnectionString(targetDb));
        var vocabRepo = new VocabRepository(DatabaseHelper.GetConnectionString(targetDb));
        var svc = new KmateDatabaseService(clipRepo, lookupRepo, lineRepo, vocabRepo, kmateDb, DatabaseHelper.GetConnectionString(targetDb));

        Assert.True(svc.ImportFromKmateDatabase());
        Assert.Single(clipRepo.GetAll());
        Assert.Single(vocabRepo.GetAll());

        Assert.True(svc.ImportFromKmateDatabase());
        Assert.Single(clipRepo.GetAll());
        Assert.Single(lineRepo.GetAllKeys());
        Assert.Single(lookupRepo.GetAll());
        Assert.Single(vocabRepo.GetAll());
    }

    /// <summary>
    /// 判重下沉到唯一约束之后(2026-10-11):与目标库已有行(含 tombstone)撞主键的 vocab
    /// 候选**静默跳过**,其余候选照常写入 —— 不再让一条冲突毁掉整批导入。
    /// </summary>
    [Fact]
    public void KmateAtomicWriter_VocabConflict_SkippedWithoutRollingBackOthers() {
        var targetDb = NewDb("kt-atomic.db");
        var targetConn = DatabaseHelper.GetConnectionString(targetDb);
        var clipRepo = new ClippingRepository(targetConn);
        var vocabRepo = new VocabRepository(targetConn);

        // Pre-existing row whose key collides with one of the incoming candidates.
        var existing = new Vocab { Id = "en:dup", Word = "dup", WordKey = "en:dup" };
        Assert.True(vocabRepo.Add(existing));

        var conflictVocab = new Vocab { Id = "en:dup", Word = "dup-2", WordKey = "en:dup" };
        var goodClipping = new Clipping {
            Key = "dddd1111222233334444555566667777",
            Content = "a highlight",
            BookName = "Atomic Book",
            AuthorName = "Author"
        };

        KmateAtomicWriter.WriteAll(
            targetConn,
            new[] { goodClipping },
            Array.Empty<OriginalClippingLine>(),
            Array.Empty<Lookup>(),
            new[] { conflictVocab });

        Assert.Single(clipRepo.GetAll()); // 好行照常写入(不再被冲突连坐)
        var remaining = Assert.Single(vocabRepo.GetAll()); // 冲突候选被跳过,库里只有原有行
        Assert.Equal("dup", remaining.Word); // 原有行未被 dup-2 覆盖
    }

    /// <summary>
    /// 非判重类的失败必须整批回滚:导入绝不允许留下半迁移的库。
    /// 冲突放在**第二步**(original_clipping_lines 主键冲突,它仍是普通 INSERT),
    /// 这样第一步写入的 clippings 是"已写但必须撤销"的,回滚断言才有意义。
    /// </summary>
    [Fact]
    public void KmateAtomicWriter_LineConflict_RollsBackEarlierTables() {
        var targetDb = NewDb("kt-atomic2.db");
        var targetConn = DatabaseHelper.GetConnectionString(targetDb);
        var clipRepo = new ClippingRepository(targetConn);
        var lineRepo = new OriginalClippingLineRepository(targetConn);
        var vocabRepo = new VocabRepository(targetConn);

        var existingLine = new OriginalClippingLine { Key = "cccc1111222233334444555566667777", Line1 = "pre-existing" };
        Assert.True(lineRepo.Add(existingLine));

        var goodClipping = new Clipping {
            Key = "dddd1111222233334444555566667777",
            Content = "a highlight",
            BookName = "Atomic Book",
            AuthorName = "Author"
        };
        var conflictLine = new OriginalClippingLine {
            Key = "cccc1111222233334444555566667777", // same primary key as the pre-existing row
            Line1 = "incoming duplicate"
        };
        var vocabCandidate = new Vocab { Id = "en:roll", Word = "roll", WordKey = "en:roll" };

        // Step 1 (clippings) succeeds, step 2 (lines) conflicts -> everything rolls back.
        Assert.ThrowsAny<Exception>(() => KmateAtomicWriter.WriteAll(
            targetConn,
            new[] { goodClipping },
            new[] { conflictLine },
            Array.Empty<Lookup>(),
            new[] { vocabCandidate }));

        Assert.Empty(clipRepo.GetAll()); // 冲突发生前已写入的 clippings 一并撤销
        Assert.Equal("cccc1111222233334444555566667777", Assert.Single(lineRepo.GetAllKeys())); // 原有行原样
        Assert.Empty(vocabRepo.GetAll()); // vocab candidate rolled back with the batch
    }

    /// <summary>
    /// 进度上报回归:导入 km3.dat 必须走出「读取 → 比对 → 写入」三个阶段,
    /// 判重进度单调不减、写入收尾饱和 —— 否则界面在整段导入期间只剩一个不定态跑马灯。
    /// </summary>
    [Fact]
    public void ImportFromKmateDatabase_ReportsStagedProgress() {
        var targetDb = NewDb("kt-progress.db");
        var kmateDb = NewKmateDb("kt-progress-kmate.db");

        using (var conn = new SqliteConnection($"Data Source={kmateDb};Mode=ReadWrite;")) {
            conn.Open();
            Execute(conn, "INSERT INTO clippings (key, content, bookname, authorname, brieftype, clippingdate, source) VALUES ('eeee1111222233334444555566667777', 'a progress quote', 'Book P', 'Author P', 0, '2026-08-21 10:00:00', 'Kindle')");
            Execute(conn, "INSERT INTO original_clipping_lines (key, line1) VALUES ('eeee1111222233334444555566667777', 'Book P (Author P)')");
        }

        var svc = new KmateDatabaseService(
            new ClippingRepository(DatabaseHelper.GetConnectionString(targetDb)),
            new LookupRepository(DatabaseHelper.GetConnectionString(targetDb)),
            new OriginalClippingLineRepository(DatabaseHelper.GetConnectionString(targetDb)),
            new VocabRepository(DatabaseHelper.GetConnectionString(targetDb)),
            kmateDb,
            DatabaseHelper.GetConnectionString(targetDb));

        var reports = new List<OperationProgress>();
        Assert.True(svc.ImportFromKmateDatabase(new TestProgress(reports.Add)));

        Assert.Equal(OperationStage.ReadingFile, reports[0].Stage);
        Assert.Contains(reports, r => r.Stage == OperationStage.Preparing);
        Assert.Contains(reports, r => r.Stage == OperationStage.Writing);

        // 判重进度单调不减(源库 2 行 → 0/2 → 2/2)
        var prepareCurrent = reports.Where(r => r.Stage == OperationStage.Preparing).Select(r => r.Current).ToList();
        for (var i = 1; i < prepareCurrent.Count; i++) {
            Assert.True(prepareCurrent[i] >= prepareCurrent[i - 1], "判重进度必须单调不减");
        }

        // 写入走单事务无法细分,但收尾必须饱和(0/2 → 2/2),否则进度条会停在半路
        var lastWrite = reports.Last(r => r.Stage == OperationStage.Writing);
        Assert.True(lastWrite.Total > 0);
        Assert.Equal(lastWrite.Total, lastWrite.Current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImportKmate_UsesMappingForClippingsAndLookups_WithOrWithoutOriginalLines(bool hasOriginal) {
        var target = NewMappedTarget("mapped-target.db");
        var source = NewKmateDb("mapped-source.dat");
        using (var connection = new SqliteConnection(DatabaseHelper.GetConnectionString(source))) {
            connection.Open();
            var title = hasOriginal ? "Source Display" : "Book A";
            var author = hasOriginal ? "Source Author" : "Author A";
            Execute(connection, $"INSERT INTO clippings (key, content, bookname, authorname, brieftype) VALUES ('kmate-source', 'KMate new highlight', '{title}', '{author}', 0)");
            Execute(connection, $"INSERT INTO lookups (word_key, usage, title, authors, timestamp) VALUES ('en:synthetic', 'usage', '{title}', '{author}', '2020-01-01 10:00:00')");
            if (hasOriginal) Execute(connection, "INSERT INTO original_clipping_lines (key, line1, line2, line3, line4, line5) VALUES ('kmate-source', 'Book A (Author A)', '- 您在第 1 页（位置 #20-20）的标注 | 添加于 2020年1月1日星期三 上午 10:00:00', '', 'KMate new highlight', '==========')");
        }
        var service = MappedKmateService(target.Path, source);
        Assert.True(service.ImportFromKmateDatabase());
        Assert.True(service.ImportFromKmateDatabase());
        Assert.Equal(2, target.Clippings.GetAll().Count);
        Assert.All(target.Clippings.GetAll(), c => {
            Assert.Equal("Target Book", c.BookName);
            Assert.Equal("Target Author", c.AuthorName);
        });
        var lookup = Assert.Single(target.Lookups.GetAll());
        Assert.Equal("Target Book", lookup.Title);
        Assert.Equal("Target Author", lookup.Authors);
        if (hasOriginal) {
            Assert.True(target.Service.RebuildDatabase(out _));
            Assert.Equal(2, target.Clippings.GetAll().Count);
            Assert.All(target.Clippings.GetAll(), c => Assert.Equal("Target Book", c.BookName));
        }
    }

    [Fact]
    public void ImportKmate_AppliesMappingBeforeBookContentDedup_AndKeepsOtherBooks() {
        var target = NewMappedTarget("mapped-dedup-target.db");
        var source = NewKmateDb("mapped-dedup-source.dat");
        using (var connection = new SqliteConnection(DatabaseHelper.GetConnectionString(source))) {
            connection.Open();
            Execute(connection, "INSERT INTO clippings (key, content, bookname, authorname) VALUES ('same-book-duplicate', 'Target existing highlight', 'Book A', 'Author A')");
            Execute(connection, "INSERT INTO clippings (key, content, bookname, authorname) VALUES ('other-book', 'Target existing highlight', 'Other Book', 'Author A')");
        }
        Assert.True(MappedKmateService(target.Path, source).ImportFromKmateDatabase());
        Assert.Equal(2, target.Clippings.GetAll().Count);
        Assert.Single(target.Clippings.GetAll(), c => c.BookName == "Target Book");
        Assert.Single(target.Clippings.GetAll(), c => c.BookName == "Other Book");
        Assert.DoesNotContain(target.Clippings.GetAll(), c => c.Key == "same-book-duplicate");
    }

    [Fact]
    public void ImportKmate_FailureStillRollsBackNormalizedCandidates() {
        var target = NewMappedTarget("mapped-atomic-target.db");
        var beforeMappings = target.Clippings.GetBookNameMappings();
        var source = NewKmateDb("mapped-atomic-source.dat");
        using (var connection = new SqliteConnection(DatabaseHelper.GetConnectionString(source))) {
            connection.Open();
            Execute(connection, "INSERT INTO clippings (key, content, bookname, authorname) VALUES ('new-before-error', 'new content', 'Book A', 'Author A')");
            Execute(connection, "INSERT INTO lookups (word_key, usage, title, authors, timestamp) VALUES ('en:error', 'usage', 'Book A', 'Author A', '2020-01-01 10:00:00')");
        }
        using (var connection = new SqliteConnection(DatabaseHelper.GetConnectionString(target.Path))) {
            connection.Open();
            Execute(connection, "CREATE TRIGGER reject_lookup BEFORE INSERT ON lookups BEGIN SELECT RAISE(ABORT, 'test failure'); END");
        }
        Assert.False(MappedKmateService(target.Path, source).ImportFromKmateDatabase());
        Assert.Equal("Target Book", Assert.Single(target.Clippings.GetAll()).BookName);
        Assert.Empty(target.Lookups.GetAll());
        Assert.Equal(beforeMappings, target.Clippings.GetBookNameMappings());
    }

    [Fact]
    public void ImportKmate_KnownOriginalLinksDisplayNameForRowsWithoutOriginalLines() {
        var target = NewMappedTarget("mapped-partial-target.db");
        var source = NewKmateDb("mapped-partial-source.dat");
        using (var connection = new SqliteConnection(DatabaseHelper.GetConnectionString(source))) {
            connection.Open();
            Execute(connection, "INSERT INTO clippings (key, content, bookname, authorname) VALUES ('with-line', 'first content', 'Source Display', 'Source Author'), ('without-line', 'second content', 'Source Display', 'Source Author')");
            Execute(connection, "INSERT INTO original_clipping_lines (key, line1) VALUES ('with-line', 'Book A (Author A)')");
            Execute(connection, "INSERT INTO lookups (word_key, title, authors, timestamp) VALUES ('en:synthetic', 'Source Display', 'Source Author', '2020-01-01 10:00:00')");
        }
        Assert.True(MappedKmateService(target.Path, source).ImportFromKmateDatabase());
        Assert.Equal(3, target.Clippings.GetAll().Count);
        Assert.All(target.Clippings.GetAll(), c => Assert.Equal("Target Book", c.BookName));
        Assert.Equal("Target Book", Assert.Single(target.Lookups.GetAll()).Title);
    }

    [Fact]
    public void ImportKmate_ConflictingOriginalIdentitiesRejectBeforeWriting() {
        var target = NewMappedTarget("mapped-conflict-target.db");
        target.Clippings.ImportBookNameMappings([new BookNameMapping("Book B", "Author B", "Other Target", null)]);
        var source = NewKmateDb("mapped-conflict-source.dat");
        using (var connection = new SqliteConnection(DatabaseHelper.GetConnectionString(source))) {
            connection.Open();
            Execute(connection, "INSERT INTO clippings (key, content, bookname, authorname) VALUES ('first', 'first content', 'Source Display', 'Source Author'), ('second', 'second content', 'Source Display', 'Source Author')");
            Execute(connection, "INSERT INTO original_clipping_lines (key, line1) VALUES ('first', 'Book A (Author A)'), ('second', 'Book B (Author B)')");
        }
        Assert.False(MappedKmateService(target.Path, source).ImportFromKmateDatabase());
        Assert.Equal("Target Book", Assert.Single(target.Clippings.GetAll()).BookName);
        Assert.Empty(target.Lookups.GetAll());
        Assert.Equal(2, target.Clippings.GetBookNameMappings().Count);
    }

    private (string Path, ClippingRepository Clippings, LookupRepository Lookups, Km2DatabaseService Service) NewMappedTarget(string name) {
        var path = NewDb(name);
        var cs = DatabaseHelper.GetConnectionString(path);
        var clips = new ClippingRepository(cs);
        var lookups = new LookupRepository(cs);
        var service = new Km2DatabaseService(clips, lookups, new OriginalClippingLineRepository(cs), new SettingRepository(cs), new VocabRepository(cs));
        var file = Path.Combine(_dir, "target-clippings.txt");
        File.WriteAllText(file, "Book A (Author A)\n- 您在第 1 页（位置 #10-10）的标注 | 添加于 2020年1月1日星期三 上午 10:00:00\n\nTarget existing highlight\n==========\n");
        Assert.True(service.ImportKindleClippings(file, out _));
        Assert.True(clips.RenameBook("Book A", "Target Book", "Target Author"));
        return (path, clips, lookups, service);
    }

    private static KmateDatabaseService MappedKmateService(string target, string source) {
        var cs = DatabaseHelper.GetConnectionString(target);
        return new KmateDatabaseService(new ClippingRepository(cs), new LookupRepository(cs),
            new OriginalClippingLineRepository(cs), new VocabRepository(cs), source, cs);
    }
}
