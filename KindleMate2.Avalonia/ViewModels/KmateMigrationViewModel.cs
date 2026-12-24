using System.Collections.Generic;
using System.Linq;
using KindleMate2.Shared;

namespace KindleMate2.Avalonia.ViewModels;

/// <summary>
/// 「从 KMate 迁移」图文指南的数据。
///
/// 迁移入口从「管理 → 导入 KMate 数据库」提到主界面顶栏后，第一次使用的用户需要知道
/// km3.dat 在哪、迁移会不会覆盖现有数据、原文件会不会被改动。这些都放在本 VM 里，
/// 视图只负责排版；--smoke 可直接核对步骤与文案是否齐全（Avalonia 的视图层单测够不着）。
/// </summary>
public sealed class KmateMigrationViewModel {
    public string Title => Strings.Ui_Migrate_Title;
    public string Intro => Strings.Ui_Migrate_Intro;
    public string StepsTitle => Strings.Ui_Migrate_StepsTitle;
    public string Hint => Strings.Ui_Migrate_Hint;
    public string PrimaryActionLabel => Strings.Ui_Migrate_SelectFile;
    public string LaterLabel => Strings.Ui_Migrate_Later;

    /// <summary>四步图文指南：找文件 → 选文件 → 自动合并 → 核对结果。</summary>
    public IReadOnlyList<KmateMigrationStep> Steps { get; } = new[] {
        new KmateMigrationStep(1, Strings.Ui_Migrate_Step1_Title, Strings.Ui_Migrate_Step1_Body),
        new KmateMigrationStep(2, Strings.Ui_Migrate_Step2_Title, Strings.Ui_Migrate_Step2_Body),
        new KmateMigrationStep(3, Strings.Ui_Migrate_Step3_Title, Strings.Ui_Migrate_Step3_Body),
        new KmateMigrationStep(4, Strings.Ui_Migrate_Step4_Title, Strings.Ui_Migrate_Step4_Body)
    };

    /// <summary>是否具备展示与执行迁移的基本数据（探针与视图共用）。</summary>
    public bool IsReady => Steps.Count == 4
                           && Steps.All(step => step.Number > 0
                                                && step.Title.Length > 0
                                                && step.Body.Length > 0)
                           && PrimaryActionLabel.Length > 0;
}

/// <summary>指南中的一步。</summary>
public sealed record KmateMigrationStep(int Number, string Title, string Body);
