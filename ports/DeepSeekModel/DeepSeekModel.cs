using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AIChat.Core.Contracts;
using AIChat.Core.Util;

namespace AIChat.Ports.DeepSeek;

/// <summary>
/// DeepSeek API 服务端端口（OpenAI 兼容协议，直接用 API Key，无需本地模型）。
/// 配置模板：DeepSeek_model.json。
///   connection.api_keys：密钥池，逗号分隔（1..N 个，请求轮流使用）。
///   models：全局两类（global_mllm / global_llm）+ 指定会话两类（chat_mllm+chat_mllm_chats /
///   chat_llm+chat_llm_chats：模型名清单配会话ID清单，各一个输入框）+ supplier（供应商显示名）。
/// 默认声明：deepseek-flash（识图，全局）+ deepseek-v4-pro（纯文本，全局）；可在设置页改为按会话白名单。
/// </summary>
public sealed class DeepSeekModel : IModel, IConfigDefaults
{
    /// <summary>配置默认值：宿主加载端口时即补齐（无需启动系统），设置页立即可见。</summary>
    public JsonObject ConfigDefaults => new()
    {
        ["connection"] = new JsonObject
        {
            ["base_url"] = "https://api.deepseek.com",
            ["api_keys"] = "",
        },
        ["performance"] = new JsonObject
        {
            ["max_concurrent_requests"] = 5,
            ["request_timeout"] = 300,
        },
        ["models"] = new JsonObject
        {
            ["supplier"] = "官方",
            ["global_mllm"] = new JsonArray("deepseek-flash"),
            ["global_llm"] = new JsonArray("deepseek-v4-pro"),
            ["chat_mllm"] = new JsonArray(),
            ["chat_mllm_chats"] = new JsonArray(),
            ["chat_llm"] = new JsonArray(),
            ["chat_llm_chats"] = new JsonArray(),
            ["thinking_models"] = "",
        },
    };

    public string Id => "DeepSeek";
    public string Supplier => _supplier;
    public IReadOnlyList<string> AcceptsModels => _accepts;
    /// <summary>声明清单（models 节由宿主默认配置自动补齐，必然存在；空清单=无模型）。</summary>
    public IReadOnlyList<ModelDecl>? DeclaredModels => _declared;

    private readonly HttpClient _http = new();
    private ILogSink _log = null!;
    private string _baseUrl = "https://api.deepseek.com";
    private IReadOnlyList<string> _apiKeys = Array.Empty<string>();
    private int _keyCursor;
    private IReadOnlyList<string> _accepts = Array.Empty<string>();
    private IReadOnlyList<ModelDecl> _declared = Array.Empty<ModelDecl>();
    private string _supplier = "官方";
    // 思考模式控制：仅思考框内列出的模型发送 thinking=enabled，其余一律 disabled
    private HashSet<string> _thinkingModels = new(StringComparer.OrdinalIgnoreCase);
    // 请求抓取（测试用）：connection.trace_requests=true 时，把每次 API 请求/响应全量落盘
    private bool _traceRequests = false;
    private readonly object _traceLock = new();
    private string TracePath =>
        Path.Combine(Path.GetDirectoryName(typeof(DeepSeekModel).Assembly.Location)!, "DeepSeek_trace.log");

    private void TraceLine(string text)
    {
        if (!_traceRequests || string.IsNullOrEmpty(text)) return;
        try
        {
            lock (_traceLock)
                File.AppendAllText(TracePath, text + "\n");
        }
        catch { }
    }

    public Task StartAsync(ModelStartContext context)
    {
        _log = context.Log;
        EnsureConfigTemplate(context);
        ApplyConfig(context);
        context.Log.Info($"DeepSeek 端口已初始化: {_baseUrl} (供应商: {_supplier}; 模型: {string.Join(",", _accepts)}; Key 池: {_apiKeys.Count} 个)");
        return Task.CompletedTask;
    }

    private void ApplyConfig(ModelStartContext context)
    {
        var cfg = context.Config;
        _baseUrl = cfg["connection"]?["base_url"]?.GetValue<string>() ?? "https://api.deepseek.com";
        _traceRequests = cfg["connection"]?["trace_requests"]?.GetValue<bool>() ?? false;

        // ---- 密钥池（v2 单字段 api_keys，逗号分隔字符串）----
        // 迁移：旧 api_key 单字段 / api_keys 数组 → 合并进字符串并回写配置。
        var conn = cfg["connection"] as JsonObject;
        if (conn == null) { conn = new JsonObject(); cfg["connection"] = conn; }
        var pool = new List<string>();
        if (conn["api_keys"] is JsonArray legacyArr)
        {
            pool.AddRange(legacyArr.Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0));
            if (conn["api_key"] is JsonValue legacyKey && !string.IsNullOrWhiteSpace(legacyKey.GetValue<string>()))
                pool.Add(legacyKey.GetValue<string>());
            conn["api_keys"] = string.Join(",", pool.Distinct());
            conn.Remove("api_key");
        }
        else if (conn["api_keys"] is JsonValue v)
        {
            pool.AddRange(v.GetValue<string>().Split(new[] { ',', '，', '\n' },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        else if (conn["api_key"] is JsonValue legacySingle)
        {
            var key = legacySingle.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(key))
            {
                pool.Add(key);
                conn["api_keys"] = key;
            }
            conn.Remove("api_key");
        }
        _apiKeys = pool;

        // ---- 模型声明：models 清单（全局两类 + 指定会话两类，各配「模型名清单 + 会话ID清单」两个输入框）----
        var models = cfg["models"] as JsonObject ?? new JsonObject();
        cfg["models"] = models;
        var parsed = ModelDeclParser.Parse(models, "官方");
        _supplier = parsed.Supplier;
        _declared = parsed.Declared;

        // 支持的模型 = 声明清单；旧版 accepts_models 已废弃（不再读取，并从配置中移除）
        _accepts = parsed.Declared.Select(d => d.Name).ToList();
        cfg.Remove("accepts_models");

        // ---- 思考模式控制：默认所有模型非思考；思考框内列出的模型开启思考 ----
        _thinkingModels = SplitNames(models["thinking_models"]?.GetValue<string>());
        models.Remove("non_thinking_models");   // 旧版双输入框字段清理
        if (_thinkingModels.Count > 0)
            _log.Info($"DeepSeek 思考模式：思考模型=[{string.Join(",", _thinkingModels)}]（未列出默认非思考）");

        int timeout = cfg["performance"]?["request_timeout"]?.GetValue<int>() ?? 300;
        _http.Timeout = TimeSpan.FromSeconds(timeout);

        // 迁移后的配置回写（保留其它键）
        try { JsonFile.SaveObject(context.ConfigPath, cfg); }
        catch (Exception ex) { _log.Warn($"DeepSeek 配置回写失败: {ex.Message}"); }    }

    /// <summary>模型名清单解析（逗号/空格分隔，忽略空项）。</summary>
    private static HashSet<string> SplitNames(string? text)
        => (text ?? "").Split(new[] { ',', '，', ' ', '\n', '\t' },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>轮询取下一个 API Key（多 Key 分散限流）。</summary>
    private string NextApiKey()
    {
        if (_apiKeys.Count == 0) return "";
        return _apiKeys[Math.Abs(Interlocked.Increment(ref _keyCursor)) % _apiKeys.Count];
    }

    private static void EnsureConfigTemplate(ModelStartContext context)
    {
        if (context.Config.Count > 0) return;
        // 单一模板来源：ConfigDefaults 深拷贝（避免两处模板漂移）
        var template = (JsonObject)new DeepSeekModel().ConfigDefaults.DeepClone();
        try
        {
            JsonFile.SaveObject(context.ConfigPath, template);
            foreach (var (k, v) in template) context.Config[k] = v?.DeepClone();
        }
        catch (Exception ex) { context.Log.Error($"写入配置模板失败: {ex.Message}"); }
    }

    public async Task<ModelResponseData?> SendRequestAsync(ModelRequestData request)
    {
        // 数据准备一次；每次尝试重新构造请求体（StringContent 不可复用）
        var data = (JsonObject)request.SessionData.DeepClone();

        // 模型名兜底：请求里的模型名不在本服务支持列表时，自动替换为第一个支持的模型
        var requestedModel = data["model"]?.GetValue<string>();
        if (string.IsNullOrEmpty(requestedModel) || !_accepts.Contains(requestedModel))
        {
            var fallback = _accepts.FirstOrDefault(a => a != "*") ?? "deepseek-flash";
            data["model"] = fallback;
            if (!string.IsNullOrEmpty(requestedModel))
                _log.Info($"请求模型 [{requestedModel}] 不在支持列表，已自动改用 [{fallback}]");
        }

        // 思考模式控制：官方默认思考，因此显式下发开关——
        // 仅 thinking_models 列表中的模型开启思考，其余（含非思考列表）一律 disabled。
        // 非思考模式下不产生 reasoning_content（省思考链 token、多轮无需回传）。
        var bareModel = data["model"]?.GetValue<string>() ?? "";
        bool thinkingEnabled = _thinkingModels.Contains(bareModel);
        data["thinking"] = new JsonObject { ["type"] = thinkingEnabled ? "enabled" : "disabled" };
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                var json = data.ToJsonString();
                var brief = System.Text.RegularExpressions.Regex.Replace(
                    json, @"data:image/[a-z0-9.+-]+;base64,[A-Za-z0-9+/=]+", "[图片数据省略]");
                _log.Debug($"DeepSeek 请求体: {brief}");
                TraceLine($"\n=== REQ {DateTimeOffset.Now:HH:mm:ss.fff} chat={request.ChatId} model={data["model"]?.GetValue<string>()} ===");
                TraceLine(brief[..Math.Min(brief.Length, 20000)]);   // 全量（含注入提示词/工具清单/消息流），图片数据省略
                var httpRequest = new HttpRequestMessage(
                    HttpMethod.Post, $"{_baseUrl.TrimEnd('/')}/v1/chat/completions")
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
                var key = NextApiKey();
                if (!string.IsNullOrEmpty(key))
                    httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

                var response = await _http.SendAsync(httpRequest);
                var body = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                {
                    // 思考模式自愈信号：历史里存在无 reasoning_content 的旧 assistant 消息。
                    // 交给管线清理历史后重试（这里不再按普通失败返回 null）。
                    if (body.Contains("reasoning_content", StringComparison.Ordinal)
                        && body.Contains("passed back", StringComparison.Ordinal))
                    {
                        _log.Info("DeepSeek 思考模式：历史含无 reasoning_content 的旧消息，请求改为自愈重试");
                        return new ModelResponseData { FailureHint = "reasoning_required" };
                    }
                    // 失败时把脱敏后的请求体一并记录（图片 base64 已省略），
                    // 便于定位 400 类"请求结构不合规"问题——不依赖调试开关。
                    _log.Warn($"DeepSeek 请求失败 {(int)response.StatusCode}，请求体: {brief[..Math.Min(brief.Length, 4000)]}");
                    _log.Error($"DeepSeek 请求失败 {(int)response.StatusCode}: {body[..Math.Min(body.Length, 300)]}");
                    TraceLine($"--- RESP {(int)response.StatusCode} 失败 ---\n{body[..Math.Min(body.Length, 2000)]}");
                    return null;
                }
                TraceLine($"--- RESP {DateTimeOffset.Now:HH:mm:ss.fff} {(int)response.StatusCode} ---\n{body[..Math.Min(body.Length, 20000)]}");
                return ModelResponseData.Parse(body);
            }
            catch (HttpRequestException ex)
            {
                if (attempt == 2)
                {
                    _log.Error($"DeepSeek 请求异常（已重试）: {ex.Message}");
                    return null;
                }
                _log.Warn($"DeepSeek 请求网络异常，1 秒后重试 (第{attempt}次): {ex.Message}");
                await Task.Delay(1000);
            }
            catch (Exception ex)
            {
                _log.Error($"DeepSeek 请求异常: {ex.Message}");
                return null;
            }
        }
        return null;
    }

    public async Task<bool> IsConnectedAsync()
    {
        // 无 /v1/models 公开接口时，以配置是否完整作为连接判据；
        // 未填密钥视为未就绪，避免无效请求。
        if (_apiKeys.Count == 0) return false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var httpRequest = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl.TrimEnd('/')}/v1/models");
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKeys[0]);
            var response = await _http.SendAsync(httpRequest, cts.Token);
            return response.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public Task StopAsync()
    {
        _http.Dispose();
        _log.Info("DeepSeek 端口已停止");
        return Task.CompletedTask;
    }
}
