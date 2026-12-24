using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using KindleMate2.Avalonia.Services;
using KindleMate2.Avalonia.ViewModels;

namespace KindleMate2.Avalonia.Views;

/// <summary>
/// 「从 KMate 迁移」图文指南。用户确认后由调用方打开文件选择器并执行已有的 km3.dat 导入；
/// 本窗口自身不读写数据库。
/// </summary>
public partial class KmateMigrationWindow : Window {
    public KmateMigrationWindow() {
        InitializeComponent();
        DataContext = new KmateMigrationViewModel();
        WindowSizing.ClampToWorkingArea(this);
    }

    /// <summary>打开指南，返回 true 表示用户选择继续（应弹出文件选择器）。</summary>
    public static async Task<bool> ShowAsync(Window owner) {
        var window = new KmateMigrationWindow();
        return await window.ShowDialog<bool>(owner);
    }

    private void OnConfirm(object? sender, RoutedEventArgs e) => Close(true);

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    protected override void OnKeyDown(KeyEventArgs e) {
        if (e.Key == Key.Escape) {
            Close(false);
            return;
        }
        if (e.Key == Key.Enter) {
            Close(true);
            return;
        }
        base.OnKeyDown(e);
    }
}
