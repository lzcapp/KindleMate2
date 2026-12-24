using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using KindleMate2.Avalonia.Services;
using KindleMate2.Avalonia.ViewModels;
using KindleMate2.Infrastructure.Helpers;
using KindleMate2.Shared;
using KindleMate2.Shared.Books;
using KindleMate2.Shared.Constants;
using KindleMate2.Shared.Vocabs;

namespace KindleMate2.Avalonia.Views;

public partial class MainWindow : Window {
    private DispatcherTimer? _deviceTimer;

    /// <summary>
    /// 设备状态探测是否有一轮仍在跑。8 秒 <see cref="DispatcherTimer"/> 的每一跳、启动首刷、
    /// 以及可能的并发调用都是 fire-and-forget,此前**无互斥** —— 上一轮的 MTP 探测(可秒级)
    /// 还没结束就又起一轮,会并发开 MTP 会话。用 <see cref="Interlocked"/> 标志让"上一轮未结束
    /// 就跳过本轮",不排队、不阻塞 UI 线程。
    /// </summary>
    private int _deviceProbeInFlight;

    /// <summary>
    /// 「检查更新」弹窗是否已在处理中 —— 启动自动检查与「帮助 → 检查更新」可能并发,
    /// 用一个标志避免叠出两个模态。只在 UI 线程读写。
    /// </summary>
    private bool _updatePromptBusy;

    /// <summary>
    /// 本**进程**(会话)内更新弹窗是否已经展示过 —— **静态**:语言切换会重建主窗口、
    /// <c>OnOpened</c> 整段重跑,实例字段活不过重建,没有这道闸同一个版本会在一次
    /// 会话里弹两次(2026-09-28 review 备注 2)。只**闸启动路径**;菜单「检查更新」
    /// 是用户的明确动作,不看它。徽标不受影响 —— 每次重建仍会重查点亮。
    /// </summary>
    private static bool _updatePromptShownThisSession;

    public MainWindow() {
        InitializeComponent();
        // 尽早夹取,避免窗口先按 XAML 的 1200x780 显示再跳变;Opened 里再兜底一次(幂等)。
        ClampToWorkingArea();
        // 表格列的显隐要跟着 VM 走,而列拿不到 DataContext(见 SyncTableColumns),
        // 只能由视图订阅。DataContext 是外部(App / 语言切换重建)赋的,所以挂在这个事件上。
        DataContextChanged += (_, _) => SyncTableColumns();

        // 详情里的正文是 SelectableTextBlock —— 它自己会在双击时选词,手势事件是否还会冒泡到父级
        // 并不确定(而且这属于"跑起来才知道"的接线)。所以用 handledEventsToo 显式挂上,
        // 免得出现"双击没反应"这种既不报错、也看不出原因的静默失效。
        DetailContentScroll.AddHandler(InputElement.DoubleTappedEvent, OnDetailContentDoubleTapped,
            RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    /// <summary>当前已订阅属性变更的 VM —— 换 DataContext(切语言会重建窗口/VM)时要退订,免得越挂越多。</summary>
    private MainWindowViewModel? _columnSource;

    /// <summary>
    /// 同步表格列的显隐(「书籍 / 作者」/「生词」在整列同值时收起)。
    ///
    /// 为什么不用 Binding:<c>DataGridColumn</c> 只是 <c>AvaloniaObject</c>,不是控件、不在可视树上,
    /// 因此**没有 DataContext** —— 写在列上的 <c>{Binding …}</c> 不会生效(而且是静默失效);
    /// 它也不能用 <c>x:Name</c>(生成不出字段)。所以只能由视图按 <c>Tag</c> 找到列再显式同步。
    /// </summary>
    private void SyncTableColumns() {
        if (!ReferenceEquals(_columnSource, Vm)) {
            if (_columnSource != null) _columnSource.PropertyChanged -= OnViewModelPropertyChanged;
            _columnSource = Vm;
            if (_columnSource != null) _columnSource.PropertyChanged += OnViewModelPropertyChanged;
        }
        ApplyTableColumnVisibility();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) {
        if (e.PropertyName is nameof(MainWindowViewModel.ShowClipBookColumns)
            or nameof(MainWindowViewModel.ShowWordColumn)
            or nameof(MainWindowViewModel.ShowStemColumn)) {
            ApplyTableColumnVisibility();
        }
    }

    private void ApplyTableColumnVisibility() {
        // 还没拿到 VM 时按"显示"处理:宁可多一列,也不要开窗瞬间整列闪一下。
        var showBookColumns = Vm?.ShowClipBookColumns ?? true;
        SetColumnVisible(ClipTableGrid, "book", showBookColumns);
        SetColumnVisible(ClipTableGrid, "author", showBookColumns);
        SetColumnVisible(WordTableGrid, "word", Vm?.ShowWordColumn ?? true);
        SetColumnVisible(WordTableGrid, "stem", Vm?.ShowStemColumn ?? true);
    }

    /// <summary>按 <c>Tag</c> 定位列 —— 比按下标稳(列顺序调整不会悄悄改错对象)。</summary>
    private static void SetColumnVisible(DataGrid grid, string tag, bool visible) {
        foreach (var column in grid.Columns) {
            if (string.Equals(column.Tag as string, tag, StringComparison.Ordinal)) {
                column.IsVisible = visible;
            }
        }
    }

    /// <summary>
    /// 把窗口尺寸夹进当前屏幕的可用区域内。
    /// </summary>
    /// <remarks>
    /// XAML 里写死了 <c>Width="1200" Height="780"</c>,而 <c>WindowStartupLocation=CenterScreen</c>
    /// 在窗口超出屏幕时会把余量**均分到上下两端** —— 于是在可用高度不足 780 的机器上
    /// (1366x768 去掉任务栏后约 728;1080p 开 150% 缩放时逻辑可用高度只有约 720),
    /// 标题栏与底部状态栏会**同时**溢出屏幕。宽度同理。
    /// 这里按 <c>WorkingArea</c>(已扣除任务栏)夹取;MinWidth/MinHeight 也必须一起夹,
    /// 否则可用区域比最小值还小时,最小值自身就会顶穿屏幕。
    /// 可用区域足够大时本方法不改变任何取值 —— 大屏行为与之前完全一致。
    ///
    /// 实现已抽到 <see cref="WindowSizing.ClampToWorkingArea"/> 供其他窗口复用。
    /// </remarks>
    private void ClampToWorkingArea() => WindowSizing.ClampToWorkingArea(this);

    private async void OnOpened(object? sender, EventArgs e) {
        // 构造期若还拿不到屏幕信息,这里兜底;夹取是取小值,重复调用无副作用。
        ClampToWorkingArea();
        SyncThemeFromApplication();
        if (Vm is { } vm) {
            // 对齐原版 FrmMain 构造函数:固定 KM2.dat → 不存在则建库 → 一次性 lookups 迁移
            var (fatal, ok, error) = await vm.PrepareDatabaseAsync();
            if (fatal) {
                // 标题优先用 VM 给的(FatalTitle 非空时);为空则完全保持原行为 ——
                // 既有的「建库失败」路径弹框内容一个字符都不变,只有"库版本过新"才换标题。
                var title = vm.FatalTitle.Length > 0 ? vm.FatalTitle : Strings.Create_Database_Failed;
                await AppDialog.AlertAsync(this, Strings.Error,
                    MessageHelper.BuildMessage(title, error));
                Close();   // 原版此处 Environment.Exit(0)
                return;
            }
            if (vm.MigrationWarning.Length > 0) {
                // 原版:迁移失败只警告,不阻断启动
                await AppDialog.AlertAsync(this, Strings.Error, vm.MigrationWarning);
            }
            if (!ok) {
                // 原版 RefreshData 的 catch:正文 = BuildMessage(Failed, ex),标题 = Error
                await AppDialog.AlertAsync(this, Strings.Error,
                    MessageHelper.BuildMessage(Strings.Failed, error));
            }
        }
        // 对齐原版 FrmMain_Load:备份恢复 / 删除备份的两个连续确认。
        // 注意原版的既定行为:第二个确认与第一个的回答**无关** —— 即使用户拒绝恢复,
        // 仍会追问是否删除备份。不要"顺手修正"成互斥。
        if (Vm is { } mainVm) {
            var (askBackup, backupFile) = mainVm.CheckStartupBackup();
            if (askBackup) {
                var restore = await AppDialog.ConfirmAsync(this, Strings.Confirm, Strings.Confirm_Restore_Database, Strings.Ui_Action_Ok);
                if (restore) {
                    try { mainVm.RestoreFromBackup(backupFile); }
                    catch (Exception ex) { await AppDialog.AlertAsync(this, Strings.Error,
                        MessageHelper.ToUserMessage(ex, Strings.Ui_Error_Unexpected)); }
                }
                var deleteBackup = await AppDialog.ConfirmAsync(this, Strings.Confirm, Strings.Confirm_Delete_Backup, Strings.Ui_Action_Ok);
                if (deleteBackup) {
                    try { mainVm.DeleteBackup(backupFile); }
                    catch (Exception ex) { await AppDialog.AlertAsync(this, Strings.Error,
                        MessageHelper.ToUserMessage(ex, Strings.Ui_Error_Unexpected)); }
                }
            }
        }

        StartDevicePolling();
        _ = RefreshDeviceStatusAsync();

        // 启动时自动查一次更新(2026-09-28 用户改档:**查到本平台可安装的更新就直接弹
        // 「取消 / 更新」**,不再只是点亮徽标;无更新 / 检查失败 / 本平台没发资产仍静默)。
        // 放在启动流程的末尾:不与建库 / 备份确认抢 IO;它不阻塞界面 —— 弹窗要等检查
        // 完成(通常不到 1 秒)才可能出现;失败静默(UpdateChecker 自己只写日志)。
        _ = CheckUpdatesOnStartupAsync();
    }

    /// <summary>
    /// 启动时的自动检查:只查一次,查到**本平台可安装**的更新就交给
    /// <see cref="PromptUpdateAsync"/> 弹「取消 / 更新」;其余情形(无更新 / 检查失败 /
    /// 本平台没发资产)一律**静默**,徽标照旧由 <c>CheckForUpdatesAsync</c> 点亮。
    ///
    /// 不在 <c>OnOpened</c> 里直接 await:检查是网络请求(超时上限 20 秒),
    /// await 会把窗口收尾拖住 —— 这里不等待地发起,弹窗在检查完成后自己出现。
    /// </summary>
    private async Task CheckUpdatesOnStartupAsync() {
        if (Vm is not { } vm) return;
        try {
            await vm.CheckForUpdatesQuietlyAsync();
            // 窗口可能已被关闭(启动检查期间退出)—— 对着关闭的宿主 ShowDialog 会抛。
            // 用户点过「跳过此版本」的,启动不再为该版本弹窗(徽标照旧;手动检查仍会提示);
            // 同会话已弹过的也不再弹 —— 挡语言切换重建窗口后 OnOpened 重跑的二次提示。
            if (IsVisible && !_updatePromptShownThisSession && !vm.IsUpdateVersionSkipped) {
                await PromptUpdateAsync(vm);
            }
        } catch (Exception ex) {
            // fire-and-forget 的 Task 没人观察异常 —— 记下来,别静默吞掉(ShowDialog 失败等)。
            KindleMate2.Shared.Diagnostics.AppLog.Write($"[Update] 启动检查/弹窗失败:{ex}");
        }
    }

    /// <summary>
    /// 有**可安装**的更新时弹「取消 / 更新」,点了就走更新流程;返回这次是否弹过。
    /// 「帮助 → 检查更新」与启动自动检查共用这一段 —— 两个入口对"要不要弹、弹什么"
    /// 必须同口径,否则同一个更新菜单里能弹、启动时就弹不出来。
    /// 无更新 / 无资产 / 窗口已关 / 已有弹窗在处理 / **更新流程进行中**时都不弹
    /// (调用方各自决定要不要给"已是最新"这类提示)。
    /// </summary>
    private async Task<bool> PromptUpdateAsync(MainWindowViewModel vm) {
        // IsUpdateBusy 与 _updatePromptBusy 是同一类"已经有更新流程在跑":前者是下载/替换进行中,
        // 后者是弹窗正开着。两种情形都不该再弹 —— 下载中重弹出来的「更新」点了会被 VM 的重入闸
        // 静默吞掉(见 MainWindowViewModel.DownloadAndApplyUpdateAsync),弹了反而是误导。
        if (!vm.CanApplyUpdate || !IsVisible || _updatePromptBusy || vm.IsUpdateBusy) return false;
        _updatePromptBusy = true;
        try {
            var (apply, skip) = await AppDialog.ConfirmWithOptionAsync(this, Strings.Ui_Update_Check,
                vm.UpdateButtonText, Strings.Ui_Update_Skip, Strings.Ui_Update_Apply,
                initialChecked: vm.IsUpdateVersionSkipped);
            _updatePromptShownThisSession = true;

            // 勾选状态**双向**落到 settings:勾着 = 记住该版本,取消勾 = 恢复自动提示 ——
            // 预勾的是库里的既有值,不同步回写就成了"取消不生效"。确定/取消都算数。
            // 必须在 RunUpdateAsync **之前**:更新成功路径会 Environment.Exit,后面的代码不执行。
            if (vm.AvailableUpdateVersion is { } version) {
                vm.SetUpdateVersionSkipped(version, skip);
            }
            if (apply) {
                await RunUpdateAsync();
            }
            return true;
        } finally {
            _updatePromptBusy = false;
        }
    }

    /// <summary>
    /// 编辑选中标注的正文 —— 对齐原版 <c>ShowContentEditDialog</c>(双击内容列触发):
    /// 「取消 / 内容为空 / 与原文相同」一律**静默返回**(原版如此,不弹任何提示);
    /// 成功弹 Successful + Clippings_Revised,失败弹 Clippings_Revised_Failed。
    ///
    /// 双击列表与右键菜单两处共用 —— 都作用于**当前选中项**,没有第二套口径。
    /// </summary>
    private async void OnEditClipping(object? sender, TappedEventArgs e) => await EditSelectedClippingAsync();

    /// <summary>右键菜单入口(列表行 / 详情面板)。</summary>
    private async void OnEditSelectedClipping(object? sender, RoutedEventArgs e) => await EditSelectedClippingAsync();

    /// <summary>
    /// 详情面板的正文上双击 —— 与双击列表同一件事:编辑选中的标注。
    /// 参数类型是 <see cref="TappedEventArgs"/>:Avalonia 的 Tapped / DoubleTapped / RightTapped
    /// 共用同一个事件参数类型(没有单独的 DoubleTappedEventArgs)。
    /// </summary>
    private async void OnDetailContentDoubleTapped(object? sender, TappedEventArgs e) =>
        await EditSelectedClippingAsync();

    private async Task EditSelectedClippingAsync() {
        if (Vm is not { } vm) return;
        if (!vm.HasSelectedItem) return;
        var key = vm.SelectedClippingKey;
        if (key.Length == 0) return;

        var current = vm.SelectedClippingContent;
        var edited = await AppDialog.PromptMultilineAsync(this, Strings.Edit_Clippings, Strings.Content, current);
        if (edited == null) return;

        var trimmed = edited.Trim();
        if (trimmed.Length == 0) return;
        if (string.Equals(trimmed, current, StringComparison.Ordinal)) return;

        await ShowResultAsync(await vm.SaveClippingContentAsync(key, trimmed));
    }

    private void SyncThemeFromApplication() {
        if (Vm is not { } vm) return;
        var variant = global::Avalonia.Application.Current?.ActualThemeVariant;
        vm.IsDarkTheme = variant != ThemeVariant.Light;
    }

    // —— 设备状态轮询(计时器由视图层持有,VM 不依赖 UI 调度器) ——

    private void StartDevicePolling() {
        _deviceTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _deviceTimer.Tick -= OnDeviceTimerTick;
        _deviceTimer.Tick += OnDeviceTimerTick;
        _deviceTimer.Start();
    }

    private void OnDeviceTimerTick(object? sender, EventArgs e) => _ = RefreshDeviceStatusAsync();

    private async Task RefreshDeviceStatusAsync() {
        if (Vm is not { } vm || !vm.HasSession) return;
        // 上一轮未结束就跳过本轮(不排队):探测会开 MTP 会话,秒级,叠加会让会话堆积。
        if (Interlocked.CompareExchange(ref _deviceProbeInFlight, 1, 0) != 0) return;
        try {
            (string Text, bool Connected) probe;
            try {
                probe = await Task.Run(vm.ProbeDevice);
            } catch (Exception ex) {
                // 走与正常路径同一个本地化键 —— 此前硬编码中文,英文界面下会漏出中文。
                // 别静默吞掉:没有日志时"设备状态莫名变未连接"根本无从查起。
                KindleMate2.Shared.Diagnostics.AppLog.Write($"[Device] 设备状态探测失败:{ex}");
                probe = (Strings.Ui_Status_DeviceOffline, false);
            }
            vm.DeviceStatus = probe.Text;
            vm.IsDeviceConnected = probe.Connected;
        } finally {
            Interlocked.Exchange(ref _deviceProbeInFlight, 0);
        }
    }

    /// <summary>
    /// 关窗时停掉设备轮询。
    /// **必须停**:DispatcherTimer 通过 Tick 委托**强引用**窗口,不停表则窗口与 VM 永不被回收,
    /// 且旧表会继续每 8 秒轮询一次。切换语言会重建主窗口(TryRebuildWindow → previous.Close()),
    /// 因此这段是"每次切语言都会泄漏一份轮询"的正解。
    /// </summary>
    protected override void OnClosed(EventArgs e) {
        _deviceTimer?.Stop();
        _deviceTimer = null;
        // 释放 VM 持有的会话与在飞查词:切语言会重建窗口,旧 VM 不释放会泄漏一份 DatabaseSession;
        // 最后一个在线释义 CTS 此前也从不释放(它只被"下一次查词"替换)。Dispose 幂等。
        Vm?.Dispose();
        base.OnClosed(e);
    }

    // —— 域 / 视图 / 排序 / 主题 ——

    private void OnSelectClipDomain(object? sender, RoutedEventArgs e) {
        if (Vm is { } vm) vm.DomainIndex = 0;
    }

    private void OnSelectWordDomain(object? sender, RoutedEventArgs e) {
        if (Vm is { } vm) vm.DomainIndex = 1;
    }

    private void OnShowList(object? sender, RoutedEventArgs e) {
        if (Vm is { } vm) vm.IsListMode = true;
    }

    private void OnShowTable(object? sender, RoutedEventArgs e) {
        if (Vm is { } vm) vm.IsListMode = false;
    }

    /// <summary>
    /// 删除左栏当前节点 —— 对齐原版 <c>DeleteNodes()</c> + <c>MenuBooksDelete_Click</c>。
    /// 按节点类型用**不同的确认文案**(原版如此,标题统一 Strings.Confirm):
    /// 全部标注 / 某本书的全部标注 / 全部生词 / 某个词的全部查询。
    /// 删除本身成功**不弹提示**(与原版一致),失败才弹 Delete_Failed。
    /// </summary>
    private async void OnDeleteNavNode(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        if (vm.SelectedNav is not { } nav) return;

        var isClip = vm.IsClipDomain;
        var message = nav.IsAll
            ? (isClip ? Strings.Confirm_Clear_Clippings : Strings.Confirm_Clear_Vocabulary)
            : (isClip ? Strings.Confirm_Delete_Clippings_Book : Strings.Confirm_Delete_Lookups_Vocabs);

        var ok = await AppDialog.ConfirmAsync(this, Strings.Confirm, message, Strings.Ui_Action_Ok);
        if (!ok) return;   // 原版选「否」直接返回

        await ShowResultAsync(await vm.DeleteCurrentNavNodeAsync());
        // 原版删除后把选中切回「全部」节点(此时原节点已不存在)
        vm.SelectedNav = vm.NavItems.FirstOrDefault();
    }

    /// <summary>左栏键盘操作 —— 对齐原版两棵树的 KeyDown:Delete 删节点,Enter 重命名。</summary>
    private void OnNavKeyDown(object? sender, KeyEventArgs e) {
        switch (e.Key) {
            case Key.Delete:
                OnDeleteNavNode(sender, e);
                e.Handled = true;
                break;
            case Key.Enter:
                OnRenameCurrent(sender, e);
                e.Handled = true;
                break;
        }
    }

    private void OnToggleSort(object? sender, RoutedEventArgs e) {
        if (Vm is { } vm) vm.SortDescending = !vm.SortDescending;
    }

    private void OnToggleTheme(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        vm.IsDarkTheme = !vm.IsDarkTheme;
        if (global::Avalonia.Application.Current is { } app) {
            app.RequestedThemeVariant = vm.IsDarkTheme ? ThemeVariant.Dark : ThemeVariant.Light;
        }
        vm.PersistTheme(vm.IsDarkTheme);
    }

    // —— 数据库 ——
    // 原版没有「打开数据库」入口:库固定为 <当前目录>/KM2.dat,不存在则自动建库。
    // 此前的库选择器/多库记忆/Probe 拒绝均为超出范围的发明,已移除(F 项)。

    private async void OnMenuRefresh(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        if (!vm.HasSession) {
            vm.StatusText = Strings.Ui_Status_NoDatabase;
            return;
        }
        await vm.ReloadAsync();
    }

    private async Task<string?> PickFileAsync(string title, string typeName, string[] patterns) {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = new[] {
                new FilePickerFileType(typeName) { Patterns = patterns },
                FilePickerFileTypes.All
            }
        });
        var file = files.FirstOrDefault();
        if (file is null) return null;
        var path = file.TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) {
            if (Vm is { } vm) vm.StatusText = string.Format(CultureInfo.CurrentCulture, Strings.Ui_Status_BadPath, file.Path);
            return null;
        }
        return path;
    }

    // —— 导入 ——

    private async void OnMenuImportClippings(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        var path = await PickFileAsync(Strings.Ui_Pick_Clippings, Strings.Ui_FileType_Clippings, new[] { "*.txt" });
        if (path == null) return;   // 原版:取消选择即静默返回
        await ShowResultAsync(await vm.ImportKindleClippingsAsync(path));
    }

    private async void OnMenuImportVocab(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        var path = await PickFileAsync(Strings.Ui_Pick_Words, Strings.Ui_FileType_Words, new[] { "*.db" });
        if (path == null) return;
        await ShowResultAsync(await vm.ImportKindleWordsAsync(path));
    }

    private async void OnMenuImportKmDatabase(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        var path = await PickFileAsync(Strings.Ui_Pick_KmDatabase, Strings.Ui_FileType_KmDatabase, new[] { "*.dat", "*.db" });
        if (path == null) return;
        await ShowResultAsync(await vm.ImportKmDatabaseAsync(path));
    }

    /// <summary>
    /// 导入另一个 Kindle Mate 2 数据库(本程序自己的库格式,通常来自另一台机器或旧备份)。
    /// 与原版 Kindle Mate 的库同 schema,故合并逻辑复用;入口单列只为让来源一目了然。
    /// </summary>
    private async void OnMenuImportKm2Database(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        var path = await PickFileAsync(Strings.Ui_Pick_Km2Database, Strings.Ui_FileType_Km2Database, new[] { "*.dat", "*.db" });
        if (path == null) return;
        await ShowResultAsync(await vm.ImportKm2DatabaseAsync(path));
    }

    private async void OnMenuImportKmateDatabase(object? sender, RoutedEventArgs e) =>
        await MigrateFromKmateAsync();

    /// <summary>
    /// 顶栏显眼的「从 KMate 迁移」入口：先展示图文指南，确认后再选 km3.dat 并复用既有导入逻辑。
    /// 菜单项「管理 → 导入 KMate 数据库」也走同一路径，保证两处体验一致。
    /// </summary>
    private async void OnMigrateFromKmate(object? sender, RoutedEventArgs e) =>
        await MigrateFromKmateAsync();

    private async Task MigrateFromKmateAsync() {
        if (Vm is not { } vm) return;
        if (!await KmateMigrationWindow.ShowAsync(this)) return;
        var path = await PickFileAsync(Strings.Ui_Pick_KmateDatabase, Strings.Ui_FileType_KmateDatabase, new[] { "*.dat", "*.db" });
        if (path == null) return;
        await ShowResultAsync(await vm.ImportKmateDatabaseAsync(path));
    }

    private async Task OpenDataSafetyAsync() {
        var vm = await Task.Run(() => DataSafetyViewModel.Load(Vm?.Session));
        await new DataSafetyWindow(vm).ShowDialog(this);
    }

    private async void OnMenuDataSafety(object? sender, RoutedEventArgs e) =>
        await OpenDataSafetyAsync();

    private async void OnOpenDataSafety(object? sender, TappedEventArgs e) =>
        await OpenDataSafetyAsync();

    // —— 通用操作反馈(严格按原版语义弹框) ——

    /// <summary>
    /// 把 VM 返回的 <see cref="MainWindowViewModel.OperationResult"/> 呈现为对话框。
    /// 静默分支不弹任何窗 —— 原版有大量此类分支(导出失败、用户取消),这是既定行为,不要"补全"。
    /// </summary>
    private async Task ShowResultAsync(MainWindowViewModel.OperationResult result) {
        if (result.Kind == MainWindowViewModel.FeedbackKind.Silent) return;
        if (result.Title.Length == 0 && result.Message.Length == 0) return;

        if (result.Kind == MainWindowViewModel.FeedbackKind.OpenFolderPrompt) {
            // 原版:YesNo 追问「需要打开文件夹吗?」,选「是」后打开资源管理器
            var open = await AppDialog.ConfirmAsync(this, result.Title, result.Message, Strings.Ui_Action_Ok);
            if (open) OpenInExplorer(result.FolderToOpen);
            return;
        }

        await AppDialog.AlertAsync(this, result.Title, result.Message);
    }

    /// <summary>
    /// 打开指定目录(对应原版 <c>Process.Start("explorer.exe", path)</c>)。
    /// 目录由本方法负责创建(导出 / 备份产物可能尚不存在);平台命令交由 <see cref="ShellHelper"/>,
    /// 原先直接 <c>Process.Start(路径)</c> 的写法只对目录成立,不能用来「选中文件」。
    /// </summary>
    private void OpenInExplorer(string path) {
        try {
            if (string.IsNullOrWhiteSpace(path)) return;
            Directory.CreateDirectory(path);
            ShellHelper.OpenDirectory(path);
        } catch (Exception ex) {
            KindleMate2.Shared.Diagnostics.AppLog.Write(ex);
        }
    }

    // —— 导出 ——

    private async void OnMenuExportMarkdown(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        // 原版 MenuExportMd_Click:一次导出「标注 + 生词本」两份,任一失败即静默无提示
        await ShowResultAsync(await vm.ExportAllMarkdownAsync());
    }

    private async void OnMenuExportCsv(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        // 默认离线:不联网,Definition 列留空。
        await ShowResultAsync(await vm.ExportAllCsvAsync());
    }

    /// <summary>
    /// 「导出为 CSV(含释义)」—— 会**联网**把全部生词发给有道词典。菜单文案已点明,这里再确认一次。
    /// </summary>
    private async void OnMenuExportCsvWithDefinitions(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        var ok = await AppDialog.ConfirmAsync(this, Strings.Confirm,
            Strings.Confirm_ExportCsv_Definitions, Strings.Ui_Action_Ok);
        if (!ok) return;
        await ShowResultAsync(await vm.ExportAllCsvAsync(includeDefinitions: true));
    }

    /// <summary>
    /// 「导出为 JSON」—— 与 CSV 并列的独立入口:一次导出「标注 + 生词」两份 JSON,全程离线。
    /// </summary>
    private async void OnMenuExportJson(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        await ShowResultAsync(await vm.ExportAllJsonAsync());
    }

    /// <summary>
    /// 「导出为 Obsidian 库」—— 与前三项并列的独立入口:产出一套可直接丢进 Obsidian vault 的目录
    /// (<c>Exports/Obsidian/</c>,含索引 + 双链 + frontmatter),全程离线。
    /// </summary>
    private async void OnMenuExportObsidian(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        await ShowResultAsync(await vm.ExportObsidianAsync());
    }

    /// <summary>
    /// 「导出为 Anki 牌组」—— 与上面四项并列的独立入口:产出一份可直接导入 Anki 的
    /// <c>Vocabs.apkg</c>(内含 SQLite 牌组),默认离线(释义留空由用户自填)。
    /// </summary>
    private async void OnMenuExportAnki(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        await ShowResultAsync(await vm.ExportAnkiDeckAsync());
    }

    // —— 维护 ——

    private async void OnMenuBackup(object? sender, RoutedEventArgs e) {
        if (Vm is { } vm) await ShowResultAsync(await vm.BackupDatabaseAsync());
    }

    /// <summary>
    /// 维护数据库(2026-09-22:由「清理数据库」+「清洗标注文本」合并而来)。
    ///
    /// 两件事本来就是同一条流水线(导入路径已经在跑 清洗 → 清理),手动入口却拆成两个
    /// 名字只差一个字的菜单项,用户既分不清该点哪个、也不知道先后。
    ///
    /// 流程仍是"先看后做":只读预演(清洗改哪些 + 清理删哪些) → 预览窗口逐条摆出来 →
    /// 确认后才落库。两步在应用内都没有撤销路径,所以 VM 会**无条件**先备份、并留一份清单。
    /// </summary>
    private async void OnMenuMaintainDatabase(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;

        var plan = await vm.PreviewMaintenanceAsync();
        if (plan is null) {
            // 无会话 / 正忙 / 读库失败对用户是同一件事:这次做不了,不必细分。
            await ShowResultAsync(new MainWindowViewModel.OperationResult(false,
                Strings.Ui_Maintenance_Failed, Strings.Ui_Status_OpenDatabaseFirst));
            return;
        }
        if (!plan.HasWork) {
            // 无事可做不是错误,但也不该静默 —— 否则用户会以为点了没反应。
            await ShowResultAsync(new MainWindowViewModel.OperationResult(false,
                Strings.Ui_Menu_MaintainDatabase, Strings.Ui_Maintenance_None));
            return;
        }

        // 逐条列出的预览窗口(独立窗口,可滚动、带差异高亮),不再把样例压成一段文字。
        var ok = await ClippingCleanPreviewWindow.ConfirmAsync(this, plan);
        if (!ok) return;
        await ShowResultAsync(await vm.MaintainDatabaseAsync());
    }

    private async void OnMenuRebuildDb(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        var ok = await AppDialog.ConfirmAsync(this, Strings.Confirm, Strings.Confirm_Rebuild_Database, Strings.Ui_Action_Ok);
        if (!ok) return;   // 原版:确认框选 No → 静默 return
        await ShowResultAsync(await vm.RebuildDatabaseAsync());
    }

    private async void OnMenuDeleteAll(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        var ok = await AppDialog.ConfirmAsync(this, Strings.Confirm, Strings.Confirm_Clear_All_Data,
            Strings.Ui_Action_Ok, danger: true);
        if (!ok) return;
        await ShowResultAsync(await vm.ClearAllDataAsync());
    }

    private async void OnMenuSyncToDevice(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        // 菜单项在设备未连接时已置灰(IsEnabled 绑 IsDeviceConnected),这里只是兜底:
        // 设备轮询有 8 秒间隔,禁用状态最多滞后一轮,期间仍可能被点到。
        // 判断用布尔标志,不再拿本地化文案里是否含「设备未连接」反推状态 ——
        // 那种写法换个语言、或改一次文案就静默失效。
        if (!vm.IsDeviceConnected) {
            vm.StatusText = Strings.Ui_Status_NoDevice;
            return;
        }
        var ok = await AppDialog.ConfirmAsync(this, Strings.Confirm, Strings.Confirm_Sync_To_Kindle, Strings.Ui_Action_Ok);
        if (!ok) return;
        await ShowResultAsync(await vm.SyncToDeviceAsync());
    }

    private async void OnMenuStatistics(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        // 库内没有任何数据(标注或生词)时提示 Database_Empty 并拒绝打开统计窗;
        // 用 HasAnyData 而非 HasClippingData —— 只导生词库的用户也该能看统计(有生词页签)。
        if (!vm.HasAnyData) {
            await AppDialog.AlertAsync(this, Strings.Prompt, Strings.Database_Empty);
            return;
        }
        var stats = await Task.Run(() => StatisticsViewModel.Load(vm.Session));
        await new StatisticsWindow(stats).ShowDialog(this);
    }

    /// <summary>
    /// 重启程序 —— 对齐原版 <c>Restart()</c>(FrmMain.cs:1573):
    /// 启动同路径的新进程后立即退出当前进程。
    /// (原版为 <c>Process.Start(ExecutablePath)</c> + <c>Environment.Exit(0)</c>;
    /// 退出会触发 App 层的 ProcessExit 备份,与原版一致。)
    /// 此前这里只是把「重启」写进状态栏的占位。
    /// </summary>
    private void OnMenuRestart(object? sender, RoutedEventArgs e) {
        try {
            // ProcessPath 比 Assembly.Location 更可靠(单文件发布/裁剪场景同样有效)
            var executable = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(executable)) {
                Process.Start(new ProcessStartInfo { FileName = executable, UseShellExecute = true });
            }
            Environment.Exit(0);
        } catch (Exception ex) {
            KindleMate2.Shared.Diagnostics.AppLog.Write(ex);
        }
    }

    private void OnMenuExit(object? sender, RoutedEventArgs e) => Close();

    // —— 剪贴板 ——

    private async void OnCopyDetail(object? sender, RoutedEventArgs e) => await CopyDetailAsync();

    private async void OnContextCopy(object? sender, RoutedEventArgs e) => await CopyDetailAsync();

    private async Task CopyDetailAsync() {
        if (Vm is not { } vm) return;
        var text = vm.BuildCopyText();
        if (string.IsNullOrWhiteSpace(text)) {
            vm.StatusText = Strings.Ui_Status_NothingToCopy;
            return;
        }
        IClipboard? clipboard = GetTopLevel(this)?.Clipboard;
        if (clipboard is null) {
            vm.StatusText = Strings.Ui_Status_ClipboardUnavailable;
            return;
        }
        await clipboard.SetTextAsync(text);
        vm.StatusText = Strings.Ui_Status_Copied;
    }

    // —— 分享为图片(2026-09-22 新增) ——

    /// <summary>
    /// 把当前选中的标注渲染成一张分享图(PNG)。
    ///
    /// 流程:选存哪(系统保存对话框)→ 渲染 → 状态栏给出路径 + 定位到文件。
    /// 渲染失败只弹一句提示,不留半张图 —— 所以先渲染到目标路径、失败就不管它
    /// (半成品会被下一次保存覆盖,不额外清理)。
    /// </summary>
    private async void OnShareSelectedClipping(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        if (vm.BuildShareCardModel() is not { } card) {
            vm.StatusText = Strings.Ui_Status_NoSelection;
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions {
            Title = Strings.Ui_Op_ShareImage,
            SuggestedFileName = card.SuggestedFileName(Strings.Ui_Op_ShareImage),
            DefaultExtension = "png",
            FileTypeChoices = new[] {
                new FilePickerFileType("PNG") { Patterns = new[] { "*.png" } }
            }
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return;

        try {
            await ShareCardRenderer.RenderToPngAsync(card, path);
        } catch (Exception ex) {
            KindleMate2.Shared.Diagnostics.AppLog.Write(ex);
            await AppDialog.AlertAsync(this, Strings.Failed, Strings.Ui_Share_Failed);
            return;
        }

        vm.StatusText = string.Format(CultureInfo.CurrentCulture, Strings.Ui_Share_Saved_Format, path);
        // 定位失败只记日志 —— 图已经存好了,打不开文件夹不该算这次分享失败
        // (与统计页截图同一处理)。
        try { ShellHelper.RevealFile(path); } catch (Exception ex) { KindleMate2.Shared.Diagnostics.AppLog.Write(ex); }
    }

    // —— 列表 / 详情动作 ——

    /// <summary>点击左栏「回收站」→ 把已删除(可恢复)的条目载入主列表(仅显示,不改数据)。</summary>
    private async void OnOpenRecycleBin(object? sender, TappedEventArgs e) {
        if (Vm is not { } vm) return;
        await vm.LoadRecycleBinAsync();
    }

    /// <summary>恢复回收站中选中的那一条(原版无此功能)。</summary>
    private async void OnRestoreFromRecycleBin(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        await ShowResultAsync(await vm.RestoreSelectedFromRecycleBinAsync());
        // 恢复后刷新回收站视图,让该条从列表消失
        await vm.LoadRecycleBinAsync();
    }

    /// <summary>清空回收站 —— 彻底删除其中全部条目。确认框与"清空数据"同理,属不可逆操作。</summary>
    private async void OnPurgeRecycleBin(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        var ok = await AppDialog.ConfirmAsync(this, Strings.Confirm,
            Strings.Ui_Menu_PurgeRecycleBin, Strings.Ui_Action_Ok, danger: true);
        if (!ok) return;
        await ShowResultAsync(await vm.PurgeRecycleBinAsync());
        await vm.LoadRecycleBinAsync();
    }

    private async void OnDeleteSelected(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        if (!vm.HasSelectedItem) {
            vm.StatusText = Strings.Ui_Status_NoSelection;
            return;
        }
        // 原版对「删除选中的查询」另有一条文案(DeleteLookupRows → Confirm_Delete_Lookups),
        // 与删除标注区分开;这里按选中项类型选择,保持与原版文案一致。
        var confirmText = vm.IsLookupSelected
            ? Strings.Confirm_Delete_Lookups
            : Strings.Confirm_Delete_Selected_Clippings;
        var ok = await AppDialog.ConfirmAsync(this, Strings.Confirm,
            confirmText, Strings.Ui_Action_Ok, danger: true);
        if (!ok) return;
        await ShowResultAsync(await vm.DeleteSelectedAsync());
    }

    /// <summary>
    /// 重命名书籍 —— 严格对齐原版 <c>ShowBookRenameDialog</c>(FrmMain.cs:1160-1206):
    /// ① 双字段「书名 + 作者」,两者都必填(由对话框禁用「确定」实现原版的 e.Cancel 校验);
    /// ② 两个值都未变 → 提示 Books_Title_Not_Changed;
    /// ③ 目标书名已被**别的**书占用 → 确认「同名合并」,确认后改用**旧书的作者**(原版行为,保证合并后作者一致);
    ///    「只改作者、书名不动」不算撞名 —— 那还是同一本书,谈不上与谁合并(见 <see cref="BookRenameRules"/>);
    /// ④ 改名同时落到生词本与标注两处(在 VM 内完成)。
    ///
    /// 左栏菜单、列表行右键、详情面板右键**三处共用本方法** —— 唯一差别是"要改哪本书":
    /// 左栏传节点名;行/详情传**那一行自己的书名**(左栏停在「全部标注」或搜索结果里时,
    /// 两者根本不是一回事,沿用节点名会改错书)。
    /// </summary>
    private async Task RenameBookAsync(string oldName) {
        if (Vm is not { } vm) return;
        if (oldName.Length == 0) {
            vm.StatusText = Strings.Ui_Status_PickBookFirst;
            return;
        }

        var oldAuthor = vm.GetBookAuthor(oldName);

        var input = await AppDialog.PromptTwoFieldsAsync(this, Strings.Rename,
            Strings.Book_Title, oldName, Strings.Author, oldAuthor);
        if (input is not { } fields) return;

        var newName = fields.First.Trim();
        var newAuthor = fields.Second.Trim();

        if (newName.Length == 0) return;
        if (oldAuthor.Length > 0 && newAuthor.Length == 0) newAuthor = oldAuthor;

        // 判定走 BookRenameRules(可测);撞名检查必须用 exceptBookName 排除**当前这本书自己**,
        // 否则「只改作者、书名不动」会拿自己撞自己,凭空弹「同名书籍已存在」。
        var action = BookRenameRules.Decide(oldName, oldAuthor, newName, newAuthor,
            vm.IsBookNameTaken(newName, exceptBookName: oldName));

        if (action == BookRenameAction.Unchanged) {
            await AppDialog.AlertAsync(this, Strings.Prompt, Strings.Books_Title_Not_Changed);
            return;
        }

        if (action == BookRenameAction.ConfirmCombine) {
            var combine = await AppDialog.ConfirmAsync(this, Strings.Confirm,
                Strings.Confirm_Same_Title_Combine, Strings.Ui_Action_Ok);
            if (!combine) return;
            newAuthor = vm.GetBookAuthor(oldName);
        }

        await ShowResultAsync(await vm.RenameBookAsync(oldName, newName, newAuthor));
    }

    /// <summary>左栏菜单:改左栏当前那本书。</summary>
    private async void OnRenameCurrent(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        if (!vm.CanRenameCurrentBook) {
            vm.StatusText = Strings.Ui_Status_PickBookFirst;
            return;
        }
        await RenameBookAsync(vm.CurrentBookName);
    }

    /// <summary>列表行 / 详情面板右键:改**那一行所属**的书(不一定是左栏节点那本)。</summary>
    private async void OnRenameSelectedBook(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        if (!vm.CanRenameSelectedItemBook) {
            vm.StatusText = Strings.Ui_Status_PickBookFirst;
            return;
        }
        await RenameBookAsync(vm.SelectedItemBookName);
    }

    /// <summary>
    /// 重命名生词 —— 左栏菜单与详情面板右键**共用**本方法,唯一差别是"要改哪个词":
    /// 左栏传节点上的那个词;详情面板传**那一行自己的词**(左栏停在「全部生词」或搜索结果里时,
    /// 两者根本不是一回事,沿用节点名会改错词)。
    ///
    /// **新名字已被别的生词占用时不拦截,而是静默并入那一个**(2026-09-23 用户明确要求:
    /// 原来弹「已存在同名生词,请先处理那一个再改名」把操作挡下了,他要求可以合并或删除)。
    /// 并入时与目标键重号的**查询行会被丢掉** —— 那些行跟目标下同 timestamp 的行本就是同一回事,
    /// 见 <c>ILookupRepository.MergeWordKey</c>。
    /// 判定本身走 <see cref="WordRenameRules"/>(可测)。
    /// </summary>
    private async Task RenameWordAsync(string oldWord) {
        if (Vm is not { } vm) return;
        if (oldWord.Length == 0) {
            vm.StatusText = Strings.Ui_Status_PickWordFirst;
            return;
        }

        // 单字段对话框:标题复用「重命名」、字段名复用生词列头「生词」(与书籍那边复用「书名」同理)。
        var input = await AppDialog.PromptAsync(this, Strings.Rename, Strings.Ui_Col_Word, oldWord);
        if (input is not { } raw) return;   // 取消

        var newWord = raw.Trim();
        if (newWord.Length == 0) return;

        var action = WordRenameRules.Decide(oldWord, newWord,
            vm.IsWordNameTaken(newWord, exceptWord: oldWord));

        if (action == WordRenameAction.Unchanged) {
            await AppDialog.AlertAsync(this, Strings.Prompt, Strings.Word_Name_Not_Changed);
            return;
        }

        // 撞名(<see cref="WordRenameAction.MergeIntoExisting"/>)**不拦** —— 交给 VM 静默并入那一个生词。
        await ShowResultAsync(await vm.RenameWordAsync(oldWord, newWord));
    }

    /// <summary>左栏菜单:改左栏当前那个词。</summary>
    private async void OnRenameCurrentWord(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        if (!vm.CanRenameCurrentWord) {
            vm.StatusText = Strings.Ui_Status_PickWordFirst;
            return;
        }
        await RenameWordAsync(vm.CurrentWord);
    }

    /// <summary>详情面板右键:改**那一行所属**的词(不一定是左栏节点那个)。</summary>
    private async void OnRenameSelectedWord(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        if (!vm.CanRenameSelectedWord) {
            vm.StatusText = Strings.Ui_Status_PickWordFirst;
            return;
        }
        await RenameWordAsync(vm.SelectedItemWord);
    }

    private async void OnExportCurrent(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        // 菜单项已按域收起;这里再兜一次 —— 键盘/残留状态不该绕过守卫走到"拿生词当书名"。
        if (!vm.CanExportCurrent) {
            vm.StatusText = Strings.Ui_Status_PickBookFirst;
            return;
        }
        await ShowResultAsync(await vm.ExportCurrentBookMarkdownAsync());
    }

    private async void OnRefreshCurrent(object? sender, RoutedEventArgs e) {
        if (Vm is { } vm && vm.HasSession) await vm.ReloadAsync();
    }

    private void OnLanguageHans(object? sender, RoutedEventArgs e) => SetLanguage("zh-hans", Strings.Ui_Lang_Hans);
    private void OnLanguageHant(object? sender, RoutedEventArgs e) => SetLanguage("zh-hant", Strings.Ui_Lang_Hant);
    private void OnLanguageEn(object? sender, RoutedEventArgs e) => SetLanguage("en", Strings.Ui_Lang_En);
    private void OnLanguageAuto(object? sender, RoutedEventArgs e) => SetLanguage("auto", Strings.Ui_Lang_Auto);

    /// <summary>
    /// 语言切换:写入设置并应用文化,然后重建主窗口。
    /// 界面文案通过 <c>{x:Static}</c> 在 XAML 加载时求值,重建窗口是让其重新求值的最直接路径。
    /// </summary>
    private void SetLanguage(string language, string display) {
        if (Vm is not { } vm) return;
        vm.PersistLanguage(language);
        var message = string.Format(CultureInfo.CurrentCulture, Strings.Ui_Result_LanguageSet, display);
        if (!TryRebuildWindow()) {
            vm.StatusText = message;
            return;
        }
        if (Vm is { } fresh) fresh.StatusText = message;
    }

    /// <summary>重建主窗口,使 XAML 中的静态文案按新文化重新求值。</summary>
    private bool TryRebuildWindow() {
        try {
            if (global::Avalonia.Application.Current is not { } app) return false;
            if (app.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return false;
            var settings = app is App current ? current.Settings : null;
            var replacement = new MainWindow {
                DataContext = new MainWindowViewModel { Settings = settings }
            };
            var previous = desktop.MainWindow;
            desktop.MainWindow = replacement;
            replacement.Show();
            previous?.Close();
            // 旧窗口只 Close 不会释放会话:DatabaseSession 持有 DeviceManager 等资源,
            // 不显式释放则每切一次语言都泄漏一份。Stop 由 OnClosed 负责。
            // OnClosed 已 Dispose 旧 VM,这里再显式 Dispose 一次(幂等)作为兜底 —— 不依赖
            // Close() 一定同步触发 OnClosed。
            (previous?.DataContext as MainWindowViewModel)?.Dispose();
            return true;
        } catch (Exception ex) {
            KindleMate2.Shared.Diagnostics.AppLog.Write(ex);
            return false;
        }
    }

    /// <summary>
    /// 「展开全文 / 收起」(生词详情的释义块)。展开状态在 VM 里、且**每次换词重置**,这里只转发一下。
    /// </summary>
    private void OnToggleDefinition(object? sender, RoutedEventArgs e) {
        Vm?.ToggleDefinitionExpanded();
    }

    /// <summary>
    /// 「帮助 → 检查更新」。查到**本平台可安装**的更新时,弹「取消 / 更新」——
    /// 点了就开始下载安装,不必关掉弹窗再回状态栏找按钮;检查结果照旧点亮状态栏的
    /// 「更新」按钮。已是最新 / 本平台没发资产 / 检查失败都只弹一句提示 ——
    /// 那些情形没有可执行的更新入口,给按钮点了也是空转,检查更新的失败也不该打断使用。
    /// 弹不弹由 <see cref="PromptUpdateAsync"/> 定(与启动自动检查同一口径)。
    /// </summary>
    private async void OnMenuCheckUpdates(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        // 更新流程进行中(下载要跑几分钟)直接不理会:该知道的都知道了 —— 再查一次也还是那个版本,
        // 而弹出来的「取消 / 更新」点了会被 VM 的重入闸吞掉、零反馈,看起来像按钮失灵。状态栏此刻
        // 正在报下载进度,"更新在跑"这个信息用户并不缺,所以这里静默跳过、连网络都不必再跑一趟
        // (与下面那句 _updatePromptBusy 是同一个道理)。
        if (vm.IsUpdateBusy) return;

        var message = await vm.CheckForUpdatesAsync();

        if (await PromptUpdateAsync(vm)) return;
        // 弹窗若正被另一条路(启动自动检查)占着,别再叠一个「已是最新 / 有新版本」的提示。
        if (!_updatePromptBusy) {
            await AppDialog.AlertAsync(this, Strings.Successful, message);
        }
    }

    /// <summary>
    /// 状态栏「更新」按钮:下载 → 交给替换脚本 → 退出。
    /// 共用流程在 <see cref="RunUpdateAsync"/>(「检查更新」弹窗的「更新」按钮也走它)。
    /// </summary>
    private async void OnUpdateClick(object? sender, RoutedEventArgs e) => await RunUpdateAsync();

    /// <summary>
    /// 下载更新并交给替换脚本 → **退出本进程**。
    /// 退出是必须的:脚本正 `kill -0` 等我们死掉,之后它才会替换文件并重新启动应用。
    /// 两个入口(状态栏按钮 / 「检查更新」弹窗)共用这一段,避免"改一处漏一处"。
    /// </summary>
    private async Task RunUpdateAsync() {
        if (Vm is not { } vm) return;

        var (restart, message) = await vm.DownloadAndApplyUpdateAsync();
        if (restart) {
            Environment.Exit(0);
        }
        // Message 为空 = 已有更新流程在跑(重复点击被 VM 的重入闸吞掉),别弹错误框。
        if (string.IsNullOrEmpty(message)) return;

        await AppDialog.AlertAsync(this, Strings.Failed, message);
    }

    private async void OnMenuAbout(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        var about = await Task.Run(() => AboutViewModel.Load(vm.Session));
        await new AboutWindow(about).ShowDialog(this);
    }

    /// <summary>
    /// 从设备导入(设备 → 库)。原版此操作**没有确认框** —— 点了就直接取文件并导入,
    /// 故这里也不加确认;设备未连接时由 VM 返回「设备未连接」而不是静默失败。
    /// </summary>
    private async void OnMenuImportFromDevice(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        await ShowResultAsync(await vm.ImportFromDeviceAsync());
    }

    /// <summary>
    /// 菜单栏「Kindle设备已连接」按钮 —— 对齐原版 <c>menuKindle</c>:
    /// 设备连接时才出现,点击即执行「从设备导入」(与原版同样**不弹确认框**)。
    /// 这也是原版对该功能**唯一对用户可见**的入口。
    /// </summary>
    private async void OnMenuKindleConnected(object? sender, RoutedEventArgs e) {
        if (Vm is not { } vm) return;
        await ShowResultAsync(await vm.ImportFromDeviceAsync());
    }

    private void OnMenuGithub(object? sender, RoutedEventArgs e) {
        try {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo {
                FileName = AppConstants.RepoUrl,
                UseShellExecute = true
            });
        } catch (Exception ex) {
            if (Vm is { } vm) vm.StatusText = MessageHelper.ToUserMessage(ex, Strings.Ui_Status_OpenLinkFailed);
        }
    }
}
