using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using KindleMate2.Avalonia.Services;
using KindleMate2.Domain.Entities.KM2DB;
using KindleMate2.Shared;
using KindleMate2.Shared.Constants;
using KindleMate2.Shared.Diagnostics;

namespace KindleMate2.Avalonia.ViewModels;

/// <summary>
/// 「数据安全与导入记录」窗口的数据。
///
/// 回收站、防已删内容复活、导入批次溯源、退出自动备份这些能力此前都已存在，但散落在
/// 不同位置（回收站只在左栏、防复活与批次记录只在库里）。这里把它们汇总到一个可读的
/// 面板里，并显示**当前库的真实计数**，让"长期保存阅读数据"不是一句空话。
///
/// 所有读取都各自兜底：任何一段读失败只显示 0 / 空列表，不能让整个窗口打不开。
/// </summary>
public sealed class DataSafetyViewModel {
    public string Title => Strings.Ui_DataSafety_Title;
    public string Intro => Strings.Ui_DataSafety_Intro;
    public string NoSessionHint => Strings.Ui_DataSafety_NoSession;

    /// <summary>是否打开了数据库（决定统计区是否显示）。</summary>
    public bool HasSession { get; private init; }

    public int RecycleBinCount { get; private init; }
    public int DeletedVocabCount { get; private init; }
    public int DeletedLookupCount { get; private init; }
    public int ExitBackupCount { get; private init; }
    public int ImportBatchCount => ImportBatches.Count;

    public string RecycleBinTitle => Strings.Ui_DataSafety_RecycleBin_Title;
    public string RecycleBinBody => Strings.Ui_DataSafety_RecycleBin_Body;
    public string RecycleBinCountText { get; private init; } = string.Empty;

    public string AntiResurrectionTitle => Strings.Ui_DataSafety_AntiResurrect_Title;
    public string AntiResurrectionBody => Strings.Ui_DataSafety_AntiResurrect_Body;
    public string AntiResurrectionCountText { get; private init; } = string.Empty;

    public string AutoBackupTitle => Strings.Ui_DataSafety_AutoBackup_Title;
    public string AutoBackupBody { get; private init; } = string.Empty;
    public string AutoBackupCountText { get; private init; } = string.Empty;
    public string BackupPath { get; private init; } = string.Empty;
    public string BackupPathText { get; private init; } = string.Empty;
    public string OpenBackupsLabel => Strings.Ui_DataSafety_OpenBackups;

    public string ImportHistoryTitle => Strings.Ui_DataSafety_ImportBatches_Title;
    public string ImportHistoryBody => Strings.Ui_DataSafety_ImportBatches_Body;
    public string ImportHistoryEmptyText => Strings.Ui_DataSafety_ImportBatches_Empty;
    public bool HasImportHistory { get; private init; }
    public IReadOnlyList<ImportBatchRow> ImportBatches { get; private init; } = Array.Empty<ImportBatchRow>();

    public string CloseLabel => Strings.Ui_DataSafety_Close;

    public static DataSafetyViewModel Load(DatabaseSession? session) {
        var recycleBinCount = 0;
        var deletedVocabCount = 0;
        var deletedLookupCount = 0;
        var exitBackupCount = 0;
        var batches = new List<ImportBatchRow>();

        var backupRoot = session?.BackupDirectory
                         ?? Path.Combine(AppPaths.DataDirectory, AppConstants.BackupsPathName);

        if (session != null) {
            recycleBinCount = TryCount("回收站", () =>
                session.Km2DatabaseService.GetDeletedOriginalLines()
                    .DistinctBy(line => line.Key, StringComparer.Ordinal).Count());

            deletedVocabCount = TryCount("生词墓碑", () =>
                session.VocabRepository.GetAllIncludingDeleted().Count(v => !string.IsNullOrEmpty(v.DeletedAt)));
            deletedLookupCount = TryCount("查询墓碑", () =>
                session.LookupRepository.GetAllIncludingDeleted().Count(l => !string.IsNullOrEmpty(l.DeletedAt)));

            var exitBackupDirectory = Path.Combine(backupRoot, AppConstants.ExitBackupsPathName);
            var databaseFileName = Path.GetFileName(session.DatabasePath);
            var exitBackupPattern = Path.GetFileNameWithoutExtension(databaseFileName)
                                    + "_backup_*" + Path.GetExtension(databaseFileName);
            exitBackupCount = TryCount("退出备份", () =>
                Directory.Exists(exitBackupDirectory)
                    ? Directory.GetFiles(exitBackupDirectory, exitBackupPattern).Length
                    : 0);

            batches = TryLoadBatches(session);
        }

        return new DataSafetyViewModel {
            HasSession = session != null,
            RecycleBinCount = recycleBinCount,
            DeletedVocabCount = deletedVocabCount,
            DeletedLookupCount = deletedLookupCount,
            ExitBackupCount = exitBackupCount,
            RecycleBinCountText = string.Format(CultureInfo.CurrentCulture,
                Strings.Ui_DataSafety_RecycleBin_Count, recycleBinCount),
            AntiResurrectionCountText = string.Format(CultureInfo.CurrentCulture,
                Strings.Ui_DataSafety_AntiResurrect_Count, deletedVocabCount, deletedLookupCount),
            AutoBackupBody = string.Format(CultureInfo.CurrentCulture,
                Strings.Ui_DataSafety_AutoBackup_Body, AppConstants.ExitBackupKeepCount),
            AutoBackupCountText = string.Format(CultureInfo.CurrentCulture,
                Strings.Ui_DataSafety_AutoBackup_Count, exitBackupCount),
            BackupPath = backupRoot,
            BackupPathText = string.Format(CultureInfo.CurrentCulture,
                Strings.Ui_DataSafety_BackupPath, backupRoot),
            ImportBatches = batches,
            HasImportHistory = batches.Count > 0
        };
    }

    private static int TryCount(string label, Func<int> read) {
        try {
            return Math.Max(0, read());
        } catch (Exception ex) {
            AppLog.Write($"[DataSafety] 读取{label}计数失败:{ex}");
            return 0;
        }
    }

    private static List<ImportBatchRow> TryLoadBatches(DatabaseSession session) {
        try {
            return session.ImportBatchRepository.GetAll()
                // 新导入排在最上面；id 相同（理论不会）时保持仓储返回顺序。
                .OrderByDescending(batch => batch.Id ?? 0)
                .Select(ToRow)
                .ToList();
        } catch (Exception ex) {
            AppLog.Write($"[DataSafety] 读取导入批次失败:{ex}");
            return new List<ImportBatchRow>();
        }
    }

    private static ImportBatchRow ToRow(ImportBatch batch) {
        var sourcePath = string.IsNullOrWhiteSpace(batch.SourcePath)
            ? Strings.Ui_DataSafety_BatchNoPath
            : batch.SourcePath!;
        return new ImportBatchRow {
            SourceLabel = FormatSourceType(batch.SourceType),
            SourcePath = sourcePath,
            ImportedAt = FormatImportedAt(batch.ImportedAt),
            Summary = string.Format(CultureInfo.CurrentCulture, Strings.Ui_DataSafety_BatchSummary,
                batch.ParsedCount, batch.InsertedCount)
        };
    }

    private static string FormatSourceType(string? sourceType) => sourceType switch {
        ImportBatch.SourceKindleClippings => Strings.Ui_ImportSource_KindleClippings,
        ImportBatch.SourceKindleVocab => Strings.Ui_ImportSource_KindleVocab,
        ImportBatch.SourceKm => Strings.Ui_ImportSource_Km,
        ImportBatch.SourceKm2 => Strings.Ui_ImportSource_Km2,
        ImportBatch.SourceKmate => Strings.Ui_ImportSource_Kmate,
        _ => Strings.Ui_ImportSource_Other
    };

    private static string FormatImportedAt(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) {
            return string.Empty;
        }
        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSeconds)) {
            try {
                return DateTimeOffset.FromUnixTimeSeconds(unixSeconds)
                    .ToLocalTime()
                    .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture);
            } catch {
                // 越界时间戳照原样显示，不因为格式化失败藏掉整条记录。
            }
        }
        return raw;
    }
}

/// <summary>导入记录列表的一行。</summary>
public sealed class ImportBatchRow {
    public string SourceLabel { get; init; } = string.Empty;
    public string SourcePath { get; init; } = string.Empty;
    public string ImportedAt { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
}
