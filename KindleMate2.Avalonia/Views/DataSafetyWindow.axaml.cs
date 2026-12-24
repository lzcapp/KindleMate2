using System;
using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using KindleMate2.Avalonia.Services;
using KindleMate2.Avalonia.ViewModels;
using KindleMate2.Infrastructure.Helpers;
using KindleMate2.Shared.Diagnostics;

namespace KindleMate2.Avalonia.Views;

/// <summary>
/// 「数据安全与导入记录」窗口：把回收站、防复活墓碑、退出自动备份和导入批次放在一处展示。
/// 只读展示，不修改任何数据；「打开备份目录」仅调用系统文件管理器。
/// </summary>
public partial class DataSafetyWindow : Window {
    public DataSafetyWindow() {
        InitializeComponent();
    }

    public DataSafetyWindow(DataSafetyViewModel vm) : this() {
        DataContext = vm;
        WindowSizing.ClampToWorkingArea(this);
    }

    private void OnOpenBackups(object? sender, RoutedEventArgs e) {
        if (DataContext is not DataSafetyViewModel vm || string.IsNullOrWhiteSpace(vm.BackupPath)) {
            return;
        }
        try {
            Directory.CreateDirectory(vm.BackupPath);
            ShellHelper.OpenDirectory(vm.BackupPath);
        } catch (Exception ex) {
            AppLog.Write(ex);
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    protected override void OnKeyDown(KeyEventArgs e) {
        if (e.Key == Key.Escape) {
            Close();
            return;
        }
        base.OnKeyDown(e);
    }
}
