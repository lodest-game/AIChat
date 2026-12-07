using System.IO.Compression;
using AIChat.Core.Contracts;

namespace AIChat.Core.Logging;

/// <summary>空日志槽：不需要日志时使用（端口在无宿主日志场景下的兜底）。</summary>
public sealed class NullLogSink : ILogSink
{
    public void Debug(string message) { }
    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message) { }
}

/// <summary>日志路由器：分发到界面事件与数据目录下的日志文件。</summary>
public sealed class LogRouter : ILogSink
{
    private readonly object _lock = new();
    private readonly string? _filePath;
    private readonly List<string> _recent = new();

    /// <summary>调试日志开关（系统配置 debug=true 时显示详细调试信息）。</summary>
    public bool DebugEnabled { get; set; }

    public event Action<string>? Line;

    public IReadOnlyList<string> Recent
    {
        get { lock (_lock) return _recent.ToList(); }
    }

    public LogRouter(string? dataDir)
    {
        if (!string.IsNullOrEmpty(dataDir))
        {
            try
            {
                var dir = Path.Combine(dataDir, "logs");
                Directory.CreateDirectory(dir);
                _filePath = Path.Combine(dir, "agent.log");
                // 每次启动归档旧日志：避免日志无限增长占用磁盘，也避免多次启动共用一份日志
                var archived = ArchiveOldLog(_filePath);
                if (archived != null)
                    Emit("INFO", $"旧日志已归档: logs/archive/{Path.GetFileName(archived)}");
            }
            catch { _filePath = null; }
        }
    }

    /// <summary>把上次运行的 agent.log 压缩归档到 logs/archive/，保留最近 30 份。</summary>
    private static string? ArchiveOldLog(string logPath)
    {
        try
        {
            if (!File.Exists(logPath) || new FileInfo(logPath).Length == 0) return null;
            var archiveDir = Path.Combine(Path.GetDirectoryName(logPath)!, "archive");
            Directory.CreateDirectory(archiveDir);
            var dest = Path.Combine(archiveDir, $"agent-{DateTime.Now:yyyyMMdd-HHmmss}.log.gz");
            using (var src = File.OpenRead(logPath))
            using (var gz = File.Create(dest))
            using (var gzStream = new GZipStream(gz, CompressionLevel.Fastest))
                src.CopyTo(gzStream);
            File.Delete(logPath);

            // 归档保留上限：只留最近 30 份，防止 archive 目录自身无限增长
            foreach (var f in Directory.GetFiles(archiveDir, "agent-*.log.gz")
                         .Select(f => new FileInfo(f))
                         .OrderByDescending(f => f.LastWriteTimeUtc)
                         .Skip(30))
            {
                try { f.Delete(); } catch { }
            }
            return dest;
        }
        catch
        {
            return null;
        }
    }

    private void Emit(string level, string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss} [{level}] {message}";
        lock (_lock)
        {
            _recent.Add(line);
            if (_recent.Count > 2000) _recent.RemoveAt(0);
            if (_filePath != null)
            {
                try { File.AppendAllText(_filePath, line + Environment.NewLine); } catch { }
            }
        }
        try { Line?.Invoke(line); } catch { }
    }

    public void Debug(string message)
    {
        if (!DebugEnabled) return;
        Emit("DEBUG", message);
    }
    public void Info(string message) => Emit("INFO", message);
    public void Warn(string message) => Emit("WARN", message);
    public void Error(string message) => Emit("ERROR", message);
}
