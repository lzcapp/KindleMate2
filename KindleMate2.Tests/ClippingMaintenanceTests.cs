using System.Text;
using KindleMate2.Application.Services;
using Microsoft.Data.Sqlite;
using Xunit;
using KindleMate2.Application.Services.KM2DB;
using KindleMate2.Domain.Entities.KM2DB;
using KindleMate2.Domain.Interfaces.KM2DB;
using KindleMate2.Infrastructure.Helpers;
using KindleMate2.Infrastructure.Repositories.KM2DB;

namespace KindleMate2.Tests;

/// <summary>
/// 破坏性维护路径的用例：回收站(删除 → 可见 → 恢复 → 彻底清除)、书籍重命名、清空数据、清理。
/// 这些操作都直接删改用户数据，且此前完全没有测试覆盖 —— 出错的代价最高。
///
/// 两个夹具上的坑，是写这组用例时才显出来的（值得记住）：
/// <list type="number">
/// <item>回收站**不加 schema 字段**，判据是「<c>original_clipping_lines</c> 里有、<c>clippings</c>
/// 里没有」。而两边靠的是**同一个 key**（导入时同时写入，key = 标注日期 + 位置）。所以回收站
/// 相关的用例必须走**真实导入路径**造数据；手工分别往两张表塞数据几乎必然写出对不上的 key，
/// 于是条目"删了却永远清不出回收站"。</item>
/// <item>导出会**静默跳过** <c>ClippingTypeLocation</c> 或内容为空的条目。</item>
/// </list>
/// </summary>
public sealed class ClippingMaintenanceTests : IDisposable {
    private readonly string _dir;
    private readonly string _db;
    private readonly IClippingRepository _clippingRepo;
    private readonly ILookupRepository _lookupRepo;
    private readonly IOriginalClippingLineRepository _originalRepo;
    private readonly ISettingRepository _settingRepo;
    private readonly IVocabRepository _vocabRepo;
    private readonly ClippingService _clippingService;
    private readonly Km2DatabaseService _km2;

    public ClippingMaintenanceTests() {
        _dir = Path.Combine(Path.GetTempPath(), "km2-maintenance-tests-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_dir);
        _db = Path.Combine(_dir, "KM2.dat");
        Assert.True(DatabaseHelper.CreateDatabase(_db, out var ex), "CreateDatabase failed: " + ex.Message);

        // 手工组装一套指向同一个库的仓储 —— 与 Avalonia 壳的 DatabaseSession 同构，
        // 但按路径参数化，避免依赖进程工作目录。
        var cs = DatabaseHelper.GetConnectionString(_db);
        _clippingRepo = new ClippingRepository(cs);
        _lookupRepo = new LookupRepository(cs);
        _originalRepo = new OriginalClippingLineRepository(cs);
        _settingRepo = new SettingRepository(cs);
        _vocabRepo = new VocabRepository(cs);

        _clippingService = new ClippingService(_clippingRepo);
        _km2 = new Km2DatabaseService(_clippingRepo, _lookupRepo, _originalRepo, _settingRepo, _vocabRepo);
    }

    public void Dispose() {
        try {
            // 刻意**不**在这里清 SQLite 连接池:那是进程级 API,会和并行跑的其他测试类互撞
            // (实测 ~1/6 概率报 ObjectDisposedException)。残留目录由 TestTempCleanup 在
            // 进程退出时统一清扫 —— 那里已无测试在跑,清池不会伤到谁。
            Directory.Delete(_dir, true);
        } catch { /* best effort */ }
    }

    // ————————————————————————— 回收站 —————————————————————————

    [Fact]
    public void RecycleBin_ListsDeletedEntry_andItsOriginalLineSurvives() {
        var key = ImportOneClipping("内容一");

        Assert.True(_clippingService.DeleteClipping(key));

        Assert.Equal(key, Assert.Single(_km2.GetDeletedOriginalLines()).Key);
        Assert.DoesNotContain(_clippingRepo.GetAll(), c => c.Key == key);
    }

    [Fact]
    public void RecycleBin_DoesNotListLiveEntries() {
        ImportOneClipping("内容一");

        Assert.Empty(_km2.GetDeletedOriginalLines());
    }

    [Fact]
    public void RecycleBin_Restore_PutsTheClippingBack_andClearsItFromTheBin() {
        var key = ImportOneClipping("内容一");
        Assert.True(_clippingService.DeleteClipping(key));
        var deletedLine = Assert.Single(_km2.GetDeletedOriginalLines());

        Assert.True(_km2.RestoreFromOriginalLine(deletedLine));

        // 恢复走"重新解析原始行"的导入路径,而原始行与恢复出来的条目共用同一个 key,
        // 所以它应当**即时离开回收站**,而不是在回收站里再留一份。
        var restored = Assert.Single(_clippingRepo.GetAll());
        Assert.Equal("内容一", restored.Content);
        Assert.Empty(_km2.GetDeletedOriginalLines());
    }

    [Fact]
    public void RecycleBin_Purge_RemovesTheOriginalLineForGood() {
        var key = ImportOneClipping("内容一");
        Assert.True(_clippingService.DeleteClipping(key));

        Assert.Equal(1, _km2.PurgeDeletedOriginalLines([key]));

        Assert.Empty(_km2.GetDeletedOriginalLines());
        Assert.DoesNotContain(_originalRepo.GetAll(), l => l.Key == key);
    }

    [Fact]
    public void RecycleBin_SurvivesDeleteAndRestoreCycles() {
        ImportOneClipping("内容一");

        // 反复删了恢复 —— 原始行始终在,所以必须能一直恢复,而不是恢复一次就没了。
        for (var i = 0; i < 3; i++) {
            var current = Assert.Single(_clippingRepo.GetAll());
            Assert.True(_clippingService.DeleteClipping(current.Key), $"第 {i + 1} 次删除失败");
            var line = Assert.Single(_km2.GetDeletedOriginalLines());
            Assert.True(_km2.RestoreFromOriginalLine(line), $"第 {i + 1} 次恢复失败");
        }

        // 三轮后仍应恰好 1 条,而不是累积出重复
        Assert.Single(_clippingRepo.GetAll());
        Assert.Empty(_km2.GetDeletedOriginalLines());
    }

    // ————————————————————————— 重命名 —————————————————————————

    [Fact]
    public void RenameBook_UpdatesEveryClippingOfThatBook_andLeavesOthersAlone() {
        SeedClipping("k1", "内容一", book: "旧书名");
        SeedClipping("k2", "内容二", book: "旧书名");
        SeedClipping("k3", "内容三", book: "别的书");

        Assert.True(_clippingService.RenameBook("旧书名", "新书名", "新作者"));

        var renamed = _clippingRepo.GetAll().Where(c => c.BookName == "新书名").ToList();
        Assert.Equal(2, renamed.Count);
        Assert.All(renamed, c => Assert.Equal("新作者", c.AuthorName));
        Assert.Single(_clippingRepo.GetAll(), c => c.BookName == "别的书");
    }

    /// <summary>原版语义：作者传空时不覆盖既有作者。</summary>
    [Fact]
    public void RenameBook_KeepsExistingAuthor_WhenNewAuthorIsBlank() {
        SeedClipping("k1", "内容一", book: "旧书名", author: "原作者");

        Assert.True(_clippingService.RenameBook("旧书名", "新书名", ""));

        var renamed = Assert.Single(_clippingRepo.GetAll());
        Assert.Equal("新书名", renamed.BookName);
        Assert.Equal("原作者", renamed.AuthorName);
    }

    [Fact]
    public void RenameBook_KeepsKeyUnchanged() {
        SeedClipping("k1", "内容一", book: "旧书名");

        Assert.True(_clippingService.RenameBook("旧书名", "新书名", "新作者"));

        // 改名不动主键 —— 将来按 key 归并的同步方案依赖这一点。
        Assert.Contains(_clippingRepo.GetAll(), c => c.Key == "k1");
    }

    // ————————————————————————— 清空与清理 —————————————————————————

    [Fact]
    public void DeleteAllData_ClearsClippings() {
        SeedClipping("k1", "内容一");
        SeedClipping("k2", "内容二");

        Assert.True(_km2.DeleteAllData());

        Assert.Empty(_clippingRepo.GetAll());
    }

    /// <summary>
    /// 只有标注、其余表全空的库(从未导过生词的用户):空表 DELETE 影响 0 行**不是失败**。
    /// 此前仓库层 `ExecuteNonQuery() > 0` 让这种库清空成功却报 Clear_Failed。
    /// </summary>
    [Fact]
    public void DeleteAllData_OnSingleDomainLibrary_Succeeds() {
        SeedClipping("k1", "内容一");

        Assert.True(_km2.DeleteAllData());

        Assert.Empty(_clippingRepo.GetAll());
    }

    [Fact]
    public void CleanDatabase_RemovesRowsWithEmptyContent() {
        SeedClipping("k1", "有内容");
        SeedClipping("k2", "");

        _km2.CleanDatabase(_db, out _);

        var keys = _clippingRepo.GetAll().Select(c => c.Key).ToList();
        Assert.Contains("k1", keys);
        Assert.DoesNotContain("k2", keys);
    }

    [Fact]
    public void CleanDatabase_RemovesRowsWithEmptyBookName() {
        SeedClipping("k1", "有内容");
        SeedClipping("k2", "内容但无书名", book: "");

        _km2.CleanDatabase(_db, out _);

        var keys = _clippingRepo.GetAll().Select(c => c.Key).ToList();
        Assert.Contains("k1", keys);
        Assert.DoesNotContain("k2", keys);
    }

    [Fact]
    public void CleanDatabase_OnCleanData_KeepsEverything() {
        SeedClipping("k1", "内容一");
        SeedClipping("k2", "内容二");

        _km2.CleanDatabase(_db, out _);

        Assert.Equal(2, _clippingRepo.GetAll().Count);
    }

    /// <summary>
    /// 导入收尾的清理(crossBookDuplicates: false)只判**同书内**重复:跨书同文是两条独立
    /// 高亮,必须保留;同书同文照删。跨书一并删的原版语义由 DataLayerFixTests 的 legacy 用例钉住。
    /// </summary>
    [Fact]
    public void CleanDatabase_CrossBookDuplicates_KeepsRowsWhenScopedToBook() {
        SeedClipping("k1", "同一句话", book: "书一");
        SeedClipping("k2", "同一句话", book: "书二");
        SeedClipping("k3", "同书重复", book: "书三");
        SeedClipping("k4", "同书重复", book: "书三");

        _km2.CleanDatabase(_db, out _, crossBookDuplicates: false);

        var keys = _clippingRepo.GetAll().Select(c => c.Key).ToList();
        Assert.Contains("k1", keys);
        Assert.Contains("k2", keys);
        Assert.DoesNotContain("k3", keys);
        Assert.DoesNotContain("k4", keys);
    }

    // ————————————————————————— 重建 —————————————————————————

    /// <summary>
    /// 重建 = 从 <c>original_clipping_lines</c> 重新解析出 <c>clippings</c>。
    /// 它和回收站共用同一个前提(原始行一直在),所以被删掉的条目应当能被重建带回。
    /// </summary>
    [Fact]
    public void RebuildDatabase_RegeneratesClippingsFromOriginalLines() {
        var key = ImportOneClipping("内容一");
        Assert.True(_clippingService.DeleteClipping(key));
        Assert.Empty(_clippingRepo.GetAll());

        Assert.True(_km2.RebuildDatabase(out _));

        Assert.Contains(_clippingRepo.GetAll(), c => c.Content == "内容一");
    }

    [Fact]
    public void RebuildDatabase_OnEmptyDatabase_DoesNotThrow() {
        _km2.RebuildDatabase(out _);

        Assert.Empty(_clippingRepo.GetAll());
    }

    // ————————————————————————— 改名后再次导入 (#10) —————————————————————————

    [Theory]
    [InlineData("")]
    [InlineData("整理后的作者")]
    public void RenameThenImport_NewClippingsUseRenamedBook_AndOldClippingsStayDeduplicated(string author) {
        ImportBatch(("原书名", "原作者", "旧标注", 10));
        var oldKey = Assert.Single(_clippingRepo.GetAll()).Key;
        Assert.True(_clippingService.RenameBook("原书名", "短书名", author));

        // 重新组装服务模拟关闭再打开，确保映射不是仅存在内存中。
        var reopened = new Km2DatabaseService(new ClippingRepository(DatabaseHelper.GetConnectionString(_db)),
            _lookupRepo, _originalRepo, _settingRepo, _vocabRepo);
        var file = WriteBatch(("原书名", "原作者", "旧标注", 10), ("原书名", "原作者", "新增标注", 20));
        Assert.True(reopened.ImportKindleClippings(file, out var result));
        Assert.Equal("1", result[KindleMate2.Shared.Constants.AppConstants.InsertedCount]);

        var rows = _clippingRepo.GetAll();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, c => c.Key == oldKey && c.Content == "旧标注");
        Assert.Contains(rows, c => c.Content == "新增标注");
        Assert.All(rows, c => {
            Assert.Equal("短书名", c.BookName);
            Assert.Equal(author.Length == 0 ? "原作者" : author, c.AuthorName);
        });
    }

    [Fact]
    public void ConsecutiveRenames_ImportOriginalAndIntermediateNames_UsesFinalName() {
        ImportBatch(("A", "作者", "第一条", 10));
        Assert.True(_clippingService.RenameBook("A", "B", "新作者"));
        ImportBatch(("A", "作者", "第二条", 20));
        Assert.True(_clippingService.RenameBook("B", "C", ""));
        ImportBatch(("A", "作者", "第三条", 30), ("B", "新作者", "第四条", 40));

        Assert.Equal(4, _clippingRepo.GetAll().Count);
        Assert.All(_clippingRepo.GetAll(), c => {
            Assert.Equal("C", c.BookName);
            Assert.Equal("新作者", c.AuthorName);
        });
        Assert.All(_clippingRepo.GetBookNameMappings(), m => Assert.Equal("C", m.TargetTitle));
        Assert.True(_km2.RebuildDatabase(out _));
        Assert.Equal(4, _clippingRepo.GetAll().Count);
        Assert.All(_clippingRepo.GetAll(), c => Assert.Equal("C", c.BookName));
    }

    [Fact]
    public void RenameMapping_DoesNotMatchOtherAuthorsOrEditions() {
        ImportBatch(("原书名", "作者", "第一条", 10));
        Assert.True(_clippingService.RenameBook("原书名", "短书名", ""));
        ImportBatch(("原书名", "其他作者", "其他作者的标注", 20), ("原书名 第二版", "作者", "第二版标注", 30));

        Assert.Equal(3, _clippingRepo.GetAll().Count);
        Assert.Contains(_clippingRepo.GetAll(), c => c.BookName == "原书名" && c.AuthorName == "其他作者");
        Assert.Contains(_clippingRepo.GetAll(), c => c.BookName == "原书名 第二版");
    }

    [Fact]
    public void ExplicitlyRenameEditionToExistingBook_BothSourcesFollowLaterRename() {
        ImportBatch(("第一版", "作者", "第一版标注", 10), ("第二版", "作者", "第二版标注", 20));
        Assert.True(_clippingService.RenameBook("第二版", "第一版", ""));
        Assert.True(_clippingService.RenameBook("第一版", "整理后的书名", ""));
        ImportBatch(("第一版", "作者", "第一版新增", 30), ("第二版", "作者", "第二版新增", 40));
        Assert.Equal(4, _clippingRepo.GetAll().Count);
        Assert.All(_clippingRepo.GetAll(), c => Assert.Equal("整理后的书名", c.BookName));
    }

    [Fact]
    public void RenameBackToOriginalName_DoesNotCreateMappingCycle() {
        ImportBatch(("A", "作者", "标注", 10));
        Assert.True(_clippingService.RenameBook("A", "B", ""));
        Assert.True(_clippingService.RenameBook("B", "A", ""));
        ImportBatch(("A", "作者", "原名称新增", 20), ("B", "作者", "中间名称新增", 30));
        Assert.Equal(3, _clippingRepo.GetAll().Count);
        Assert.All(_clippingRepo.GetAll(), c => Assert.Equal("A", c.BookName));
    }

    [Fact]
    public void ClearAllData_RemovesMappingsBeforeFreshImport() {
        ImportBatch(("A", "作者", "标注", 10));
        Assert.True(_clippingService.RenameBook("A", "B", ""));
        Assert.NotEmpty(_clippingRepo.GetBookNameMappings());
        Assert.True(_km2.DeleteAllData());
        Assert.Empty(_clippingRepo.GetBookNameMappings());
        ImportBatch(("A", "作者", "标注", 10));
        Assert.Equal("A", Assert.Single(_clippingRepo.GetAll()).BookName);
    }

    [Fact]
    public void RenameFailure_RollsBackMappingsAndClippings() {
        ImportBatch(("A", "作者", "标注", 10));
        using var connection = new SqliteConnection(DatabaseHelper.GetConnectionString(_db));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER reject_rename BEFORE UPDATE ON clippings BEGIN SELECT RAISE(ABORT, 'test failure'); END;";
        command.ExecuteNonQuery();

        Assert.Throws<SqliteException>(() => _clippingService.RenameBook("A", "B", ""));
        Assert.Empty(_clippingRepo.GetBookNameMappings());
        Assert.Equal("A", Assert.Single(_clippingRepo.GetAll()).BookName);
    }

    [Fact]
    public void ExistingDatabase_MappingMigrationIsIdempotentAndPreservesData() {
        ImportBatch(("A", "作者", "标注", 10));
        using (var connection = new SqliteConnection(DatabaseHelper.GetConnectionString(_db))) {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE book_name_mappings";
            command.ExecuteNonQuery();
        }
        DatabaseHelper.EnsureBookNameMappingsSchemaIfNeeded(_db);
        Assert.True(_clippingService.RenameBook("A", "B", ""));
        DatabaseHelper.EnsureBookNameMappingsSchemaIfNeeded(_db);
        ImportBatch(("A", "作者", "新增", 20));
        Assert.Equal(2, _clippingRepo.GetAll().Count);
        Assert.All(_clippingRepo.GetAll(), c => Assert.Equal("B", c.BookName));
        Assert.Single(_clippingRepo.GetBookNameMappings());
    }

    // ————————————————————————— 跨库映射导入 (#10) —————————————————————————

    [Theory]
    [InlineData("")]
    [InlineData("整理后的作者")]
    public void ImportRenamedKm2Database_PreservesMappingThroughRebuildAndReimport(string author) {
        var source = CreateSourceDatabase();
        Assert.True(source.Service.ImportKindleClippings(WriteBatch(("原书名", "原作者", "源库标注", 10)), out _));
        Assert.True(source.Clippings.RenameBook("原书名", "新书名", author));
        var sourceBefore = ReadSourceBytes(source.Path);

        Assert.True(ImportSourceDatabase(source.Path));
        Assert.True(ImportSourceDatabase(source.Path)); // 重复导入不复制映射或标注。
        Assert.Single(_clippingRepo.GetBookNameMappings());
        Assert.Equal("新书名", Assert.Single(_clippingRepo.GetAll()).BookName);
        Assert.True(_km2.RebuildDatabase(out _));
        Assert.Equal("新书名", Assert.Single(_clippingRepo.GetAll()).BookName);

        ImportBatch(("原书名", "原作者", "源库标注", 10), ("原书名", "原作者", "设备新增", 20));
        Assert.Equal(2, _clippingRepo.GetAll().Count);
        Assert.All(_clippingRepo.GetAll(), c => {
            Assert.Equal("新书名", c.BookName);
            Assert.Equal(author.Length == 0 ? "原作者" : author, c.AuthorName);
        });
        Assert.Equal(sourceBefore, ReadSourceBytes(source.Path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("当前库作者")]
    public void ImportConflictingMappings_TargetWinsAndSourceClippingsUseOriginalIdentity(string targetAuthor) {
        ImportBatch(("原书名", "原作者", "当前库标注", 10));
        Assert.True(_clippingService.RenameBook("原书名", "当前库书名", targetAuthor));
        var source = CreateSourceDatabase();
        Assert.True(source.Service.ImportKindleClippings(WriteBatch(("原书名", "原作者", "源库新增", 20)), out _));
        Assert.True(source.Clippings.RenameBook("原书名", "源库书名", "源库作者"));

        Assert.True(ImportSourceDatabase(source.Path));
        Assert.Equal("当前库书名", Assert.Single(_clippingRepo.GetBookNameMappings()).TargetTitle);
        Assert.Equal(2, _clippingRepo.GetAll().Count);
        Assert.All(_clippingRepo.GetAll(), c => {
            Assert.Equal("当前库书名", c.BookName);
            Assert.Equal(targetAuthor.Length == 0 ? "原作者" : targetAuthor, c.AuthorName);
        });
        Assert.True(_km2.RebuildDatabase(out _));
        ImportBatch(("原书名", "原作者", "设备新增", 30));
        Assert.Equal(3, _clippingRepo.GetAll().Count);
        Assert.All(_clippingRepo.GetAll(), c => {
            Assert.Equal("当前库书名", c.BookName);
            Assert.Equal(targetAuthor.Length == 0 ? "原作者" : targetAuthor, c.AuthorName);
        });
    }

    [Fact]
    public void ImportLegacyDatabase_WithoutMappingTable_UsesTargetMappingWithoutChangingSource() {
        ImportBatch(("原书名", "原作者", "当前库标注", 10));
        Assert.True(_clippingService.RenameBook("原书名", "当前库书名", ""));
        var source = CreateSourceDatabase();
        Assert.True(source.Service.ImportKindleClippings(WriteBatch(("原书名", "原作者", "旧库标注", 20)), out _));
        ExecuteSourceSql(source.Path, "DROP TABLE book_name_mappings");
        var sourceBefore = ReadSourceBytes(source.Path);

        Assert.True(ImportSourceDatabase(source.Path));
        Assert.Equal(2, _clippingRepo.GetAll().Count);
        Assert.All(_clippingRepo.GetAll(), c => Assert.Equal("当前库书名", c.BookName));
        Assert.True(_km2.RebuildDatabase(out _));
        Assert.All(_clippingRepo.GetAll(), c => Assert.Equal("当前库书名", c.BookName));
        Assert.Equal(sourceBefore, ReadSourceBytes(source.Path));
        Assert.Throws<SqliteException>(() => source.Clippings.GetBookNameMappings());
    }

    [Fact]
    public void ImportSourceWithDamagedMappingTable_FailsBeforeImportingClippings() {
        var source = CreateSourceDatabase();
        Assert.True(source.Service.ImportKindleClippings(WriteBatch(("原书名", "原作者", "标注", 10)), out _));
        ExecuteSourceSql(source.Path, "DROP TABLE book_name_mappings; CREATE TABLE book_name_mappings (source_title TEXT)");

        Assert.False(ImportSourceDatabase(source.Path));
        Assert.Empty(_clippingRepo.GetAll());
        Assert.Empty(_originalRepo.GetAll());
        Assert.Empty(_clippingRepo.GetBookNameMappings());
    }

    [Fact]
    public void ImportDeletedSourceClipping_PreservesMappingForRecycleBinRestore() {
        var source = CreateSourceDatabase();
        Assert.True(source.Service.ImportKindleClippings(WriteBatch(("原书名", "原作者", "标注", 10)), out _));
        Assert.True(source.Clippings.RenameBook("原书名", "新书名", ""));
        Assert.True(source.Clippings.Delete(Assert.Single(source.Clippings.GetAll()).Key));

        Assert.True(ImportSourceDatabase(source.Path));
        Assert.Empty(_clippingRepo.GetAll());
        Assert.True(_km2.RestoreFromOriginalLine(Assert.Single(_km2.GetDeletedOriginalLines())));
        Assert.Equal("新书名", Assert.Single(_clippingRepo.GetAll()).BookName);
    }

    [Fact]
    public void ImportClippingWithoutOriginalLine_UsesExistingTargetMapping() {
        ImportBatch(("原书名", "原作者", "当前库标注", 10));
        Assert.True(_clippingService.RenameBook("原书名", "新书名", ""));
        var source = CreateSourceDatabase();
        source.Clippings.Add(new Clipping { Key = "source-only-key", BookName = "原书名", AuthorName = "原作者", Content = "无原始行标注" });

        Assert.True(ImportSourceDatabase(source.Path));
        Assert.Equal(2, _clippingRepo.GetAll().Count);
        Assert.All(_clippingRepo.GetAll(), c => Assert.Equal("新书名", c.BookName));
    }

    [Fact]
    public void ImportMappings_InvalidRowRollsBackTheWholeMappingBatch() {
        Assert.Throws<SqliteException>(() => _clippingRepo.ImportBookNameMappings([
            new BookNameMapping("有效来源", "作者", "新书名", null),
            new BookNameMapping("无效来源", "作者", null!, null)
        ]));
        Assert.Empty(_clippingRepo.GetBookNameMappings());
    }

    [Theory]
    [InlineData("")]
    [InlineData("源库作者")]
    public void ImportedMapping_ReconcilesExistingTargetBeforeRebuild(string author) {
        ImportBatch(("A", "原作者", "目标旧标注", 10));
        var existing = Assert.Single(_clippingRepo.GetAll());
        existing.Tag = "保留标签";
        existing.Read = 1;
        Assert.True(_clippingRepo.Update(existing));
        var source = CreateSourceDatabase();
        Assert.True(source.Service.ImportKindleClippings(WriteBatch(("A", "原作者", "源库新标注", 20)), out _));
        Assert.True(source.Clippings.RenameBook("A", "B", author));

        Assert.True(ImportSourceDatabase(source.Path));
        Assert.Equal(2, _clippingRepo.GetAll().Count);
        Assert.All(_clippingRepo.GetAll(), c => {
            Assert.Equal("B", c.BookName);
            Assert.Equal(author.Length == 0 ? "原作者" : author, c.AuthorName);
        });
        Assert.Equal("保留标签", _clippingRepo.GetByKey(existing.Key)!.Tag);
        Assert.Equal(1, _clippingRepo.GetByKey(existing.Key)!.Read);
        Assert.True(_km2.RebuildDatabase(out _));
        Assert.Equal(2, _clippingRepo.GetAll().Count);
        Assert.All(_clippingRepo.GetAll(), c => Assert.Equal("B", c.BookName));
    }

    [Theory]
    [InlineData("")]
    [InlineData("源库作者")]
    public void RenamedSourceWithoutOriginalLines_RecoversIdentityFromSourceMapping(string sourceAuthor) {
        ImportBatch(("A", "原作者", "目标标注", 10));
        Assert.True(_clippingService.RenameBook("A", "目标名", "目标作者"));
        var source = CreateSourceDatabase();
        Assert.True(source.Service.ImportKindleClippings(WriteBatch(("A", "原作者", "源库标注", 20)), out _));
        Assert.True(source.Clippings.RenameBook("A", "源库名", sourceAuthor));
        ExecuteSourceSql(source.Path, "DELETE FROM original_clipping_lines");

        Assert.True(ImportSourceDatabase(source.Path));
        Assert.True(ImportSourceDatabase(source.Path));
        ImportBatch(("A", "原作者", "再次导入", 30));
        Assert.Equal(3, _clippingRepo.GetAll().Count);
        Assert.All(_clippingRepo.GetAll(), c => {
            Assert.Equal("目标名", c.BookName);
            Assert.Equal("目标作者", c.AuthorName);
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("源库作者")]
    public void PartialAliasConflict_KeepsEntireSourceBookTogether(string sourceAuthor) {
        ImportBatch(("A", "原作者", "目标标注", 10));
        Assert.True(_clippingService.RenameBook("A", "目标名", "目标作者"));
        var source = CreateSourceDatabase();
        Assert.True(source.Service.ImportKindleClippings(WriteBatch(("A", "原作者", "原名标注", 20)), out _));
        Assert.True(source.Clippings.RenameBook("A", "B", ""));
        Assert.True(source.Service.ImportKindleClippings(WriteBatch(("B", "原作者", "别名标注", 30)), out _));
        Assert.True(source.Clippings.RenameBook("B", "C", sourceAuthor));

        Assert.True(ImportSourceDatabase(source.Path));
        Assert.Equal(3, _clippingRepo.GetAll().Count);
        Assert.All(_clippingRepo.GetAll(), c => Assert.Equal("目标名", c.BookName));
        Assert.True(_km2.RebuildDatabase(out _));
        ImportBatch(("A", "原作者", "原名新增", 40), ("B", "原作者", "别名新增", 50));
        Assert.Equal(5, _clippingRepo.GetAll().Count);
        Assert.All(_clippingRepo.GetAll(), c => {
            Assert.Equal("目标名", c.BookName);
            Assert.Equal("目标作者", c.AuthorName);
        });
        Assert.All(_clippingRepo.GetBookNameMappings(), m => Assert.Equal("目标名", m.TargetTitle));
    }

    [Fact]
    public void AmbiguousAliasConflict_RejectsImportWithoutChangingTarget() {
        ImportBatch(("A", "原作者", "第一本", 10), ("B", "原作者", "第二本", 11));
        Assert.True(_clippingService.RenameBook("A", "目标一", ""));
        Assert.True(_clippingService.RenameBook("B", "目标二", ""));
        var before = _clippingRepo.GetAll().Select(c => (c.Key, c.BookName, c.AuthorName)).ToArray();
        var beforeMappings = _clippingRepo.GetBookNameMappings().OrderBy(m => m.SourceTitle).ToArray();
        var source = CreateSourceDatabase();
        Assert.True(source.Service.ImportKindleClippings(WriteBatch(("A", "原作者", "源库标注", 20)), out _));
        Assert.True(source.Clippings.RenameBook("A", "B", ""));
        Assert.True(source.Clippings.RenameBook("B", "C", ""));

        Assert.False(ImportSourceDatabase(source.Path));
        Assert.Equal(before, _clippingRepo.GetAll().Select(c => (c.Key, c.BookName, c.AuthorName)).ToArray());
        Assert.Equal(beforeMappings, _clippingRepo.GetBookNameMappings().OrderBy(m => m.SourceTitle).ToArray());
        Assert.Equal(2, _originalRepo.GetAll().Count);
    }

    [Fact]
    public void SourceRenameOfTargetDisplayName_DoesNotCreateMappingChain() {
        ImportBatch(("A", "原作者", "目标标注", 10));
        Assert.True(_clippingService.RenameBook("A", "B", ""));
        var source = CreateSourceDatabase();
        Assert.True(source.Service.ImportKindleClippings(WriteBatch(("B", "原作者", "源库标注", 20)), out _));
        Assert.True(source.Clippings.RenameBook("B", "C", ""));

        Assert.True(ImportSourceDatabase(source.Path));
        Assert.All(_clippingRepo.GetAll(), c => Assert.Equal("B", c.BookName));
        Assert.True(_km2.RebuildDatabase(out _));
        ImportBatch(("A", "原作者", "原名新增", 30), ("B", "原作者", "显示名新增", 40));
        Assert.Equal(4, _clippingRepo.GetAll().Count);
        Assert.All(_clippingRepo.GetAll(), c => Assert.Equal("B", c.BookName));
    }

    [Fact]
    public void ReconcileFailure_RollsBackImportedMappingsAndTargetNames() {
        ImportBatch(("A", "原作者", "目标标注", 10));
        var source = CreateSourceDatabase();
        Assert.True(source.Service.ImportKindleClippings(WriteBatch(("A", "原作者", "源库标注", 20)), out _));
        Assert.True(source.Clippings.RenameBook("A", "B", ""));
        ExecuteSourceSql(_db, "CREATE TRIGGER reject_reconcile BEFORE UPDATE ON clippings BEGIN SELECT RAISE(ABORT, 'test failure'); END");

        Assert.False(ImportSourceDatabase(source.Path));
        Assert.Empty(_clippingRepo.GetBookNameMappings());
        Assert.Equal("A", Assert.Single(_clippingRepo.GetAll()).BookName);
        Assert.Single(_originalRepo.GetAll());
    }

    [Fact]
    public void ImportedLookup_UsesSameResolvedSourceBookAsClippings() {
        ImportBatch(("A", "原作者", "目标标注", 10));
        Assert.True(_clippingService.RenameBook("A", "目标名", "目标作者"));
        var source = CreateSourceDatabase();
        Assert.True(source.Service.ImportKindleClippings(WriteBatch(("A", "原作者", "源库标注", 20)), out _));
        Assert.True(source.Clippings.RenameBook("A", "源库名", "源库作者"));
        var lookups = new LookupRepository(DatabaseHelper.GetConnectionString(source.Path));
        Assert.True(lookups.Add(new Lookup { WordKey = "en:synthetic", Timestamp = "2020-01-01 10:00:00", Title = "源库名", Authors = "源库作者" }));

        Assert.True(ImportSourceDatabase(source.Path));
        var lookup = Assert.Single(_lookupRepo.GetAll());
        Assert.Equal("目标名", lookup.Title);
        Assert.Equal("目标作者", lookup.Authors);
    }

    // ————————————————————————— helpers —————————————————————————

    private (string Path, ClippingRepository Clippings, Km2DatabaseService Service) CreateSourceDatabase() {
        var path = Path.Combine(_dir, "source.dat");
        Assert.True(DatabaseHelper.CreateDatabase(path, out var ex), ex.Message);
        var cs = DatabaseHelper.GetConnectionString(path);
        var clippings = new ClippingRepository(cs);
        return (path, clippings, new Km2DatabaseService(clippings, new LookupRepository(cs),
            new OriginalClippingLineRepository(cs), new SettingRepository(cs), new VocabRepository(cs)));
    }

    private bool ImportSourceDatabase(string sourcePath) => new KmDatabaseServiceFactory(
        _clippingRepo, _lookupRepo, _originalRepo, _settingRepo, _vocabRepo)
        .Create(sourcePath).ImportFromKmDatabase();

    private static void ExecuteSourceSql(string path, string sql) {
        using var connection = new SqliteConnection(DatabaseHelper.GetConnectionString(path));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static byte[] ReadSourceBytes(string path) {
        // SQLite 连接池可能仍持有可写句柄；共享读取不需要清空全进程连接池。
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var bytes = new MemoryStream();
        file.CopyTo(bytes);
        return bytes.ToArray();
    }

    private void ImportBatch(params (string Book, string Author, string Content, int Location)[] entries) {
        Assert.True(_km2.ImportKindleClippings(WriteBatch(entries), out var result), string.Join("; ", result.Values));
    }

    private string WriteBatch(params (string Book, string Author, string Content, int Location)[] entries) {
        var file = Path.Combine(_dir, "My Clippings.txt");
        var text = new StringBuilder();
        foreach (var (book, author, content, location) in entries) {
            text.AppendLine($"{book} ({author})")
                .AppendLine($"- 您在第 1 页（位置 #{location}-{location}）的标注 | 添加于 2020年1月1日星期三 上午 10:00:00")
                .AppendLine().AppendLine(content).AppendLine("==========");
        }
        File.WriteAllText(file, text.ToString(), new UTF8Encoding(false));
        return file;
    }

    /// <summary>
    /// 走**真实导入路径**造一条标注并返回它的 key。回收站相关的用例必须用这个 ——
    /// 见类注释里的说明（两张表靠同一个 key 关联）。
    /// </summary>
    private string ImportOneClipping(string content, string book = "Book", string author = "Author") {
        var file = Path.Combine(_dir, $"My Clippings {Guid.NewGuid().ToString("N")[..6]}.txt");
        var text = new StringBuilder()
            .AppendLine($"{book} ({author})")
            .AppendLine($"- 您在第 1 页（位置 #1-1）的标注 | 添加于 2020年1月1日星期三 上午 10:00:00")
            .AppendLine()
            .AppendLine(content)
            .AppendLine("==========")
            .ToString();
        File.WriteAllText(file, text, new UTF8Encoding(false));
        Assert.True(_km2.ImportKindleClippings(file, out _), "导入夹具失败");
        return Assert.Single(_clippingRepo.GetAll()).Key;
    }

    /// <summary>
    /// 直接往 clippings 写一条(不涉及回收站判据的用例用它更省事)。
    /// 注意 <c>ClippingTypeLocation</c> 不能省 —— 导出会静默跳过它。
    /// </summary>
    private void SeedClipping(string key, string content, string book = "Book", string author = "Author") {
        _clippingRepo.Add(new Clipping {
            Key = key,
            Content = content,
            BookName = book,
            AuthorName = author,
            ClippingTypeLocation = "标注 位置 #1-1",
        });
    }
}
