using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KindleMate2.Avalonia.Models;
using KindleMate2.Avalonia.Services;
using KindleMate2.Application.Models;
using KindleMate2.Application.Services;
using KindleMate2.Avalonia.Collections;
using KindleMate2.Domain.Entities.KM2DB;
using KindleMate2.Infrastructure.Helpers;
using KindleMate2.Infrastructure.Repositories.KM2DB;
using KindleMate2.Shared;
using KindleMate2.Shared.Books;
using KindleMate2.Shared.Constants;
using KindleMate2.Shared.Diagnostics;
using KindleMate2.Shared.Errors;
using KindleMate2.Shared.Vocabs;

namespace KindleMate2.Avalonia.ViewModels;

/// <summary>
/// 主界面 VM(内容优先布局):
/// 顶部命令栏(全局搜索 + 视图/主题/语言) · 左栏导航(标注/生词 + 列表) · 中列表 · 右预览面板 · 底状态栏。
/// 数据全部来自现有分层(仓储 / 实体),UI 零业务逻辑。
/// </summary>
public sealed class MainWindowViewModel : INotifyPropertyChanged, IDisposable {
    private string _searchText = string.Empty;
    private string _searchType = TypeTextMap.SearchTypes[0];
    private string _statusText = Strings.Ui_Status_Initial;
    private string _deviceStatus = Strings.Ui_Status_DeviceOffline;
    private int _domainIndex;
    private bool _isBusy;
    private bool _isDarkTheme;
    private bool _isListMode = true;
    private bool _sortDescending = true;

    private NavItem? _selectedNav;
    private ListItem? _selectedItem;
    private Clipping? _selectedClipTable;
    private Lookup? _selectedLookupTable;
    private DetailModel _detail = DetailModel.Empty;

    // 全量数据(打开库时一次性装载)
    private List<Clipping> _allClippings = new();
    private List<Lookup> _allLookups = new();
    private List<Vocab> _allVocabs = new();
    private int _originLineCount;
    private int _distinctWordCount;

    /// <summary>当前库的服务会话(仓储 + 导入/导出/维护/设备管理器)。未打开库时为 null。</summary>
    private DatabaseSession? _session;

    /// <summary>当前会话,供视图层轮询设备状态。</summary>
    public DatabaseSession? Session => _session;

    public bool HasSession => _session != null;

    /// <summary>应用级设置(由 App 注入);为 null 时不做持久化,便于无头自检。</summary>
    public AppSettings? Settings { get; set; }

    public MainWindowViewModel() {
        // 必须在 UI 线程构造:Progress<T> 在此捕获同步上下文,
        // 之后后台线程调用 Report 时会自动回到 UI 线程更新属性。
        _progressReporter = new Progress<OperationProgress>(p => Progress = p);

        // 表格里"整列同值"的列是否该收起,由**表内容**决定 ⇒ 表一变就重算(见 RefreshTableColumnRedundancy)。
        // 挂在集合通知上而不是逐个 Rebuild 方法里去调:换表内容的路径不止一条
        // (筛选 / 回收站 / 删除后刷新 / 恢复…),漏掉一处就会出现"换了视图列没跟着换"。
        ClipTable.CollectionChanged += (_, _) => RefreshTableColumnRedundancy();
        LookupTable.CollectionChanged += (_, _) => RefreshTableColumnRedundancy();
    }

    private readonly Dictionary<string, string> _noteHighlightMap = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Vocab> _vocabByWordKey = new(StringComparer.Ordinal);

    /// <summary>查词去抖:选中生词后先等这么久再发请求 —— 用方向键连着切词时**一个请求都不发**。</summary>
    private const int DefinitionDebounceMilliseconds = 300;

    /// <summary>在线释义的**本次会话缓存**(词 → 查词结果;值 null 表示"查过了,是空的")。
    /// 缓存只为来回切换选中项时别反复打接口;**刻意不落库** —— 需求是"没联网就不显示",
    /// 落库会让它在离线时仍然出现,也会给将来的库同步引入一份第三方数据。</summary>
    private readonly Dictionary<string, WordDefinition?> _definitionCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>在飞的那次查词。用户换选中项时要取消,免得旧结果盖到新词的详情上。</summary>
    private CancellationTokenSource? _definitionCancellation;

    /// <summary>当前详情面板对应的那条生词记录 —— 异步结果回来时用它确认"选中项没变过"。</summary>
    private Lookup? _definitionSeed;

    /// <summary>释义正文是否处于"展开全文"状态。**每次换词重置**(否则看下一个词会误以为已经展开)。</summary>
    private bool _definitionExpanded;

    /// <summary>
    /// 启动期「迁移 / 补索引」的**进程级**串行闸门。迁移移到后台线程后,UI 在迁移期间可交互:
    /// 用户此时切语言会重建主窗口,新窗口的 <c>OnOpened</c> 会再跑一次 <see cref="PrepareDatabaseAsync"/> ——
    /// 两个迁移会并发操作同一个 SQLite 库(<c>ALTER TABLE ... ADD COLUMN</c> 是 check-then-act:
    /// 都先查列不存在、再都去加),极端情况下多弹一个 duplicate column / locked 告警。
    /// 用闸门把后到者挡到前一个跑完(迁移按列探测幂等,第二次是 no-op)。
    /// **必须 static**:重建窗口会换一个新的 VM 实例。
    /// </summary>
    private static readonly AsyncSerialGate MigrationGate = new();

    /// <summary>
    /// **进程级**放行开关。自检路径(--smoke / --ops)会把它关掉:CI 不该依赖第三方词典
    /// (会慢、会 flaky),也不该把词条发出去。与 DeviceManager 的 detectMtpDevices 同类,是"测试确定性接缝"。
    /// **刻意没有"用户开关"**(2026-09-23 用户拍定)。理由:触发范围本来就窄 ——
    /// 只在**生词本**里选中一个词时才会联网(不碰生词本的用户一个字节都不发);而一个默认打开的开关
    /// 保护力很薄(真想关的人得先知道它在哪),却要付出"为它新立一个设置菜单"的先例成本。
    /// 行为如实写进 README 的「联网行为」章,不靠菜单兜底。
    /// </summary>
    public static bool OnlineDefinitionAllowed { get; set; } = true;

    /// <summary>左栏导航(书籍 / 生词)。</summary>
    public ObservableCollection<NavItem> NavItems { get; } = new();

    /// <summary>主列表(内容优先)。数千条量级,整体替换用 <c>ReplaceAll</c> 避免逐条通知淹没 UI 线程。</summary>
    public BulkObservableCollection<ListItem> Items { get; } = new();

    /// <summary>表格视图 · 标注。</summary>
    public BulkObservableCollection<Clipping> ClipTable { get; } = new();

    /// <summary>表格视图 · 生词。</summary>
    public BulkObservableCollection<Lookup> LookupTable { get; } = new();

    public IReadOnlyList<string> SearchTypes => TypeTextMap.SearchTypes;

    public string SearchText {
        get => _searchText;
        set { if (_searchText == value) return; _searchText = value; OnPropertyChanged(); ApplyFilter(); }
    }

    public string SearchType {
        get => _searchType;
        set { if (_searchType == value) return; _searchType = value; OnPropertyChanged(); ApplyFilter(); }
    }

    public string StatusText {
        get => _statusText;
        set { if (_statusText == value) return; _statusText = value; OnPropertyChanged(); }
    }

    public string DeviceStatus {
        get => _deviceStatus;
        set {
            if (_deviceStatus == value) return;
            _deviceStatus = value;
            OnPropertyChanged();
            // 设备已连接时提示里带盘符,所以文案变化也要带上提示一起刷新
            OnPropertyChanged(nameof(SyncToDeviceHint));
        }
    }

    public bool IsBusy {
        get => _isBusy;
        set {
            if (_isBusy == value) return;
            _isBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsProgressVisible));
        }
    }

    public bool IsProgressVisible => _isBusy;

    // —— 进度展示(取代此前的"跑马灯 + 读取中"占位) ——
    //
    // 设计要点:能算比例就给确定进度条(导入按「已处理 / 总条数」算),
    // 算不出才退化为不确定态;阶段文案由 VM 本地化(应用层只报结构化的 OperationStage)。

    private OperationProgress _progress = OperationProgress.At(OperationStage.None);
    private readonly IProgress<OperationProgress> _progressReporter;

    /// <summary>当前进度快照。</summary>
    public OperationProgress Progress {
        get => _progress;
        private set {
            _progress = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProgressStageText));
            OnPropertyChanged(nameof(ProgressDetailText));
            OnPropertyChanged(nameof(ProgressValue));
            OnPropertyChanged(nameof(IsProgressIndeterminate));
        }
    }

    /// <summary>供后台操作上报进度;<see cref="Progress{T}"/> 构造于 UI 线程,回调会自动回到 UI 线程。</summary>
    public IProgress<OperationProgress> ProgressReporter => _progressReporter;

    /// <summary>进度条是否为不确定态(无法估计比例)。</summary>
    public bool IsProgressIndeterminate => _progress.Fraction is null;

    /// <summary>确定进度的百分比(0..100),供 ProgressBar.Value 使用。</summary>
    public double ProgressValue => (_progress.Fraction ?? 0d) * 100d;

    /// <summary>阶段文案,如「正在导入标注」。</summary>
    public string ProgressStageText => _progress.Stage switch {
        // 操作已开始但处理器还没报出第一个阶段:用中性文案,避免与「正在读取文件…」撞车
        OperationStage.None => Strings.Ui_Progress_Starting,
        OperationStage.ReadingFile => Strings.Ui_Progress_ReadingFile,
        OperationStage.Parsing => Strings.Ui_Progress_Parsing,
        OperationStage.Preparing => Strings.Ui_Progress_Preparing,
        OperationStage.Writing => Strings.Ui_Progress_Writing,
        OperationStage.Reloading => Strings.Ui_Progress_Reloading,
        _ => Strings.Ui_Status_Reading
    };

    /// <summary>数量明细,如「3,200 / 5,680 条」;无数量时为空。</summary>
    public string ProgressDetailText => _progress.Total > 0
        ? $"{_progress.Current:N0} / {_progress.Total:N0}"
        : string.Empty;

    public bool IsDarkTheme {
        get => _isDarkTheme;
        set { if (_isDarkTheme == value) return; _isDarkTheme = value; OnPropertyChanged(); }
    }

    public bool SortDescending {
        get => _sortDescending;
        set {
            if (_sortDescending == value) return;
            _sortDescending = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SortLabel));
            ApplyFilter();
        }
    }

    public string SortLabel => _sortDescending ? Strings.Ui_Sort_TimeDesc : Strings.Ui_Sort_TimeAsc;

    /// <summary>0 = 标注,1 = 生词本。</summary>
    public int DomainIndex {
        get => _domainIndex;
        set {
            var next = value < 0 ? 0 : value;
            if (_domainIndex == next) return;
            _domainIndex = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsClipDomain));
            OnPropertyChanged(nameof(IsWordDomain));
            OnPropertyChanged(nameof(DomainTabClippingClass));
            OnPropertyChanged(nameof(DomainTabWordClass));
            OnPropertyChanged(nameof(ShowClipTable));
            OnPropertyChanged(nameof(ShowWordTable));
            SelectedNav = null;
            SelectedItem = null;
            RebuildNav();
        }
    }

    public bool IsClipDomain => _domainIndex == 0;
    public bool IsWordDomain => _domainIndex == 1;
    public string DomainTabClippingClass => IsClipDomain ? "active" : string.Empty;
    public string DomainTabWordClass => IsWordDomain ? "active" : string.Empty;

    public bool IsListMode {
        get => _isListMode;
        set {
            if (_isListMode == value) return;
            _isListMode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsTableMode));
            OnPropertyChanged(nameof(ShowList));
            OnPropertyChanged(nameof(ShowClipTable));
            OnPropertyChanged(nameof(ShowWordTable));
        }
    }

    public bool IsTableMode => !_isListMode;
    public bool ShowList => IsListMode;
    public bool ShowClipTable => IsTableMode && IsClipDomain;
    public bool ShowWordTable => IsTableMode && IsWordDomain;

    // —— 表格里"整列同值"的列 ——
    //
    // 左栏选中**某一本书**时,「书籍 / 作者」两列整列都是同一个值:白占 240px 宽度、
    // 把「内容」挤窄,每一行还在重复同一句话。生词表同理 —— 选中某个生词时
    // 「生词」与「词干」两列整列同值。
    //
    // 判据刻意取**表里的数据**而不是"左栏选了什么":
    //   · 回收站、以及"选中某本书后再看回收站"这类跨书视图同样会被正确处理,
    //     不必为每个视图补一条条件(左栏选中项与表内容本来就可能不同步);
    //   · 空表按"无冗余信息"处理 → 收起;
    //   · 表内容一变就重算,不会出现"换了视图列没跟着换"。
    //
    // 「生词」与「词干」**分开判**:两者通常一起同值,但并不必然 ——
    // 跨生词搜索时完全可能命中同一个词干的多个词形(beautiful / beautifully),
    // 那时「词干」列确实是废话,而「生词」列不是。硬绑在一起就会藏错。

    private bool _showClipBookColumns = true;
    private bool _showWordColumn = true;
    private bool _showStemColumn = true;

    /// <summary>标注表格是否显示「书籍 / 作者」两列(整列同值时不显示)。</summary>
    public bool ShowClipBookColumns => _showClipBookColumns;

    /// <summary>生词表格是否显示「生词」列(整列同值时不显示)。</summary>
    public bool ShowWordColumn => _showWordColumn;

    /// <summary>生词表格是否显示「词干」列(整列同值时不显示)。</summary>
    public bool ShowStemColumn => _showStemColumn;

    /// <summary>按当前表内容重算上面三个标志,变了才发通知。</summary>
    private void RefreshTableColumnRedundancy() {
        var showBookColumns = !AllSame(ClipTable, c => c.BookName);
        if (showBookColumns != _showClipBookColumns) {
            _showClipBookColumns = showBookColumns;
            OnPropertyChanged(nameof(ShowClipBookColumns));
        }

        var showWordColumn = !AllSame(LookupTable, l => l.Word);
        if (showWordColumn != _showWordColumn) {
            _showWordColumn = showWordColumn;
            OnPropertyChanged(nameof(ShowWordColumn));
        }

        var showStemColumn = !AllSame(LookupTable, l => l.Stem);
        if (showStemColumn != _showStemColumn) {
            _showStemColumn = showStemColumn;
            OnPropertyChanged(nameof(ShowStemColumn));
        }
    }

    /// <summary>
    /// 表内所有行的键是否**完全相同**(空表 / 单行视为相同)。
    /// 早退在第一个不同的值上 —— 数千行的表通常比两行就返回。
    /// </summary>
    private static bool AllSame<T>(IReadOnlyList<T> rows, Func<T, string?> key) {
        if (rows.Count <= 1) return true;
        var first = key(rows[0]) ?? string.Empty;
        for (var i = 1; i < rows.Count; i++) {
            if (!string.Equals(first, key(rows[i]) ?? string.Empty, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    public NavItem? SelectedNav {
        get => _selectedNav;
        set {
            if (ReferenceEquals(_selectedNav, value)) return;
            _selectedNav = value;
            OnPropertyChanged();
            ApplyFilter();
        }
    }

    public ListItem? SelectedItem {
        get => _selectedItem;
        set {
            if (ReferenceEquals(_selectedItem, value)) return;
            _selectedItem = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedItem));
            // 分享图的可用性取自**选中行自己** ⇒ 换行必须一起通知
            // (绑定的计算属性不发通知,菜单项会永远停在初始状态 —— 这个坑本仓已踩过两次)。
            OnPropertyChanged(nameof(CanShareSelectedClipping));
            // 右键菜单的两条可用性判定取自**选中行自己** ⇒ 换行必须一起通知。
            // (这正是不久前刚踩过的坑:绑定的计算属性不发通知 ⇒ 菜单项永远停在初始状态。)
            NotifySelectedItemDerived();
            RebuildDetailFromListItem();
        }
    }

    /// <summary>
    /// 是否有**可操作的**选中项。
    ///
    /// 分组标题行**不算** —— 它不是记录,没有可删/可编辑/可复制的对象。
    /// 不排除的话,选中标题行再按「删除」会先弹一次确认框,用户确认后才报「未选择」:
    /// 一个毫无意义的对话框,而且用的是错误语气(2026-09-22 生词域切段时补上)。
    /// </summary>
    public bool HasSelectedItem => _selectedItem is { IsSectionHeader: false };

    /// <summary>
    /// 重建列表期间**抑制**"表格选中 → 列表选中"的回写(见 <see cref="SyncSelectionFromTable"/>)。
    ///
    /// 重建时两处选中由重建方法落定,且**取值同源**(表格侧跟随 <c>SelectedItem</c>,见
    /// RebuildClippings / RebuildLookups 内注释)—— 不再有"表格把列表拉回第一行"的问题。
    /// 抑制保留:回写虽是同值空转,却会再走一遍详情构建;更关键的是让"重建期间由
    /// SelectedItem 一侧负责建详情"的边界保持单一。用户点表格是另一回事:
    /// 那时不在重建中,回写照常发生。
    /// </summary>
    private bool _suppressTableSelectionSync;

    /// <summary>表格模式 · 标注选中行。</summary>
    public Clipping? SelectedClipTable {
        get => _selectedClipTable;
        set {
            if (ReferenceEquals(_selectedClipTable, value)) return;
            _selectedClipTable = value;
            OnPropertyChanged();
            if (_selectedClipTable != null && IsClipDomain) {
                Detail = BuildClippingDetail(_selectedClipTable);
                SyncSelectionFromTable(_selectedClipTable, null);
            }
        }
    }

    /// <summary>表格模式 · 生词选中行。</summary>
    public Lookup? SelectedLookupTable {
        get => _selectedLookupTable;
        set {
            if (ReferenceEquals(_selectedLookupTable, value)) return;
            _selectedLookupTable = value;
            OnPropertyChanged();
            if (_selectedLookupTable != null && IsWordDomain) {
                ShowVocabDetail(_selectedLookupTable);
                SyncSelectionFromTable(null, _selectedLookupTable);
            }
        }
    }

    /// <summary>
    /// 表格的选中 → 回写到**列表的**选中(<c>_selectedItem</c>)。
    ///
    /// 为什么必须有这一步:删除 / 重命名书籍 / 重命名生词 / 编辑标注 / 分享图
    /// **一律只读 <c>_selectedItem</c>**(列表的选中行),而两个 DataGrid 各有自己的选中项。
    /// 表格模式下列表是隐藏的,用户**根本改不了** <c>_selectedItem</c> ⇒
    /// 在表格里点第 4 行、右键「删除」,删掉的是列表里选中的那一行(重建后通常是第一行);
    /// 而详情面板显示的却是表格里那一行 —— **看到 A、操作作用在 B**。
    /// 2026-09-23 无头实测复现:表格点 seedk3,库里 seedk0 被删,且不报错。
    ///
    /// 按**实体引用**回找列表项即可:三处用的是同一批实例
    /// (<c>RebuildClippings</c> 把同一组 Clipping 分别塞进 <c>Items</c> 与 <c>ClipTable</c>),
    /// 所以这里只做引用比较 —— 不碰内容、不新建对象、不改顺序。
    /// 走 <see cref="SelectedItem"/> 的 setter 而不是直接改字段:右栏详情与各菜单的可用性
    /// 都挂在那条 setter 的通知上(直接改字段会静默漏掉它们,本仓踩过两次)。
    /// </summary>
    private void SyncSelectionFromTable(Clipping? clip, Lookup? lookup) {
        if (_suppressTableSelectionSync) return;

        var match = Items.FirstOrDefault(i => clip is not null
            ? ReferenceEquals(i.Clipping, clip)
            : ReferenceEquals(i.Lookup, lookup));
        if (match is not null) {
            SelectedItem = match;
        }
    }

    public DetailModel Detail {
        get => _detail;
        private set { _detail = value; OnPropertyChanged(); }
    }

    // —— 左栏分区标题 / 计数 ——
    public string NavSectionTitle => IsClipDomain ? Strings.Books : Strings.Ui_Nav_Words;
    public int NavSectionCount => IsClipDomain ? BookCount : WordCount;

    // —— 主区标题 ——
    //
    // 回收站优先:它不是"某本书的列表"(内容跨书),左栏那个节点名放这里就是撒谎。
    // 进入/离开回收站时由 IsRecycleBinView 的 setter 一并通知本属性。
    public string HeaderTitle => IsRecycleBinView
        ? Strings.Ui_Nav_RecycleBin
        : _selectedNav is { IsAll: false } nav
            ? nav.Name
            : (IsClipDomain ? Strings.Ui_Header_AllClippings : Strings.Ui_Header_AllWords);

    // 生词域要**只数查询行**:中栏切段后 Items 里混着标题行与标注行,
    // 直接数 Count 会把「1 条查询」说成「22 条查询」。
    public string HeaderSubtitle => IsClipDomain
        ? string.Format(CultureInfo.CurrentCulture, Strings.Ui_Text_ClippingCount, Items.Count)
        : string.Format(CultureInfo.CurrentCulture, Strings.Ui_Text_LookupCount, Items.Count(i => i.Lookup != null));

    // —— 状态栏 ——
    public int BookCount => _allClippings.Select(c => c.BookName).Where(b => !string.IsNullOrWhiteSpace(b)).Distinct().Count();
    public int ClipCount => _allClippings.Count;
    public int WordCount => _distinctWordCount;
    public int LookupCount => _allLookups.Count;

    /// <summary>库内是否有标注数据 —— 清理/清空前是否需要提示或确认(对齐原版的 Count 判断)。</summary>
    public bool HasClippingData => _allClippings.Count > 0;

    /// <summary>库内是否有生词数据(生词或查询任一有内容)。</summary>
    public bool HasVocabularyData => _allLookups.Count > 0 || _allVocabs.Count > 0;

    /// <summary>
    /// 库内是否有任意数据(标注 ∪ 生词)。备份 / 统计 / 清空作用于**整库**,
    /// 门禁必须用它 —— 只用标注判断会把「只导入了 vocab.db」的用户挡在门外。
    /// </summary>
    public bool HasAnyData => HasClippingData || HasVocabularyData;

    /// <summary>已删除 = 原始标注行 − 当前标注(与原版 GetStatusText 口径一致)。</summary>
    public int DeletedCount => Math.Max(0, _originLineCount - _allClippings.Count);

    public string StatusLeft => IsClipDomain
        ? string.Format(CultureInfo.CurrentCulture, Strings.Ui_Status_SummaryClippings, BookCount, ClipCount, DeletedCount)
        : string.Format(CultureInfo.CurrentCulture, Strings.Ui_Status_SummaryVocab, WordCount, LookupCount);

    /// <summary>
    /// 启动流程 —— 严格对齐原 WinForms 版 <c>FrmMain</c> 构造函数里的数据库生命周期:
    /// <list type="number">
    ///   <item>库路径固定为 <c>&lt;当前目录&gt;/KM2.dat</c>(原版即如此,没有库选择器);</item>
    ///   <item>文件不存在则用 <c>DatabaseHelper.CreateDatabase</c> 自动建库,失败则报错并退出;</item>
    ///   <item><b>前向保护</b>:库的 schema 版本高于本程序支持的版本 → 拒绝打开(硬失败,不是警告);</item>
    ///   <item>执行一次幂等的 <c>MigrateSchemaIfNeeded</c>,把老库(v0)升到当前 schema 版本(失败仅告警);</item>
    ///   <item>执行一次幂等的 <c>MigrateLookupsSchemaIfNeeded</c>(失败仅告警,不中断);</item>
    ///   <item>执行一次幂等的 <c>EnsureSoftDeleteSchemaIfNeeded</c>,补软删除列与 import_batches 表
    ///     (失败或列仍缺失 → <b>硬失败拒绝打开</b>:半迁移库写路径全挂,见后置条件验证);</item>
    ///   <item>执行一次幂等的 <c>EnsureIndexesIfNeeded</c>,给老库补上查询索引(失败仅告警)。</item>
    /// </list>
    /// 建库失败由视图层弹错误框并退出(原版为 <c>Environment.Exit(0)</c>)——VM 不碰 UI。
    /// </summary>
    /// <returns>
    /// <c>Fatal</c> = 建库失败、库版本过新,或软删除迁移验证失败(原版会错误框 + 退出);<c>Ok</c> = 库已成功打开;
    /// <c>Error</c> 为消息(失败时)。
    /// </returns>
    public async Task<(bool Fatal, bool Ok, string Error)> PrepareDatabaseAsync() {
        var databasePath = AppPaths.DatabasePath;

        if (!File.Exists(databasePath)) {
            if (!DatabaseHelper.CreateDatabase(databasePath, out var exception)) {
                return (true, false, MessageHelper.ToUserMessage(exception));
            }
        }

        // 前向保护:库版本高于本程序支持的版本 → 拒绝打开(照常写入可能损坏更新的 schema)。
        // 判定放在迁移之前、且在「迁移失败仅告警」的 try 之外 —— 它是硬失败,不能被降级成警告。
        // 新库刚由 CreateDatabase 建成 v1,所以这段对新建库不会触发。
        var schemaVersion = DatabaseHelper.GetSchemaVersion(databasePath);
        if (schemaVersion > DatabaseHelper.CurrentSchemaVersion) {
            FatalTitle = Strings.Error_Database_TooNew;
            return (true, false, string.Format(CultureInfo.CurrentCulture,
                Strings.Database_TooNew_Message, schemaVersion));
        }

        try {
            // 迁移 / 补索引是**同步**文件 IO:大库上建索引可达秒级。本方法由 MainWindow.OnOpened
            // 在 **UI 线程**调用,此前这几步在 await OpenDatabaseAsync 之前同步跑,会冻结启动界面。
            // 放进 Task.Run 后台执行(失败仅告警的语义不变)。
            // 这几个 DatabaseHelper 方法各自开连接、不共享可变状态,后台执行安全;await 之后
            // 续体会回到 UI 线程,下面的 MigrationWarning 赋值/通知仍在 UI 线程上。
            // 再经 MigrationGate 串行化:后台化之后 UI 在迁移期间可交互,若此时切语言,重建出的新窗口
            // 会再跑一次本方法 —— 两段迁移不能并发操作同一个库(见 MigrationGate 注释)。
            await MigrationGate.RunAsync(() => Task.Run(() => {
                DatabaseHelper.MigrateSchemaIfNeeded(databasePath);
                DatabaseHelper.MigrateLookupsSchemaIfNeeded(databasePath);
                // 软删除列 + import_batches 表(就地演进第一步)。必须在 MigrateLookupsSchemaIfNeeded 之后:
                // 那个旧迁移重建 lookups 时用老的 5 列脚本,会抹掉 deleted_at/origin_batch。
                DatabaseHelper.EnsureSoftDeleteSchemaIfNeeded(databasePath);
                // #10:纯加表，旧库也必须保留改名后的来源匹配关系。
                DatabaseHelper.EnsureBookNameMappingsSchemaIfNeeded(databasePath);
                // 老库补建查询索引(clippings 复合索引、vocab.word_key;幂等,新建的库已由建库脚本带上)。
                DatabaseHelper.EnsureIndexesIfNeeded(databasePath);
            }));
        } catch (Exception ex) {
            // 原版此处只弹一个警告框,不阻断启动
            MigrationWarning = MessageHelper.ToUserMessage(ex, Strings.Error_DatabaseAccess);
            OnPropertyChanged(nameof(MigrationWarning));
        }

        // 迁移后置条件验证:软删除两列必须真的补上了。此前"失败仅告警继续"在软删除改造后
        // 不再安全 —— 仓储只有**读**路径按列分支(能读),**写**路径(插入/编辑/删除/词频)
        // 会直接 no such column,半迁移库"能打开、看得见,却什么都写不了",用户只撞得到
        // 含糊的 SQLite 报错。表在、列缺 = 明确的迁移失败 → 按 Fatal 拒绝打开并说清成因,
        // 修复(磁盘/占用)后重启即可(迁移按列探测幂等,重跑安全)。
        // 缺表 / 读不出等其他形态返回 false,不归这里管 —— 交由既有的缺表提示与
        // "库打不开"错误框按原样接手,免得把"结构损坏"误诊成"迁移失败"。
        if (DatabaseHelper.NeedsSoftDeleteColumns(databasePath)) {
            FatalTitle = Strings.Error_Database_Migration_Failed;
            var detail = string.IsNullOrEmpty(MigrationWarning) ? string.Empty : Environment.NewLine + MigrationWarning;
            return (true, false, Strings.Database_Migration_Failed_Message + detail);
        }

        await OpenDatabaseAsync(databasePath);
        // 原版对「库打不开」不退出:弹错误框,界面继续(数据为空)。
        return (false, HasSession, HasSession ? string.Empty : StatusText);
    }

    /// <summary>schema 迁移失败的告警文案(空表示无告警);由视图层弹一次提示。</summary>
    public string MigrationWarning { get; private set; } = string.Empty;

    /// <summary>
    /// <c>Fatal</c> 时的错误标题(空表示沿用既有的「创建数据库失败」)。
    /// </summary>
    /// <remarks>
    /// 视图层 <c>MainWindow.axaml.cs</c> 的 fatal 分支此前把标题硬编码为
    /// <c>Strings.Create_Database_Failed</c>,但 fatal 现在有**三种**成因 —— 建库失败、库版本过新、
    /// 软删除迁移验证失败。后两者若也弹「创建数据库失败」就语义不符,故把标题做成可覆写的属性;
    /// 为空时视图层完全保持原行为,于是既有的「建库失败」路径弹框内容一个字符都不变。
    /// </remarks>
    public string FatalTitle { get; private set; } = string.Empty;

    /// <summary>持久化主题选择。</summary>
    public void PersistTheme(bool dark) {
        if (Settings is not { } settings) return;
        settings.Theme = dark ? "dark" : "light";
        settings.Save();
    }


    /// <summary>持久化语言选择并立即应用文化。</summary>
    public void PersistLanguage(string language) {
        if (Settings is not { } settings) return;
        settings.Language = language;
        settings.ApplyCulture();
        settings.Save();
    }

    /// <summary>
    /// 打开指定库。**注意:不再做 schema 预校验** —— 原版没有这层发明,
    /// 库损坏时就是让异常发生,由调用方(视图层)按原版方式弹错误框。
    /// 失败时必须把会话清干净,否则 <c>HasSession</c> 会说谎,后续刷新会在坏会话上重演异常。
    /// </summary>
    /// <summary>
    /// 释放当前数据库会话。主窗口被重建(切换语言)时,旧 VM 会连同窗口一起被丢弃 ——
    /// 但 <c>DatabaseSession</c> 持有 DeviceManager 等资源,**必须显式释放**,
    /// 否则每次切换语言都会泄漏一份会话(调用方见 MainWindow.TryRebuildWindow)。
    /// </summary>
    public void ReleaseSession() {
        _session?.Dispose();
        _session = null;
        NotifySessionStateChanged();
    }

    /// <summary>
    /// 会话建立 / 释放时统一发通知。
    /// <c>SyncToDeviceHint</c> 同样依赖"会话是否存在",合在一处发就**不会漏** ——
    /// 每个调用点各写两行 <c>OnPropertyChanged</c> 的写法,再加一个依赖项时必然漏掉某处。
    /// </summary>
    private void NotifySessionStateChanged() {
        OnPropertyChanged(nameof(HasSession));
        OnPropertyChanged(nameof(Session));
        OnPropertyChanged(nameof(SyncToDeviceHint));
    }

    public async Task OpenDatabaseAsync(string path) {
        if (IsBusy) return;
        if (!File.Exists(path)) {
            StatusText = string.Format(CultureInfo.CurrentCulture, Strings.Ui_Status_FileNotFound, path);
            return;
        }

        IsBusy = true;
        StatusText = Strings.Ui_Status_Loading;
        ResetCollections();

        try {
            _session?.Dispose();
            _session = new DatabaseSession(path);
            NotifySessionStateChanged();

            var elapsedMs = await Task.Run(ReloadFromSession);
            RebuildNav();
            StatusText = $"{Path.GetFileName(path)} · {_allClippings.Count:N0} / {_allLookups.Count:N0} ({elapsedMs} ms)";
        } catch (Exception ex) {
            // 打开失败必须把会话清干净:否则 _session 非 null 会让 HasSession 说谎,
            // 后续任何刷新/导入都会在一个坏会话上重演同一个异常。
            _session?.Dispose();
            _session = null;
            ResetCollections();
            NotifySessionStateChanged();
            // 结构损坏(库里缺表 —— 版本号说"已是最新"但表不全、或文件被外部工具改过)时,
            // 给一条用户看得懂、能照着做的提示;其余情况沿用原文(含 SQLite 错误号与表名,
            // 那是给开发者看的)。**只读识别,不修补**:补出来的是空表、原数据已丢,
            // 要不要修由用户决定(见 issue #148)。
            if (DatabaseHelper.TryDescribeMissingTables(path, out var missingTables)) {
                // 分隔符走资源键而不用 CultureInfo.TextInfo.ListSeparator:后者对 zh-CN 给的是半角逗号,
                // 与仓库既定的「中文全角标点」口径(见 #136)不符。
                var names = string.Join(Strings.Ui_Text_ListSeparator, missingTables);
                StatusText = string.Format(CultureInfo.CurrentCulture,
                    Strings.Ui_Status_OpenFailed_SchemaIncomplete, names);
                KindleMate2.Shared.Diagnostics.AppLog.Write(
                    $"[OpenDatabase] 数据库结构不完整,缺失的表: {names}");
            } else {
                StatusText = string.Format(CultureInfo.CurrentCulture, Strings.Ui_Status_OpenFailed,
                    MessageHelper.Describe(ex, Strings.Error_DatabaseAccess));
            }
            // 这里刻意吞掉异常(不向上抛),因此必须自己留痕:否则该错误只会短暂出现在状态栏,
            // 用户切走就再无从查起。WinExe 下 Console.WriteLine 无处可去,走文件日志。
            KindleMate2.Shared.Diagnostics.AppLog.Write(ex);
        } finally {
            IsBusy = false;
            NotifyCountsChanged();
        }
    }

    /// <summary>从当前会话重新装载全部数据(打开库 / 导入 / 维护 / 删除后)。须在后台线程调用。</summary>
    private long ReloadFromSession() {
        // 经 Strings 资源取文案:此前硬编码中文,一旦这条异常被 Ui_Status_OpenFailed 格式串
        // 带进状态栏,英文界面下就会漏出中文。
        var session = _session ?? throw new UserFacingException(Strings.Ui_Status_DatabaseNotOpen);
        var stopwatch = Stopwatch.StartNew();
        _allClippings = session.ClippingRepository.GetAll();
        _allLookups = session.LookupRepository.GetAll();
        _allVocabs = session.VocabRepository.GetAll();
        _originLineCount = session.OriginalClippingLineRepository.GetAll().Count;
        IndexVocabs();
        IndexNoteHighlights();
        EnrichLookups();
        stopwatch.Stop();
        return stopwatch.ElapsedMilliseconds;
    }

    /// <summary>重新装载数据并刷新界面(不改变当前库)。</summary>
    public async Task ReloadAsync() {
        if (!HasSession || IsBusy) return;
        var previous = _selectedNav is { IsAll: false } nav ? nav.Key : null;
        IsBusy = true;
        try {
            await Task.Run(ReloadFromSession);
            RebuildNav();
            RestoreSelection(previous);
        } catch (Exception ex) {
            // 这里必须捕获:ReloadAsync 由 async void 事件处理器调用,
            // 异常逃逸会直接击穿到 UI 层导致进程崩溃(库被删除/损坏时很容易触发)。
            StatusText = string.Format(CultureInfo.CurrentCulture, Strings.Ui_Status_OpenFailed,
                MessageHelper.ToUserMessage(ex, Strings.Error_DatabaseAccess));
        } finally {
            IsBusy = false;
            NotifyCounts();
        }
    }

    private void RestoreSelection(string? previousKey) {
        if (string.IsNullOrEmpty(previousKey)) return;
        var match = NavItems.FirstOrDefault(n => !n.IsAll && string.Equals(n.Key, previousKey, StringComparison.Ordinal));
        if (match != null) SelectedNav = match;
    }

    /// <summary>
    /// 「计数类」派生属性**一起**通知 —— 必须成对,别只发其中一个。
    ///
    /// <see cref="StatusLeft"/> 的正文里嵌着 <see cref="DeletedCount"/>,但两者是**各自独立**的绑定源:
    /// 只通知前者,状态栏会更新,而左栏那个「回收站 N」会**永远停在初始值 0** ——
    /// 它只在 DataContext 赋值那一刻求过一次值,而那时数据还没装进来(2026-09-22 实测症状:
    /// 状态栏显示「已删除 604 条」,左栏却一直是 0)。所以凡是要通知 StatusLeft 的地方,一律走这里。
    /// </summary>
    private void NotifyCountsChanged() {
        OnPropertyChanged(nameof(StatusLeft));
        OnPropertyChanged(nameof(DeletedCount));
    }

    private void NotifyCounts() {
        NotifyCountsChanged();
        OnPropertyChanged(nameof(NavSectionCount));
    }

    /// <summary>操作反馈类型 —— 决定视图层弹哪种对话框(严格对齐原版)。</summary>
    public enum FeedbackKind {
        /// <summary>不弹窗。原版有大量静默分支(如导出失败、用户取消),不得擅自补提示。</summary>
        Silent,

        /// <summary>单按钮提示框,对应原版 <c>MessageBox(..., OK)</c>。</summary>
        Info,

        /// <summary>是/否追问,选「是」后打开资源管理器 —— 对应原版
        /// <c>Export_Successful / Backup_Successful</c> 后拼接 <c>Open_Folder</c> 的 YesNo 框。</summary>
        OpenFolderPrompt
    }

    /// <summary>
    /// 一次写操作的结果。语义对齐原版 <c>RunBackgroundTask</c>:
    /// 操作返回的字符串即成功提示正文;返回空串视为失败;抛异常视为失败(详情为异常消息)。
    /// </summary>
    public readonly record struct OperationResult(bool Ok, string Title, string Message,
        FeedbackKind Kind = FeedbackKind.Info, string FolderToOpen = "") {
        /// <summary>原版的静默分支:什么都不弹。</summary>
        public static OperationResult Silent => new(false, string.Empty, string.Empty, FeedbackKind.Silent);
    }

    /// <summary>
    /// 统一的写操作执行壳。**不弹窗** —— 按原版 <c>RunBackgroundTask</c> 的语义把结果交回视图层:
    /// <list type="bullet">
    ///   <item>返回非空串 → 成功,该串就是成功框正文(标题 = <paramref name="successTitle"/>);</item>
    ///   <item>返回空串 → 失败,弹一个「只有标题」的错误框(标题=正文=<paramref name="failureTitle"/>);</item>
    ///   <item>抛异常 → 失败,正文 = <c>failureTitle + 换行 + 异常消息</c>。</item>
    /// </list>
    /// 注意:成功与否**靠返回串是否为空判定**,不是靠 bool —— 这是原版的既定契约,不要"改进"。
    /// </summary>
    private async Task<OperationResult> RunOperationAsync(Func<string> operation, bool reload,
        string successTitle, string failureTitle, bool silentOnSuccess = false, int restoreRowIndex = -1) {
        if (_session == null) {
            return new OperationResult(false, failureTitle, failureTitle);
        }
        if (IsBusy) return OperationResult.Silent;

        var previous = _selectedNav is { IsAll: false } nav ? nav.Key : null;
        IsBusy = true;
        Progress = OperationProgress.At(OperationStage.None);
        // 只有**行级删除**才带索引(见 DeleteSelectedAsync);左栏删整本书/整个词不带 ——
        // 那时列表内容本来就整体换掉了,还原索引没有意义。
        // 置位要覆盖**整个操作期间**,而不是只给某一次重建:重载后 RebuildNav 与 RestoreSelection
        // 会各触发一次 ApplyFilter,两次重建都得按同一个索引选行,否则第二次又退回第一条。
        _pendingRestoreRowIndex = restoreRowIndex;
        try {
            var result = await Task.Run(operation);
            if (reload) {
                Progress = OperationProgress.At(OperationStage.Reloading);
                await Task.Run(ReloadFromSession);
                RebuildNav();
                RestoreSelection(previous);
            }
            return string.IsNullOrWhiteSpace(result)
                ? new OperationResult(false, failureTitle, failureTitle)
                : silentOnSuccess
                    // 操作成功但原版不弹窗(如删除):仍如实标记 Ok=true,只是 Kind=Silent
                    ? new OperationResult(true, string.Empty, string.Empty, FeedbackKind.Silent)
                    : new OperationResult(true, successTitle, result);
        } catch (Exception ex) {
            return new OperationResult(false, failureTitle, MessageHelper.BuildMessage(failureTitle, ex));
        } finally {
            // 一次性:只在本次操作内有效,别让一次删除把行位置"粘"到之后每一次重建上
            // (否则用户之后改搜索词、切排序,列表都会莫名其妙停在当初那个索引)。
            _pendingRestoreRowIndex = -1;
            Progress = OperationProgress.At(OperationStage.None);
            IsBusy = false;
            NotifyCounts();
        }
    }

    // —— 导入 ——
    // 原版四路导入统一走 RunBackgroundTask(..., Strings.Successful, Strings.Import_Failed),
    // 成功正文即 ImportManager 的返回串。

    public Task<OperationResult> ImportKindleClippingsAsync(string path) =>
        RunOperationAsync(() => _session!.ImportManager.ImportKindleClippings(path, ProgressReporter), true,
            Strings.Successful, Strings.Import_Failed);

    /// <summary>
    /// 从设备导入(设备 → 库)—— 对齐原版 <c>ImportFromKindle</c>(FrmMain.cs:1272):
    /// ① 把设备上的 My Clippings.txt 与 vocab.db 取到 &lt;Backups&gt;/Imports/(文件名带时间戳,
    ///    既当备份也便于追溯);② 再走合并导入(标注 + 生词)。
    /// 成功标题 Successful、失败 Import_Failed;取文件失败时把异常抛出去,
    /// 由统一契约呈现「失败标题 + 异常详情」。
    /// </summary>
    public Task<OperationResult> ImportFromDeviceAsync() {
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        if (!session.DeviceManager.IsKindleConnected()) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_NoDevice));
        }

        var importDir = Path.Combine(session.BackupDirectory, AppConstants.ImportsPathName);
        var stamp = DateTime.Now.ToString(AppConstants.FileTimestampFormat, CultureInfo.InvariantCulture);
        var clippingsFile = Path.Combine(importDir, "MyClippings_" + stamp + FileExtension.TXT);
        var wordsFile = Path.Combine(importDir, "vocab_" + stamp + FileExtension.DB);

        return RunOperationAsync(() => {
            Directory.CreateDirectory(importDir);
            // 设备→本地这一步此前完全没有进度(整文件传输,大库上有可感知耗时),现在按「第几个文件」上报
            if (!session.DeviceManager.ImportFilesFromDevice(clippingsFile, wordsFile, out var failure, ProgressReporter)) {
                throw failure ?? new UserFacingException(Strings.Import_Failed);
            }
            return session.ImportManager.Import(clippingsFile, wordsFile, ProgressReporter);
        }, true, Strings.Successful, Strings.Import_Failed);
    }

    public Task<OperationResult> ImportKindleWordsAsync(string path) =>
        RunOperationAsync(() => _session!.ImportManager.ImportKindleWords(path, ProgressReporter), true,
            Strings.Successful, Strings.Import_Failed);

    public Task<OperationResult> ImportKmDatabaseAsync(string path) =>
        RunOperationAsync(() => _session!.ImportManager.ImportKmDatabase(path, ProgressReporter), true,
            Strings.Successful, Strings.Import_Failed);

    /// <summary>导入另一个 Kindle Mate 2 数据库(本程序自己的库格式)。</summary>
    public Task<OperationResult> ImportKm2DatabaseAsync(string path) =>
        RunOperationAsync(() => _session!.ImportManager.ImportKm2Database(path, ProgressReporter), true,
            Strings.Successful, Strings.Import_Failed);

    public Task<OperationResult> ImportKmateDatabaseAsync(string path) =>
        RunOperationAsync(() => _session!.ImportManager.ImportKmateDatabase(path, ProgressReporter), true,
            Strings.Successful, Strings.Import_Failed);

    // —— 导出 ——
    // 注:原版 MenuExportMd_Click 在导出失败时是 **完全静默**(直接 return,不弹任何窗);
    // 用户 2026-09-13 明确要求失败也要弹窗,故此处按用户要求返回失败结果 ——
    // 这是**有意偏离原版**的一处,已在提交说明中标注。

    public Task<OperationResult> ExportAllMarkdownAsync() {
        // 与写操作互斥:导入/清理持锁期间并行导出会撞 SQLITE_BUSY。连接串虽已统一带
        // 命令超时(DatabaseHelper.BuildConnectionString 的 Default Timeout),但那只让命令在锁上
        // 重试等待,长导入仍可能等超时后失败,还会被误报成「没有可导出的内容」。忙碌时静默让路。
        if (IsBusy) return Task.FromResult(OperationResult.Silent);
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        var exportDir = session.ExportDirectory;
        return Task.Run(() => {
            var clippingsOk = session.ExportManager.ExportClippingsToMarkdown();
            var vocabsOk = session.ExportManager.ExportVocabsToMarkdown();
            if (!clippingsOk || !vocabsOk) {
                return new OperationResult(false, Strings.Failed, Strings.Ui_Result_NothingToExport);
            }
            return new OperationResult(true, Strings.Successful,
                Strings.Export_Successful + Strings.Open_Folder,
                FeedbackKind.OpenFolderPrompt, exportDir);
        });
    }

    /// <summary>
    /// 导出标注 + 生词本为 CSV(Anki 可直接导入,#8)。
    /// <paramref name="includeDefinitions"/> 为 true 时生词会**联网**查释义(把生词发给有道),词多时稍慢;
    /// 为 false(默认)时完全离线,Definition 列留空。
    /// </summary>
    public Task<OperationResult> ExportAllCsvAsync(bool includeDefinitions = false) {
        // 与写操作互斥(理由同 ExportAllMarkdownAsync):导入/清理持锁期间并行导出会撞
        // SQLITE_BUSY(连接串的命令超时只提供等待窗口,长操作仍可能等超时失败)。忙碌时静默让路。
        if (IsBusy) return Task.FromResult(OperationResult.Silent);
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        var exportDir = session.ExportDirectory;
        return Task.Run(async () => {
            var clippingsOk = session.ExportManager.ExportClippingsToCsv();
            var vocabsOk = await session.ExportManager.ExportVocabsToCsvAsync(includeDefinitions)
                .ConfigureAwait(false);
            if (!clippingsOk || !vocabsOk) {
                return new OperationResult(false, Strings.Failed, Strings.Ui_Result_NothingToExport);
            }
            return new OperationResult(true, Strings.Successful,
                Strings.Export_Successful + Strings.Open_Folder,
                FeedbackKind.OpenFolderPrompt, exportDir);
        });
    }

    /// <summary>
    /// 导出标注 + 生词本为 JSON。
    /// </summary>
    /// <remarks>
    /// 为什么不塞进现有菜单:CSV 面向 Anki 这类"表格导入",JSON 面向脚本 / Obsidian 之类
    /// 的下游消费(后续 PR 会基于同一套中间模型再出 Markdown frontmatter),两者用途不重叠;
    /// 合并成一项只会把"我要哪种"变成一次额外的选择,且导出产物格式会变得不由文件名说了算。
    /// 两份文件共用上游中间模型,所以跳过 / 省略的口径与 CSV **大体**一致;唯一**刻意差异**是
    /// <c>page</c> 键 —— CSV 列结构固定,<c>PageNumber = 0</c> 只能写 <c>"0"</c>;JSON 键可省,
    /// <c>&lt;= 0</c> 时整个省略(下游不会把 <c>"0"</c> 误当成「第 0 页」)。
    /// 别据此认为两格式逐字段可对齐,<c>stem</c> 的补齐口径目前也不一致(见 ExportManager.FillStemsFromVocabs)。
    /// </remarks>
    public Task<OperationResult> ExportAllJsonAsync() {
        // 与写操作互斥(理由同 ExportAllMarkdownAsync):导入/清理持锁期间并行导出会撞
        // SQLITE_BUSY(连接串的命令超时只提供等待窗口,长操作仍可能等超时失败)。忙碌时静默让路。
        if (IsBusy) return Task.FromResult(OperationResult.Silent);
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        var exportDir = session.ExportDirectory;
        return Task.Run(() => {
            var clippingsOk = session.ExportManager.ExportClippingsToJson();
            var vocabsOk = session.ExportManager.ExportVocabsToJson();
            if (!clippingsOk || !vocabsOk) {
                return new OperationResult(false, Strings.Failed, Strings.Ui_Result_NothingToExport);
            }
            return new OperationResult(true, Strings.Successful,
                Strings.Export_Successful + Strings.Open_Folder,
                FeedbackKind.OpenFolderPrompt, exportDir);
        });
    }

    /// <summary>
    /// 导出标注 + 生词为一份**可直接放进 Obsidian vault** 的目录(<c>Exports/Obsidian/</c>)。
    /// </summary>
    /// <remarks>
    /// 与 CSV / JSON 并列的独立入口:Obsidian 要的是一套"双链 + frontmatter"的目录结构,而不是
    /// 单份扁平文件,消费方式与另外三者都不同,合并只会让产物形态不由菜单项说得清。
    /// 拼装全部基于同一份中间模型(见 <c>ExportManager.ExportObsidianVault</c>),故分组 / 省略口径与 JSON 一致。
    /// </remarks>
    public Task<OperationResult> ExportObsidianAsync() {
        // 与写操作互斥(理由同 ExportAllMarkdownAsync):导入/清理持锁期间并行导出会撞
        // SQLITE_BUSY(连接串的命令超时只提供等待窗口,长操作仍可能等超时失败)。忙碌时静默让路。
        if (IsBusy) return Task.FromResult(OperationResult.Silent);
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        var exportDir = session.ExportDirectory;
        return Task.Run(() => {
            if (!session.ExportManager.ExportObsidianVault()) {
                return new OperationResult(false, Strings.Failed, Strings.Ui_Result_NothingToExport);
            }
            return new OperationResult(true, Strings.Successful,
                Strings.Export_Successful + Strings.Open_Folder,
                FeedbackKind.OpenFolderPrompt, exportDir);
        });
    }

    /// <summary>
    /// 导出生词为一份**可直接导入 Anki 的牌组**(<c>Vocabs.apkg</c>)。
    /// </summary>
    /// <remarks>
    /// 与 CSV / JSON / Obsidian 并列的独立入口:产物是 Anki 自己的二进制牌组格式(内含 SQLite),
    /// 消费方式与前三者都不同(拖进 Anki 即可,不必手工映射字段),合并只会让产物形态说不清。
    /// **默认离线**:释义字段留空由用户自己填 —— 联网查释义会把全部生词发给第三方,不放进这个入口。
    /// </remarks>
    public Task<OperationResult> ExportAnkiDeckAsync() {
        // 与写操作互斥(理由同 ExportAllMarkdownAsync):导入/清理持锁期间并行导出会撞
        // SQLITE_BUSY(连接串的命令超时只提供等待窗口,长操作仍可能等超时失败)。忙碌时静默让路。
        if (IsBusy) return Task.FromResult(OperationResult.Silent);
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        var exportDir = session.ExportDirectory;
        return Task.Run(async () => {
            // 与菜单一致:离线导出(includeDefinitions: false),不发起任何网络请求。
            if (!await session.ExportManager.ExportVocabsToAnkiDeckAsync(includeDefinitions: false)
                    .ConfigureAwait(false)) {
                return new OperationResult(false, Strings.Failed, Strings.Ui_Result_NothingToExport);
            }
            return new OperationResult(true, Strings.Successful,
                Strings.Export_Successful + Strings.Open_Folder,
                FeedbackKind.OpenFolderPrompt, exportDir);
        });
    }

    /// <summary>导出当前选中书籍的标注(原版 MenuBooksExport_Click 的书页分支)。</summary>
    public Task<OperationResult> ExportCurrentBookMarkdownAsync() {
        // 忙碌期与写操作互斥,理由见 ExportAllMarkdownAsync。
        if (IsBusy) return Task.FromResult(OperationResult.Silent);
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        var book = _selectedNav is { IsAll: false } nav ? nav.Key : string.Empty;
        var exportDir = session.ExportDirectory;
        return Task.Run(() => {
            if (!session.ExportManager.ExportClippingsToMarkdown(book)) {
                return new OperationResult(false, Strings.Failed, Strings.Ui_Result_NothingToExport);
            }
            return new OperationResult(true, Strings.Successful,
                Strings.Export_Successful + Strings.Open_Folder,
                FeedbackKind.OpenFolderPrompt, exportDir);
        });
    }

    // —— 维护 ——

    /// <summary>
    /// 备份数据库。严格对齐原版 <c>MenuBackup_Click</c>:
    /// 先无条件执行一次库文件备份(无提示)→ 无标注数据则提示「没有数据可备份」→
    /// 否则 <c>BackupClippings</c>,成功弹「备份完成! 需要打开文件夹吗?」(选是打开 Backups 目录),
    /// 失败弹 <c>Backup_Clippings_Failed</c> 错误框。
    /// </summary>
    public Task<OperationResult> BackupDatabaseAsync() {
        // 忙碌期与写操作互斥(备份要 VACUUM INTO 读一致快照,与导入抢锁同样会失败)。
        if (IsBusy) return Task.FromResult(OperationResult.Silent);
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        if (!HasAnyData) {
            return Task.FromResult(new OperationResult(false, Strings.Prompt, Strings.No_Data_To_Backup));
        }
        var hasClippings = HasClippingData;
        return Task.Run(() => {
            // 提示"打开文件夹"要指向**备份真正落地的那个目录**(session 的),而不是当前目录下的
            // Backups —— 用户从文件对话框打开了别处的库时,两者不是同一个地方。
            var backupPath = session.BackupDirectory;
            session.ExportManager.BackupDatabase();

            // 标注文本副本只在确有标注时产出;纯生词库也应能完成数据库备份(不再报「无数据可备份」)。
            if (hasClippings && !session.ExportManager.BackupClippings(out var exception)) {
                return new OperationResult(false, Strings.Error,
                    MessageHelper.BuildMessage(Strings.Backup_Clippings_Failed, exception));
            }

            return new OperationResult(true, Strings.Successful,
                Strings.Backup_Successful + Strings.Open_Folder,
                FeedbackKind.OpenFolderPrompt, backupPath);
        });
    }

    // —— 维护数据库(2026-09-22:由「清理数据库」+「清洗标注文本」合并而来) ——
    //
    // 合并的理由:两件事本来就是**同一条流水线** —— 导入路径已经在跑
    // HandleClippings(内含清洗) → CleanDatabase(收尾清理),而导入结果文案也早就把
    // 「本次新增」与「收尾清理删除」分开展示。手动入口却拆成两个菜单项,名字只差一个字
    // (清理 / 清洗),用户既分不清该点哪个、也不知道先后。
    //
    // 顺序**固定为 清洗 → 清理**,不可颠倒:清洗把内容归一化(去掉首尾噪音标点)⇒
    // 两条原本"只差一个首部标点"的标注会变成**完全相同** ⇒ 成为清理眼里的重复项,
    // 而清理的规则是"内容相同则**两行都删**"。所以"改了什么"与"删了什么"必须一起预演 ——
    // ScanDatabaseMaintenance 就是先在内存里投影出清洗结果、再在投影上判重。
    //
    // 合并顺带修掉一个反差:此前「清理」(删空条目 + 判重删行 + VACUUM)只弹一句
    // "建议先备份",而「清洗」(只改标点、一条不删)反而**无条件**备份。现在统一为无条件备份。
    //
    // 清洗规则本体在 Shared/Clippings/ClippingCleanRules.cs(抽出去才有单测,
    // 测试工程不引用 Avalonia)。导入时也会自动走一遍 —— 挂在 HandleClippings 里。

    /// <summary>
    /// 只读预演:清洗会改哪些、清理会删哪些。不写任何东西。
    /// 返回 null 表示无会话 / 正忙 / 读库失败 —— 这几种对用户是同一件事:这次做不了。
    /// </summary>
    public Task<DatabaseMaintenancePlan?> PreviewMaintenanceAsync() {
        if (_session is not { } session || IsBusy) {
            return Task.FromResult<DatabaseMaintenancePlan?>(null);
        }
        return Task.Run(() => session.Km2DatabaseService.ScanDatabaseMaintenance(out var plan) ? plan : null);
    }

    /// <summary>
    /// 执行「维护数据库」:无条件备份 → 清洗 → 清理 → 落盘清单。
    ///
    /// **先备份再动**:清洗改字、清理删行,两者在应用内都没有撤销路径 ——
    /// 备份 + 落盘清单是唯一的回头路,所以备份不放进"可选"里。
    /// </summary>
    public Task<OperationResult> MaintainDatabaseAsync() {
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        if (_allClippings.Count <= 0) {
            return Task.FromResult(new OperationResult(false, Strings.Prompt, Strings.Database_Empty));
        }
        return RunOperationAsync(() => {
            session.ExportManager.BackupDatabase();

            // 执行前**重新**预演一次,而不是复用确认框那一份:清单要记录的是"这一遍到底动了什么",
            // 重算一遍才与紧随其后的两步同源。判重是 O(n) 分组 + 少量包含检查,相比后面的 VACUUM 可忽略。
            session.Km2DatabaseService.ScanDatabaseMaintenance(out var plan);

            // ① 清洗:只改首尾标点,一条都不删
            if (!session.Km2DatabaseService.CleanClippingTexts(out var cleaning, ProgressReporter)) {
                return string.Empty;
            }

            // ② 清理:删空条目 + 判重 + VACUUM。
            //    无事可做时 CleanDatabase 以哨兵值收场并返回 false —— 那是**正常结果**,不是失败。
            //    合并成一个入口后这条尤其要紧:"清洗有改动、清理无事可做"是最常见的情形。
            var cleaned = session.Km2DatabaseService.CleanDatabase(session.DatabasePath, out var cleanResult, ProgressReporter);
            if (!cleaned && !IsNoNeedCleaning(cleanResult)) {
                return string.Empty;
            }
            var countEmpty = cleanResult.TryGetValue(AppConstants.EmptyCount, out var e) ? e : "0";
            var countDuplicated = cleanResult.TryGetValue(AppConstants.DuplicatedCount, out var d) ? d : "0";

            // 清单文件**静默落盘**:正文里既不提它、也不报它的路径(2026-09-23 用户明确
            // "可以静默生成 log,但不要抛给用户")。此前那句末尾甩一个又长又深、在提示框里还**不可复制**的
            // 绝对路径,读起来像日志而不像给人看的结论。
            WriteMaintenanceManifest(session, cleaning, plan);

            var builder = new StringBuilder();
            builder.AppendLine(string.Format(CultureInfo.CurrentCulture,
                Strings.Ui_Maintenance_Result_Cleaned_Format, cleaning.ChangedCount, cleaning.Scanned));
            // 两项都是 0 时合成一句 —— "删除空条目 0 条、重复项 0 条" 这种逐项报零是清单腔,不是人话
            builder.AppendLine(HasCount(countEmpty) || HasCount(countDuplicated)
                ? string.Format(CultureInfo.CurrentCulture, Strings.Ui_Maintenance_Result_Deleted_Format,
                    countEmpty, countDuplicated)
                : Strings.Ui_Maintenance_Result_DeletedNone);
            if (cleaning.AllPunctuationCount > 0) {
                builder.AppendLine(string.Format(CultureInfo.CurrentCulture,
                    Strings.Ui_ClippingClean_Skipped_Format, cleaning.AllPunctuationCount));
            }
            return builder.ToString().TrimEnd();
        }, true, Strings.Ui_Menu_MaintainDatabase, Strings.Ui_Maintenance_Failed);
    }

    /// <summary>
    /// 「清理无事可做」的判据:<c>CleanDatabase</c> 在空条目与重复项都为 0 时会以
    /// <see cref="AppConstants.DatabaseNoNeedCleaning"/> 这个哨兵值收场并返回 false。
    /// 那是正常结果,不是失败 —— 别让它把整个维护报成失败。
    /// </summary>
    private static bool IsNoNeedCleaning(Dictionary<string, string> result) =>
        result.TryGetValue(AppConstants.Exception, out var message) &&
        string.Equals(message, AppConstants.DatabaseNoNeedCleaning, StringComparison.Ordinal);

    /// <summary>
    /// 维护结果里的计数是不是"真有东西"。**按字符串判断**,因为结果字典里的值可能不是裸数字
    /// (历史上就有格式化过的文本混进来,例如文件大小 "12 KB");
    /// **解析不出来时按"有"处理** —— 宁可多显示一行,也不能把"真删了东西"藏起来。
    /// </summary>
    private static bool HasCount(string value) => !int.TryParse(value.Trim(), out var count) || count > 0;

    /// <summary>
    /// 把这一遍动过的东西落成清单文件,返回文件路径(写失败返回空串)。
    ///
    /// ⚠️ **调用方不再把路径报给用户**(2026-09-23 用户明确:可以静默生成 log,但不要抛给用户)——
    /// 文件照写,位置就在备份目录,用户从「备份」那一侧自取;正文只给人看的结论。
    /// (返回路径保留,是因为自检与将来可能的"打开清单"入口要用。)
    ///
    /// 两段的来源刻意不同:清洗段用**执行结果**(真的写进库的才算数,与
    /// <c>CleanClippingTexts</c> 内部同源),清理段用**执行前的预演** ——
    /// <c>CleanDatabase</c> 只回报条数、不回报删了哪几行,键只能从预演里拿。
    ///
    /// 清单写失败**不该**让整个维护算失败 —— 数据那时已经改完了,报"维护失败"反而是谎话;
    /// 吞掉异常、只留日志。
    /// </summary>
    private static string WriteMaintenanceManifest(DatabaseSession session, ClippingCleanReport cleaning,
        DatabaseMaintenancePlan? plan) {
        try {
            Directory.CreateDirectory(session.BackupDirectory);
            // 格式与 culture 的约定集中在 AppConstants.FileTimestampFormat
            // ——当年这个坑是分头改的,现在只留一处说明。
            var stamp = DateTime.Now.ToString(AppConstants.FileTimestampFormat, CultureInfo.InvariantCulture);
            var path = Path.Combine(session.BackupDirectory, $"Maintenance_{stamp}.txt");

            var removals = plan?.Cleanup.Removals ?? [];
            var lines = new List<string> {
                $"# 维护数据库清单 {stamp}",
                $"# 清洗:扫描 {cleaning.Scanned} 条,改动 {cleaning.ChangedCount} 条,整条皆标点而跳过 {cleaning.AllPunctuationCount} 条",
                "#"
            };
            // 多行内容压成一行显示,否则一条标注就能把清单撑散;正文里的换行用 \n 记号代替。
            lines.AddRange(cleaning.Changes.Select(change =>
                $"--- 清洗 {change.BookName} | {change.Key}{Environment.NewLine}" +
                $"改前: {change.Before.Replace(Environment.NewLine, "\\n")}{Environment.NewLine}" +
                $"改后: {change.After.Replace(Environment.NewLine, "\\n")}"));

            // 删行比改字更需要留痕 —— 改错了还能看出改成了什么,删错了只剩一个键。
            lines.Add("#");
            lines.Add($"# 清理:删除 {removals.Count} 条(空条目 {plan?.Cleanup.EmptyCount ?? 0} / 重复项 {plan?.Cleanup.DuplicatedCount ?? 0})");
            lines.AddRange(removals.Select(removal =>
                $"--- 删除[{ReasonLabel(removal.Reason)}] {removal.BookName} | {removal.Key}{Environment.NewLine}" +
                $"内容: {removal.Content.Replace(Environment.NewLine, "\\n")}"));

            File.WriteAllLines(path, lines, new UTF8Encoding(false));
            return path;
        } catch (Exception e) {
            AppLog.Write(StringHelper.GetExceptionMessage(nameof(WriteMaintenanceManifest), e));
            return string.Empty;
        }
    }

    /// <summary>清单里的删除原因。清单正文本来就是中文(改前/改后),这里保持一致。</summary>
    private static string ReasonLabel(DatabaseCleanRemovalReason reason) =>
        reason == DatabaseCleanRemovalReason.Empty ? "空条目" : "重复项";

    /// <summary>
    /// 重建数据库 —— 原版成功正文为「解析 N 条标注,导入 M 条标注」,
    /// 成功标题 <c>Rebuild_Database</c>、失败标题 <c>Rebuild_Database + Failed</c>。
    /// </summary>
    public Task<OperationResult> RebuildDatabaseAsync() {
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        return RunOperationAsync(() => {
            // 重建先 DeleteAll 再重插、跨多个连接无事务,中途失败会留下空表/半表 ——
            // 与维护数据库一致,动手前先落一份保底备份(失败时至少能整库找回)。
            session.ExportManager.BackupDatabase();

            if (!session.Km2DatabaseService.RebuildDatabase(out var result)) {
                return string.Empty;
            }
            var parsedCount = result.TryGetValue(AppConstants.ParsedCount, out var p) ? p : "0";
            var insertedCount = result.TryGetValue(AppConstants.InsertedCount, out var i) ? i : "0";
            return Strings.Parsed_X + Strings.Space + parsedCount + Strings.Space + Strings.X_Clippings +
                   Strings.Symbol_Comma + Strings.Imported_X + Strings.Space + insertedCount +
                   Strings.Space + Strings.X_Clippings;
        }, true, Strings.Rebuild_Database, Strings.Rebuild_Database + Strings.Failed);
    }

    /// <summary>
    /// 清空全部数据 —— 原版 <c>MenuClear_Click</c>:库为空时提示「数据库为空」(标题 Prompt);
    /// 成功正文 <c>Data_Cleared</c>(标题 Successful)、失败 <c>Clear_Failed</c>。
    /// 确认框由视图层弹出。
    /// </summary>
    public Task<OperationResult> ClearAllDataAsync() {
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        if (!HasAnyData) {
            return Task.FromResult(new OperationResult(false, Strings.Prompt, Strings.Database_Empty));
        }
        return RunOperationAsync(() => {
            Directory.CreateDirectory(session.BackupDirectory);
            // 格式与 culture 的约定集中在 AppConstants.FileTimestampFormat ——
            // 清空前的这份保底备份读不出日期,用户就没法按名字找回来。
            var stamp = DateTime.Now.ToString(AppConstants.FileTimestampFormat, CultureInfo.InvariantCulture);
            var fileName = $"{Path.GetFileNameWithoutExtension(session.DatabasePath)}_{stamp}{Path.GetExtension(session.DatabasePath)}";
            // 走一致性快照(VACUUM INTO)而不是 File.Copy —— 理由见
            // DatabaseHelper.CreateConsistentSnapshot 的 remarks(为什么不用 File.Copy):
            // 直接复制库文件会在 rollback journal 下静默产出部分改写的文件、在 WAL 下丢掉最近提交,
            // 恰在这份"清空前的唯一保底备份"最需要可靠时,产出损坏或漏行的结果。
            // 这里刻意用 CreateConsistentSnapshot 而非 DatabaseHelper.BackupDatabase:后者的文件名
            // 带 `_backup_` 中缀,会与手动/维护备份混在同一层;保底备份沿用旧式
            // `<库名>_<时间戳><扩展名>` 命名(用户能按名字找回,也与 `_backup_` 备份一眼可分)。
            // 注:PruneBackups 只清理 Backups/OnExit(App.axaml.cs),根目录备份本就不在保留策略范围内。
            DatabaseHelper.CreateConsistentSnapshot(
                session.DatabasePath,
                Path.Combine(session.BackupDirectory, fileName),
                overwrite: true);
            return session.Km2DatabaseService.DeleteAllData() ? Strings.Data_Cleared : string.Empty;
        }, true, Strings.Successful, Strings.Clear_Failed);
    }

    // —— 删除 / 重命名 ——

    /// <summary>
    /// 删除左栏当前节点 —— 对齐原版 <c>DeleteNodes()</c>(FrmMain.cs:1019):
    /// 按当前页分发(标注页 → 书籍节点;生词页 → 生词节点)。
    /// 原版由两棵树的 **Delete 键** 与右键菜单「删除」触发。
    /// </summary>
    public Task<OperationResult> DeleteCurrentNavNodeAsync() {
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        if (_selectedNav is not { } nav) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_NoSelection));
        }
        return IsClipDomain ? DeleteBookNodeAsync(session, nav) : DeleteWordNodeAsync(session, nav);
    }

    /// <summary>
    /// 删除「全部标注」或某一本书的全部标注 —— 对齐原版 <c>DeleteBookNodes()</c>(FrmMain.cs:1032)。
    /// **成功不弹窗**(原版只有 deletedCount == 0 时才报 Delete_Failed)。
    /// ⚠️ **有意偏离原版**:原版此处会连 `original_clipping_lines` 一起删,本版**保留原始行**,
    /// 使被删条目进入回收站、可恢复(回收站功能见 GetDeletedOriginalLines/RestoreFromOriginalLine)。
    /// </summary>
    private Task<OperationResult> DeleteBookNodeAsync(DatabaseSession session, NavItem nav) {
        var bookName = nav.Key;
        return RunOperationAsync(() => {
            if (nav.IsAll) {
                session.ClippingService.DeleteAllClippings();
                return "-";
            }

            var clippings = session.ClippingService.GetClippingsByBookName(bookName);
            var deleted = 0;
            foreach (var clipping in clippings) {
                if (session.ClippingService.DeleteClipping(clipping.Key)) deleted++;
            }
            return deleted == 0 ? string.Empty : "-";
        }, true, string.Empty, Strings.Delete_Failed, silentOnSuccess: true);
    }

    /// <summary>
    /// 删除「全部生词」或某个词的全部查询 —— 对齐原版 <c>DeleteWordNodes()</c>(FrmMain.cs:1062)。
    /// 原版判定:仅当「删 Vocab」与「删 Lookup」**都失败**时才报 Delete_Failed;
    /// 且按 <c>Word</c> 找**第一个**匹配的 WordKey(原版行为,保持一致)。
    /// </summary>
    private Task<OperationResult> DeleteWordNodeAsync(DatabaseSession session, NavItem nav) {
        var word = nav.Key;
        return RunOperationAsync(() => {
            if (nav.IsAll) {
                session.VocabService.DeleteAllVocabs();
                return "-";
            }

            var wordKey = session.VocabService.GetAllVocabs()
                .FirstOrDefault(v => string.Equals(v.Word, word, StringComparison.Ordinal))?.WordKey;
            if (wordKey == null) return string.Empty;

            var vocabDeleted = session.VocabService.DeleteVocabByWordKey(wordKey);
            var lookupDeleted = session.LookupService.DeleteLookup(wordKey);
            if (vocabDeleted || lookupDeleted) {
                // 删词会连带删掉该词键下的全部查询行 ⇒ 重算词频,免得统计页停在旧值(同删除单条查询)。
                session.Km2DatabaseService.UpdateFrequency();
            }
            return vocabDeleted || lookupDeleted ? "-" : string.Empty;
        }, true, string.Empty, Strings.Delete_Failed, silentOnSuccess: true);
    }

    // —— 回收站(2026-09-13 新增;原版无此概念) ——
    //
    // 回收站 = 「原始行仍在、clippings 里已不存在」的条目,与原版"已删除 N 条"同一口径。
    // 显示到主列表(复用 Items/ClipTable),不改数据;恢复/彻底删除分别见下面两个方法。

    private bool _isRecycleBinView;

    /// <summary>当前是否正在查看回收站(而非正常的标注 / 生词列表)。</summary>
    public bool IsRecycleBinView {
        get => _isRecycleBinView;
        private set {
            if (_isRecycleBinView == value) return;
            _isRecycleBinView = value;
            OnPropertyChanged();
            // 标题依赖它(回收站视图下显示「回收站」而不是左栏那个节点名)。
            OnPropertyChanged(nameof(HeaderTitle));
            // 分享图也依赖它:回收站里的行是从原始行临时拼的,做不出分享图。
            OnPropertyChanged(nameof(CanShareSelectedClipping));
            // 右键菜单的两条可用性也依赖它:回收站视图下「重命名书籍」「编辑标注」都要收起
            // (那里的行是从原始行临时拼的,改不动)。
            NotifySelectedItemDerived();
        }
    }

    /// <summary>把回收站内容(仅显示)载入主列表。不触发 reload,避免被常规重建覆盖。</summary>
    public async Task<OperationResult> LoadRecycleBinAsync() {
        if (_session is not { } session) {
            return new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst);
        }
        if (IsBusy) return OperationResult.Silent;

        IsBusy = true;
        Progress = OperationProgress.At(OperationStage.Preparing);
        try {
            // 后台构建,再回 UI 线程一次性替换集合(整批替换,避免逐条界面通知)
            var (items, table) = await Task.Run(() => {
                var deleted = session.Km2DatabaseService.GetDeletedOriginalLines();
                var list = new List<ListItem>(deleted.Count);
                var clips = new List<Clipping>(deleted.Count);
                foreach (var line in deleted) {
                    var header = MyClippingsHelper.ParseTitleAndAuthor(line.Line1 ?? string.Empty);
                    var clip = new Clipping {
                        Key = line.Key,
                        Content = line.Line4 ?? string.Empty,
                        BookName = header.Title,
                        AuthorName = header.Author
                    };
                    clips.Add(clip);
                    list.Add(ToListItem(clip));
                }
                return (list, clips);
            });

            Items.ReplaceAll(items);
            ClipTable.ReplaceAll(table);
            SelectedItem = Items.FirstOrDefault();
            SelectedClipTable = ClipTable.FirstOrDefault();

            // 回收站不是"某本书的列表":左栏那个高亮继续挂在书上会撒谎,
            // 更要紧的是 —— 留着高亮会让"再点一次这本书"变成**无变化**事件
            // (SelectedNav 的 setter 对同一实例直接 return,不会重建列表),
            // 用户就出不来了;清掉之后任何一次节点点击都是一次真正的切换。
            //
            // 这里直接改字段而**不走 setter**:setter 会顺带 ApplyFilter(),
            // 把常规列表整份重建一遍(实测库 5752 行)再被下面的回收站内容整个替换掉 —— 纯浪费。
            // 代价是得手动补上 setter 里还需要的那条通知(左栏列表靠它清掉选中)。
            _selectedNav = null;
            OnPropertyChanged(nameof(SelectedNav));

            IsRecycleBinView = true;
            return OperationResult.Silent;
        } finally {
            Progress = OperationProgress.At(OperationStage.None);
            IsBusy = false;
            NotifyCounts();
        }
    }

    /// <summary>恢复回收站中选中的那一条(重新插回 clippings;原始行原本就在,故可反复恢复)。</summary>
    public Task<OperationResult> RestoreSelectedFromRecycleBinAsync() {
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        var key = SelectedClippingKey;
        if (key.Length == 0) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_NoSelection));
        }
        return RunOperationAsync(() => {
            var line = session.OriginalClippingLineService.GetOriginalClippingLineByKey(key);
            if (line == null) return string.Empty;
            return session.Km2DatabaseService.RestoreFromOriginalLine(line) ? Strings.Restored : string.Empty;
        }, true, Strings.Successful, Strings.Restore_Failed);
    }

    /// <summary>清空回收站 —— 彻底删除其中全部条目(不影响仍在使用的数据)。</summary>
    public Task<OperationResult> PurgeRecycleBinAsync() {
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        return RunOperationAsync(() => {
            var keys = session.Km2DatabaseService.GetDeletedOriginalLines().Select(l => l.Key).ToList();
            if (keys.Count == 0) return string.Empty;
            var removed = session.Km2DatabaseService.PurgeDeletedOriginalLines(keys);
            return removed > 0 ? "-" : string.Empty;
        }, true, string.Empty, Strings.Delete_Failed, silentOnSuccess: true);
    }

    /// <summary>
    /// 删除选中的标注 / 查询 —— 原版语义:确认框由视图层弹,**成功不弹窗**,
    /// 只有失败才弹 <c>Delete_Failed</c>(故成功时返回 Silent)。
    /// </summary>
    public Task<OperationResult> DeleteSelectedAsync() {
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        // 删掉的只是**一行**,删完人还在这附近接着看 ⇒ 把这一行此刻的**位置**一并传下去,
        // 让重载之后的选中落回原处。不带的话,重建会把选中冲成第一条
        // (连带把视口拉回顶部、右栏详情也跳回第一条),连续清理时每删一条都要重新滚下去找位置。
        // 索引取不到(-1)时就是不还原,行为与从前一致。
        var rowIndex = _selectedItem is { } selected ? Items.IndexOf(selected) : -1;
        if (_selectedItem?.Clipping is { } clip) {
            var key = clip.Key;
            return RunOperationAsync(() => session.ClippingService.DeleteClipping(key) ? "-" : string.Empty,
                true, string.Empty, Strings.Delete_Failed, silentOnSuccess: true, restoreRowIndex: rowIndex);
        }
        if (_selectedItem?.Lookup is { } lookup) {
            var wordKey = lookup.WordKey ?? string.Empty;
            var timestamp = lookup.Timestamp ?? string.Empty;
            return RunOperationAsync(() => {
                if (!session.LookupRepository.Delete(wordKey, timestamp)) {
                    return string.Empty;
                }
                // 查询行删掉后 frequency 不会自己变 —— 统计页的「查询次数」/ TopWords / 频次分布都读
                // 这个**落库值**(见 StatisticsViewModel),不在这里重算就会停在删除前的偏高值。
                session.Km2DatabaseService.UpdateFrequency();
                return "-";
            }, true, string.Empty, Strings.Delete_Failed, silentOnSuccess: true, restoreRowIndex: rowIndex);
        }
        return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_NoSelection));
    }

    /// <summary>当前选中的是「查询(生词)」而非「标注」—— 决定删除确认用哪条文案。</summary>
    public bool IsLookupSelected => _selectedItem?.Lookup != null;

    /// <summary>
    /// 左栏右键的「重命名书籍」是否可用。
    ///
    /// 必须**同时**满足两条:① 选中的是具体节点(不是「全部…」);② 当前在**标注域**。
    ///
    /// 早先只判了 ① ⇒ 生词本里右键一个生词也会出现「重命名书籍」,而且点下去真的会拿
    /// **那个词**当书名去找同名书改名 —— 不只是菜单难看,是能改到数据。
    /// 同理「导出」:生词域里点它按「书名 == 这个词」去找,导出的是一本同名书(或什么都没有)。
    /// 2026-09-22 修。
    /// </summary>
    public bool CanRenameCurrentBook => IsClipDomain && _selectedNav is { IsAll: false };

    /// <summary>
    /// 左栏右键的「导出」是否可用 —— 导出的是**某本书的**标注(「全部标注」时导出全部),
    /// 生词域里没有对应物。命名与 <c>OnExportCurrent</c> 对齐。
    /// </summary>
    public bool CanExportCurrent => IsClipDomain;

    public string CurrentBookName => _selectedNav is { IsAll: false } nav ? nav.Key : string.Empty;

    /// <summary>当前选中书籍的作者(重命名对话框的初值)。</summary>
    public string CurrentBookAuthor =>
        _selectedNav is { IsAll: false } nav ? GetBookAuthor(nav.Key) : string.Empty;

    /// <summary>取某本书的作者 —— 取第一行,与原版 <c>resultRows[0].AuthorName</c> 一致。</summary>
    public string GetBookAuthor(string bookName) =>
        _allClippings.FirstOrDefault(c => string.Equals(c.BookName, bookName, StringComparison.Ordinal))?.AuthorName
        ?? string.Empty;

    /// <summary>
    /// 该书名是否已被**别的**书占用(原版据此弹「同名合并」确认)。
    ///
    /// <paramref name="exceptBookName"/> 必须传「当前正操作的那本书原来的名字」:
    /// 书单里必然含这本书自己的行,不排除时「只改作者、书名不动」会拿自己撞自己,
    /// 凭空弹「同名书籍已存在」。判定本身在 <see cref="BookRenameRules"/> 里(可测)。
    /// </summary>
    public bool IsBookNameTaken(string bookName, string? exceptBookName = null) =>
        BookRenameRules.IsNameTakenByOther(_allClippings.Select(c => c.BookName), bookName, exceptBookName);

    /// <summary>
    /// 重命名书籍 —— 成功标题 Successful、正文 <c>Books_Renamed</c>;失败 <c>Book_Renamed_Failed</c>。
    /// 对齐原版:书名与作者**都要**改,且**生词本与标注两处都要**改 ——
    /// 此前只调了 ClippingService,导致改完书名后生词本里仍显示旧书名(见原版 FrmMain.cs:1196-1197)。
    /// </summary>
    public Task<OperationResult> RenameCurrentBookAsync(string newName, string newAuthor) {
        if (_selectedNav is not { IsAll: false } nav) {
            return Task.FromResult(new OperationResult(false, Strings.Prompt, Strings.Ui_Status_PickBookFirst));
        }
        return RenameBookAsync(nav.Key, newName, newAuthor);
    }

    /// <summary>
    /// 重命名**指定的**那本书(不限于左栏当前节点)。
    ///
    /// 左栏菜单传 <see cref="CurrentBookName"/>;列表行与详情面板的右键菜单传那一行自己的书名 ——
    /// 左栏停在「全部标注」或搜索结果里时,行所属的书与左栏节点根本不是一个东西,
    /// 沿用 CurrentBookName 会改错书。
    /// </summary>
    public Task<OperationResult> RenameBookAsync(string oldName, string newName, string newAuthor) {
        if (_session is not { } session || oldName.Length == 0) {
            return Task.FromResult(new OperationResult(false, Strings.Prompt, Strings.Ui_Status_PickBookFirst));
        }
        return RunOperationAsync(() => {
            session.LookupService.RenameBook(oldName, newName, newAuthor);
            return session.ClippingService.RenameBook(oldName, newName, newAuthor)
                ? Strings.Books_Renamed
                : string.Empty;
        }, true, Strings.Successful, Strings.Book_Renamed_Failed);
    }

    // —— 重命名生词(2026-09-23;原版无此功能) ——
    //
    // 与「重命名书籍」最要紧的差别:**一个生词的身份是 word_key,不是显示名**。
    //   · `vocab.word` 是存储列,左栏按它分组;
    //   · `lookups` 表**没有 word 列** —— `Lookup.Word` 是从 `word_key` 现算出来的
    //     (取第一个 ':' 之后),而中栏列表正是按 `Lookup.Word` 过滤。
    // 只改显示列的话:左栏显示新名、中栏那批查询行一条都匹配不上 ——
    // 看上去就像"这个词的查询记录凭空没了"。所以改名必须同时改键与显示名,
    // 且键的**前缀原样保留**。规则在 WordRenameRules 里(抽出去才测得到)。

    /// <summary>左栏生词节点右键的「重命名生词」是否可用 —— 生词域 + 选中具体词(不是「全部生词」)。</summary>
    public bool CanRenameCurrentWord => IsWordDomain && _selectedNav is { IsAll: false };

    /// <summary>
    /// 详情面板右键的「重命名生词」是否可用 —— 当前那一行确实是**一条查询**。
    /// 标注行与分组标题行都不挂 <c>Lookup</c>,所以只看这一条就够。
    ///
    /// 这里**故意不写** <c>!IsRecycleBinView</c>:回收站的行是由原始标注行临时拼出来的
    /// (<c>ToListItem(Clipping)</c> 只挂 <c>Clipping</c>),<c>Lookup</c> 必为 null ⇒
    /// 那条守卫恒为真、是死条件。写上去只会让人以为"回收站那一支有单独逻辑"。
    /// (对比 <see cref="HasLiveSelectedClipping"/>:那边必须判回收站,因为回收站的行
    /// **带着非空的 Key**,只判 Key 是拦不住的。)
    /// </summary>
    public bool CanRenameSelectedWord => SelectedItemWord.Length > 0;

    /// <summary>左栏当前选中的词(左栏菜单重命名时的初值)。</summary>
    public string CurrentWord => _selectedNav is { IsAll: false } nav ? nav.Key : string.Empty;

    /// <summary>
    /// 右栏正文**要高亮**的那个生词 —— 只在「生词域 + 选中了具体生词」时才有值,其余场合为 null。
    ///
    /// 为什么不能直接用 <see cref="CurrentWord"/>:两个域的 <c>nav.Key</c> 是**两种东西** ——
    /// 生词域是词,标注域是**书名**。少了域判据,在标注域里点一条标注就会把书名当生词去加粗
    /// (书名几乎总是出现在自己的正文里,于是满屏加粗,而且看上去像随机的)。
    ///
    /// 为什么复用左栏选中词而不是另取一份:中栏「标注」段正是用
    /// <c>FindClippingsContainingWord(nav.Key)</c> 筛出来的(见 <see cref="RebuildLookups"/>),
    /// 两边同源才不会出现"列出来了却一个字没加粗"。
    /// </summary>
    private string? EmphasisWord => IsWordDomain && _selectedNav is { IsAll: false } nav ? nav.Key : null;

    /// <summary>
    /// 当前选中**行**所属的词(详情面板重命名用)。标注行 / 分组标题行返回空串,调用方据此拒绝。
    /// </summary>
    public string SelectedItemWord => _selectedItem?.Lookup?.Word ?? string.Empty;

    /// <summary>
    /// 新词是否已被**别的**生词占用。比较口径(忽略大小写)见 <see cref="WordRenameRules"/> ——
    /// 必须与左栏生词的分组口径一致,别照抄「重命名书籍」那边的序数比较。
    /// </summary>
    public bool IsWordNameTaken(string newWord, string? exceptWord = null) =>
        WordRenameRules.IsNameTakenByOther(_allVocabs.Select(v => v.Word), newWord, exceptWord);

    /// <summary>
    /// 重命名一个生词(会覆盖该词的**全部**查询行与词条行)。成功标题 Successful、
    /// 正文 <c>Word_Renamed</c>(撞名并入时是 <c>Word_Merged</c>);失败 <c>Word_Renamed_Failed</c>。
    ///
    /// **新名字已被别的生词占用时不拒绝,而是并入那一个**(用户 2026-09-23 明确要求静默解决)。
    /// 并入时 <c>lookups</c> 里与目标键重号的行会被丢掉 —— 那些行跟目标下同 timestamp 的行
    /// 本就是同一次阅读事件,见 <c>ILookupRepository.MergeWordKey</c>。
    ///
    /// 执行**顺序**有讲究:
    /// <list type="number">
    /// <item>先改 <c>lookups</c> —— 它要动 (word_key,timestamp) 唯一约束(并入时得先删重号行);
    ///   放在最前面,出事时一行都还没动过,不会留下"词条改名了、查询还挂在旧键上"的半截状态。</item>
    /// <item>再改 <c>vocab</c>。**<c>id</c> 一律不动** —— 它是导入去重键
    ///   (<c>KM2DatabaseService</c> 按 <c>Id</c> 判重),改掉的话下次从设备导入
    ///   会把旧词原样加回来,改名等于白做。并入时被并的词条行**保留**、只改指向:
    ///   <c>vocab.word_key</c> 没有唯一约束,而按 word_key 建的字典是"后者覆盖"——
    ///   两行同键不会出错,也不丢 <c>stem</c>/<c>translation</c>。</item>
    /// </list>
    ///
    /// 左栏菜单传 <see cref="CurrentWord"/>;详情面板传 <see cref="SelectedItemWord"/> ——
    /// 左栏停在「全部生词」或搜索结果里时,行所属的词与左栏节点根本不是一回事。
    /// </summary>
    public async Task<OperationResult> RenameWordAsync(string oldWord, string newWord) {
        if (_session is not { } session || oldWord.Length == 0) {
            return new OperationResult(false, Strings.Prompt, Strings.Ui_Status_PickWordFirst);
        }

        // 只有在"人就在这个词的节点上"改名时才把左栏跟到新名字上。
        // 若是在「全部生词」或搜索结果里改某一行的词,左栏不该被拽走(那不是用户当下的位置)。
        var followNode = _selectedNav is { IsAll: false } nav
                         && string.Equals(nav.Key, oldWord, StringComparison.OrdinalIgnoreCase)
            ? newWord
            : null;

        // 撞名时**静默并入**那一个(用户 2026-09-23 要求:不要弹「已存在同名生词,请先处理那一个」把操作拦下)。
        // 判定必须在操作**之前**、用当前缓存 —— 操作里两个词会被并成一个,那之后就判不出来了。
        var merging = IsWordNameTaken(newWord, exceptWord: oldWord);

        var result = await RunOperationAsync(() => {
            var vocabs = session.VocabService.GetAllVocabs()
                .Where(v => string.Equals(v.Word, oldWord, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (vocabs.Count == 0) return string.Empty;

            // ① 查询行先并。与目标行同 timestamp、或同句同书同作者(句子非空)的源行会被丢掉
            //    —— 它们跟目标那一条本就是同一次阅读事件(见 MergeWordKey)。
            //    放最前面是因为它要动唯一约束:出事时一行都还没改过。
            var oldKeys = vocabs
                .Select(v => v.WordKey)
                .Where(k => !string.IsNullOrEmpty(k))
                .Select(k => k!)
                .Distinct(StringComparer.Ordinal);
            foreach (var oldKey in oldKeys) {
                session.LookupService.MergeWordKey(oldKey, WordRenameRules.BuildWordKey(oldKey, newWord));
            }

            // ② 再改词条。word_key 有值就连键一起改(前缀照旧),没有就只改显示名。
            foreach (var vocab in vocabs) {
                if (!string.IsNullOrEmpty(vocab.WordKey)) {
                    vocab.WordKey = WordRenameRules.BuildWordKey(vocab.WordKey, newWord);
                }
                vocab.Word = newWord;
                session.VocabService.UpdateVocab(vocab);
            }

            // ③ 改名 / 并入都会改变各 word_key 下的查询条数 ⇒ 重算词频。frequency 是**落库值**
            //    (只有 UpdateFrequency 会回写),不在这里重算的话,左栏显示的词频会停在旧值,
            //    直到下次导入/重建才纠正。
            session.Km2DatabaseService.UpdateFrequency();

            // 撞名时文案要说清"并进去了",否则用户发现少了一个词会以为出了错。
            return merging ? Strings.Word_Merged : Strings.Word_Renamed;
        }, true, Strings.Successful, Strings.Word_Renamed_Failed);

        // 改名之后**旧节点名已经不存在了** ⇒ 统一写操作壳那套"按操作前的节点名还原"必然落空,
        // 左栏会掉回「全部生词」。所以在操作**结束之后**再切一次节点(此刻 IsBusy 已复位,
        // 切节点就是一次普通的界面动作,与删除那条路互不干扰)。
        if (result.Ok && followNode is not null) {
            var target = NavItems.FirstOrDefault(n => !n.IsAll
                && string.Equals(n.Key, followNode, StringComparison.OrdinalIgnoreCase));
            if (target is not null) {
                SelectedNav = target;
            }
        }
        return result;
    }

    // —— 设备 ——

    /// <summary>
    /// 探测设备状态(可后台线程调用,不触碰绑定属性)。
    /// 同时返回"是否已连接",供菜单栏「Kindle设备已连接」按钮的显隐使用 ——
    /// 文案与连接判定出自同一次探测,避免再探一次设备或靠文案字符串反推状态。
    /// </summary>
    public (string Text, bool Connected) ProbeDevice() {
        if (_session == null) return (Strings.Ui_Status_DeviceOffline, false);
        try {
            if (!_session.DeviceManager.IsKindleConnected()) return (Strings.Ui_Status_DeviceOffline, false);
            var drive = _session.DeviceManager.DriveLetter;
            var text = string.IsNullOrWhiteSpace(drive)
                ? Strings.Ui_Status_DeviceOnline
                : string.Format(CultureInfo.CurrentCulture, Strings.Ui_Status_DeviceOnlineDrive, drive);
            return (text, true);
        } catch (Exception ex) {
            // 此前是裸 catch{} —— 探测失败(设备被占用 / MTP 会话打不开等)被静默吞掉,
            // 界面只表现为"未连接",用户与开发者都无从判断成因。至少留一条日志。
            AppLog.Write($"[ProbeDevice] 设备探测失败:{ex}");
            return (Strings.Ui_Status_DeviceOffline, false);
        }
    }

    /// <summary>仅取状态文案(自检用;内部复用 <see cref="ProbeDevice"/>)。</summary>
    public string ProbeDeviceStatus() => ProbeDevice().Text;

    // ————————————————————————— 检查更新 —————————————————————————

    /// <summary>最近一次检查发现的可用更新;null 表示没有更新(或尚未检查过)。</summary>
    private UpdateInfo? _availableUpdate;

    /// <summary>是否有可用更新 —— 主界面那个「更新」按钮的显隐依据。</summary>
    public bool IsUpdateAvailable => _availableUpdate is not null;

    /// <summary>
    /// 可用更新里有**本平台可安装的资产** —— 「检查更新」弹窗要不要给「更新」按钮的依据。
    /// 发布页没发本平台资产时仍算"有新版本"(该告知的要告知),但没有一键安装的入口,
    /// 只能退回带发布页链接的提示 —— 给按钮点了也是空转。
    /// </summary>
    public bool CanApplyUpdate => _availableUpdate?.Asset is not null;

    /// <summary>可用更新的版本号(tag 形式);没有更新时为 null。用于「跳过此版本」。</summary>
    public string? AvailableUpdateVersion => _availableUpdate?.Version;

    /// <summary>
    /// 启动自动检查是否该为这个版本闭嘴 —— 用户点过「跳过此版本」。
    /// 只抑制**启动**自动弹窗;手动「检查更新」照常提示(那是用户的明确动作)。
    /// </summary>
    public bool IsUpdateVersionSkipped =>
        _availableUpdate is { } update
        && Settings is { } settings
        && !string.IsNullOrEmpty(settings.SkippedUpdateVersion)
        && string.Equals(settings.SkippedUpdateVersion, update.Version, StringComparison.Ordinal);

    /// <summary>
    /// 落盘「跳过此版本」的勾选状态:<paramref name="skipped"/> 为 true 记住该版本,
    /// 为 false **清除**(恢复自动提示)—— 勾选状态与持久化状态必须始终一致,
    /// 否则用户取消勾选后库里的旧跳过值还压着启动弹窗,看起来就是"取消不生效"。
    /// 只影响**启动**自动弹窗;手动「检查更新」照常提示(那是用户的明确动作)。
    /// </summary>
    public void SetUpdateVersionSkipped(string version, bool skipped) {
        if (Settings is not { } settings || string.IsNullOrWhiteSpace(version)) return;
        settings.SkippedUpdateVersion = skipped ? version : string.Empty;
        settings.Save();
    }

    private bool _isUpdateBusy;

    /// <summary>
    /// 更新流程(下载 + 交给替换脚本)是否进行中 —— 「更新」按钮的启用依据。
    /// 下载要跑几分钟,期间重复点击会各开一条完整下载(各自的临时目录、各自校验,
    /// 先完成的还会先跑替换脚本)—— 故下载期间把按钮置灰,入口处也按此闸拒绝重入。
    /// </summary>
    public bool IsUpdateBusy {
        get => _isUpdateBusy;
        private set {
            if (_isUpdateBusy == value) return;
            _isUpdateBusy = value;
            OnPropertyChanged(nameof(IsUpdateBusy));
        }
    }

    /// <summary>更新按钮的文案,如「有新版本 2026.09.17」。</summary>
    public string UpdateButtonText => _availableUpdate is null
        ? string.Empty
        : string.Format(CultureInfo.CurrentCulture, Strings.Ui_Update_Available, _availableUpdate.Version);

    /// <summary>当前应用版本(取自程序集,形如 <c>2026.9.17.0</c>),用于与发布页的 tag 比较。</summary>
    public static string CurrentVersion =>
        typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString() ?? "0.0.0";

    /// <summary>
    /// 检查更新。**本方法不弹窗** —— 只把结论文本返回给调用方(菜单与按钮各自决定怎么呈现),
    /// 有更新时顺手点亮主界面的「更新」按钮。检查失败与"已是最新"对用户是同一种结果,
    /// 细节只进日志(见 <see cref="UpdateChecker"/>):不该因为连不上 GitHub 就弹个错误框。
    /// </summary>
    public async Task<string> CheckForUpdatesAsync() {
        var info = await UpdateChecker.CheckAsync(CurrentVersion).ConfigureAwait(true);

        _availableUpdate = info;
        OnPropertyChanged(nameof(IsUpdateAvailable));
        OnPropertyChanged(nameof(UpdateButtonText));

        if (info is null) {
            return Strings.Ui_Update_UpToDate;
        }

        // 发布页没有对本平台资产时(例如某次只发了部分平台),仍要告知有新版本,只是没有一键下载的入口
        return info.Asset is null
            ? $"{UpdateButtonText} —— {info.ReleaseUrl}"
            : UpdateButtonText;
    }

    /// <summary>
    /// **启动时的自动检查**:只查并点亮状态栏的「更新」按钮 —— **弹不弹窗由视图层按
    /// <see cref="CanApplyUpdate"/> 决定**(2026-09-28 起启动路径查到可安装更新会直接弹
    /// 「取消 / 更新」,见 <c>MainWindow.CheckUpdatesOnStartupAsync</c>)。
    /// 没更新 / 连不上都当没这回事,与菜单那条共用同一套口径与同一条实现。
    /// 下载与安装仍由用户点「更新」触发 —— 本方法只负责"让他知道"。
    ///
    /// 为什么与 <see cref="CheckForUpdatesAsync"/> 分开命名而不是直接复用:
    /// 菜单那处也调用同名方法,若启动路径复用它,CI 里"启动确实接了这一步"的源码断言
    /// 会因为菜单那次调用而**恒真** —— 这种"空断言"本项目踩过,故刻意留一个可被 grep 的独立名字。
    /// </summary>
    public async Task CheckForUpdatesQuietlyAsync() {
        await CheckForUpdatesAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// 下载并启动替换脚本。返回 <c>Restart = true</c> 表示**调用方应当立即退出进程**:
    /// 脚本正在等我们退出,退出之后它才会替换文件并重新启动。
    ///
    /// 之所以把"退出"留给调用方(视图)而不是在这里 <c>Environment.Exit</c>:
    /// 进程级动作放在壳里,VM 只管业务结论 —— 与既有的「重启」菜单项一致。
    /// </summary>
    public async Task<(bool Restart, string Message)> DownloadAndApplyUpdateAsync() {
        if (_availableUpdate is not { } update || update.Asset is not { } asset) {
            return (false, Strings.Ui_Update_UpToDate);
        }
        // 重入闸:下载要跑几分钟,期间重复点击(状态栏按钮 / 弹窗各一条入口)会各开一条
        // 完整下载 —— 各自临时目录、各自校验,先完成的还会先跑替换脚本。已在更新就静默返回,
        // Message 留空 = 调用方别弹错误框(用户没做错什么,只是点快了)。
        if (IsUpdateBusy) return (false, string.Empty);

        IsUpdateBusy = true;
        try {
            var progress = new Progress<double>(fraction =>
                StatusText = string.Format(CultureInfo.CurrentCulture, Strings.Ui_Update_Downloading,
                    (int)Math.Round(fraction * 100)));

            // 只有以「安装形态」启动时才自动替换(开发期 `dotnet …dll` 时 ProcessPath 是 dotnet.exe,
            // 其目录是 .NET 运行时目录)。这里先做**快速失败**:非安装形态没必要先白下载一整包;
            // 生成替换脚本前 ApplyAndRestart 内会再校验一次,防调用方绕过。
            var executable = Environment.ProcessPath ?? string.Empty;
            UpdateInstaller.EnsureInstalledLayout(executable);

            var target = UpdateInstaller.TargetForCurrentPlatform();
            var prepared = await UpdateInstaller.PrepareAsync(asset, target, progress).ConfigureAwait(true);

            UpdateInstaller.ApplyAndRestart(prepared, executable, Environment.ProcessId);

            StatusText = Strings.Ui_Update_Restarting;
            return (true, Strings.Ui_Update_Restarting);
        } catch (Exception ex) {
            // ToUserMessage 会把原始异常写入日志；界面只显示友好提示，不暴露技术原文。
            var message = string.Format(CultureInfo.CurrentCulture, Strings.Ui_Update_ApplyFailed,
                MessageHelper.ToUserMessage(ex, Strings.Ui_Error_Unexpected));
            StatusText = message;
            return (false, message);
        } finally {
            IsUpdateBusy = false;
        }
    }

    private bool _isDeviceConnected;

    /// <summary>
    /// 设备是否已连接 —— 菜单栏「Kindle设备已连接」按钮的显隐依据(对齐原版 menuKindle),
    /// 同时也是「同步到 Kindle 设备」菜单项的**启用条件**(未连接时置灰)。
    /// </summary>
    public bool IsDeviceConnected {
        get => _isDeviceConnected;
        set {
            if (_isDeviceConnected == value) return;
            _isDeviceConnected = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SyncToDeviceHint));
        }
    }

    /// <summary>
    /// 「同步到 Kindle 设备」菜单项的悬停提示。菜单项不可用时它是**唯一的解释来源**
    /// —— 灰掉的项点不动,原先"点了才在状态栏说明原因"的路子就断了:
    /// 没有会话 → 先说开库;有会话但没连设备 → 说去连设备。
    /// 设备已连接时给的是设备状态(含盘符),顺带说明这次同步会落到哪个盘。
    /// </summary>
    public string SyncToDeviceHint => !HasSession
        ? Strings.Ui_Status_OpenDatabaseFirst
        : IsDeviceConnected
            ? DeviceStatus
            : Strings.Ui_Menu_SyncToDevice_NeedsDevice;

    /// <summary>在 UI 线程刷新设备状态(文案 + 按钮显隐)。</summary>
    public void RefreshDeviceStatus() {
        var probe = ProbeDevice();
        DeviceStatus = probe.Text;
        IsDeviceConnected = probe.Connected;
    }

    /// <summary>同步到设备 —— 原版:确认框(视图层)后,成功 <c>Sync_Successful</c>;失败弹 <c>Sync_Failed</c>。</summary>
    public Task<OperationResult> SyncToDeviceAsync() {
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        return RunOperationAsync(() => {
            session.ExportManager.SyncToKindle();
            return Strings.Sync_Successful;
        }, false, Strings.Successful, Strings.Sync_Failed);
    }

    // —— 启动时的备份确认(对齐原版 FrmMain_Load 第 242-261 行的条件链) ——

    /// <summary>
    /// 启动时是否需要询问「从备份恢复 / 删除备份」。条件链严格照搬原版:
    /// 库文件存在 → 库为空 → Backups 目录存在 → Backups/KM2.dat 存在 → 该文件 ≥ 20KB。
    /// 返回 (是否需要询问, 备份文件路径)。
    /// </summary>
    public (bool Ask, string BackupFile) CheckStartupBackup() {
        var databasePath = AppPaths.DatabasePath;
        if (!File.Exists(databasePath)) return (false, string.Empty);
        if (_allClippings.Count > 0) return (false, string.Empty);

        var backupDir = AppPaths.BackupsDirectory;
        if (!Directory.Exists(backupDir)) return (false, string.Empty);

        var backupFile = Path.Combine(backupDir, AppConstants.DatabaseFileName);
        if (!File.Exists(backupFile)) return (false, string.Empty);
        if (new FileInfo(backupFile).Length / 1024 < 20) return (false, string.Empty);

        return (true, backupFile);
    }

    /// <summary>从备份恢复库文件(原版为 <c>File.Copy(backup, db, true)</c>;实际生效在下次启动)。</summary>
    public void RestoreFromBackup(string backupFile) {
        var databasePath = AppPaths.DatabasePath;
        File.Copy(backupFile, databasePath, true);
    }

    /// <summary>删除备份文件(原版为 <c>File.Delete</c>)。</summary>
    public void DeleteBackup(string backupFile) => File.Delete(backupFile);

    // —— 编辑标注(对齐原版 ShowContentEditDialog) ——

    /// <summary>当前选中的标注键(供编辑入口取用);无选中或非标注时为空。</summary>
    public string SelectedClippingKey => _selectedItem?.Clipping?.Key ?? string.Empty;

    /// <summary>当前选中标注的正文(输入框初值)。</summary>
    public string SelectedClippingContent => _selectedItem?.Clipping?.Content ?? string.Empty;

    // —— 分享图(2026-09-22 新增) ——

    /// <summary>
    /// 选中的是一条**活标注**(在 <c>clippings</c> 里、且不在回收站视图)——
    /// 「能编辑」与「能分享」的**共同前提**。
    ///
    /// 刻意只写一处:这两件事的条件**目前**恰好相同,但它们是两个独立功能 ——
    /// 将来任何一边加了条件(比如"分享也允许书签")都不该连带改另一边。
    /// 2026-09-22 合并 #79/#80 时发现两条表达式一字不差;两份拷贝迟早会漂移,
    /// 所以把前提抽到这里,两个公开属性各自保留名字与语义。
    /// </summary>
    private bool HasLiveSelectedClipping =>
        !IsRecycleBinView && _selectedItem?.Clipping is { } clip && clip.Key.Length > 0;

    /// <summary>
    /// 选中项能否生成分享图 —— 前提见 <see cref="HasLiveSelectedClipping"/>
    /// (回收站的行是从原始行临时拼的,没有可分享的"活"标注)。
    /// </summary>
    public bool CanShareSelectedClipping => HasLiveSelectedClipping;

    /// <summary>
    /// 组装分享卡片的内容。没选中标注(或正在看回收站)时返回 null。
    ///
    /// 内容口径由用户定死:只留 **标注内容 + 书名 + 作者**,页数/日期一律舍去 ——
    /// 分享图上没人看那两样,还挤占正文的版面。类型标签保留(划线/笔记/书签/摘抄),
    /// 它是视觉识别,且与应用里那四套 chip 配色同源。
    ///
    /// 正文走 <see cref="Flatten"/> 压成单行:卡片正文是 hero,保留原文换行会让版式忽宽忽窄。
    /// </summary>
    public ShareCardModel? BuildShareCardModel() {
        if (!CanShareSelectedClipping || _selectedItem?.Clipping is not { } clip) return null;
        var (typeText, kind) = TypeTextMap.Of(clip.BriefType);
        var (location, clippingTime) = SplitClippingKey(clip.Key);
        return new ShareCardModel {
            Quote = Flatten(clip.Content),
            BookName = clip.BookName ?? string.Empty,
            AuthorName = clip.AuthorName ?? string.Empty,
            TypeText = typeText,
            Kind = kind,
            Location = location,
            ClippingTime = clippingTime
        };
    }

    /// <summary>
    /// 从标注主键 <c>标注日期|位置</c> 里拆出「位置」与「时间(能直接进文件名的形式)」。
    /// 键里没有 <c>|</c> 时两段都返回空串,由 <see cref="ShareCardModel.SuggestedFileName"/> 退回默认值。
    ///
    /// 时间**刻意不做 DateTime 解析**:解析要处理文化差异(非公历文化下 <c>2017-06-11</c>
    /// 可能被解成别的年份),而我们只需要一段稳定、唯一的文本 —— 换个字符就够。
    /// </summary>
    private static (string Location, string Time) SplitClippingKey(string key) {
        var separator = key.IndexOf('|', StringComparison.Ordinal);
        if (separator < 0) return (string.Empty, string.Empty);
        return (key[(separator + 1)..], key[..separator].Replace(' ', '-'));
    }

    // —— 列表行 / 详情面板的右键菜单要用到的判定 ——
    //
    // 这两条都**取选中行自己的信息**,而不是左栏节点:左栏停在「全部标注」或搜索结果里时,
    // 行所属的书与左栏节点不是一个东西(沿用 CurrentBookName 会改错书)。
    // 回收站视图两者都关掉:那里的行是从原始行临时拼出来的(键在 clippings 里已不存在),
    // 改书名叫不醒任何一行、改正文更是无从写起 —— 与其点下去报错,不如不给。

    /// <summary>
    /// 当前选中那一行所属的**书名** —— 标注取 <c>BookName</c>,生词取 <c>Title</c>。
    /// </summary>
    public string SelectedItemBookName =>
        _selectedItem?.Clipping?.BookName ?? _selectedItem?.Lookup?.Title ?? string.Empty;

    /// <summary>选中行是否属于某一本书(决定右键「重命名书籍」是否可用)。</summary>
    public bool CanRenameSelectedItemBook => !IsRecycleBinView && SelectedItemBookName.Length > 0;

    /// <summary>
    /// 选中行派生的那几个属性一起通知。
    /// 目前是右键菜单的两条可用性判定 + 选中行书名 —— 它们全都只看 <c>_selectedItem</c>,
    /// 换行/进回收站时**必须**跟着更新,否则菜单项会停在初始状态(与 <c>NotifyCountsChanged</c> 同一个理由)。
    /// </summary>
    private void NotifySelectedItemDerived() {
        OnPropertyChanged(nameof(SelectedItemBookName));
        OnPropertyChanged(nameof(CanRenameSelectedItemBook));
        OnPropertyChanged(nameof(CanEditSelectedClipping));
        // 「重命名生词」的可用性也取自**选中行自己**(那一行必须是条查询) ⇒ 一并通知。
        OnPropertyChanged(nameof(CanRenameSelectedWord));
        OnPropertyChanged(nameof(SelectedItemWord));
    }

    /// <summary>
    /// 选中的是不是一条**能改的标注** —— 生词项不算(它不是标注),
    /// 回收站项也不算(那一行已不在 <c>clippings</c> 里,写不进去)。
    /// 前提见 <see cref="HasLiveSelectedClipping"/>。
    /// </summary>
    public bool CanEditSelectedClipping => HasLiveSelectedClipping;

    /// <summary>
    /// 保存编辑后的标注正文。对齐原版:更新 <c>clippings.content</c>,
    /// 并同步更新 <c>original_clipping_lines.line4</c>(存在该行时)。
    /// 成功标题 <c>Successful</c>、正文 <c>Clippings_Revised</c>;失败弹 <c>Clippings_Revised_Failed</c>。
    /// </summary>
    public Task<OperationResult> SaveClippingContentAsync(string key, string newContent) {
        if (_session is not { } session) {
            return Task.FromResult(new OperationResult(false, Strings.Error, Strings.Ui_Status_OpenDatabaseFirst));
        }
        return RunOperationAsync(() => {
            var clipping = session.ClippingService.GetClippingByKey(key);
            if (clipping == null) return string.Empty;
            clipping.Content = newContent;
            if (!session.ClippingService.UpdateClipping(clipping)) return string.Empty;

            var originalLine = session.OriginalClippingLineService.GetOriginalClippingLineByKey(key);
            if (originalLine != null) {
                originalLine.Line4 = newContent;
                session.OriginalClippingLineService.UpdateOriginalClippingLine(originalLine);
            }
            return Strings.Clippings_Revised;
        }, true, Strings.Successful, Strings.Clippings_Revised_Failed);
    }

    private void ResetCollections() {
        NavItems.Clear();
        Items.Clear();
        ClipTable.Clear();
        LookupTable.Clear();
        _allClippings = new List<Clipping>();
        _allLookups = new List<Lookup>();
        _allVocabs = new List<Vocab>();
        _originLineCount = 0;
        _distinctWordCount = 0;
        _noteHighlightMap.Clear();
        _vocabByWordKey.Clear();
        _definitionCache.Clear();   // 库换了,旧的"在线释义"结论不再适用
        _selectedNav = null;
        _selectedItem = null;
        _selectedClipTable = null;
        _selectedLookupTable = null;
        ClearDetail();
        OnPropertyChanged(nameof(SelectedNav));
        OnPropertyChanged(nameof(SelectedItem));
        OnPropertyChanged(nameof(SelectedClipTable));
        OnPropertyChanged(nameof(SelectedLookupTable));
    }

    private void IndexVocabs() {
        foreach (var vocab in _allVocabs) {
            if (!string.IsNullOrWhiteSpace(vocab.WordKey)) {
                _vocabByWordKey[vocab.WordKey!] = vocab;
            }
        }
    }

    /// <summary>笔记型标注需要配对的划线内容(按 书名 + 页码 建索引,避免逐次查库)。</summary>
    private void IndexNoteHighlights() {
        foreach (var clip in _allClippings) {
            if (clip.BriefType != (long)BriefType.Highlight) continue;
            var key = NoteKey(clip.BookName ?? string.Empty, clip.PageNumber ?? 0);
            if (!_noteHighlightMap.ContainsKey(key)) {
                _noteHighlightMap[key] = clip.Content;
            }
        }
    }

    /// <summary>把 Vocab 的词干 / 词频回填到 Lookup。</summary>
    private void EnrichLookups() {
        foreach (var lookup in _allLookups) {
            if (lookup.WordKey == null) continue;
            if (_vocabByWordKey.TryGetValue(lookup.WordKey, out var vocab)) {
                lookup.Stem = vocab.Stem ?? string.Empty;
                lookup.Frequency = vocab.Frequency?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            }
        }
    }

    private static string NoteKey(string bookName, int pageNumber) =>
        string.Concat(bookName, "\u0001", pageNumber.ToString(CultureInfo.InvariantCulture));

    // —— 导航 ——

    private void RebuildNav() {
        NavItems.Clear();
        if (IsClipDomain) {
            NavItems.Add(new NavItem { Key = string.Empty, Name = Strings.Ui_Header_AllClippings, IsAll = true, Count = _allClippings.Count });
            var groups = _allClippings
                .Where(c => !string.IsNullOrWhiteSpace(c.BookName))
                .GroupBy(c => c.BookName!, StringComparer.Ordinal)
                .Select(g => new NavItem { Key = g.Key, Name = g.Key, Count = g.Count() })
                .OrderBy(x => x.Name, StringComparer.CurrentCulture);
            foreach (var item in groups) NavItems.Add(item);
        } else {
            NavItems.Add(new NavItem { Key = string.Empty, Name = Strings.Ui_Header_AllWords, IsAll = true, Count = _allLookups.Count });
            var groups = _allVocabs
                .Where(v => !string.IsNullOrWhiteSpace(v.Word))
                .GroupBy(v => v.Word, StringComparer.OrdinalIgnoreCase)
                .Select(g => new NavItem {
                    Key = g.Key,
                    Name = g.Key,
                    Count = _allLookups.Count(l => string.Equals(l.Word, g.Key, StringComparison.OrdinalIgnoreCase))
                })
                .OrderBy(x => x.Name, StringComparer.CurrentCulture)
                .ToList();
            _distinctWordCount = groups.Count;
            foreach (var item in groups) NavItems.Add(item);
        }

        SelectedNav = NavItems.FirstOrDefault();
        OnPropertyChanged(nameof(NavSectionTitle));
        OnPropertyChanged(nameof(NavSectionCount));
        ApplyFilter();
    }

    // —— 过滤 / 列表重建 ——

    public void ApplyFilter() {
        // 走到这里就意味着**主列表要被重建成常规内容**(筛选 / 排序 / 换节点 / 换域 / 重载)——
        // 回收站那批合成行马上就被换掉了,所以"正在看回收站"必须跟着复位。
        //
        // 此前它只置 true、从无置 false(全仓库仅 LoadRecycleBinAsync 一处赋值),
        // 于是看过一次回收站之后:「列表右键菜单永久变成『恢复』(『删除』再也不出现)」
        // 且「管理 → 清空回收站」永久可见。
        //
        // 放在这个**唯一漏斗**上,而不是逐个调用方去补:ApplyFilter 的调用方
        // (SearchText / SearchType / SortDescending / SelectedNav / RebuildNav)正是
        // "用户要求看常规列表"的全部入口,漏掉任何一个都会留下同一个 bug 的变体。
        IsRecycleBinView = false;

        // 重建期间抑制"表格选中 → 列表选中"的回写(理由见 _suppressTableSelectionSync)。
        // 必须包住整段:两个重建方法都会**先**设 SelectedItem(可能是"还原到原位置"的那一行)、
        // **再**按 SelectedItem 落表格选中 —— 抑制让这段的详情构建只走列表侧一条路。
        _suppressTableSelectionSync = true;
        try {
            if (IsClipDomain) RebuildClippings();
            else RebuildLookups();
        } finally {
            _suppressTableSelectionSync = false;
        }

        OnPropertyChanged(nameof(HeaderTitle));
        OnPropertyChanged(nameof(HeaderSubtitle));
        // 左栏右键菜单的两条可用性依赖「哪个域 + 选中哪个节点」——
        // 不发通知它们就会停在初始状态(同一个坑本仓已踩过两次)。
        // 放在这个**唯一漏斗**上:换域、换节点、重建左栏最终都会走到这里。
        OnPropertyChanged(nameof(CanRenameCurrentBook));
        OnPropertyChanged(nameof(CanExportCurrent));
        // 「重命名生词」同理:它依赖「哪个域 + 选中哪个词节点」。
        OnPropertyChanged(nameof(CanRenameCurrentWord));
        OnPropertyChanged(nameof(CurrentWord));
        NotifyCountsChanged();
        OnPropertyChanged(nameof(NavSectionTitle));
        OnPropertyChanged(nameof(NavSectionCount));
    }

    /// <summary>
    /// 一次性「重建后把选中行还原到这个索引」的请求,由 <see cref="RunOperationAsync"/> 在
    /// **行级删除**期间置位、并在操作结束时清掉;别的路径一律是 -1(不还原)。
    ///
    /// 为什么需要它:删除 → 重载 → 重建列表,重建的最后一步是"选中第一条"。
    /// 于是删掉第 200 条之后,列表跳回顶部、右栏详情也跳回第一条 ——
    /// 而用户此时多半正一条条往下处理,丢位置比删错更烦人。
    /// 注意 Avalonia 的 <c>ListBox.AutoScrollToSelectedItem</c> 默认是开的:
    /// 一旦把选中项改回去,视口会自动跟过去,所以这里只要把"选中谁"定对就够,不用去碰滚动条。
    /// </summary>
    private int _pendingRestoreRowIndex = -1;

    /// <summary>重建后该选中哪一行 —— 有还原请求就按索引挑,没有(返回 null)则调用方退回第一条。</summary>
    private ListItem? PickRowAfterRebuild() => PickRowByIndex(Items, _pendingRestoreRowIndex);

    /// <summary>
    /// 按索引挑要选中的行:越界取最后一条;分组标题行跳过(它不是记录,选中它右栏只会空着)。
    ///
    /// 之所以先往后找再往前兜底:原来那条已经被删掉了,同一个位置上现在坐着它的"下一条",
    /// 这才是用户眼里"位置没动";只有删的是最后一条时,才退而选上一条。
    /// 抽成静态纯函数是为了自检够得着(<c>--smoke</c> 的 word/clip 两个探针)。
    /// </summary>
    public static ListItem? PickRowByIndex(IReadOnlyList<ListItem> rows, int index) {
        if (index < 0 || rows.Count == 0) return null;
        var start = Math.Min(index, rows.Count - 1);
        for (var i = start; i < rows.Count; i++) {
            if (!rows[i].IsSectionHeader) return rows[i];
        }
        for (var i = start - 1; i >= 0; i--) {
            if (!rows[i].IsSectionHeader) return rows[i];
        }
        return null;
    }

    private void RebuildClippings() {
        IEnumerable<Clipping> query = _allClippings;
        if (_selectedNav is { IsAll: false } nav) {
            query = query.Where(c => string.Equals(c.BookName, nav.Key, StringComparison.Ordinal));
        }
        var keyword = _searchText.Trim();
        if (keyword.Length > 0) {
            var k = keyword;
            var type = _searchType;
            query = query.Where(c => MatchClipping(c, k, type));
        }

        var ordered = (_sortDescending
            ? query.OrderByDescending(c => c.ClippingDate, StringComparer.Ordinal)
            : query.OrderBy(c => c.ClippingDate, StringComparer.Ordinal)).ToList();

        // 整批替换;逐条 Add 会产生与条目数同量级的界面通知,数千条时足以卡死 UI 线程
        var items = new List<ListItem>(ordered.Count);
        foreach (var clip in ordered) {
            items.Add(ToListItem(clip));
        }
        Items.ReplaceAll(items);
        ClipTable.ReplaceAll(ordered);
        // 有一次性还原请求(行级删除)就落回原处,否则仍是第一条(切节点/改搜索/改排序等)。
        SelectedItem = PickRowAfterRebuild() ?? Items.FirstOrDefault();
        // 表格侧**跟着列表选中走**(两处装的是同一批实例,见 SyncSelectionFromTable 注释)。
        // 早前取 ClipTable.FirstOrDefault():删除后 SelectedItem 已还原到原位,表格却指向
        // 第 0 行,而 SelectedClipTable 的 setter 会无条件用表格那行覆写右栏 Detail(抑制开关
        // 管不到它)⇒ 详情显示第 0 行、菜单却操作还原行。取 SelectedItem 的实体即三者同源。
        SelectedClipTable = SelectedItem?.Clipping;
        if (SelectedItem == null) ClearDetail();
    }

    private void RebuildLookups() {
        IEnumerable<Lookup> query = _allLookups;
        // 选中具体生词时中栏会切成「查询 / 标注」两段(见 BuildWordDomainItems)。
        var selectedWord = _selectedNav is { IsAll: false } nav ? nav.Key : null;
        if (selectedWord != null) {
            var word = selectedWord;
            query = query.Where(l => string.Equals(l.Word, word, StringComparison.OrdinalIgnoreCase));
        }
        var keyword = _searchText.Trim();
        if (keyword.Length > 0) {
            var k = keyword;
            query = query.Where(l =>
                (l.Word?.Contains(k, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (l.Usage?.Contains(k, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (l.Title?.Contains(k, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        var ordered = (_sortDescending
            ? query.OrderByDescending(l => l.Timestamp, StringComparer.Ordinal)
            : query.OrderBy(l => l.Timestamp, StringComparer.Ordinal)).ToList();

        var containing = selectedWord != null
            ? FindClippingsContainingWord(selectedWord)
            : new List<Clipping>();

        // 整批替换;逐条 Add 会产生与条目数同量级的界面通知
        // (要不要切段由 BuildWordDomainItems 自己判 —— 判据放那儿自检才够得着。)
        Items.ReplaceAll(BuildWordDomainItems(ordered, containing, selectedWord, keyword.Length > 0));
        LookupTable.ReplaceAll(ordered);
        // 标题行不是记录 ⇒ 自动选中要跳过它,否则一进生词域右栏就是个空面板。
        // 同 RebuildClippings:行级删除带了还原请求时落回原处(挑行时同样跳过标题行)。
        SelectedItem = PickRowAfterRebuild() ?? Items.FirstOrDefault(i => !i.IsSectionHeader);
        // 同 RebuildClippings:表格选中跟随列表选中(同一批实例),否则 setter 会用错误的行覆写详情。
        // 选中的是「标注」段的剪贴行时 Lookup 为 null ⇒ 表格不选中,详情仍由 SelectedItem 一侧负责。
        SelectedLookupTable = SelectedItem?.Lookup;
        if (SelectedItem == null) ClearDetail();
    }

    /// <summary>
    /// 生词域中栏的行序列:切成「查询」「标注」两段(各带一行小标题)。
    ///
    /// **为什么单独抽一个方法**:无头自检拿不到真库数据(CI 跑的是空库),而"切段结构对不对"
    /// 恰恰是这次改动最该钉住的东西 —— 抽出来它才够得着(自检 new 一个空 VM 就能调)。
    /// 非 static 是因为 <c>ToListItem(Lookup)</c> 要读实例上的词干/词频索引。
    ///
    /// <paramref name="selectedWord"/> 为 null(全部生词视图)或 <paramref name="hasSearch"/> 为 true 时
    /// **不切段**,输出一条平表:
    /// · 全部生词是跨词的一条平表,切段没有意义;
    /// · 搜索筛的是中栏的内容,而标注段不参与这个筛选口径 —— 与其留一段不受搜索影响的内容
    ///   让人以为搜索坏了,不如整段收起。
    /// 这两个判据**刻意放在函数里而不是调用处**:放调用处,自检就只能验结构、验不到判据本身。
    ///
    /// 空段不出标题行:没有内容还留一行「0 条…」只是噪音。
    /// </summary>
    public List<ListItem> BuildWordDomainItems(
        IReadOnlyList<Lookup> lookups, IReadOnlyList<Clipping> clippings,
        string? selectedWord, bool hasSearch) {
        var sectioned = selectedWord != null && !hasSearch;
        var items = new List<ListItem>(lookups.Count + clippings.Count + 2);
        if (sectioned && lookups.Count > 0) {
            items.Add(SectionHeader(string.Format(CultureInfo.CurrentCulture, Strings.Ui_Text_LookupCount, lookups.Count)));
        }
        foreach (var lookup in lookups) items.Add(ToListItem(lookup));
        if (sectioned && clippings.Count > 0) {
            items.Add(SectionHeader(string.Format(CultureInfo.CurrentCulture, Strings.Ui_Text_ClippingCount, clippings.Count)));
        }
        // 标注段的行**一定**含这个词(它们就是这么筛出来的),所以生词必然画得出高亮 ——
        // 高亮用的词就用 selectedWord,与筛选同源,不另取一份。
        foreach (var clip in clippings) items.Add(ToListItem(clip, selectedWord));
        return items;
    }

    /// <summary>
    /// 一行分组标题。<c>Key</c> 留空、不挂 Clipping/Lookup ⇒ 即使被选中,
    /// 右栏也只会拿到空详情(见 <see cref="RebuildDetailFromListItem"/>)。
    /// </summary>
    private static ListItem SectionHeader(string title) => new() { Key = string.Empty, SectionTitle = title };

    /// <summary>
    /// 找出**正文里出现过这个词**的标注。
    ///
    /// 口径原样沿用右栏原先那段列表(2026-09-22 把它挪到中栏、成为独立一段):
    /// · 单字词返回空 —— 一个字几乎命中每一条,列出来只是噪音;
    /// · 顺序跟随中栏的排序开关(按时间),与标注域的列表一致 ——
    ///   挪过来之后它就是"中栏的一个列表",排序按钮理应管到它。
    /// </summary>
    private List<Clipping> FindClippingsContainingWord(string word) {
        var matched = new List<Clipping>();
        if (word.Length <= 1) return matched;
        foreach (var clip in _allClippings) {
            var content = clip.Content.Replace(AppConstants.SpaceForNewLine, Environment.NewLine);
            if (content.Trim().Length == 0) continue;
            if (!content.Contains(word, StringComparison.OrdinalIgnoreCase)) continue;
            matched.Add(clip);
        }
        return (_sortDescending
            ? matched.OrderByDescending(c => c.ClippingDate, StringComparer.Ordinal)
            : matched.OrderBy(c => c.ClippingDate, StringComparer.Ordinal)).ToList();
    }

    private static bool MatchClipping(Clipping c, string k, string type) {
        bool Hit(string? s) => !string.IsNullOrEmpty(s) && s.Contains(k, StringComparison.OrdinalIgnoreCase);
        if (type == Strings.Ui_Search_Type_Books) return Hit(c.BookName);
        if (type == Strings.Ui_Search_Type_Author) return Hit(c.AuthorName);
        if (type == Strings.Ui_Search_Type_Content) return Hit(c.Content);
        if (type == Strings.Ui_Search_Type_Note) {
            return c.BriefType == (long)BriefType.Note && (Hit(c.Content) || Hit(c.BookName));
        }
        return Hit(c.Content) || Hit(c.BookName) || Hit(c.AuthorName);
    }

    /// <summary>
    /// 剪藏 → 列表行。<paramref name="emphasisWord"/> 非空时把正文里的它**加粗**
    /// (生词域的中栏:那一段列的就是"正文里出现过这个词的剪藏",生词藏在中间得自己找)。
    /// 其余场合传 null —— 高亮只服务于"正在看某个生词"这个语境,无关列表不加。
    /// </summary>
    private static ListItem ToListItem(Clipping clip, string? emphasisWord = null) {
        var (typeText, kind) = TypeTextMap.Of(clip.BriefType);
        var primary = Flatten(clip.Content);
        return new ListItem {
            Key = clip.Key,
            Primary = primary,
            PrimarySegments = WordEmphasis.Split(primary, emphasisWord),
            Book = clip.BookName ?? string.Empty,
            Place = (clip.PageNumber ?? 0) > 0
                ? string.Format(CultureInfo.CurrentCulture, Strings.Ui_Text_Page, clip.PageNumber ?? 0)
                : string.Empty,
            Time = clip.ClippingDate ?? string.Empty,
            TypeText = typeText,
            Kind = kind,
            Clipping = clip
        };
    }

    private ListItem ToListItem(Lookup lookup) {
        var wordKey = lookup.WordKey ?? string.Empty;
        string stem = string.Empty, frequency = string.Empty;
        if (wordKey.Length > 0 && _vocabByWordKey.TryGetValue(wordKey, out var vocab)) {
            stem = vocab.Stem ?? string.Empty;
            frequency = vocab.Frequency is > 0 ? vocab.Frequency.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;
        }
        var extra = new List<string>();
        if (stem.Length > 0 && !string.Equals(stem, lookup.Word, StringComparison.OrdinalIgnoreCase)) {
            extra.Add(string.Format(CultureInfo.CurrentCulture, Strings.Ui_Text_Stem, stem));
        }
        if (frequency.Length > 0) {
            extra.Add(string.Format(CultureInfo.CurrentCulture, Strings.Ui_Text_Frequency, frequency));
        }

        var usage = Flatten(lookup.Usage ?? string.Empty);
        var primary = usage.Length > 0 ? usage : (lookup.Word ?? string.Empty);
        return new ListItem {
            Key = string.Concat(wordKey, "\u0001", lookup.Timestamp ?? string.Empty),
            Primary = primary,
            PrimarySegments = WordEmphasis.Split(primary, lookup.Word),
            Book = lookup.Title ?? string.Empty,
            Time = lookup.Timestamp ?? string.Empty,
            Extra = string.Join(" · ", extra),
            TypeText = string.Empty,
            Kind = TypeKind.None,
            Lookup = lookup,
            LookupWordKey = wordKey
        };
    }

    private static string Flatten(string? text) =>
        string.IsNullOrEmpty(text)
            ? string.Empty
            : text.Replace(AppConstants.SpaceForNewLine, " ").Replace("\r", " ").Replace("\n", " ").Trim();

    // —— 详情面板 ——

    private void RebuildDetailFromListItem() {
        // 分组标题行不是一条记录,没有详情可显示 —— 空面板(而不是留着上一行的内容,
        // 那会让人以为面板是陈旧的)。
        if (_selectedItem == null || _selectedItem.IsSectionHeader) {
            ClearDetail();
            return;
        }
        if (_selectedItem.Clipping != null) {
            Detail = BuildClippingDetail(_selectedItem.Clipping);
        } else if (_selectedItem.Lookup != null) {
            ShowVocabDetail(_selectedItem.Lookup);
        } else {
            ClearDetail();
        }
    }

    /// <summary>
    /// 拼剪藏详情。正文按 <see cref="EmphasisWord"/> 切分出高亮段 ——
    /// 生词域里从「标注」段点进来的这一条,中栏那行**已经**把生词加粗了,
    /// 右栏同一句话不加,用户看到的就是"高亮时灵时不灵"(2026-09-24 报的正是这个)。
    ///
    /// <see cref="EmphasisWord"/> 为 null(标注域 / 回收站)时切出来是整段未命中,
    /// 渲染与改动前逐字一致 —— 所以这里不必再判一次域。
    /// </summary>
    private DetailModel BuildClippingDetail(Clipping clip) {
        var (typeText, kind) = TypeTextMap.Of(clip.BriefType);
        var place = (clip.PageNumber ?? 0) > 0
            ? string.Format(CultureInfo.CurrentCulture, Strings.Ui_Text_Page, clip.PageNumber ?? 0)
            : string.Empty;
        var subtitle = string.Join(" · ", new[] { clip.AuthorName ?? string.Empty, place }
            .Where(s => s.Length > 0));

        var emphasis = EmphasisWord;

        var model = new DetailModel {
            HasSelection = true,
            Title = clip.BookName ?? string.Empty,
            Subtitle = subtitle,
            TypeText = typeText,
            Kind = kind,
            Time = clip.ClippingDate ?? string.Empty
        };

        if (kind == TypeKind.Note) {
            var key = NoteKey(clip.BookName ?? string.Empty, clip.PageNumber ?? 0);
            var quote = _noteHighlightMap.TryGetValue(key, out var value) ? value : string.Empty;
            return new DetailModel {
                HasSelection = true,
                Title = model.Title,
                Subtitle = model.Subtitle,
                TypeText = model.TypeText,
                Kind = kind,
                Time = model.Time,
                HasQuote = quote.Length > 0,
                QuoteLabel = Strings.Ui_Type_Highlight,
                Quote = quote,
                QuoteSegments = WordEmphasis.Split(quote, emphasis),
                HasNote = true,
                NoteLabel = Strings.Ui_Type_Note,
                Note = clip.Content,
                NoteSegments = WordEmphasis.Split(clip.Content, emphasis)
            };
        }

        return new DetailModel {
            HasSelection = true,
            Title = model.Title,
            Subtitle = model.Subtitle,
            TypeText = model.TypeText,
            Kind = kind,
            Time = model.Time,
            HasBody = true,
            Body = clip.Content,
            BodySegments = WordEmphasis.Split(clip.Content, emphasis)
        };
    }

    /// <summary>
    /// 拼生词详情。<paramref name="definition"/> 是**已经拿到的**在线释义(音标 + 释义行),
    /// 为 <c>null</c> 时只是不显示那一块 —— 发起联网查询走 <see cref="ShowVocabDetail"/>。
    /// </summary>
    private DetailModel BuildVocabDetail(Lookup seed, WordDefinition? definition = null) {
        var word = seed.Word;
        var wordKey = seed.WordKey ?? string.Empty;
        string stem = string.Empty, frequency = string.Empty;
        if (wordKey.Length > 0 && _vocabByWordKey.TryGetValue(wordKey, out var vocab)) {
            stem = vocab.Stem ?? string.Empty;
            frequency = vocab.Frequency is > 0 ? vocab.Frequency.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;
        }

        var lookupEntries = new List<string>();
        foreach (var lookup in _allLookups.Where(l => string.Equals(l.WordKey, wordKey, StringComparison.OrdinalIgnoreCase))
                                          .OrderBy(l => l.Timestamp, StringComparer.Ordinal)) {
            var usage = lookup.Usage?.Replace(AppConstants.SpaceForNewLine, Environment.NewLine) ?? string.Empty;
            if (usage.Trim().Length == 0) continue;
            lookupEntries.Add(lookup.Title is { Length: > 0 }
                ? string.Concat(usage, string.Format(CultureInfo.CurrentCulture, AppConstants.BookTitleFormat, lookup.Title))
                : usage);
        }

        // 「这个词出现过的标注」**不再拼进正文** —— 2026-09-22 起挪到中栏、成为独立一段
        // (见 FindClippingsContainingWord)。右栏只有 330px,20 条长标注挤在里面根本读不了;
        // 中栏本来就空着,而且它本来就是个列表。
        // 副标题里**仍报条数**:那是个有用的概览(要看明细就去点中栏那一段)。
        var clippingCount = FindClippingsContainingWord(word).Count;

        var builder = new StringBuilder();
        foreach (var entry in lookupEntries) builder.Append("• ").Append(entry.Trim()).Append('\n');

        var body = builder.ToString().TrimEnd();

        var stats = new List<string>();
        if (stem.Length > 0 && !string.Equals(stem, word, StringComparison.OrdinalIgnoreCase)) {
            stats.Add(string.Format(CultureInfo.CurrentCulture, Strings.Ui_Text_Stem, stem));
        }
        if (frequency.Length > 0) {
            stats.Add(string.Format(CultureInfo.CurrentCulture, Strings.Ui_Text_Frequency, frequency));
        }
        if (lookupEntries.Count > 0) {
            stats.Add(string.Format(CultureInfo.CurrentCulture, Strings.Ui_Text_LookupCount, lookupEntries.Count));
        }
        if (clippingCount > 0) {
            stats.Add(string.Format(CultureInfo.CurrentCulture, Strings.Ui_Text_ClippingCount, clippingCount));
        }

        // 释义正文:超长时(只有百科会)截断 —— 不截的话几百字会把下面的标注挤出屏幕
        var fullDefinition = definition?.ToDisplayText() ?? string.Empty;
        var preview = DefinitionPreview.Shorten(fullDefinition);

        return new DetailModel {
            HasSelection = true,
            Title = word,
            Subtitle = string.Join(" · ", stats),
            HasBody = true,
            Body = body,
            // 右栏这几句用法与中栏的「查询」段是同一批句子 —— 只在中栏加粗、右栏不加,
            // 同一句话两种样子,看上去就像高亮坏了,所以两边同源。
            BodySegments = WordEmphasis.Split(body, word),
            HasDefinition = definition is not null,
            DefinitionLabel = DescribeDefinitionSource(definition),
            Definition = _definitionExpanded ? fullDefinition : preview.Text,
            HasDefinitionOverflow = definition is not null && preview.Shortened,
            DefinitionToggleLabel = _definitionExpanded ? Strings.Ui_Definition_Collapse : Strings.Ui_Definition_Expand
        };
    }

    /// <summary>
    /// 「展开全文 / 收起」。只改显示长度,所以重走一遍拼装即可(字段只在一处组装)——
    /// 与在线释义结果回来时同一个理由,别在这里复制旧 DetailModel 改字段。
    /// </summary>
    public void ToggleDefinitionExpanded() {
        if (_definitionSeed is not { } seed) return;
        if (!_definitionCache.TryGetValue(seed.Word, out var definition) || definition is null) return;
        _definitionExpanded = !_definitionExpanded;
        Detail = BuildVocabDetail(seed, definition);
    }

    /// <summary>
    /// 释义块的标题,形如「在线释义 · 百度百科」。
    /// **必须带来源**:百科段会误命中同名条目(实测查「谢了」命中的是**同名歌曲**),
    /// 把来源亮出来,用户一眼就能判断这条可不可信;来源取不到时才退回不带来源的说法。
    /// </summary>
    private static string DescribeDefinitionSource(WordDefinition? definition) {
        if (definition is null) return string.Empty;
        if (definition.Source.Length == 0) return Strings.Ui_Word_OnlineDefinition;
        // 百科不是词典:标题写成「百科摘要 · 百度百科」,免得用户把它当词义读
        var format = definition.IsEncyclopedia
            ? Strings.Ui_Word_OnlineDefinitionEncyclopedia
            : Strings.Ui_Word_OnlineDefinitionFrom;
        return string.Format(CultureInfo.CurrentCulture, format, definition.Source);
    }

    /// <summary>
    /// 清空详情面板。**必须走这里,不要直接 <c>Detail = DetailModel.Empty</c>** ——
    /// 清空的同时要取消在飞的查词:否则晚到的释义会把已经清掉的面板又填回**上一个词**的内容
    /// (结果回来时只比对了"是不是同一个词",而面板早就不显示它了)。
    /// </summary>
    private void ClearDetail() {
        _definitionSeed = null;
        _definitionCancellation?.Cancel();
        Detail = DetailModel.Empty;
    }

    /// <summary>
    /// 显示生词详情,**并顺手发起一次在线释义查询**(本次会话已查过就直接用缓存)。
    /// 两个入口(中栏选中 / 列表行选中)都走这里 —— 免得"查词"这件事散在几处。
    /// </summary>
    private void ShowVocabDetail(Lookup seed) {
        var word = seed.Word;
        _definitionSeed = seed;
        _definitionExpanded = false;   // 换词就收起
        Detail = BuildVocabDetail(seed, _definitionCache.TryGetValue(word, out var cachedDefinition) ? cachedDefinition : null);

        // 已经查过(不论有没有释义)就不再打接口,否则来回切选中项会反复发请求
        if (OnlineDefinitionAllowed && word.Trim().Length > 0 && !_definitionCache.ContainsKey(word)) {
            StartDefinitionLookup(word);
        }
    }

    private void StartDefinitionLookup(string word) {
        _definitionCancellation?.Cancel();
        _definitionCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _definitionCancellation = cancellation;
        _ = LoadDefinitionAsync(word, cancellation.Token);
    }

    /// <summary>
    /// 查一个词的在线释义,拿到后**原地补进详情面板**。
    /// 拿不到(没联网 / 没这个词 / 接口变了)就什么都不做:那一块不显示,不弹提示、不报错 ——
    /// 与「检查更新」同一条口径。
    /// </summary>
    private async Task LoadDefinitionAsync(string word, CancellationToken cancellationToken) {
        WordDefinition? definition;
        try {
            // 去抖:手快时(方向键连着切词)先等一下,期间被取消就一个请求都不发
            await Task.Delay(DefinitionDebounceMilliseconds, cancellationToken).ConfigureAwait(true);
            definition = await WordDefinitionService.LookupAsync(word, cancellationToken: cancellationToken)
                .ConfigureAwait(true);
        } catch (OperationCanceledException) {
            return;   // 选中项换过了 —— 不是"没有释义",什么都不记
        }

        if (cancellationToken.IsCancellationRequested) return;
        _definitionCache[word] = definition;

        // 结果回来时用户可能已经切到别的词了 ⇒ 丢掉,否则旧词的释义会盖在新词的详情上
        if (_definitionSeed is not { } seed || !string.Equals(seed.Word, word, StringComparison.OrdinalIgnoreCase)) return;
        if (definition is null) return;   // ★ 没有释义 / 没联网 ⇒ 不显示

        // 重新走一遍拼装(而不是"复制旧模型再改字段"):字段只在一处组装,将来加字段不会漏
        Detail = BuildVocabDetail(seed, definition);
    }

    /// <summary>复制当前详情为纯文本(右键「复制」/ 动作按钮用)。</summary>
    public string BuildCopyText() {
        if (!_detail.HasSelection) return string.Empty;
        var builder = new StringBuilder();
        builder.AppendLine(_detail.Title);
        if (_detail.Subtitle.Length > 0) builder.AppendLine(_detail.Subtitle);
        if (_detail.HasDefinition) builder.AppendLine().AppendLine(_detail.DefinitionLabel).AppendLine(_detail.Definition);
        if (_detail.HasQuote) builder.AppendLine().AppendLine(_detail.QuoteLabel).AppendLine(_detail.Quote);
        if (_detail.HasNote) builder.AppendLine().AppendLine(_detail.NoteLabel).AppendLine(_detail.Note);
        if (_detail.HasBody) builder.AppendLine().AppendLine(_detail.Body);
        return builder.ToString().TrimEnd();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>
    /// 释放本 VM 持有的托管资源:在飞的在线释义查询(<see cref="_definitionCancellation"/>)
    /// 与数据库会话。**幂等**。此前的漏洞是 <see cref="_definitionCancellation"/> 从不释放:
    /// 它只被"下一次查词"取消/替换,窗口关闭后最后那个 CTS 就悬着(连同其注册的定时器)。
    ///
    /// 调用方:<c>MainWindow.OnClosed</c>(关窗,以及切语言时重建窗口关闭旧窗)与
    /// <c>MainWindow.TryRebuildWindow</c>。会话释放复用 <see cref="ReleaseSession"/>。
    /// </summary>
    public void Dispose() {
        _definitionCancellation?.Cancel();
        _definitionCancellation?.Dispose();
        _definitionCancellation = null;
        ReleaseSession();
    }
}
