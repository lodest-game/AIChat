using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using AIChat.Core.Config;
using AIChat.Core.Contracts;
using AIChat.Core.Logging;
using AIChat.Core.Managers;
using AIChat.Core.Pipeline;
using AIChat.Core.Plugins;
using AIChat.Core.Util;

namespace AIChat.Core;

/// <summary>
/// 宿主：把配置/端口/上下文/会话/工具/图片/指令装配起来。
/// 消息处理细节在 MessagePipeline（每会话队列锁 + 指令→模型→工具循环），
/// 本体不自带任何端口——客户端/服务端/工具全部来自 ports/ 目录的动态加载。
/// </summary>
public sealed class AgentHost : IHostServices, IHostBackplane, IDisposable
{
    public string BaseDir { get; }
    public string PortsDir { get; }
    public string DataDir { get; }

    public LogRouter Log { get; }
    public ConfigManager Config { get; }
    public PluginRegistry Registry { get; } = new();
    public ContextManager Context { get; }
    public SessionManager Sessions { get; }
    public ToolManager Tools { get; }
    public PortManager Ports { get; }
    public ImageManager Images { get; }
    public MemoryStore Memory { get; }
    public EssentialsManager Essentials { get; }
    public TaskRegistry Tasks { get; }
    private readonly BackgroundExecutor _executor;

    private readonly MessagePipeline _pipeline;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private CancellationTokenSource? _cts;
    // P5 定时任务：扫描器每 20 秒巡检一次 PENDING + FireAt 到点的任务；_scheduledTriggered 防同进程重复触发
    private CancellationTokenSource? _scheduledScannerCts;
    private readonly ConcurrentDictionary<string, byte> _scheduledTriggered = new();

    // ---------------- 续答链护栏 ----------------
    private readonly ConcurrentDictionary<string, (int Count, DateTime Last)> _continuationHops = new();
    private static readonly TimeSpan ContinuationWindow = TimeSpan.FromMinutes(5);

    public bool IsRunning { get; private set; }

    /// <summary>回复已发送（供界面/测试观察）。</summary>
    public event Action<ResponseData>? ResponseSent;

    public AgentHost(string baseDir)
    {
        BaseDir = baseDir;
        DataDir = ChooseWritableDataDir(baseDir);
        PortsDir = Path.Combine(baseDir, "ports");
        Log = new LogRouter(DataDir);
        Config = new ConfigManager(DataDir);
        Context = new ContextManager(DataDir, Log);
        Sessions = new SessionManager(Log);
        Tools = new ToolManager(Registry, Log);
        Ports = new PortManager(Registry, Log, DataDir);
        Images = new ImageManager(DataDir, Log);
        Memory = new MemoryStore(Log);
        Essentials = new EssentialsManager(Context, Tools, Ports, this, this);
        Tasks = new TaskRegistry(DataDir, Log);
        _executor = new BackgroundExecutor(this);
        _pipeline = new MessagePipeline(Context, Sessions, Tools, Ports, Images, Memory, Essentials,
            this, Log, SendResponseAsync);

        // 会话不活跃卸载后联动回收该会话的队列锁（防 _chatLocks 只增不减的缓慢泄漏）
        Context.ChatUnloaded += _pipeline.OnChatUnloaded;
    }

    /// <summary>可写数据目录：优先 exe 根下 data/，不可写则回退用户目录。</summary>
    private static string ChooseWritableDataDir(string baseDir)
    {
        var candidate = Path.Combine(baseDir, "data");
        try
        {
            Directory.CreateDirectory(candidate);
            var probe = Path.Combine(candidate, ".probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return candidate;
        }
        catch
        {
            var fallback = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AIChat");
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    /// <summary>首次启动：生成客户端/服务端/工具集端口目录与数据目录。</summary>
    public void EnsureDirectories()
    {
        Directory.CreateDirectory(Path.Combine(PortsDir, "clients"));
        Directory.CreateDirectory(Path.Combine(PortsDir, "models"));
        Directory.CreateDirectory(Path.Combine(PortsDir, "tools"));
        Directory.CreateDirectory(Path.Combine(DataDir, "plugins"));
        Directory.CreateDirectory(Path.Combine(DataDir, "chat", "history"));
        Directory.CreateDirectory(Path.Combine(DataDir, "logs"));
    }

    /// <summary>应用启动即生成默认配置文件（system.json / image_config.json），
    /// 保证「设置」页首次打开就有可编辑的配置，无需先启动系统。</summary>
    public void EnsureConfigFiles()
    {
        try
        {
            Config.Load(); // 不存在则写默认 system.json，存在则深合并后回写
            Images.ApplyConfig(Path.Combine(DataDir, "plugins", "image_config.json")); // 不存在则写默认
        }
        catch (Exception ex)
        {
            Log.Error($"生成默认配置失败: {ex.Message}");
        }
    }

    public async Task StartAsync()
    {
        // 生命周期锁：防止并发 Start/Stop/Reload 相互穿插导致端口注册表枚举期间被修改
        await _lifecycleGate.WaitAsync();
        try
        {
            if (IsRunning) return;
            EnsureDirectories();
            _cts = new CancellationTokenSource();

            var config = Config.Load();
            var system = config["system"] as JsonObject ?? new JsonObject();
            var settings = AIChat.Core.Config.HostSettings.FromJson(system);
            ApplySettings(settings);

            Ports.MessageCallback = SubmitMessageAsync;

            RescanAndConfigurePorts();

            await Ports.StartAllAsync(_cts.Token);
            ValidateDefaultModel(settings);       // 模型注册表就绪后体检 default_model
            Context.SetModelProviders(PickModelForChat, fullName => Ports.IsMultimodal(fullName));
            Context.StartDaemon();
            Sessions.StartDaemon();
            Images.StartDaemon();
            StartScheduledTaskScanner();
            IsRunning = true;
            Log.Info("系统已启动（本体不含端口，端口从 ports/ 目录动态加载）");
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            IsRunning = false;
            _scheduledScannerCts?.Cancel();
            await Ports.StopAllAsync();
            await Context.FlushAllAsync();
            _cts?.Cancel();
            Log.Info("系统已停止");
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    // ---------------- 消息管线（委托 MessagePipeline） ----------------

    public Task SubmitMessageAsync(MessageData msg) => _pipeline.SubmitAsync(msg);

    // ---------------- send_chunk 分段发送（已随 send_chunk 工具移除） ----------------
    // 注：文本发送通道已并入普通回复路径，无需独立宿主服务

    private async Task SendResponseAsync(ResponseData response)
    {
        await Ports.SendResponseAsync(response);
        ResponseSent?.Invoke(response);
    }

    /// <summary>剥除思考块（DeepSeek-R1 等思考模型的输出清洗）。实现位于 MessagePipeline。</summary>
    public static string FilterThinking(string text) => MessagePipeline.FilterThinking(text);

    /// <summary>重载端口（#重载 指令 / 设置页保存 / 端口文件操作共用）。
    /// 运行中：停→扫→启；未运行：仅重新扫描（调用方无需再自行区分）。</summary>
    public async Task<string> ReloadPortsAsync()
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            var wasRunning = IsRunning;
            if (wasRunning) await Ports.StopAllAsync();
            RescanAndConfigurePorts();
            if (wasRunning)
            {
                // StopAllAsync 会释放旧 cts，这里新建一个供重启后的端口使用
                _cts?.Dispose();
                _cts = new CancellationTokenSource();
                await Ports.StartAllAsync(_cts.Token);
            }
            var summary = $"客户端 {Registry.Clients.Count} / 服务端 {Registry.Models.Count} / 工具 {Registry.Tools.Count}";
            return wasRunning ? $"端口系统已重载（{summary}）" : $"端口扫描完成（{summary}，系统未运行）";
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>端口扫描 + 密钥脱敏清单刷新 + RAG 工具定位（启动与重载共用序列）。</summary>
    private void RescanAndConfigurePorts()
    {
        Registry.Rescan(PortsDir, Log);
        SecretRedactor.UpdateSecrets(
            Registry.All().Select(e => e.Config),
            Registry.All().Select(e => e.ConfigFile).Append(PortsDir));
        ConfigureMemoryTools();
        // 内置工具在扫描之后注册：Rescan 会重建工具列表（含 #重载 路径），
        // 内置工具必须每次扫描后重新挂上（Agent 核心能力，不随端口分发）
        RegisterBuiltinTaskTools();
    }

    /// <summary>主程式内置的任务型 Agent 工具（spawn/list/cancel/report）+ 续答工具。</summary>
    private void RegisterBuiltinTaskTools()
    {
        Registry.RegisterBuiltinTool(new LayeredReplyTool());
        Registry.RegisterBuiltinTool(new TasksListTool());
        Registry.RegisterBuiltinTool(new TasksCancelTool());
        Registry.RegisterBuiltinTool(new TasksSpawnTool());
        Registry.RegisterBuiltinTool(new TasksReportTool());
    }

    /// <summary>定位 RAG 工具并配置长期记忆存档：
    /// 存档落在工具所在目录的 &lt;工具名&gt;_data 文件夹，移除工具时随之一并删除；
    /// 同时把存档默认配置种入工具配置文件，方便用户在「设置」页调整。</summary>
    private void ConfigureMemoryTools()
    {
        var entry = Registry.Tools.FirstOrDefault(t => t.Id is "memory_search" or "memory_stats");
        if (entry == null)
        {
            Memory.SetArchiveDir(null);
            return;
        }
        try
        {
            var toolDir = Path.GetDirectoryName(entry.AssemblyFile)!;
            var dataDir = Path.Combine(toolDir, Path.GetFileNameWithoutExtension(entry.AssemblyFile) + "_data");
            Memory.SetArchiveDir(dataDir);

            // 种入默认存档配置（缺失键补齐并写回 Rag_tools.json）
            var defaults = new JsonObject
            {
                ["archive"] = new JsonObject
                {
                    ["max_records_per_chat"] = 50000,
                    ["retain_days"] = 365,
                    ["max_image_bytes"] = 10 * 1024 * 1024,
                    ["bot_related_boost"] = 2.5,
                    ["max_search_records"] = 20000,
                },
            };
            var merged = JsonFile.DeepMerge(defaults, entry.Config);
            JsonFile.SaveObject(entry.ConfigFile, merged);
            entry.Config = merged;
            Memory.ApplyConfig(merged);
            Log.Info($"RAG 记忆存档目录: {dataDir}");
        }
        catch (Exception ex)
        {
            Log.Error($"配置 RAG 记忆失败: {ex.Message}");
        }
    }

    /// <summary>热更新系统/图片配置：重新读取配置文件并应用到各管理器（无需重启）。</summary>
    public void ReloadSystemConfig()
    {
        var config = Config.Load();
        var system = config["system"] as JsonObject ?? new JsonObject();
        ApplySettings(AIChat.Core.Config.HostSettings.FromJson(system));
        Log.Info("系统/图片配置已热更新（无需重启）");
    }

    /// <summary>把类型化配置应用到宿主自身与各管理器（单一解析入口）。</summary>
    private void ApplySettings(AIChat.Core.Config.HostSettings s)
    {
        Log.DebugEnabled = s.Debug;
        _pipeline.UpdateSettings(s.MaxTokens, s.Temperature, s.Stream, s.ProgressVisible,
            s.MaxToolRounds, s.ConcurrentSameChat, s.DefaultModel);
        _executor.UpdateMaxToolRounds(s.TaskAgentMaxToolRounds);

        Context.ApplyConfig(s);
        Sessions.ApplyConfig(s);
        Tools.ApplyConfig(s);
        Ports.ApplyConfig(s);
        Essentials.ApplyConfig(s);
        Images.ApplyConfig(Path.Combine(DataDir, "plugins", "image_config.json"));
    }

    /// <summary>启动体检：default_model 必须全局可用；非全局则自动修正为第一个全局模型（配置回写）。</summary>
    private void ValidateDefaultModel(AIChat.Core.Config.HostSettings s)
    {
        var all = Ports.AllModels();
        var globalModels = all.Where(m => m.Global).ToList();
        if (globalModels.Count == 0)
        {
            Log.Warn("没有全局模型：未授权会话将无法使用 AI。请在服务端端口配置的「模型清单」中设置全局模型，或将会话加入指定会话清单。");
            return;
        }
        if (Ports.ResolveModel(s.DefaultModel) is { } resolved && globalModels.Any(m => m.FullName == resolved.FullName))
            return;
        var corrected = globalModels[0].FullName;
        Log.Warn($"default_model [{s.DefaultModel}] 不是全局模型，已自动修正为 [{corrected}]");
        Config.SetDefaultModel(corrected);
    }

    /// <summary>为会话挑选默认模型：default_model（本会话可见）→ 可见集第一个 → 空字符串（无模型）。</summary>
    private string PickModelForChat(string chatId, string defaultModel)
    {
        var visible = Ports.ModelsForChat(chatId);
        var resolved = Ports.ResolveModel(defaultModel);
        if (resolved != null && visible.Any(m => m.FullName == resolved.FullName)) return resolved.FullName;
        return visible.FirstOrDefault()?.FullName ?? "";
    }

    // ---------------- IHostBackplane ----------------

    ILogSink IHostBackplane.Log => Log;

    // ---------------- IHostServices ----------------

    public string GetCustomPrompt(string chatId) => Context.GetCustomPrompt(chatId);
    public string SetCustomPrompt(string chatId, string content)
        => Context.SetCustomPromptAsync(chatId, content).GetAwaiter().GetResult();
    public string DeleteCustomPrompt(string chatId)
        => Context.SetCustomPromptAsync(chatId, null).GetAwaiter().GetResult();
    public void RememberMessage(string chatId, string role, string text) => Memory.RecordMessage(chatId, role, text);
    public string SearchMemory(string chatId, string query, int maxResults) => Memory.Search(chatId, query, maxResults);
    public string MemoryStats(string chatId) => Memory.Stats(chatId);
    public Task<string> SendFileToChatAsync(string chatId, string filePath, string fileName)
        => Ports.SendFileAsync(chatId, filePath, fileName);

    /// <summary>续答入口：取该会话在活的临时快照（含工具调用/结果/思考块）与续答指令合成新请求入列。
    /// 快照仅内存转交；投递后即返回——续答请求在本会话队列锁上排在当前回合之后（自然插队保序）。
    /// 护栏上限由调用工具指定（maxHops）；调用时机契约：必须在工具执行期间调用（此时会话仍 Active）。</summary>
    public async Task<string> EnqueueContinuationAsync(string chatId, string instruction, int maxHops = 5)
    {
        if (string.IsNullOrWhiteSpace(chatId)) return "续答失败：会话标识缺失";

        // 链护栏：同一会话在窗口期内最多 maxHops 段续答，超限让模型直接收尾
        var now = DateTime.UtcNow;
        var (count, last) = _continuationHops.GetOrAdd(chatId, (0, now));
        if (now - last > ContinuationWindow) { count = 0; last = now; }
        if (count >= Math.Max(1, maxHops))
        {
            _continuationHops[chatId] = (count, now);
            return $"续答已达到分段上限（{maxHops} 段）：请把剩余内容一次性全部输出，不要再调用本工具。";
        }
        _continuationHops[chatId] = (count + 1, now);

        var active = await Sessions.GetActiveByChatAsync(chatId);
        if (active == null) return "续答失败：当前没有进行中的会话快照（可能已超时），请把剩余内容一次性全部输出。";
        var snapshot = (JsonObject)active.Data.DeepClone();

        var msg = new MessageData
        {
            ChatId = chatId,
            Content = instruction,
            IsContinuation = true,
            ContinuationSnapshot = snapshot,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        };
        _ = SubmitMessageAsync(msg);
        Log.Debug($"续答已入列: {chatId}（护栏 {_continuationHops[chatId].Count} 段）");
        return "已安排下一段续答：请直接输出下一段正文；若已说完，输出最后一段后不要再调用本工具。";
    }

    /// <summary>读取会话历史中引用过的图片（image_read 工具用）。
    /// 安全边界：编号必须是 32 位十六进制（md5），且必须出现在本会话历史中才返回 data URI，
    /// 否则 null（防任意图片库探测与路径型输入）。</summary>
    public string? ReadImageBase64(string chatId, string imageId)
    {
        if (string.IsNullOrWhiteSpace(imageId)) return null;
        var id = imageId.Trim();
        if (id.StartsWith("image:", StringComparison.OrdinalIgnoreCase)) id = id["image:".Length..];
        if (id.Length != 32 || !id.All(c => char.IsAsciiHexDigit(c))) return null;   // 严格 md5 十六进制格式
        var reference = "image:" + id.ToLowerInvariant();
        try
        {
            var ctx = Context.GetAsync(chatId).GetAwaiter().GetResult();
            var referenced = ctx.Messages.Any(m => m.Content is List<ContentPart> parts
                && parts.Any(p => p.Type == "image_url"
                    && string.Equals(p.ImageUrl?.Url ?? "", reference, StringComparison.OrdinalIgnoreCase)));
            if (!referenced) return null;
            return Images.GetBase64Async(chatId, reference).GetAwaiter().GetResult();
        }
        catch { return null; }
    }

    // ---------------- IHostServices · 任务型 Agent 编排层（4x P0-P5） ----------------

    /// <summary>任务型 Agent（4x 编排层 P0）：该会话的任务清单文本（隔离键 = chatId，含账号段）。</summary>
    public string ListTasks(string chatId) => Tasks.FormatList(chatId);

    /// <summary>取消任务（记录级）：状态 → CANCELED 并落盘；后台执行器每轮检查该状态并同步中止。</summary>
    public bool CancelTask(string chatId, string taskId)
    {
        var task = Tasks.Get(chatId, taskId);
        if (task == null || task.State is TaskStates.Done or TaskStates.Canceled or TaskStates.Failed) return false;
        task.State = TaskStates.Canceled;
        task.Progress.Add($"{TaskTime.Now()} 已被取消（会话 {chatId}）");
        Tasks.Upsert(task);
        return true;
    }

    /// <summary>登记并启动后台任务（P1 单子代理 / P4 并发 fan-out / P5 定时）。
    /// 返回任务编号（失败时「任务登记失败：原因」）。</summary>
    public string SpawnBackgroundTask(string chatId, string instruction, string? snapshot = null,
        IReadOnlyList<string>? subTasks = null, string? fireAt = null, int delayMinutes = 0)
    {
        if (subTasks is { Count: > 0 } && (!string.IsNullOrEmpty(fireAt) || delayMinutes > 0))
            return "任务登记失败：sub_tasks 与 fire_at/delay_minutes 不能同时使用";

        var task = new TaskRecord
        {
            TaskId = "T" + DateTime.Now.ToString("yyyyMMdd") + "-" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(),
            ChatId = chatId,
            Instruction = instruction?.Trim() ?? "",
            Snapshot = snapshot?.Trim() ?? "",
            State = TaskStates.Pending,
        };
        if (string.IsNullOrEmpty(task.Instruction)) return "任务登记失败：指令为空";

        // P5 定时任务：登记为 PENDING + FireAt，由扫描器到点接管（不立即执行）
        if (subTasks is not { Count: > 0 })
        {
            string? fire = null;
            if (!string.IsNullOrEmpty(fireAt))
            {
                if (!TryParseFireAt(fireAt, out _)) return "任务登记失败：fire_at 格式应为 yyyy-MM-dd HH:mm";
                fire = fireAt.Trim();
            }
            else if (delayMinutes > 0)
            {
                fire = DateTime.Now.AddMinutes(delayMinutes).ToString("yyyy-MM-dd HH:mm");
            }
            if (fire != null)
            {
                task.FireAt = fire;
                task.Progress.Add($"{TaskTime.Now()} 已登记定时任务（到点 {fire}）");
                if (Tasks.Upsert(task) == null) return "任务登记失败：该会话活跃任务已达上限";
                Log.Info($"定时任务已登记: {task.TaskId}（{chatId}，到点 {fire}）");
                return task.TaskId;
            }
        }

        // P4 并发 fan-out：父任务只汇总，每个子任务一个后台子代理（reportBack=false，仅父任务回注）
        if (subTasks is { Count: > 0 })
        {
            task.State = TaskStates.Running;
            if (Tasks.Upsert(task) == null) return "任务登记失败：该会话活跃任务已达上限";

            var children = new List<TaskRecord>();
            var childIds = new List<string>();
            for (var i = 0; i < subTasks.Count; i++)
            {
                var child = new TaskRecord
                {
                    TaskId = task.TaskId + "." + (i + 1),
                    ChatId = chatId,
                    Instruction = (subTasks[i] ?? "").Trim(),
                    State = TaskStates.Pending,
                };
                if (string.IsNullOrEmpty(child.Instruction))
                {
                    child.State = TaskStates.Failed;
                    child.Result = "子任务指令为空";
                }
                // 超限的子任务按 FAILED 登记（终态不占活跃名额），由父任务汇总时呈现
                if (Tasks.Upsert(child) == null)
                {
                    child.State = TaskStates.Failed;
                    child.Result = "任务登记失败：该会话活跃任务已达上限";
                    Tasks.Upsert(child);
                }
                children.Add(child);
                childIds.Add(child.TaskId);
            }
            task.SubAgents = childIds;
            task.Progress.Add($"{TaskTime.Now()} 父任务开始汇总（{children.Count} 个子任务）");
            Tasks.Upsert(task);

            var model = ResolveBackgroundModel(chatId);
            if (model.Length == 0)
            {
                foreach (var child in children)
                {
                    if (child.State != TaskStates.Pending) continue;
                    child.State = TaskStates.Failed;
                    child.Result = "父任务失败：该会话没有可用模型";
                    Tasks.Upsert(child);
                }
                task.State = TaskStates.Failed;
                task.Result = "该会话没有可用模型";
                task.Progress.Add($"{TaskTime.Now()} 父任务失败：无可用模型");
                Tasks.Upsert(task);
                EnqueueTaskResult(task);
                return "任务登记失败：该会话没有可用模型";
            }

            foreach (var child in children)
                if (child.State == TaskStates.Pending) _executor.Start(child, model, reportBack: false);
            _executor.StartFanOut(task, children, model);
            Log.Info($"并发任务已登记: {task.TaskId}（{chatId}，{children.Count} 个子任务，模型 {model}）");
            return task.TaskId;
        }

        // P1 单子代理
        if (Tasks.Upsert(task) == null) return "任务登记失败：该会话活跃任务已达上限";
        var singleModel = ResolveBackgroundModel(chatId);
        if (singleModel.Length == 0)
        {
            task.State = TaskStates.Failed;
            task.Result = "该会话没有可用模型";
            Tasks.Upsert(task);
            return "任务登记失败：该会话没有可用模型";
        }
        _executor.Start(task, singleModel);
        Log.Info($"后台任务已登记: {task.TaskId}（{chatId}，模型 {singleModel}）");
        return task.TaskId;
    }

    /// <summary>任务执行模型：default_model（本会话可见）→ 可见集第一个 → 空（无模型）。</summary>
    private string ResolveBackgroundModel(string chatId)
    {
        var defaultModel = Config.Load()["system"]?["context_manager"]?["default_model"]?.GetValue<string>() ?? "";
        return PickModelForChat(chatId, defaultModel);
    }

    // ---------------- P5 定时任务扫描器 ----------------

    /// <summary>定时任务扫描间隔（20 秒巡检一次）。</summary>
    private static readonly TimeSpan ScheduledScanInterval = TimeSpan.FromSeconds(20);
    private static readonly string[] FireAtFormats = { "yyyy-MM-dd HH:mm", TaskTime.Format };

    private static bool TryParseFireAt(string text, out DateTime when)
        => DateTime.TryParseExact(text.Trim(), FireAtFormats, null,
            System.Globalization.DateTimeStyles.None, out when);

    /// <summary>启动定时任务扫描器：后台循环每 20 秒巡检一次注册表。
    /// 重启恢复天然成立：注册表加载后，PENDING + FireAt 到点的任务会被扫描器接管，
    /// 未到点的保持 PENDING 等待（加载时不误启动）。</summary>
    private void StartScheduledTaskScanner()
    {
        _scheduledScannerCts?.Cancel();
        _scheduledScannerCts = new CancellationTokenSource();
        var token = _scheduledScannerCts.Token;
        _ = Task.Run(async () =>
        {
            Log.Info("定时任务扫描器已启动（每 20 秒巡检）");
            while (!token.IsCancellationRequested)
            {
                try { ScanScheduledTasks(); }
                catch (Exception ex) { Log.Error($"定时任务扫描异常: {ex.Message}"); }
                try { await Task.Delay(ScheduledScanInterval, token); }
                catch (OperationCanceledException) { break; }
            }
        }, token);
    }

    /// <summary>单轮巡检：PENDING + FireAt 已到点 → 加「[定时任务到点]」前缀并交给执行器。
    /// 已 CANCELED 的定时任务状态不再是 PENDING，扫描器自然跳过。</summary>
    private void ScanScheduledTasks()
    {
        var now = DateTime.Now;
        foreach (var task in Tasks.All())
        {
            if (task.State != TaskStates.Pending || string.IsNullOrWhiteSpace(task.FireAt)) continue;
            if (!TryParseFireAt(task.FireAt, out var due) || due > now) continue;
            if (!_scheduledTriggered.TryAdd(task.TaskId, 0)) continue;   // 本进程已触发，防重复

            if (!task.Instruction.StartsWith("[定时任务到点]")) task.Instruction = "[定时任务到点]" + task.Instruction;
            task.Progress.Add($"{now.ToString(TaskTime.Format)} 定时任务到点，交给后台执行器");
            Tasks.Upsert(task);

            var model = ResolveBackgroundModel(task.ChatId);
            if (model.Length == 0)
            {
                task.State = TaskStates.Failed;
                task.Result = "该会话没有可用模型";
                task.Progress.Add($"{now.ToString(TaskTime.Format)} 定时任务失败：无可用模型");
                Tasks.Upsert(task);
                EnqueueTaskResult(task);
                continue;
            }
            _executor.Start(task, model);
            Log.Info($"定时任务到点启动: {task.TaskId}（{task.ChatId}，模型 {model}）");
        }
    }

    // ---------------- 任务进度直达与结果回注（P3） ----------------

    /// <summary>任务进度直达会话（P3）：走响应通道，不进管线、不触发模型。</summary>
    public void ReportTaskProgress(string chatId, string message)
    {
        if (string.IsNullOrWhiteSpace(chatId) || string.IsNullOrWhiteSpace(message)) return;
        _ = SendResponseAsync(new ResponseData
        {
            ChatId = chatId,
            Content = message,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        Log.Debug($"任务进度已发送: {chatId}");
    }

    /// <summary>全部会话的全部任务记录（P5 GUI 面板）。</summary>
    public IReadOnlyList<TaskRecord> AllTasks() => Tasks.All();

    /// <summary>回注头部中指令摘要的长度上限（字符数）。</summary>
    private const int TaskResultSummaryChars = 40;

    /// <summary>任务完成回注：合成一条消息送进管线 → 模型自然语言向用户汇报结果。
    /// IsRespond=true 保证管线会跑一轮模型（否则只写历史、用户看不到汇报）。</summary>
    public void EnqueueTaskResult(TaskRecord task)
    {
        var summary = task.Instruction.Truncate(TaskResultSummaryChars);
        // 元/载荷分层：头部 = 交付方式（归类纠正：汇报也是一次正常回复，按本会话提示词规则作答）；
        // 冒号后 = 纯结果原文。不点名任何工具——分层/续答由模型按提示词规则自主选择。
        var content = task.State == TaskStates.Done
            ? $"[后台任务完成] 任务 {task.TaskId}（{summary}）结果（请向用户汇报——按本会话提示词规则作答）：\n{task.Result}"
            : $"[后台任务失败] 任务 {task.TaskId}（{summary}）（请向用户如实说明失败原因——按本会话提示词规则作答）：{task.Result}";
        var msg = new MessageData
        {
            ChatId = task.ChatId,
            Content = content,
            IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        };
        _ = SubmitMessageAsync(msg);
        Log.Debug($"任务回注已入列: {task.TaskId} → {task.ChatId}");
    }

    public void Dispose()
    {
        Context.Dispose();
        Sessions.Dispose();
        Images.Dispose();
        Ports.Dispose();
        _cts?.Dispose();
        _scheduledScannerCts?.Dispose();
        _pipeline.DisposeLocks();
    }
}
