using System.Collections.Concurrent;
using System.Text.Json;
using AIChat.Core.Contracts;

namespace AIChat.Core.Managers;

/// <summary>
/// 任务记录（任务型 Agent 编排层 P0）：持久化工作单元。
/// 任务与会话解耦：自带快照（派发时的指令 + 上下文摘要），会话回收/宿主重启都不丢。
/// </summary>
public sealed class TaskRecord
{
    public string TaskId { get; set; } = "";
    /// <summary>归属会话（含账号段）：隔离键，A 群看不到 B 群的任务。</summary>
    public string ChatId { get; set; } = "";
    /// <summary>用户原始诉求（自包含，任务不依赖会话存活）。</summary>
    public string Instruction { get; set; } = "";
    /// <summary>派发时的上下文快照（摘要/关键事实，非全文）。</summary>
    public string Snapshot { get; set; } = "";
    /// <summary>PENDING / RUNNING / DONE / CANCELED / FAILED。</summary>
    public string State { get; set; } = TaskStates.Pending;
    public List<string> SubAgents { get; set; } = new();
    /// <summary>进度日志（里程碑时间 + 内容）。</summary>
    public List<string> Progress { get; set; } = new();
    /// <summary>最终结果文本（DONE = 结果正文；FAILED = 错误摘要）。</summary>
    public string Result { get; set; } = "";
    /// <summary>定时执行点（yyyy-MM-dd HH:mm，P5 定时任务；非定时任务为空）。</summary>
    public string FireAt { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

/// <summary>任务状态字符串常量（值与落盘 JSON 完全一致，勿改）。</summary>
internal static class TaskStates
{
    public const string Pending = "PENDING";
    public const string Running = "RUNNING";
    public const string Done = "DONE";
    public const string Canceled = "CANCELED";
    public const string Failed = "FAILED";
}

/// <summary>
/// 任务注册表：按 chatId 隔离的任务清单 + 磁盘持久化（data/tasks/&lt;chatId&gt;/&lt;taskId&gt;.json）。
/// 登记/查询/落盘由本类负责；执行由 BackgroundExecutor 驱动、控制通道由任务工具集提供。
/// </summary>
public sealed class TaskRegistry
{
    private readonly string _root;
    private readonly ILogSink _log;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, TaskRecord>> _byChat = new();
    private const int MaxActivePerChat = 8;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public TaskRegistry(string dataDir, ILogSink log)
    {
        _root = Path.Combine(dataDir, "tasks");
        _log = log;
        try
        {
            Directory.CreateDirectory(_root);
            foreach (var chatDir in Directory.EnumerateDirectories(_root))
            {
                var chatId = Path.GetFileName(chatDir);
                var map = new ConcurrentDictionary<string, TaskRecord>();
                foreach (var file in Directory.EnumerateFiles(chatDir, "*.json"))
                {
                    try
                    {
                        var rec = JsonSerializer.Deserialize<TaskRecord>(File.ReadAllText(file), JsonOpts);
                        if (rec != null && !string.IsNullOrEmpty(rec.TaskId)) map[rec.TaskId] = rec;
                    }
                    catch (Exception ex)
                    {
                        log.Warn($"任务记录损坏，已跳过: {file} ({ex.Message})");
                    }
                }
                if (!map.IsEmpty) _byChat[chatId] = map;
            }
            log.Info($"任务注册表已加载: {_byChat.Count} 个会话");
        }
        catch (Exception ex)
        {
            log.Error($"任务注册表初始化失败: {ex.Message}");
        }
    }

    /// <summary>该会话的活跃任务数（PENDING/RUNNING）。</summary>
    public int ActiveCount(string chatId)
    {
        if (!_byChat.TryGetValue(chatId, out var map)) return 0;
        return map.Values.Count(t => t.State is TaskStates.Pending or TaskStates.Running);
    }

    /// <summary>该会话的任务清单（活跃在前，按更新时间倒序）。</summary>
    public IReadOnlyList<TaskRecord> List(string chatId)
    {
        if (!_byChat.TryGetValue(chatId, out var map)) return Array.Empty<TaskRecord>();
        return map.Values
            .OrderByDescending(t => t.State is TaskStates.Pending or TaskStates.Running)
            .ThenByDescending(t => t.UpdatedAt)
            .ToList();
    }

    /// <summary>全部会话的全部任务（P5 GUI 面板用），按更新时间倒序。</summary>
    public IReadOnlyList<TaskRecord> All()
        => _byChat.Values
            .SelectMany(m => m.Values)
            .OrderByDescending(t => t.UpdatedAt)
            .ToList();

    public TaskRecord? Get(string chatId, string taskId)
    {
        if (!_byChat.TryGetValue(chatId, out var map)) return null;
        return map.TryGetValue(taskId, out var rec) ? rec : null;
    }

    /// <summary>登记/更新任务并落盘。新建时校验每会话活跃任务上限（返回 null = 超限）。</summary>
    public TaskRecord? Upsert(TaskRecord task)
    {
        if (string.IsNullOrEmpty(task.TaskId) || string.IsNullOrEmpty(task.ChatId)) return null;
        var map = _byChat.GetOrAdd(task.ChatId, _ => new ConcurrentDictionary<string, TaskRecord>());
        if (!map.ContainsKey(task.TaskId)
            && (task.State is TaskStates.Pending or TaskStates.Running)
            && ActiveCount(task.ChatId) >= MaxActivePerChat)
        {
            _log.Warn($"任务登记超限（每会话活跃任务上限 {MaxActivePerChat}）: {task.ChatId}");
            return null;
        }
        var now = TaskTime.Now();
        if (string.IsNullOrEmpty(task.CreatedAt)) task.CreatedAt = now;
        task.UpdatedAt = now;
        map[task.TaskId] = task;
        Persist(task);
        return task;
    }

    public bool Remove(string chatId, string taskId)
    {
        if (!_byChat.TryGetValue(chatId, out var map)) return false;
        if (!map.TryRemove(taskId, out _)) return false;
        TryDeleteFile(chatId, taskId);
        return true;
    }

    /// <summary>格式化任务清单文本（供控制通道「查看任务」与 GUI 面板使用）。</summary>
    public string FormatList(string chatId)
    {
        var list = List(chatId);
        if (list.Count == 0) return "当前会话没有任务记录。";
        return string.Join("\n", list.Select(t =>
            $"[{t.State}] {t.TaskId} · {t.Instruction.Truncate(60)} · 更新 {t.UpdatedAt}"));
    }

    private void Persist(TaskRecord task)
    {
        try
        {
            var dir = Path.Combine(_root, Sanitize(task.ChatId));
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, Sanitize(task.TaskId) + ".json");
            File.WriteAllText(file, JsonSerializer.Serialize(task, JsonOpts));
        }
        catch (Exception ex)
        {
            _log.Error($"任务落盘失败 {task.TaskId}: {ex.Message}");
        }
    }

    private void TryDeleteFile(string chatId, string taskId)
    {
        try
        {
            var file = Path.Combine(_root, Sanitize(chatId), Sanitize(taskId) + ".json");
            if (File.Exists(file)) File.Delete(file);
        }
        catch { /* 清理失败不影响内存态 */ }
    }

    private static string Sanitize(string name)
    {
        var safe = new string(name.Where(c => char.IsLetterOrDigit(c) || c is '_' or '-').ToArray());
        return safe.Length == 0 ? "default" : safe;
    }
}

internal static class TaskTextExtensions
{
    public static string Truncate(this string text, int max)
        => text.Length <= max ? text : text[..max] + "…";
}

/// <summary>任务时间戳：编排层统一的本地时间格式（进度/落盘/日志共用）。</summary>
internal static class TaskTime
{
    public const string Format = "yyyy-MM-dd HH:mm:ss";
    public static string Now() => DateTime.Now.ToString(Format);
}
