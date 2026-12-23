using System.Management;
using KindleMate2.Application.Models;
using KindleMate2.Application.Services;
using KindleMate2.Domain.Entities.KM2DB;
using KindleMate2.Shared;
using KindleMate2.Shared.Constants;
using KindleMate2.Shared.Entities;
using MediaDevices;
using KindleMate2.Shared.Diagnostics;
using KindleMate2.Shared.Errors;
using KindleMate2.Shared.Threading;

namespace KindleMate2.Devices.Windows;

/// <summary>
/// Windows 专有的 Kindle 设备检测与同步:USB 盘符枚举 + MTP(MediaDevices)+ WMI 事件监听。
/// 接口 <see cref="IDeviceManager"/> 定义在 Application 层,本类是其 Windows 实现。
/// </summary>
public class DeviceManager : IDeviceManager {
    /// <summary>从设备取回的文件数(My Clippings.txt + vocab.db),用于按「第几个文件」上报进度。</summary>
    private const int DeviceFileCount = 2;

    private ManagementEventWatcher? _usbDeviceArrivalWatcher;
    private ManagementEventWatcher? _usbDeviceRemovalWatcher;
    private ManagementEventWatcher? _mtpDeviceArrivalWatcher;
    private ManagementEventWatcher? _mtpDeviceRemovalWatcher;

    private Device.Type _deviceType = Device.Type.Unknown;
    private string _driveLetter = string.Empty;
    private readonly string _versionFilePath;

    /// <summary>设备变化事件后的防抖上报器。WMI 事件可能在 <see cref="Dispose"/> 之后才到达,
    /// 释放竞态统一由 <see cref="DebouncedAction"/> 处理,与 POSIX 实现共用同一份语义。</summary>
    private readonly DebouncedAction _debounce;

    public Device.Type DeviceType => _deviceType;
    public string DriveLetter => _driveLetter;
    public bool IsConnected => !string.IsNullOrWhiteSpace(_driveLetter);

    public event Action<bool>? ConnectionChanged;

    /// <summary>状态变化后的防抖时长,与 POSIX 实现取同一值。</summary>
    private static readonly TimeSpan DebounceInterval = TimeSpan.FromMilliseconds(2500);

    public DeviceManager(string versionFilePath) {
        _versionFilePath = versionFilePath;
        _debounce = new DebouncedAction(DebounceInterval, OnDebounceElapsed);
    }

    /// <summary>
    /// 启动 WMI 设备监听。**注意:当前 Avalonia 壳尚未调用本方法**(全仓只有接口声明、各平台实现
    /// 与测试引用它) —— 所以下面这条"二次调用会泄漏上一组 watcher"的保护目前属**防御性修复**;
    /// 等壳按预期接线后,重复调用/窗口重建不会再泄漏 WMI 订阅。
    /// </summary>
    public void StartWatching() {
        IsKindleConnected();

        // 幂等/重入保护:二次调用时先释放上一组 watcher —— 否则旧 watcher 既不再被 Stop、
        // 也不再被 Dispose,会持续持有 WMI 订阅(句柄泄漏,且设备事件被重复上报)。
        StopWatchers();

        const string usbCreationQuery = "SELECT * FROM Win32_DeviceChangeEvent WHERE EventType = 2";
        _usbDeviceArrivalWatcher = new ManagementEventWatcher(usbCreationQuery);
        _usbDeviceArrivalWatcher.EventArrived += UsbDeviceEventHandler;
        _usbDeviceArrivalWatcher.Start();

        const string usbDeletionQuery = "SELECT * FROM Win32_DeviceChangeEvent WHERE EventType = 3";
        _usbDeviceRemovalWatcher = new ManagementEventWatcher(usbDeletionQuery);
        _usbDeviceRemovalWatcher.EventArrived += DeviceRemovedEventHandler;
        _usbDeviceRemovalWatcher.Start();

        const string mtpCreationQuery = "SELECT * FROM __InstanceCreationEvent WITHIN 2 WHERE TargetInstance ISA 'Win32_PnPEntity'";
        _mtpDeviceArrivalWatcher = new ManagementEventWatcher(mtpCreationQuery);
        _mtpDeviceArrivalWatcher.EventArrived += MtpDeviceEventHandler;
        _mtpDeviceArrivalWatcher.Start();

        const string mtpDeletionQuery = "SELECT * FROM __InstanceDeletionEvent WITHIN 2 WHERE TargetInstance ISA 'Win32_PnPEntity'";
        _mtpDeviceRemovalWatcher = new ManagementEventWatcher(mtpDeletionQuery);
        _mtpDeviceRemovalWatcher.EventArrived += DeviceRemovedEventHandler;
        _mtpDeviceRemovalWatcher.Start();
    }

    /// <summary>停止并释放全部 WMI watcher,并把字段置空;可重复调用(幂等)。</summary>
    private void StopWatchers() {
        StopWatcher(ref _usbDeviceArrivalWatcher);
        StopWatcher(ref _usbDeviceRemovalWatcher);
        StopWatcher(ref _mtpDeviceArrivalWatcher);
        StopWatcher(ref _mtpDeviceRemovalWatcher);
    }

    private static void StopWatcher(ref ManagementEventWatcher? watcher) {
        watcher?.Stop();
        watcher?.Dispose();
        watcher = null;
    }

    private readonly object _lockObj = new object();

    /// <summary>
    /// 是否有一次昂贵探测(MTP 会 <c>Connect()</c> + <c>DownloadFile</c>,秒级)正在跑。
    /// 旧实现把整段探测包在 <see cref="_lockObj"/> 里,后果是 UI 状态刷新 / 8 秒轮询 / 防抖回调
    /// **互相阻塞**在锁上,而且每次都重开一次 MTP 会话。现在探测在锁外执行,并发调用者不排队,
    /// 直接拿最近一次结果 —— 详见 <see cref="IsKindleConnected"/>。
    /// </summary>
    private int _probeInFlight;

    /// <summary>最近一次探测完成的时间(UTC)。用于合并短时间内的重复探测,避免反复开 MTP 会话。</summary>
    private DateTime _lastProbeUtc = DateTime.MinValue;

    /// <summary>
    /// 探测结果缓存窗口。窗口内重复调用直接复用上次结果 ——
    /// 8 秒轮询、用户动作(同步 / 从设备导入 / 关于页)以及测试里的重入调用,可能在很短时间
    /// 内各触发一次探测;没有缓存就会连开数次 MTP 会话(单会话协议,既慢又可能与导入/写回抢设备)。
    /// 取 1.5 秒:远短于 8 秒轮询,不至于让"刚拔了设备"滞后太久。
    ///
    /// 注意作用范围:UI 的设备状态只由 <c>MainWindow</c> 的 8 秒轮询刷新(见
    /// <c>RefreshDeviceStatusAsync</c>),本缓存只减少探测次数、**不改变 UI 刷新节奏**
    /// (拔设备后最多等下一轮轮询)。Windows 的 WMI 事件链路(<c>StartWatching</c> /
    /// <c>ConnectionChanged</c>)目前没有在 Avalonia 壳里接线,属既有缺口,不在本类内解决 ——
    /// 因此"启动时 StartWatching 与首次刷新连调数次"并不成立,缓存的实际收益是合并轮询与用户动作。
    /// </summary>
    private static readonly TimeSpan ProbeCacheDuration = TimeSpan.FromMilliseconds(1500);

    public bool IsKindleConnected() {
        // ① 已有探测在飞:不排队等待(旧实现的持锁阻塞就在这里),直接给最近一次已知结果。
        if (Volatile.Read(ref _probeInFlight) != 0) {
            return IsConnected;
        }

        // ② 结果还在缓存窗口内:复用,不再开一次 MTP 会话。
        lock (_lockObj) {
            if (DateTime.UtcNow - _lastProbeUtc < ProbeCacheDuration) {
                return IsConnected;
            }
        }

        // ③ 抢到"本轮唯一探测者"才真正探测;抢不到说明别人刚抢到,用其结果即可。
        if (Interlocked.CompareExchange(ref _probeInFlight, 1, 0) != 0) {
            return IsConnected;
        }

        try {
            // 昂贵探测全部在锁外执行。探测函数只读、不改共享状态;结果在锁内一次性写回。
            var usbDrive = TryProbeUsbDevice();
            var connected = usbDrive != null || TryProbeMtpDevice();

            lock (_lockObj) {
                if (usbDrive != null) {
                    _driveLetter = usbDrive;
                    _deviceType = Device.Type.USB;
                } else if (connected) {
                    _driveLetter = @"\Internal Storage\";
                    _deviceType = Device.Type.MTP;
                } else {
                    _driveLetter = string.Empty;
                    _deviceType = Device.Type.Unknown;
                }
                _lastProbeUtc = DateTime.UtcNow;
                return connected;
            }
        } catch (Exception ex) {
            // 保持既有语义:探测抛异常时返回 false 且不改动已缓存的状态。
            AppLog.Write($"[IsKindleConnected] {ex}");
            return false;
        } finally {
            Volatile.Write(ref _probeInFlight, 0);
        }
    }

    public string GetKindleVersionText() {
        if (string.IsNullOrWhiteSpace(_driveLetter)) {
            return string.Empty;
        }

        var versionText = string.Empty;
        try {
            var kindleVersionPath = Path.Combine(_driveLetter, _versionFilePath);
            if (File.Exists(kindleVersionPath)) {
                using var reader = new StreamReader(kindleVersionPath);
                versionText = reader.ReadToEnd();
            }
        } catch (Exception ex) {
            AppLog.Write($"[GetKindleVersionText] {ex}");
        }
        return versionText;
    }

    /// <summary>
    /// 关于窗口「设备」段的数据源(见 <see cref="IDeviceManager.GetDeviceInfo"/>)。
    /// 不**额外**开新会话:连接与否复用既有探测(与状态栏同源)。注意该探测在没找到 USB 卷时
    /// 会走 <see cref="TryProbeMtpDevice"/>(对 MTP 机型本就 <c>Connect()</c> 一次)—— 这是既有行为,
    /// 本 getter 不为其单独再开一次;字段只用卷路径/DriveInfo/既有状态。
    /// Windows 的 MTP 分支拿不到固件与容量(<c>_driveLetter</c> 是 <c>\Internal Storage\</c>
    /// 这种非文件系统占位,不是盘符)——字段留 null,UI 隐藏对应行,只显示连接方式一行。
    /// </summary>
    public DeviceSummary? GetDeviceInfo() {
        if (!IsKindleConnected()) {
            return null;
        }

        if (_deviceType == Device.Type.MTP) {
            return new DeviceSummary(Device.Type.MTP, DrivePath: null, Firmware: null,
                TotalBytes: null, FreeBytes: null);
        }

        if (_deviceType == Device.Type.USB && !string.IsNullOrWhiteSpace(_driveLetter)) {
            return DeviceSummary.FromUsb(_driveLetter, GetKindleVersionText());
        }

        return null;
    }

    private void UsbDeviceEventHandler(object sender, EventArrivedEventArgs e) {
        DeviceEventHandler(sender);
    }

    private void MtpDeviceEventHandler(object sender, EventArrivedEventArgs e) {
        DeviceEventHandler(sender);
    }

    private void DeviceRemovedEventHandler(object sender, EventArrivedEventArgs e) {
        DeviceEventHandler(sender);
    }

    /// <summary>收到任一设备变化事件:重置防抖,静默后复检一次状态。释放后为空操作。</summary>
    private void DeviceEventHandler(object sender) {
        _debounce.Schedule();
    }

    private void OnDebounceElapsed() {
        IsKindleConnected();
        ConnectionChanged?.Invoke(IsConnected);
    }

    /// <summary>
    /// 只读探测 USB 大容量存储机型:返回命中卷的盘符(如 <c>D:\</c>),没找到返回 null。
    /// **不改动任何共享状态** —— 状态由 <see cref="IsKindleConnected"/> 在锁内统一写回,
    /// 于是探测本身可以安全地在锁外执行。
    /// </summary>
    private static string? TryProbeUsbDevice() {
        try {
            foreach (DriveInfo drive in DriveInfo.GetDrives()) {
                if (drive.DriveType != DriveType.Removable) {
                    continue;
                }
                var documentsDir = Path.Combine(drive.Name, AppConstants.DocumentsPathName);
                if (!Directory.Exists(documentsDir)) {
                    continue;
                }
                var clippingsPath = Path.Combine(documentsDir, AppConstants.ClippingsFileName);
                if (!File.Exists(clippingsPath)) {
                    continue;
                }
                return drive.Name;
            }
            return null;
        } catch (Exception e) {
            AppLog.Write(e);
            return null;
        }
    }

    /// <summary>
    /// 探测 MTP 机型:开一次会话读 <c>system/version.txt</c> 以确认设备可用。
    /// **昂贵**(<c>Connect()</c> + <c>DownloadFile</c>),但同样不改动共享状态,可在锁外执行。
    /// </summary>
    private static bool TryProbeMtpDevice() {
        try {
            var device = FindKindleDevice();
            if (device == null) {
                return false;
            }

            try {
                device.Connect();
                const string internalStorage = @"\Internal Storage\";
                MediaDirectoryInfo? systemDir = device.GetDirectoryInfo(
                    Path.Combine(internalStorage, AppConstants.SystemPathName));
                var files = systemDir.EnumerateFiles(AppConstants.VersionFileName);
                var mediaFileInfos = files as MediaFileInfo[] ?? files.ToArray();
                if (mediaFileInfos.Length == 0) {
                    return false;
                }
                MediaFileInfo? file = mediaFileInfos[0];
                using var memoryStream = new MemoryStream();
                device.DownloadFile(file.FullName, memoryStream);
                memoryStream.Position = 0;
                using var reader = new StreamReader(memoryStream, leaveOpen: true);
                reader.ReadToEnd(); // Version read for validation only
                return true;
            } catch (Exception e) {
                AppLog.Write(e);
                return false;
            } finally {
                try { device.Disconnect(); } catch { /* best effort */ }
                // MediaDevice 构造即启动事件线程,只有 Dispose 才停 —— 只 Disconnect 会让线程 +
                // WPD 会话在 8 秒一次的探测里持续堆积(写回路径 SyncFileToDevice 早有正解)。
                device.Dispose();
            }
        } catch (Exception e) {
            AppLog.Write(e);
            return false;
        }
    }

    /// <summary>
    /// Copies files from the connected Kindle device to local backup paths.
    /// <paramref name="progress"/> 按「第几个文件」上报(共 <see cref="DeviceFileCount"/> 个):
    /// 两个文件都是整文件传输,几千条标注 / 几千词的大库上这一步本身就有可感知耗时。
    /// </summary>
    public bool ImportFilesFromDevice(string backupClippingsPath, string backupWordsPath, out Exception? exception,
        IProgress<OperationProgress>? progress = null) {
        exception = null;
        try {
            var documentPath = Path.Combine(_driveLetter, AppConstants.DocumentsPathName);
            var vocabularyPath = Path.Combine(_driveLetter, AppConstants.SystemPathName, AppConstants.VocabularyPathName);
            switch (_deviceType) {
                case Device.Type.USB: {
                    // 拔出后 _deviceType 若还停在 USB,Path.Combine("", "documents") 会退化成
                    // 相对路径,误读/误写本机工作目录里的文件。这里用 IsConnected 兜底。
                    if (!IsConnected) {
                        throw new UserFacingException(Strings.Kindle_Connect_Failed);
                    }
                    progress?.Report(new OperationProgress(OperationStage.ReadingFile, 0, DeviceFileCount));
                    File.Copy(Path.Combine(documentPath, AppConstants.ClippingsFileName), backupClippingsPath);
                    progress?.Report(new OperationProgress(OperationStage.ReadingFile, 1, DeviceFileCount));
                    File.Copy(Path.Combine(vocabularyPath, AppConstants.VocabFileName), backupWordsPath);
                    progress?.Report(new OperationProgress(OperationStage.ReadingFile, DeviceFileCount, DeviceFileCount));
                    return true;
                }
                case Device.Type.MTP: {
                    var device = FindKindleDevice();
                    if (device == null) {
                        throw new UserFacingException(Strings.Device_Mtp_Connect_Failed);
                    }
                    try {
                        device.Connect();
                        progress?.Report(new OperationProgress(OperationStage.ReadingFile, 0, DeviceFileCount));
                        if (!ReadMtpFile(device, documentPath, AppConstants.ClippingsFileName, backupClippingsPath)) {
                            throw new UserFacingException(Strings.Device_Clippings_Not_Found);
                        }
                        progress?.Report(new OperationProgress(OperationStage.ReadingFile, 1, DeviceFileCount));
                        // vocab.db 尽力而为:没查过词/老固件没有这个库,不该让整个导入失败。
                        if (!ReadMtpFile(device, vocabularyPath, AppConstants.VocabFileName, backupWordsPath)) {
                            AppLog.Write("[DeviceManager] MTP: 设备上没有 vocab.db,跳过生词本");
                        }
                        progress?.Report(new OperationProgress(OperationStage.ReadingFile, DeviceFileCount, DeviceFileCount));
                        return true;
                    } finally {
                        try { device.Disconnect(); } catch { /* best effort */ }
                        // 同 HandleMtpDevice:不 Dispose 每次导入都会漏掉一个事件线程。
                        device.Dispose();
                    }
                }
                case Device.Type.Unknown:
                default: {
                    throw new UserFacingException(Strings.Kindle_Connect_Failed);
                }
            }
        } catch (Exception e) {
            exception = e;
            return false;
        }
    }

    /// <summary>
    /// Syncs exported clippings file back to the connected Kindle device.
    /// </summary>
    public void SyncFileToDevice(string exportedFilePath, string targetFileName) {
        if (!IsConnected) {
            throw new UserFacingException(Strings.Kindle_Connect_Failed);
        }
        var documentPath = Path.Combine(_driveLetter, AppConstants.DocumentsPathName);
        switch (_deviceType) {
            case Device.Type.USB:
                File.Copy(exportedFilePath, Path.Combine(documentPath, targetFileName), true);
                break;
            case Device.Type.MTP: {
                var device = FindKindleDevice();
                if (device == null) {
                    throw new UserFacingException(Strings.Kindle_Connect_Failed);
                }
                try {
                    device.Connect();
                    var targetPath = Path.Combine(documentPath, targetFileName);
                    SyncFileToDeviceViaMtp(device, documentPath, targetFileName, targetPath, exportedFilePath);
                } finally {
                    if (device is { IsConnected: true }) {
                        device.Disconnect();
                    }
                    device.Dispose();
                }
                break;
            }
        }
    }

    /// <summary>
    /// Find the first Kindle MTP device without connecting to every device.
    /// FriendlyName / Model are available before Connect().
    /// </summary>
    private static MediaDevice? FindKindleDevice() {
        return MediaDeviceManager.Instance.GetDevices()?
            .FirstOrDefault(d =>
                d.FriendlyName?.Contains(AppConstants.Kindle, StringComparison.InvariantCultureIgnoreCase) == true ||
                d.Model?.Contains(AppConstants.Kindle, StringComparison.InvariantCultureIgnoreCase) == true);
    }

    private static bool ReadMtpFile(MediaDevice device, string path, string fileName, string filePath) {
        MediaDirectoryInfo? dir = device.GetDirectoryInfo(path);
        if (dir == null) {
            return false;
        }
        IEnumerable<MediaFileInfo> files = dir.EnumerateFiles(fileName);
        var fileInfos = files as MediaFileInfo[] ?? files.ToArray();
        if (fileInfos.Length == 0) {
            return false;
        }
        MediaFileInfo file = fileInfos[0];
        using var memoryStream = new MemoryStream();
        device.DownloadFile(file.FullName, memoryStream);
        memoryStream.Position = 0;
        // 失败(传输中断/写盘失败)向上抛,由调用方记入 exception —— 不能再像以前那样
        // 吞掉写盘异常,让「备份根本没写成」也返回成功。
        File.WriteAllBytes(filePath, memoryStream.ToArray());
        return true;
    }

    /// <summary>
    /// 经 MTP 把文件写回设备(覆盖 <c>documents/</c> 下同名文件)。MTP 没有原子替换,
    /// 「删旧 → 传新」中间有个窗口:删成功、传失败 → 设备上就没有该文件了,而应用重试
    /// 第一步是「从设备导入」,缺文件即无法自愈。所以先下载现有文件当回滚点,传失败就恢复。
    /// </summary>
    private static void SyncFileToDeviceViaMtp(MediaDevice device, string documentPath,
        string targetFileName, string targetPath, string exportedFilePath) {
        var rollbackPath = Path.Combine(Path.GetTempPath(), "km2-mtp-rollback-" + Guid.NewGuid().ToString("N") + ".tmp");
        var hasRollback = TryDownloadRollback(device, documentPath, targetFileName, rollbackPath);

        var keepRollback = false;
        try {
            try { device.DeleteFile(targetPath); } catch { /* 首次同步可能没有该文件 */ }

            try {
                using var fileStream = File.OpenRead(exportedFilePath);
                device.UploadFile(fileStream, targetPath);
            } catch {
                // 上传失败:把设备上的原文件恢复回去。恢复也失败时,保留本地回滚副本。
                if (hasRollback) {
                    keepRollback = !RestoreRollback(device, rollbackPath, targetPath);
                }
                throw;
            }
        } finally {
            if (!keepRollback) {
                try { File.Delete(rollbackPath); } catch { /* 临时文件删不掉不影响结果 */ }
            }
        }
    }

    /// <summary>上传前把设备上现有文件下载到本地当回滚点。文件不存在返回 false(无需回滚);读不出来则抛出。</summary>
    private static bool TryDownloadRollback(MediaDevice device, string documentPath, string fileName, string rollbackPath) {
        try {
            MediaDirectoryInfo? dir = device.GetDirectoryInfo(documentPath);
            if (dir == null) {
                return false;
            }
            IEnumerable<MediaFileInfo> files = dir.EnumerateFiles(fileName);
            var fileInfos = files as MediaFileInfo[] ?? files.ToArray();
            if (fileInfos.Length == 0) {
                return false;
            }
            using var fs = File.Create(rollbackPath);
            device.DownloadFile(fileInfos[0].FullName, fs);
            return true;
        } catch (Exception ex) {
            // 连回滚点都拿不到就先别删 —— 宁可这次写回不成功,也不让设备处于删了却传不上的中间态。
            AppLog.Write($"[DeviceManager] MTP: 无法为设备上现有文件创建回滚点,放弃本次写回:{ex}");
            try { File.Delete(rollbackPath); } catch { /* best effort */ }
            throw new UserFacingException(Strings.Device_Mtp_Sync_Failed);
        }
    }

    /// <summary>上传失败后把回滚点传回设备。true = 已恢复(可删本地副本);false = 恢复也失败(必须保留副本)。</summary>
    private static bool RestoreRollback(MediaDevice device, string rollbackPath, string targetPath) {
        try {
            using var rollbackStream = File.OpenRead(rollbackPath);
            device.UploadFile(rollbackStream, targetPath);
            AppLog.Write("[DeviceManager] MTP: 上传失败,已把设备上的原文件恢复回去");
            return true;
        } catch (Exception ex) {
            AppLog.Write($"[DeviceManager] MTP: 上传失败后恢复也失败,设备上可能已无该文件。原始副本保留在:{rollbackPath} ({ex})");
            return false;
        }
    }

    public void Dispose() {
        // 幂等,并挡住 Dispose 之后才到达的 WMI 事件(可能与 Stop/Dispose watcher 并发)。
        _debounce.Dispose();

        StopWatchers();
    }
}
