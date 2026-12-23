using System.Diagnostics;
using System.Globalization;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using KindleMate2.Shared;
using KindleMate2.Shared.Diagnostics;
using KindleMate2.Shared.Errors;

namespace KindleMate2.Application.Services;

/// <summary>要替换的目标形态。</summary>
public enum UpdateTarget {
    /// <summary>macOS 的 <c>.app</c> 包(从 .dmg 里取出)。</summary>
    MacOsAppBundle,

    /// <summary>解压即用的目录(Linux 的 tar.gz、Windows 的 zip)。</summary>
    Directory,
}

/// <summary>
/// 下载并安装更新 —— "更新并自动重启"的落地部分。
///
/// **为什么不让当前进程自己替换自己**:Windows 上运行中的 exe 被占用、macOS 上正在运行的 .app
/// 也不宜原地改写。通行做法是**派一个独立脚本**:它先等当前进程退出,再替换文件,最后重新启动。
///
/// 分工上刻意让 .NET 侧多做一点:解压(<see cref="Extract"/>)与校验在托管代码里完成,脚本只做
/// "等退出 → 合并覆盖 → 重启"三件事。这样脚本足够简单以致能读懂,而解压/覆盖这些真正会出错的
/// 步骤可以在测试里真的跑一遍(不需要真的替换自己)。
/// </summary>
public static class UpdateInstaller {
    /// <summary>
    /// 未注入 <c>httpClient</c> 时使用的下载客户端。**静态复用** —— 每次下载新建 HttpClient
    /// 会各自持有连接池、socket 无法复用(TIME_WAIT 堆积)。超时是下载专用的 10 分钟,
    /// 与检查更新/查词各自保留自己的超时,不共用一个实例。
    /// </summary>
    private static readonly HttpClient DownloadClient = new() { Timeout = TimeSpan.FromMinutes(10) };

    /// <summary>
    /// 下载资产到临时目录并解压好,返回**待安装内容的目录**;macOS 例外 —— 那里返回下载到的 dmg
    /// (挂载镜像只能靠 <c>hdiutil</c>,不适合在托管代码里做)。
    /// </summary>
    public static async Task<string> PrepareAsync(UpdateAsset asset, UpdateTarget target,
        IProgress<double>? progress = null, HttpClient? httpClient = null, CancellationToken cancellationToken = default) {
        var downloaded = await DownloadAsync(asset, progress, httpClient, cancellationToken).ConfigureAwait(false);
        if (target == UpdateTarget.MacOsAppBundle) {
            return downloaded;
        }

        var prepared = Path.Combine(Path.GetDirectoryName(downloaded)!, "prepared");
        Directory.CreateDirectory(prepared);
        Extract(downloaded, prepared);
        AppLog.Write($"[UpdateInstaller] 已解压到 {prepared}");
        return prepared;
    }

    /// <summary>下载到临时目录,返回文件路径。失败抛异常(调用方要提示用户)。</summary>
    public static async Task<string> DownloadAsync(UpdateAsset asset, IProgress<double>? progress = null,
        HttpClient? httpClient = null, CancellationToken cancellationToken = default) {
        // 资产名来自发布页 JSON:含路径分隔符/相对段时 Path.Combine 会把文件落到临时目录之外,
        // 这里直接拒绝(正常资产名从不含分隔符;UpdateChecker 侧共用同一处判定)。
        // 先校验再建目录 —— 非法名一个临时目录都不该落。
        if (!UpdateAsset.IsSafeName(asset.Name)) {
            AppLog.Write($"[UpdateInstaller] 非法的资产名(含路径分隔符或相对段):{asset.Name}");
            throw new UserFacingException(Strings.Update_Error_InvalidAsset);
        }
        var fileName = asset.Name;

        var directory = Path.Combine(TempRoot, "km2-update-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, fileName);

        try {
            // httpClient 是测试注入点:注入则用注入的,否则复用静态实例(不再每次新建)。
            var client = httpClient ?? DownloadClient;

            using var response = await client.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var total = asset.Size > 0 ? asset.Size : response.Content.Headers.ContentLength ?? 0;

            // 写入流必须在校验之前关闭/落盘 —— 否则 File.OpenRead 会因文件仍被占用而失败。
            long written = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var destination = File.Create(target)) {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0) {
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    written += read;
                    if (total > 0) {
                        progress?.Report((double)written / total);
                    }
                }
            }

            AppLog.Write($"[UpdateInstaller] 已下载 {asset.Name}({written} 字节)");

            // 下载完立刻校验完整性(清单缺失/命中不到/哈希不一致一律中止)。放在解压/替换之前
            // —— 坏包不该走到"删旧包"那一步。
            await VerifyChecksumAsync(asset, target, client, cancellationToken).ConfigureAwait(false);

            return target;
        } catch {
            // fail-closed:清单缺失/哈希不符都会抛到这里。半成品/未校验过的包不该留在临时目录
            // (这里的所有文件流都已随 try 作用域退出而关闭,删得掉)。
            TryDeleteDirectory(directory);
            throw;
        }
    }

    /// <summary>临时目录根。生产恒为系统临时目录;测试改写它以隔离「失败清理」断言。</summary>
    internal static string TempRoot { get; set; } = Path.GetTempPath();

    /// <summary>替换脚本的落盘目录。生产恒为系统临时目录;测试改写它以隔离「守卫拒绝时未落脚本」断言。</summary>
    internal static string ScriptTempRoot { get; set; } = Path.GetTempPath();

    private static void TryDeleteDirectory(string directory) {
        try { Directory.Delete(directory, true); } catch { /* best effort */ }
    }

    /// <summary>
    /// 用发布页的 <c>SHA256SUMS</c> 校验下载文件:清单缺失、命中不到、或哈希不一致,一律抛异常中止。
    /// **失败关闭** —— 不存在"没清单就跳过"的路径(2026-09 全项目审查改:带 SHA256SUMS 的发布
    /// 自 2026.09.24 起恒有该资产,正常更新永远拿得到清单;缺失即发布/页面异常,不该装)。
    /// </summary>
    private static async Task VerifyChecksumAsync(UpdateAsset asset, string filePath, HttpClient client,
        CancellationToken cancellationToken) {
        if (string.IsNullOrWhiteSpace(asset.ChecksumUrl)) {
            throw new UserFacingException(string.Format(CultureInfo.CurrentCulture,
                Strings.Update_Error_ChecksumMissing, asset.Name));
        }

        string checksumText;
        try {
            checksumText = await client.GetStringAsync(asset.ChecksumUrl, cancellationToken).ConfigureAwait(false);
        } catch (Exception ex) {
            throw new UserFacingException(Strings.Update_Error_ChecksumDownloadFailed, ex);
        }

        var expected = ParseExpectedHash(checksumText, asset.Name);
        if (expected is null) {
            throw new UserFacingException(string.Format(CultureInfo.CurrentCulture,
                Strings.Update_Error_ChecksumEntryMissing, asset.Name));
        }

        await using var stream = File.OpenRead(filePath);
        var actual = Convert.ToHexString(
            await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));

        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase)) {
            AppLog.Write($"[UpdateInstaller] {asset.Name} 的 SHA-256 不匹配(期望 {expected},实际 {actual}),已中止更新");
            throw new UserFacingException(string.Format(CultureInfo.CurrentCulture,
                Strings.Update_Error_ChecksumMismatch, asset.Name));
        }

        AppLog.Write($"[UpdateInstaller] {asset.Name} SHA-256 校验通过");
    }

    /// <summary>
    /// 解析 <c>sha256sum</c> 风格清单里某个文件名的哈希:行形如 <c>&lt;hex&gt;␠␠&lt;文件名&gt;</c>
    /// (GNU coreutils 在文本模式下可能带 <c>*</c> 前缀)。**只认合法的 64 位十六进制哈希** ——
    /// 清单被篡改/损坏时,哈希段可能是任意垃圾串,不校验就会把垃圾当作"期望哈希"返回,后续
    /// 比对失败的错误信息会误导(说"哈希不匹配",实际是清单坏了)。非法行视为无效、继续找下一行;
    /// 全部无效返回 null(调用方对"找不到"是 fail-closed,会中止更新)。
    ///
    /// <para>
    /// <b>只支持 GNU sha256sum 的文本输出格式</b>(本仓库 `release.yml` 在 dist 目录内直接
    /// <c>sha256sum KindleMate2_*.zip …</c> 生成:64 位小写 hex + 两个空格 + **裸文件名**、LF)。
    /// CRLF 由 <see cref="string.Trim()"/> 兼容;不支持 <c>./</c>/目录前缀的古板清单 —— 若哪天
    /// 清单生成方式改成带路径,这里会返回 null 让更新 fail-closed,而不是静默放过。
    /// </para>
    /// </summary>
    internal static string? ParseExpectedHash(string checksumText, string fileName) {
        foreach (var raw in checksumText.Split('\n')) {
            var line = raw.Trim();
            if (line.Length == 0) {
                continue;
            }
            var separator = line.IndexOf(' ');
            if (separator <= 0) {
                continue;
            }
            var hash = line[..separator];
            if (!IsSha256Hex(hash)) {
                continue;
            }
            var name = line[(separator + 1)..].Trim().TrimStart('*');
            if (string.Equals(name, fileName, StringComparison.Ordinal)) {
                return hash;
            }
        }
        return null;
    }

    /// <summary>严格判定:长度必须为 64 且全为十六进制字符(大小写均可)。</summary>
    private static bool IsSha256Hex(string value) {
        if (value.Length != 64) {
            return false;
        }
        foreach (var c in value) {
            if (c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F')) {
                continue;
            }
            return false;
        }
        return true;
    }

    /// <summary>按扩展名解压(tar.gz / zip)。两种发布产物都用得上,且两条路径都要能被测试真的跑一遍。</summary>
    public static void Extract(string archivePath, string destination) {
        Directory.CreateDirectory(destination);

        if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
            archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)) {
            // TarFile 能直接读 gzip 流,不必先手动解压
            using var file = File.OpenRead(archivePath);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            TarFile.ExtractToDirectory(gzip, destination, overwriteFiles: true);
            return;
        }

        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) {
            ZipFile.ExtractToDirectory(archivePath, destination, overwriteFiles: true);
            return;
        }

        AppLog.Write($"[UpdateInstaller] 不认识的安装包格式:{Path.GetFileName(archivePath)}");
        throw new UserFacingException(Strings.Update_Error_UnsupportedArchive);
    }

    /// <summary>当前平台对应的目标形态。</summary>
    public static UpdateTarget TargetForCurrentPlatform() =>
        OperatingSystem.IsMacOS() ? UpdateTarget.MacOsAppBundle : UpdateTarget.Directory;

    /// <summary>
    /// 本应用可执行文件的**基名**(不含扩展名)。三平台一致,取自
    /// <c>KindleMate2.Avalonia.csproj</c> 的 <c>AssemblyName</c>:Windows 的 <c>KindleMate2.exe</c>,
    /// 以及 Linux/macOS 启动器 <c>exec</c> 到的真程序 <c>KindleMate2</c>(启动脚本本身不会被
    /// <c>ProcessPath</c> 如实报告 —— <c>exec</c> 已把进程镜像换成真程序)。
    /// </summary>
    internal const string AppExecutableName = "KindleMate2";

    /// <summary>
    /// **历史遗留的 Windows 可执行名**(不带扩展名)。
    ///
    /// 2026.09.13–09.23 发布的 Windows 包叫 <c>KindleMate2.Avalonia.exe</c>(程序集名当时是
    /// <c>KindleMate2.Avalonia</c>),2026.09.24 起才改为 <c>KindleMate2.exe</c>。旧版内置的更新器
    /// 按 <c>Path.GetFileName(ProcessPath)</c> 重启(见 <see cref="WriteApplyScript"/>),xcopy
    /// 合并覆盖后新包又没有旧名文件,于是重启的是**残留的旧二进制** + 新版
    /// <c>KindleMate2.Application.dll</c> —— 旧壳调新库,报
    /// <c>MissingMethodException: ImportManager..ctor(...)</c>(2026-10-17 用户报障)。
    ///
    /// **旧名只在 Windows 上用过**(macOS/Linux 的启动器/真程序名历史上一直是 <c>KindleMate2</c>),
    /// 所以只有 Windows 接受它;且它只是**迁移桥**,不是第二种合法安装形态。
    /// </summary>
    internal const string LegacyWindowsExecutableName = "KindleMate2.Avalonia";

    /// <summary>
    /// **可执行文件名守卫**:<paramref name="executablePath"/> 的基名必须确实是本应用可执行文件。
    ///
    /// **为什么必须有**:<see cref="ApplyAndRestart"/> 拿可执行文件所在目录当**安装目录**去覆盖。
    /// 若应用是以 <c>dotnet KindleMate2.dll</c> 启动的,<c>Environment.ProcessPath</c> 是
    /// <c>dotnet.exe</c>,其目录是 **.NET 运行时安装目录** —— 脚本会把新包 <c>xcopy</c> 进去,
    /// 破坏的是共享运行时,后果远超本应用。开发期跑 dll、或用别的方式宿主时不具备自动替换的前提,
    /// 应当明确报错而不是静默替换(与 <see cref="ResolveAppBundlePath"/> 同一套风格)。
    ///
    /// **口径说明**:本方法只校验**可执行文件名**,不校验可执行文件所在的目录/安装位置 —— 所以
    /// <c>dotnet run</c> 等开发场景下 apphost 同样叫 <c>KindleMate2.exe</c>、也会通过。这已覆盖
    /// 实际会破坏共享运行时的 `dotnet …dll` 场景;更强的"安装位置"判定不在本次范围(2026-10 审阅口径)。
    ///
    /// **Windows 额外接受旧名 <see cref="LegacyWindowsExecutableName"/>**:2026.09.13–09.23 的
    /// 用户机器上 <c>ProcessPath</c> 就是旧名,若在这里拒绝,"从旧版升级"的用户永远走不到自动更新
    /// (只能手动下载)。接受它之后,替换脚本会以规范名 <c>KindleMate2.exe</c> 重启(见
    /// <see cref="ResolveWindowsLaunchFileName"/>),下一次启动就完成迁移。macOS/Linux **不接受**
    /// 旧名:那里历史上从没叫过 <c>KindleMate2.Avalonia</c>,接受它只会把守卫的覆盖面白放开。
    ///
    /// 同时作为**快速失败**入口供 UI 在下载前调用(避免非安装形态白下载一整包);替换脚本生成前
    /// 仍会再校验一次,防调用方绕过。
    /// </summary>
    public static void EnsureInstalledLayout(string? executablePath) {
        var name = string.IsNullOrEmpty(executablePath) ? string.Empty : Path.GetFileNameWithoutExtension(executablePath);
        if (string.Equals(name, AppExecutableName, StringComparison.OrdinalIgnoreCase)) {
            return;
        }
        // Windows 上的旧名(2026.09.13–09.23)是待迁移的安装形态,不是非法宿主。
        if (OperatingSystem.IsWindows() &&
            string.Equals(name, LegacyWindowsExecutableName, StringComparison.OrdinalIgnoreCase)) {
            return;
        }
        throw new UserFacingException(string.Format(CultureInfo.CurrentCulture,
            Strings.Update_Error_NotInstalledLayout, Path.GetFileName(executablePath), AppExecutableName));
    }

    /// <summary>
    /// 替换脚本里 Windows 该用哪个可执行文件名重启(只对 Windows 调用)。
    ///
    /// 从旧名 <see cref="LegacyWindowsExecutableName"/> 启动时返回规范名 <c>KindleMate2.exe</c>
    /// —— 这是迁移的关键一步:新包内虽有旧名的兼容启动器(见 csproj 的
    /// <c>Km2AddLegacyWindowsLauncher</c>),但**替换后再按旧名重启会让迁移永远完不成**,
    /// 每次都停在兼容副本上。其余名字原样返回 <see cref="Path.GetFileName(string)"/>。
    /// </summary>
    internal static string ResolveWindowsLaunchFileName(string executablePath) {
        var fileName = Path.GetFileName(executablePath);
        return string.Equals(Path.GetFileNameWithoutExtension(fileName), LegacyWindowsExecutableName,
            StringComparison.OrdinalIgnoreCase)
            ? AppExecutableName + ".exe"
            : fileName;
    }

    /// <summary>
    /// 生成替换脚本并分离启动它。**调用方随后应立即退出应用** —— 脚本在等我们退出。
    /// </summary>
    /// <param name="preparedPath"><see cref="PrepareAsync"/> 的返回值(dmg 或已解压目录)。</param>
    /// <param name="executablePath">当前可执行文件完整路径。</param>
    /// <param name="processId">当前进程 id,脚本靠它等我们退出。</param>
    public static string ApplyAndRestart(string preparedPath, string executablePath, int processId) {
        var scriptPath = WriteApplyScript(preparedPath, executablePath, processId);

        // 分离启动:脚本要活过当前进程,所以不能用"父进程等子进程"的普通方式
        var startInfo = OperatingSystem.IsWindows()
            ? new ProcessStartInfo { FileName = "cmd.exe", Arguments = $"/c \"{scriptPath}\"", UseShellExecute = false, CreateNoWindow = true }
            : new ProcessStartInfo { FileName = "/bin/sh", Arguments = $"\"{scriptPath}\"", UseShellExecute = false };

        Process.Start(startInfo);
        AppLog.Write($"[UpdateInstaller] 已启动替换脚本 {scriptPath}(等待 PID {processId} 退出)");
        return scriptPath;
    }

    /// <summary>
    /// 生成替换脚本并落盘,**不启动**它。先过**可执行文件名守卫** —— 非法形态一个脚本都不该写出来。
    /// 与启动分离是为了让守卫与脚本内容可在测试里直接验证(启动会真的跑替换脚本)。
    ///
    /// Windows 的重启名走 <see cref="ResolveWindowsLaunchFileName"/>:从旧名
    /// <see cref="LegacyWindowsExecutableName"/> 启动的更新,替换后按**规范名**
    /// <c>KindleMate2.exe</c> 重启,完成改名迁移(否则每次更新都会停在兼容副本上)。
    ///
    /// **为什么不能靠"更新时顺手删掉旧 exe"代替迁移**:真正会踩坑的是**已经发布出去的旧版本**内置
    /// 的更新器 —— 它的重启脚本由旧代码在旧机器上生成,写死了旧的 <c>start</c> 目标,我们无法回改。
    /// 因此只能在**新包**里带一个旧名兼容启动器(csproj Target <c>Km2AddLegacyWindowsLauncher</c>),
    /// 让旧脚本按旧名启动时落到新版程序上;删旧文件反而会让旧脚本的 <c>start</c> 指向不存在的路径。
    /// </summary>
    internal static string WriteApplyScript(string preparedPath, string executablePath, int processId) {
        EnsureInstalledLayout(executablePath);

        var installDirectory = Path.GetDirectoryName(executablePath)!;

        var (script, extension) = OperatingSystem.IsWindows()
            ? (BuildWindowsScript(preparedPath, installDirectory, processId, ResolveWindowsLaunchFileName(executablePath)), ".cmd")
            : OperatingSystem.IsMacOS()
                ? (BuildMacOsScript(preparedPath, ResolveAppBundlePath(executablePath), processId), ".sh")
                : (BuildLinuxScript(preparedPath, installDirectory, processId), ".sh");

        var scriptPath = Path.Combine(ScriptTempRoot, "km2-apply-update-" + Guid.NewGuid().ToString("N")[..8] + extension);
        File.WriteAllText(scriptPath, script);
        return scriptPath;
    }

    /// <summary>
    /// 从可执行文件路径反推 <c>.app</c> 包路径(<c>/Applications/Kindle Mate 2.app/Contents/MacOS/…</c>)。
    /// 不在 .app 里(开发期直接跑 dll)时抛异常 —— 那种情况下"自动替换"本来就不适用。
    /// </summary>
    internal static string ResolveAppBundlePath(string executablePath) {
        var directory = new DirectoryInfo(Path.GetDirectoryName(executablePath)!);
        while (directory is not null) {
            if (directory.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) {
                return directory.FullName;
            }
            directory = directory.Parent;
        }

        throw new UserFacingException(Strings.Update_Error_NotAppBundle);
    }

    /// <summary>
    /// macOS:等进程退出 → 挂载 dmg → **整包替换** → 去隔离标记 → 卸下并重启。
    /// 整包替换是 macOS 的标准做法(<c>.app</c> 自带全部内容),顺序必须是先移除旧包再拷新的。
    ///
    /// <c>hdiutil attach</c> 偶发 <c>Resource temporarily unavailable</c>(CI 与真机都见过)。
    /// 这段脚本是在**旧进程已经退出之后**才跑的 —— 一旦挂载失败就 <c>exit 1</c>,用户会看到
    /// 「点了更新并重启,应用却消失了」,只能自己重新打开。故重试 3 次、间隔 3 秒;
    /// 每次重试前先 detach 清残留,保证幂等;3 次都失败才放弃。
    /// </summary>
    internal static string BuildMacOsScript(string dmgPath, string appPath, int processId) => $"""
        #!/bin/bash
        # Kindle Mate 2 自动更新脚本(由应用生成)。等旧进程退出后再动手 —— 否则等于拆掉自己脚下的地板。
        while kill -0 {processId} 2>/dev/null; do sleep 0.3; done

        mount="$(mktemp -d)"
        attached=0
        for i in 1 2 3; do
          if hdiutil attach "{dmgPath}" -nobrowse -readonly -mountpoint "$mount" >/dev/null; then
            attached=1
            break
          fi
          hdiutil detach "$mount" >/dev/null 2>&1 || true
          if [ "$i" -lt 3 ]; then sleep 3; fi
        done
        [ "$attached" -eq 1 ] || exit 1

        rm -rf "{appPath}"
        cp -R "$mount/KindleMate2.app" "{appPath}" || exit 1

        # 下载来的包带隔离标记,不清掉会被 Gatekeeper 拦下
        xattr -dr com.apple.quarantine "{appPath}" 2>/dev/null || true

        hdiutil detach "$mount" >/dev/null 2>&1 || true
        rmdir "$mount" 2>/dev/null || true

        open "{appPath}"
        """;

    /// <summary>
    /// Linux:等进程退出 → **合并覆盖**安装目录 → 重新启动。
    /// 刻意不 <c>rm -rf</c> 安装目录:那是用户自己解压出来的位置,不归我们管;
    /// 合并覆盖最多留下几个旧文件,远比误删用户目录安全。
    /// </summary>
    internal static string BuildLinuxScript(string preparedDirectory, string installDirectory, int processId,
        string launcherName = "kindlemate2") => $"""
        #!/bin/bash
        # Kindle Mate 2 自动更新脚本(由应用生成)。
        while kill -0 {processId} 2>/dev/null; do sleep 0.3; done

        cp -R "{preparedDirectory}"/. "{installDirectory}/" || exit 1
        cd "{installDirectory}" && ./{launcherName} &
        """;

    /// <summary>
    /// Windows:等进程退出 → 覆盖安装目录 → 重新启动。
    /// 必须等进程真的退出:运行中的 exe 被占用,直接覆盖会失败(这正是不能自己更新自己的原因)。
    /// </summary>
    internal static string BuildWindowsScript(string preparedDirectory, string installDirectory, int processId,
        string exeName = "KindleMate2.exe") => $"""
        @echo off
        rem Kindle Mate 2 自动更新脚本(由应用生成)
        :waitloop
        tasklist /FI "PID eq {processId}" 2>NUL | find "{processId}" >NUL
        if not errorlevel 1 (
            timeout /t 1 /nobreak >NUL
            goto waitloop
        )

        xcopy /E /Y /I "{preparedDirectory}" "{installDirectory}" >NUL || exit /b 1
        start "" "{Path.Combine(installDirectory, exeName)}"
        """;
}
