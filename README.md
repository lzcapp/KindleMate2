# Kindle Mate `2`

![](docs/images/banner.png#gh-light-mode-only)
![](docs/images/banner_dark.png#gh-dark-mode-only)

[![GitHub License](https://img.shields.io/github/license/lzcapp/KindleMate2?style=for-the-badge)](https://github.com/lzcapp/KindleMate2/blob/main/LICENSE) &ensp; [![GitHub Release](https://img.shields.io/github/v/release/lzcapp/KindleMate2?style=for-the-badge)](https://github.com/lzcapp/KindleMate2/releases/latest) &ensp; [![GitHub Release](https://img.shields.io/github/v/release/lzcapp/KindleMate2?include_prereleases&style=for-the-badge)
](https://github.com/lzcapp/KindleMate2/releases)

**Kindle Mate 2** 是一款Kindle标注/笔记、Kindle生词本内容管理程序，旨在在 [Kindle Mate](https://web.archive.org/web/20231205072358/https://kmate.me/) 停止更新后提供替代的解决方案。

**Kindle Mate 2** is a program for managing Kindle's clippings/notes and Kindle's vocabulary list, aiming to provide an alternative solution after the [Kindle Mate](https://web.archive.org/web/20231205072358/https://kmate.me/) stopped updating.

<img src="https://github.com/user-attachments/assets/cfaeb54e-f237-4803-af61-23beb77a65f8" width="35px">**README** &ensp; [![中文](https://img.shields.io/badge/README-%E4%B8%AD%E6%96%87-red?style=for-the-badge
)](#) &ensp; [![English](https://img.shields.io/badge/README-English-blue?style=for-the-badge
)](README.en.md)

## 为什么选择 Kindle Mate 2

- **免费开源**：GPL-3.0 许可，无付费墙、无功能阉割。
- **无容量限制**：标注、生词与查询记录保存在本机 SQLite（`KM2.dat`），不设条数上限。
- **无需账号**：不用注册或登录，不依赖任何云服务。
- **三大桌面系统**：Windows / macOS / Linux 均有原生发布包。
- **本地数据**：书、标注与生词保存在本机；仅「检查更新」与词典查询会联网，触发条件与范围见下方「联网行为」。
- **支持 KMate 迁移**：内置一键迁移 KMate 的 `km3.dat`，合并去重、不覆盖现有库，也不改动原文件（见下方「从 KMate 迁移」）。

如果你正在用 KMate，遇到容量限制、按平台付费，或希望在 Linux 上使用，可以直接把已有数据迁过来。

## 系统要求

- **Windows**：`Windows 10 1809` 或更高（.NET 10 的要求）—— `KindleMate2_{arm64,x64,x86}[_runtime].zip`
- **macOS**：`macOS 11`（Apple Silicon）/ `macOS 10.15`（Intel）或更高 —— `KindleMate2_macos-{arm64,x64}.dmg`
- **Linux**：`KindleMate2_{linux-x64,linux-arm64}[_runtime].tar.gz`
- **架构**: `x86` 或 `x64` 或 `ARM64`
- **三个平台的 Kindle 设备同步均已支持**（USB 大容量存储 + MTP）：Windows 原生支持 MTP；macOS 包里内嵌 libmtp（见下方「第三方组件」）；Linux 走系统自带的 libmtp（见下）

依赖运行时（runtime）的版本需要安装对应平台的 [.NET 10 运行时](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)（Windows 需 Desktop Runtime）；文件名带 `_runtime` 的是**自包含**包，无需安装。macOS 只提供自包含包。

### 下载与运行

Windows / Linux 各提供两种包：带 `_runtime` = **自包含**（免装 .NET 运行时）；不带该后缀 = 需先安装上面的运行时。

- **Windows**：解压 `.zip` 后运行 `KindleMate2.exe`（64 位系统取 `KindleMate2_x64[_runtime].zip`）；库文件建在程序所在目录（与旧版一致）
- **Linux**：解压后运行 `./kindlemate2` —— 启动器会自动切到数据目录再拉起程序，不必手动 `cd`
  ```bash
  mkdir -p ~/KindleMate2 && tar -xzf KindleMate2_linux-x64_runtime.tar.gz -C ~/KindleMate2
  ~/KindleMate2/kindlemate2
  ```
  库文件在 `~/.local/share/KindleMate2/`（遵守 XDG，可用环境变量 `KINDLEMATE2_HOME` 覆盖）。
  归档已保留可执行位；若用图形化解压工具导致权限丢失，`chmod +x kindlemate2 KindleMate2` 即可。
  > **从旧版 tar.gz 升级**：旧库还在原解压目录，先搬一次 ——
  > `mkdir -p ~/.local/share/KindleMate2 && cp 旧目录/KM2.dat ~/.local/share/KindleMate2/`
- **macOS**：打开 `.dmg`，把 `KindleMate2.app` 拖进 Applications。产物**未做公证**（无 Apple 开发者账号），
  首次启动需清除隔离标记，或右键应用选「打开」：
  ```bash
  xattr -dr com.apple.quarantine "/Applications/KindleMate2.app"
  ```
   库文件固定在 `~/Library/Application Support/KindleMate2/`。

### 验证下载

每个 Release 都附 `SHA256SUMS`（SHA-256 清单）、`SHA256SUMS.asc`（维护者 GPG 签名）与公钥 `KindleMate2-release-key.asc`：

```bash
gpg --import KindleMate2-release-key.asc
gpg --verify SHA256SUMS.asc SHA256SUMS
sha256sum -c SHA256SUMS        # Windows 可用 Get-FileHash
```

应用内「检查更新」在下载安装包后，也会自动按 `SHA256SUMS` 校验 SHA-256。

### 从旧版升级

库文件（`KM2.dat`）与程序同目录，所以**把新包解压覆盖到原来的目录就行** —— 标注与生词本会自动沿用，
既不需要导入，也不需要重新配置。

- **从 Windows Forms 版（≤ `2026.09.07`）升级**：解压覆盖到原目录后，双击的仍是 `KindleMate2.exe`（可执行文件名与旧版一致）。
  建议取 `_runtime` 自包含包 —— 旧壳依赖的是 .NET 8 运行时，而不带该后缀的新包要求 .NET 10。
  与新版同名的文件会被覆盖；旧壳遗留的其它文件（如 `DarkModeForms.dll`、`ReaLTaiizor.dll`）留着不影响使用，删掉也可以。
- **从 `2026.09.13`–`2026.09.23`（含两端）的版本升级**：那一版的可执行文件名是 `KindleMate2.Avalonia.exe`，
  升级后请改用同目录的 `KindleMate2.exe`。新版 Windows 包另附一个同名的**一次性兼容启动器**
  （内容与 `KindleMate2.exe` 相同），让旧快捷方式与旧版「检查更新」的重启都落到新版；
  确认迁移后可把它和旧的 `KindleMate2.Avalonia.dll` 一并删掉。
- **从旧 Linux tar.gz 升级**：库还在原来的解压目录，先搬一次（见上方 Linux 一节）。
- **想把程序换到新目录**：**Windows 上**数据目录就是程序目录 —— 新目录首次运行会新建一个空库，
  把旧的 `KM2.dat` 拷进新目录即可，也可以用「管理 → 导入 Kindle Mate 2 数据库」把旧库整份合并进来。
  **Linux / macOS 的数据目录固定在** `~/.local/share/KindleMate2/` / `~/Library/Application Support/KindleMate2/`
  （见上方各平台一节）—— 换程序目录**不会**新建空库，库也不会跟着走；要迁移数据请把 `KM2.dat` 放进数据目录。

> **升级后打不开（`Method not found`）？** 若看到
> `打开失败: Method not found: 'Void … ImportManager..ctor(…)`，说明启动的是残留的旧
> `KindleMate2.Avalonia.exe`：关掉报错窗口，运行同目录的 `KindleMate2.exe` 即可；`KM2.dat` 数据不受影响。

> 主题与语言**不会**随库迁移：旧版把这两项存在库里，新版存在系统的应用数据目录
> （Windows 为 `%APPDATA%\KindleMate2\settings.json`），升级后需要重新选一次。

## 从 KMate 迁移

![图示：km3.dat → Kindle Mate 2 → KM2.dat，合并去重，数据留在本机](docs/images/kmate-migration.svg)

应用内顶栏提供显眼的 **「从 KMate 迁移」** 按钮（「管理 → 导入 KMate 数据库」是同一入口）：

1. **找到 `km3.dat`**：完全退出 KMate，在 KMate 的数据目录（或程序目录）中找到 `km3.dat`。
2. **选择文件**：点击「从 KMate 迁移」查看图文指南，再点「选择 km3.dat 并开始迁移」。Kindle Mate 2 只读取源文件，不会改动它，并在数据目录的 `Imports` 下留一份副本。
3. **自动合并去重**：标注（含原始行）、生词本与查询记录会合并入当前库；相同内容自动去重，已删除的生词不会被重新带回。
4. **核对导入结果**：完成后可在「管理 → 数据安全与导入记录」（或左下角「数据安全」）查看本次批次、来源文件与数量。

> 迁移是**合并**而不是覆盖：当前库中已有的数据会保留。迁移前建议先从「管理 → 备份」手动备份一次。

## 数据安全与长期保存

阅读数据值得长期保存。Kindle Mate 2 提供以下保护与追溯能力，并可在应用内 **「管理 → 数据安全与导入记录」** 查看当前状态：

- **回收站**：删除的**标注**会先进入回收站，可随时恢复；只有「清空回收站」才真正不可逆。删除的生词不进入回收站。
- **防止已删内容复活**：已删除的生词与查询会在库中保留防重复标记（墓碑），重新导入同一份文件时不会把它们带回来。
- **退出自动备份**：每次退出自动备份当前库到数据目录下的 `Backups/OnExit`，只保留最近 3 份；手动备份与维护前备份保存在 `Backups` 根目录。
- **导入批次溯源**：每次导入都会记录来源类型、源文件路径、时间、解析与新增数量，方便核对数据来自哪里。

## 构建

需要 .NET SDK 10 或更高（Avalonia 12 的 XAML 源生成器要求 Roslyn ≥ 4.14；
在 SDK 8/9 上它会被 Roslyn **静默跳过**，表现为满屏 `CS0103: The name 'InitializeComponent' does not exist`）。

```bash
dotnet build KindleMate2.sln -c Debug
dotnet test  KindleMate2.Tests/KindleMate2.Tests.csproj
```

> **本仓库不含任何 git 子模块**（`DarkModeForms` 子模块随旧壳一并退役，无需 `submodule update`）。

### 项目

解决方案含 10 个工程：`Shared` / `Domain` / `Infrastructure` / `Application` /
`Devices.Windows` / `Devices.Posix` / `Devices.MacOS` / `Devices.Linux` / `Avalonia`（**唯一桌面 UI**）/ `Tests`。分层与依赖关系见 [`arch.md`](arch.md)；
壳自身的构建、运行与无头自检见 [`KindleMate2.Avalonia/README.md`](KindleMate2.Avalonia/README.md)。

> 早期基于 Windows Forms / WPF 的两个壳已退役。需要对照旧版行为时，可用只读 tag **`winforms-final`**
> （如 `git show winforms-final:KindleMate2/FrmMain.cs`）；可直接使用的旧版见 Release **`2026.09.07`**
> （WinForms，单文件免安装）。
    
    
      
    

## 特性

- [x] 导入标注（`My Clippings.txt`）
- [x] 导入生词本（`vocab.db`）
- [x] 导入 Kindle Mate 数据库（迁移旧库）
- [x] 导入 Kindle Mate 2 数据库（`KM2.dat`，把别处一份库合并进来）
- [x] 一键从 KMate 迁移（`km3.dat`）：顶栏显眼入口 + 图文指南，合并去重、不改动原文件
- [x] 从已连接的 Kindle 设备导入（标注 + 生词本）
- [x] 同步到已连接的 Kindle 设备
- [x] 关于窗口显示已连接设备概览（连接方式 / 卷路径 / 固件 / 存储）
- [x] 编辑标注
- [x] 重命名生词（改名即合并该词的全部查询，撞名自动并入）
- [x] 删除（单条 / 整本书 / 某个词）；**回收站**可恢复**标注**删除（删除的生词无法恢复）
- [x] 防已删内容复活（墓碑机制，重复导入同一份文件不会带回已删生词与查询）
- [x] 数据安全与导入记录面板（回收站计数、防复活标记、退出自动备份、导入批次溯源）
- [x] 重命名书籍（书名 + 作者）
- [x] 分享选中标注为图片（PNG 分享卡）
- [x] 清理 / 重建 / 备份 / 清空数据库；退出时自动备份到 `Backups/OnExit`（保留最近 3 份）
- [x] 导出为 Markdown / CSV（可导入 Anki）/ JSON（结构化）/ Obsidian 库（双链 + frontmatter）/ Anki 牌组（`.apkg`，拖进 Anki 即可）
- [x] 统计功能
- [x] 夜间模式（深色模式）
- [x] 语言切换（简体中文 / 繁体中文 / English，或跟随系统）
- [x] 搜索功能（书名 / 作者 / 内容 / 笔记）
- [x] **跨平台**（Windows / Linux / macOS 均有发布包，设备同步三平台均支持 USB 大容量存储 + MTP）

## 联网行为

本程序**默认只做两件需要联网的事**，两件都不会发送你的书、你的标注或任何本机数据；
另有一项「导出 CSV（含释义）」**需你手动选择并确认**才会联网，默认不触发。

| 行为 | 何时发生 | 发出什么 | 怎么关 |
|---|---|---|---|
| 检查更新 | **启动时检查一次**（查到**本平台可安装**的新版本会弹「更新」提示，无新版本 / 检查失败 / 本平台没发资产保持静默），也可从「帮助 → 检查更新」手动触发 | 一个 HTTPS 请求到 GitHub Releases，只读取公开的版本信息 | 无独立开关（更新弹窗可勾选「跳过此版本」：仅对该版本不再自动提示，取消勾选即恢复自动提示） |
| 在线释义 | 在**生词本**里选中一个词时（详情面板右侧） | **该词本身**发给有道词典的公开接口 | 无开关（只在你浏览生词本并选中某个词时才会发生） |
| 导出 CSV（含释义） | 点「导出为 CSV（含释义）」并确认时 | **生词本里的全部生词**发给有道词典的公开接口，用于填 Definition 列 | **默认不触发**：不点这个菜单项就完全不联网；「导出为 CSV」（不带释义）是纯离线的 |

拿不到结果时**界面什么都不显示**（不弹错误框、不报错）；在线释义的结果只在本次会话内缓存，
**不写入数据库**。

其余功能全部离线可用：数据是本地 SQLite 文件（`KM2.dat`），设备读写走 USB，都不出网。

前两项不可关闭；「导出 CSV（含释义）」默认关，不主动点选就不会发生。若你需要**完全离线**的版本，
可以自行编译并去掉这些调用（本程序是开源的，GPL-3.0 许可）。

## 截图

<img src="docs/screenshots/01.png" width="100%">
<img src="docs/screenshots/02.png" width="100%">
<img src="docs/screenshots/03.png" width="100%">
<img src="docs/screenshots/04.png" width="100%">
<img src="docs/screenshots/05.png" width="100%">

## 小星星⭐历史

<a href="https://star-history.com/#lzcapp/KindleMate2&Date">
 <picture>
   <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=lzcapp/KindleMate2&type=Date&theme=dark" />
   <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=lzcapp/KindleMate2&type=Date" />
   <img alt="Star History Chart" src="https://api.star-history.com/svg?repos=lzcapp/KindleMate2&type=Date" />
 </picture>
</a>

## 第三方组件

macOS 发布包内嵌以下两个库（**均未经修改**，以动态链接方式使用），用于访问 MTP 模式的 Kindle
（2024 年及以后发布的 Kindle —— 12 代 Paperwhite、Colorsoft、Scribe —— 在 macOS 上不会挂载为磁盘）：

| 库 | 版本 | 许可证 | 用途 |
| --- | --- | --- | --- |
| [libmtp](https://libmtp.sourceforge.io/) | 1.1.23 | LGPL-2.1-or-later | MTP 协议实现 |
| [libusb](https://libusb.info/) | 1.0.30 | LGPL-2.1-or-later | libmtp 的 USB 传输后端 |

按 LGPL-2.1 的要求：许可证全文随包放在 `KindleMate2.app/Contents/Resources/licenses/`；
两个库的**对应源码随同一发布页提供**（`libmtp-1.1.23.tar.gz`、`libusb-1.0.30.tar.bz2`）。
依 LGPL-2.1 第 6b 条，你可以用自行编译的兼容版本替换 `Contents/Frameworks` 下的同名动态库
（替换后需重新签名，ad-hoc 即可：`codesign --force --deep --sign - "/Applications/Kindle Mate 2.app"`）。

构建与内嵌由 [`scripts/bundle-libmtp.sh`](scripts/bundle-libmtp.sh) 完成（从上面两个上游源码包
构建通用二进制，一次覆盖 osx-arm64 与 osx-x64），可在本机脱离 CI 单独运行。

**Linux 不内嵌这两个库**：libmtp / libusb 在绝大多数发行版里都是现成的软件包，随包再带一份
既臃肿又要重复履行 LGPL 义务。请按发行版安装，例如：

```bash
sudo apt install libmtp9 libusb-1.0-0        # Debian / Ubuntu
sudo dnf install libmtp libusb1              # Fedora / RHEL
sudo pacman -S libmtp libusb                 # Arch
```

缺少时 USB 大容量存储（2024 年以前机型）照常工作，只有 MTP 机型会读不到设备，日志里会说明原因。
