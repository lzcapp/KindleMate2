# KindleMate2.Avalonia

Kindle Mate 2 的 **Avalonia 桌面客户端**。数据/业务层（`Shared` / `Domain` /
`Infrastructure` / `Application`）原样复用，平台专有代码收敛在独立程序集里。

> 2026-09-13：原 WinForms 壳（`KindleMate2/`）与 `DarkModeForms` 子模块已**退役**，
> 本工程即当前唯一的桌面 UI，并已加入 `KindleMate2.sln`。

## 设计规范

**核心原则：UI 与跨平台可变；功能与行为须与原 WinForms 版完全一致。**
界面按原版布局复刻（内容优先列表 + 右侧预览面板、搜索命令栏），并按设计系统自主打磨：
- 设计令牌：5 阶冷中性表面 + 唯一强调色 `#7B8CFF` + 4 类标注标签色；正文对比度
  15.2:1、次要 6.3:1（过 WCAG AA）。深浅双主题，默认跟随系统。
- 全部定义在 `App.axaml`（`ThemeDictionaries` + 控件样式），无第三方 UI 库。
- 图表是自研的 `Charts/ChartControl.cs`（重写 `Render(DrawingContext)` 自绘，零依赖）。
- 若用到 `DataGrid`，其主题须在 `App.axaml` 显式包含
  （`avares://Avalonia.Controls.DataGrid/Themes/Fluent.xaml`）—— 缺它会**整个渲染不出来**。

> **有意偏离原版之处**（均在代码注释与提交说明中标注）：导出失败改为弹窗（原版静默）、
> 清理数据库增加确认框（原版无）、统计截图成功后 Yes/No 追问（原版无条件打开）、
> **删除进回收站且可恢复**（原版直接连原始行一起删）、
> **新增菜单「导入 Kindle Mate 2 数据库」**（原版只有「导入 Kindle Mate 数据库」一条 ——
> 两者底层是同一套扁平 schema，单列入口是为了让用户看清导入的是哪种来源）。

## 平台与目标框架

| 工程 | TFM | 说明 |
|---|---|---|
| `KindleMate2.Avalonia` | **按宿主 OS 条件化**：非 Windows 宿主上 `net10.0`；Windows 宿主上 `net10.0-windows;net10.0` | Windows 用 `WinExe`，其他平台用 `Exe` |
| `KindleMate2.Devices.Windows` | `net10.0-windows` | Kindle 设备 USB 盘符 + MTP(MediaDevices) 实现，仅 Windows TFM 引用 |
| `KindleMate2.Devices.Posix` | `net10.0` | macOS / Linux 共用的设备实现（libmtp P/Invoke + libusb 只读探测 + 卷扫描） |
| `KindleMate2.Devices.MacOS` / `KindleMate2.Devices.Linux` | `net10.0` | Posix 实现的薄壳（候选挂载根不同） |
| 其余类库 | `net10.0` | 纯跨平台 |

设备层通过 `IDeviceManager` 抽象：Windows 用 `Devices.Windows`，macOS 用 `Devices.MacOS`，
Linux 用 `Devices.Linux`（由 `Services/DatabaseSession.CreateDeviceManager` 按平台选择）；
三者之外的平台才由 `Application.Services.NullDeviceManager` 兜底（如实报告「未连接」）。

## 构建与运行

Avalonia 12.x 的 XAML 生成器要求 Roslyn ≥ 4.14，因此**最低可用 SDK 是 10**（SDK 8 的 Roslyn 是 4.8、
SDK 9 是 4.12，都不够）。低版 SDK 下 Roslyn 不报错，只发一条 CS9057 警告就**静默跳过**生成器，
于是 `InitializeComponent` 与所有 x:Name 字段都未被声明，每个 `.axaml.cs` 满屏 CS0103。

```bash
# Windows（含设备支持）
dotnet build KindleMate2.Avalonia/KindleMate2.Avalonia.csproj -f net10.0-windows -c Debug
dotnet run   --project KindleMate2.Avalonia/KindleMate2.Avalonia.csproj -f net10.0-windows

# 跨平台
dotnet build KindleMate2.Avalonia/KindleMate2.Avalonia.csproj -f net10.0 -c Debug
```

启动后**自动使用程序当前目录下的 `KM2.dat`**：文件不存在会按当前 schema 自动建库；
库损坏或结构不完整时不做自动修补，会给出本地化的友好错误提示（缺表时在状态栏列出缺失的表名；其余情况按异常类别提示，原始异常只写入日志）。
**没有"选择数据库"入口** —— 与原版行为一致。
主题与语言偏好记录在系统的应用数据目录（Windows 为 `%APPDATA%\KindleMate2\settings.json`）。

## 无头自检

两套自检都不开窗口，用于 CI 与本机验证：

```bash
# 只读链路：列表 / 详情 / 统计 / 关于 / 设置 / 搜索 / 多语言
KindleMate2(.exe) --smoke <db> [out.txt]

# 写操作端到端：导入 → 导出 → 备份 → 重命名 → 编辑标注 → 删除 → 清理 → 重建
#              → 清空 → 空库重导 → 删整本/删整词 → 回收站(删除→可见→恢复→回主表)
#              → 重复 key 导入 → 批量插入降级 → 日志出口
KindleMate2(.exe) --ops <db> <clippings.txt> <vocab.db> <out.txt> [旧格式库样本]
```

`--ops` **全程在临时副本上执行**，不会改动传入的库。测试夹具见
`Documents\KindleMate2\fixtures\`（不在仓库内）。

## 注意

- **数据库 schema**：只读写**本程序生成的库**（扁平 `clippings(key, content, bookname, …)`）。
  仓库根原有的 `KM2.db` 属于另一套关系型 schema（`books` + `clippings.book_id` +
  `source_clippings`），**任何现有导入器都不支持**，已从仓库移除（样本保留在仓库外的
  测试夹具目录，仅供回归测试用）。旧数据的迁入通道是
  「管理 → 导入 Kindle Mate 数据库 / 导入 Kindle Mate 2 数据库 / 导入 KMate 数据库」——
  其中「Kindle Mate 2 数据库」是本程序**自己的**库格式（`KM2.dat`），用于把别处一份库合并进来。
- **跨平台现状**：Windows / macOS / Linux 三个平台的 **Kindle 设备同步均已支持**
  （USB 大容量存储 + MTP）：Windows 原生支持 MTP；macOS 包内嵌 libmtp（见根 README「第三方组件」）；
  Linux 走系统自带的 libmtp / libusb（缺失时仅 MTP 机型不可用，USB 大容量存储照常，日志会说明原因）。
  三者之外的平台才由 `NullDeviceManager` 兜底。
  **各平台发布包已由 `release.yml` 覆盖**（Windows 6 个 zip + Linux 4 个 tar.gz + macOS 2 个 dmg）。
- **界面文案**一律走 `Shared.Strings`（简/繁/英三套），不要在 XAML / VM 里写死中文。
  新增文案需同步改 4 个 resx 并手工补 `Strings.Designer.cs` 的强类型属性。
- **日志**：库层（`Application` / `Infrastructure` / `Devices.*`）一律用
  `Shared.Diagnostics.AppLog`，**不要写 `Console.WriteLine`** —— Windows 上是 `WinExe`（无控制台），
  写 Console 的消息无人接收。App 层用 `Services.FileLogSink` 注入 sink，落到**程序目录**的
  `error.log`（已被 `.gitignore` 的 `*.log` 覆盖）。
  **自检路径（`--smoke` / `--ops`）不注入文件 sink** —— 它们的日志打在 stderr，避免污染 `error.log`。
- **CI**：`.github/workflows/build.yml` 在 windows 上跑全量构建 + 单测 + `--smoke` / `--ops` 自检，
  在 ubuntu/macOS 上跑跨平台构建 + 单测 + `--smoke` / `--ops` 自检。
  **`release.yml`** 负责发布：`version`（版本号唯一来源）→ `publish`（Windows 6 变体 zip）→
  `publish-linux`（ubuntu 上发布 linux-x64 / linux-arm64 × 框架依赖/自包含，tar.gz）→
  `publish-macos`（macOS 上发布自包含 .app，打包成 .dmg）→ `release`。
  **Linux 产物必须在 Unix runner 上打包** —— 从 NTFS 打出的归档记录不出可执行位，
  解压出来是 644、直接运行会 permission denied；打包前必须 `chmod +x`。
  包内另带 `kindlemate2` 启动器：程序按「当前工作目录」定位库（与原版一致），而双击/从别处调用时
  工作目录并不在解压目录 —— 启动器先切到 XDG 数据目录（`$KINDLEMATE2_HOME` 或
  `~/.local/share/KindleMate2`）再 exec 真程序；自检也走启动器，所以这段逻辑同样被验到。
  **macOS 必须在 macOS runner 上做**：arm64 要求可执行文件签名有效（原生路径才会签），
  且 iconutil / codesign / hdiutil 只有 macOS 有。`.app` 里的 `launch` 脚本负责先 `cd` 到
  `~/Library/Application Support/KindleMate2/` 再 exec 真程序 —— Finder 启动时工作目录是 `/`，
  而库路径按「当前目录」解析（与原版一致）；**不能切进 .app 内部**（会丢数据且破坏 bundle 签名）。
