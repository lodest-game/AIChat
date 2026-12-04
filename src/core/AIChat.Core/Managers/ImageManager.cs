using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AIChat.Core.Contracts;

namespace AIChat.Core.Managers;

/// <summary>
/// 图片管理器（内容寻址持久化存储）：
///  - 消息到达即下载（趁平台链接有效），对原始字节自算 md5；
///    原图存 image_cache/&lt;md5&gt;.bin、base64 存 image_cache/&lt;md5&gt;.b64——同一张图全平台只存一份；
///  - 预取时把消息中的图片 URL 改写为 image:&lt;md5&gt;，之后的历史回放/多轮调用只读本地文件，不再重新下载；
///  - 零内存驻留（操作系统页缓存自动加速重复读取）；
///  - 字节配额 + 最久未使用淘汰 + 引用保护（被聊天历史引用的图片不删）。
/// </summary>
public sealed class ImageManager : IDisposable
{
    /// <summary>下载失败的图片改写为此标记，避免多轮调用反复重试刷错误日志。</summary>
    private const string MissingMarker = "image:missing";

    private readonly string _storeDir;
    private readonly string _historyDir;
    private HttpClient _http;
    private readonly ILogSink _log;
    private readonly ConcurrentDictionary<string, Task<(string Md5, string Base64)?>> _processing = new();
    private readonly ConcurrentDictionary<string, long> _failAt = new();   // 下载失败负缓存：URL → 失败时刻（短时内不重试）
    private static readonly TimeSpan FailCacheTtl = TimeSpan.FromMinutes(10);
    private readonly object _storeLock = new();
    private SemaphoreSlim _downloadGate;
    private CancellationTokenSource? _daemonCts;

    private int _maxConcurrentDownloads = 8;
    private int _downloadTimeoutSeconds = 30;
    private long _maxImageBytes = 20 * 1024 * 1024;             // 单张图片字节上限（防内存溢出）
    private long _maxStoreBytes = 10L * 1024 * 1024 * 1024;    // 图片库总配额（0=不限制）

    public ImageManager(string dataDir, ILogSink log)
    {
        _storeDir = Path.Combine(dataDir, "image_cache");
        _historyDir = Path.Combine(dataDir, "chat", "history");
        _log = log;
        _http = new HttpClient();
        _downloadGate = new SemaphoreSlim(_maxConcurrentDownloads);
        try { Directory.CreateDirectory(_storeDir); } catch { }
    }

    public void ApplyConfig(string imageConfigPath)
    {
        try
        {
            var cfg = Util.JsonFile.LoadOrCreateObject(imageConfigPath, BuildDefaults);
            var changed = false;

            var storage = cfg["storage"] as JsonObject;
            if (storage == null)
            {
                storage = new JsonObject();
                cfg["storage"] = storage;
                changed = true;
            }

            // 配额：GB 为单位（0=不限制）；兼容旧版字节键 max_bytes（自动换算并写回新键）
            long maxGb = 10;
            if (storage["max_gb"] is JsonValue gv && gv.TryGetValue<long>(out var g))
                maxGb = g;
            else if (storage["max_bytes"] is JsonValue ob && ob.TryGetValue<long>(out var obv))
            {
                maxGb = Math.Max(1, obv / (1024L * 1024 * 1024));
                storage["max_gb"] = maxGb;
                changed = true;
            }
            else
            {
                storage["max_gb"] = maxGb;
                changed = true;
            }
            _maxStoreBytes = maxGb <= 0 ? 0 : maxGb * 1024L * 1024 * 1024;

            var concurrency = cfg["concurrency"] as JsonObject ?? new JsonObject();
            if (cfg["concurrency"] == null)
            {
                cfg["concurrency"] = concurrency;
                changed = true;
            }
            _maxConcurrentDownloads = concurrency["max_concurrent_downloads"]?.GetValue<int>() ?? 8;
            _downloadTimeoutSeconds = concurrency["download_timeout"]?.GetValue<int>() ?? 30;

            // 单图上限：MB 为单位；兼容旧版字节键 max_image_bytes（自动换算并写回新键）
            long maxMb = 20;
            if (concurrency["max_image_mb"] is JsonValue mv && mv.TryGetValue<long>(out var m))
                maxMb = m;
            else if (concurrency["max_image_bytes"] is JsonValue ib && ib.TryGetValue<long>(out var ibv))
            {
                maxMb = Math.Max(1, ibv / (1024L * 1024));
                concurrency["max_image_mb"] = maxMb;
                changed = true;
            }
            else
            {
                concurrency["max_image_mb"] = maxMb;
                changed = true;
            }
            _maxImageBytes = maxMb * 1024L * 1024;

            if (changed) Util.JsonFile.SaveObject(imageConfigPath, cfg);

            // HttpClient 一旦发起过请求就不能再改 Timeout：重新创建实例
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(_downloadTimeoutSeconds) };
            _downloadGate = new SemaphoreSlim(_maxConcurrentDownloads);
        }
        catch (Exception ex) { _log.Error($"加载图片配置失败: {ex.Message}"); }
    }

    /// <summary>单张图片字节上限（测试/状态用）。</summary>
    public long MaxImageBytes => _maxImageBytes;

    /// <summary>图片库当前文件数（概览页展示）。</summary>
    public int CachedCount
    {
        get
        {
            try { return Directory.GetFiles(_storeDir, "*.bin").Length; }
            catch { return 0; }
        }
    }

    private static JsonObject BuildDefaults() => new()
    {
        ["storage"] = new JsonObject
        {
            // 图片内容库总磁盘配额（GB），0=不限制；超限自动淘汰最久未使用且未被历史引用的图片
            ["max_gb"] = 10,
        },
        ["concurrency"] = new JsonObject
        {
            ["max_concurrent_downloads"] = 8,
            ["download_timeout"] = 30,
            // 单张图片大小上限（MB）
            ["max_image_mb"] = 20,
        },
    };

    public void StartDaemon()
    {
        _daemonCts = new CancellationTokenSource();
        _ = Task.Run(() => DaemonLoopAsync(_daemonCts.Token));
    }

    private async Task DaemonLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); }
            catch (OperationCanceledException) { break; }
            EnforceQuota();
        }
    }

    // ---------------- 预取（消息到达即入库，改写 URL） ----------------

    /// <summary>把消息中的图片下载入库，并把 URL 改写为 image:&lt;md5&gt;（失败改 MissingMarker）。</summary>
    public async Task PrefetchAsync(MessageData msg)
    {
        if (msg.Content is not IEnumerable<ContentPart> parts) return;
        var tasks = new List<Task>();
        foreach (var part in parts)
        {
            if (part.Type != "image_url" || part.ImageUrl == null) continue;
            var url = part.ImageUrl.Url;
            if (string.IsNullOrEmpty(url) || url.StartsWith("image:") || url.StartsWith("data:image/")) continue;
            tasks.Add(PrefetchPartAsync(part.ImageUrl));
        }
        if (tasks.Count > 0) await Task.WhenAll(tasks);
    }

    private async Task PrefetchPartAsync(ImageUrlRef imageUrl)
    {
        var url = imageUrl.Url ?? "";
        var result = await IngestSharedAsync(url);
        // 改写为内容寻址引用：此后历史回放/多轮调用只读本地，不再触碰平台链接
        imageUrl.Url = result != null ? "image:" + result.Value.Md5 : MissingMarker;
    }

    // ---------------- 取 base64 ----------------

    /// <summary>取图片 base64（data URI）。image:&lt;md5&gt; 读本地库；其它来源下载入库后返回。</summary>
    public async Task<string?> GetBase64Async(string chatId, string url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        if (url == MissingMarker) return null;
        if (url.StartsWith("data:image/")) return url;
        if (url.StartsWith("image:"))
            return await ReadStoredBase64Async(url["image:".Length..]);

        var result = await IngestSharedAsync(url);
        return result?.Base64;
    }

    /// <summary>共享去重入口：同一 URL 并发只入库一次；完成后移除条目防止字典无限增长。</summary>
    private async Task<(string Md5, string Base64)?> IngestSharedAsync(string url)
    {
        var task = _processing.GetOrAdd(url, _ =>
            Task.Run(async () =>
            {
                try { return await IngestCoreAsync(url); }
                catch (Exception ex)
                {
                    _log.Error($"图片入库异常: {ex.Message}, URL: {url[..Math.Min(url.Length, 60)]}");
                    return null;
                }
            }));
        try { return await task; }
        finally { _processing.TryRemove(url, out _); }
    }

    private async Task<(string Md5, string Base64)?> IngestCoreAsync(string url)
    {
        if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return await IngestLocalFileAsync(url);
        return await IngestHttpAsync(url);
    }

    private async Task<(string Md5, string Base64)?> IngestLocalFileAsync(string fileUrl)
    {
        var localPath = new Uri(fileUrl).LocalPath;
        // 诊断（Debug 级）：打印原始 URL 与解析路径，定位本地图片问题
        _log.Debug($"[IMGDX] 原始URL={fileUrl} 解析路径={localPath}");
        var info = new FileInfo(localPath);
        if (!info.Exists)
        {
            _log.Warn($"本地图片不存在: {localPath}");
            return null;
        }
        if (info.Length > _maxImageBytes)
        {
            _log.Warn($"图片超过大小上限被拒绝（{info.Length} > {_maxImageBytes} 字节）: {localPath}");
            return null;
        }
        var bytes = await File.ReadAllBytesAsync(localPath);
        var mime = MimeFromExtension(Path.GetExtension(localPath));
        return await StoreAsync(bytes, mime);
    }

    private async Task<(string Md5, string Base64)?> IngestHttpAsync(string url)
    {
        await _downloadGate.WaitAsync();
        try
        {
            // 失败负缓存：同一 URL 短时内不重试（避免商城表情等不可直链资源反复 404 刷屏）
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (_failAt.TryGetValue(url, out var lastFail) && now - lastFail < FailCacheTtl.TotalSeconds)
            {
                _log.Debug($"图片下载失败负缓存命中（{FailCacheTtl.TotalMinutes:0} 分钟内不重试）: {url[..Math.Min(url.Length, 60)]}");
                return null;
            }
            if (_failAt.Count > 2000) _failAt.Clear();   // 防无界增长

            var response = await _http.GetAsync(url);
            if (!response.IsSuccessStatusCode)
            {
                _failAt[url] = now;
                // 日志分级：4xx（资源不可用/无权限，属预期内失败）→ Warn；5xx/网络 → Error（真故障）
                if ((int)response.StatusCode >= 500)
                    _log.Error($"下载图片失败: HTTP {(int)response.StatusCode}, URL: {url[..Math.Min(url.Length, 60)]}");
                else
                    _log.Warn($"下载图片失败: HTTP {(int)response.StatusCode}, URL: {url[..Math.Min(url.Length, 60)]}");
                return null;
            }
            _failAt.TryRemove(url, out _);

            var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
            if (contentType.Length > 0
                && !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                && !contentType.Contains("octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                _log.Warn($"非图片响应已拒绝（{contentType}）: {url[..Math.Min(url.Length, 60)]}");
                return null;
            }

            if (response.Content.Headers.ContentLength is long declared && declared > _maxImageBytes)
            {
                _log.Warn($"图片超过大小上限被拒绝（{declared} > {_maxImageBytes} 字节）: {url[..Math.Min(url.Length, 60)]}");
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync();
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer)) > 0)
            {
                total += read;
                if (total > _maxImageBytes)
                {
                    _log.Warn($"图片超过大小上限被拒绝（>{_maxImageBytes} 字节）: {url[..Math.Min(url.Length, 60)]}");
                    return null;
                }
                ms.Write(buffer, 0, read);
            }
            var bytes = ms.ToArray();
            var mime = contentType.Length > 0 && contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                ? contentType
                : MimeFromExtension(Path.GetExtension(url.Split('?', '#')[0]));
            return await StoreAsync(bytes, mime);
        }
        catch (Exception ex)
        {
            _log.Error($"下载图片异常: {ex.Message}, URL: {url[..Math.Min(url.Length, 60)]}");
            return null;
        }
        finally { _downloadGate.Release(); }
    }

    // ---------------- 内容寻址存储 ----------------

    /// <summary>计算 md5 → 命中读 .b64（刷新使用时间）；未命中原子写 .bin/.b64 并执行配额维护。</summary>
    private Task<(string Md5, string Base64)?> StoreAsync(byte[] bytes, string mime)
    {
        var md5 = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
        var binPath = Path.Combine(_storeDir, md5 + ".bin");
        var b64Path = Path.Combine(_storeDir, md5 + ".b64");

        lock (_storeLock)
        {
            if (File.Exists(b64Path))
            {
                try { File.SetLastWriteTimeUtc(binPath, DateTime.UtcNow); } catch { }
                return Task.FromResult<(string Md5, string Base64)?>((md5, File.ReadAllText(b64Path)));
            }

            // 原子写：先写 .tmp 再改名，崩溃最多留下孤儿临时文件
            var binTmp = binPath + ".tmp";
            File.WriteAllBytes(binTmp, bytes);
            File.Move(binTmp, binPath, true);

            var dataUri = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
            var b64Tmp = b64Path + ".tmp";
            File.WriteAllText(b64Tmp, dataUri);
            File.Move(b64Tmp, b64Path, true);
            return Task.FromResult<(string Md5, string Base64)?>((md5, dataUri));
        }
    }

    private async Task<string?> ReadStoredBase64Async(string md5)
    {
        var binPath = Path.Combine(_storeDir, md5 + ".bin");
        var b64Path = Path.Combine(_storeDir, md5 + ".b64");
        try
        {
            if (!File.Exists(b64Path)) return null;
            try { File.SetLastWriteTimeUtc(binPath, DateTime.UtcNow); } catch { }
            return await File.ReadAllTextAsync(b64Path);
        }
        catch
        {
            return null;
        }
    }

    // ---------------- 配额与引用保护 ----------------

    /// <summary>
    /// 配额维护：总字节超限时按"最久未使用"淘汰（.bin/.b64 成对删），
    /// 被聊天历史引用的图片（image:&lt;md5&gt;）受保护不删；.tmp 孤儿一并清理。
    /// </summary>
    private void EnforceQuota()
    {
        if (_maxStoreBytes <= 0) return;
        try
        {
            var files = Directory.GetFiles(_storeDir, "*.bin")
                .Select(f => new FileInfo(f))
                .ToList();
            var total = files.Sum(f => f.Length);
            if (total <= _maxStoreBytes)
            {
                CleanTmpOrphans();
                return;
            }

            // 引用保护：扫描全部聊天历史，收集 image:<md5> 引用集合
            var referenced = new HashSet<string>();
            if (Directory.Exists(_historyDir))
            {
                foreach (var hf in Directory.GetFiles(_historyDir, "*.json"))
                {
                    try
                    {
                        var content = File.ReadAllText(hf);
                        foreach (Match m in Regex.Matches(content, @"image:([0-9a-fA-F]{32})"))
                            referenced.Add(m.Groups[1].Value.ToLowerInvariant());
                    }
                    catch { }
                }
            }

            foreach (var f in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (total <= _maxStoreBytes) break;
                var md5 = Path.GetFileNameWithoutExtension(f.Name);
                if (referenced.Contains(md5)) continue;
                try { f.Delete(); } catch { continue; }
                try { File.Delete(Path.Combine(_storeDir, md5 + ".b64")); } catch { }
                total -= Math.Max(0, f.Length);
                _log.Info($"图片库超配额，淘汰最久未使用图片: {md5}");
            }
            CleanTmpOrphans();
        }
        catch (Exception ex)
        {
            _log.Error($"图片库配额维护失败: {ex.Message}");
        }
    }

    private void CleanTmpOrphans()
    {
        try
        {
            foreach (var f in Directory.GetFiles(_storeDir, "*.tmp"))
            {
                try { if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddHours(-1)) File.Delete(f); }
                catch { }
            }
        }
        catch { }
    }

    private static string MimeFromExtension(string ext) => ext.ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".webp" => "image/webp",
        _ => "image/jpeg",
    };

    public void Dispose()
    {
        _daemonCts?.Cancel();
        _daemonCts?.Dispose();
        _downloadGate.Dispose();
        _http.Dispose();
    }
}
