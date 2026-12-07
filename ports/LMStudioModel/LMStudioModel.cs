using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using AIChat.Core.Contracts;
using AIChat.Core.Util;

namespace AIChat.Ports.LMStudio;

/// <summary>
/// LM Studio 服务端端口（OpenAI 兼容协议）。
/// 配置模板：与 dll 同名的 LMStudio_model.json（首次启动自动生成）。
/// 任何 OpenAI 兼容服务（vLLM/Ollama/远程 API…）改 base_url 即可复用。
/// 模型声明：models 四类清单（global_mllm / global_llm / chat_mllm / chat_llm）
/// + supplier（供应商显示名，默认"本地"）。默认声明 local_model 为全局纯文本模型。
/// </summary>
public sealed class LMStudioModel : IModel, IConfigDefaults
{
    /// <summary>配置默认值：宿主加载端口时即补齐（无需启动系统），设置页立即可见。</summary>
    public JsonObject ConfigDefaults => new()
    {
        ["connection"] = new JsonObject
        {
            ["base_url"] = "http://localhost:1234",
            ["api_key"] = "",
        },
        ["performance"] = new JsonObject
        {
            ["max_concurrent_requests"] = 10,
            ["request_timeout"] = 300,
        },
        ["models"] = new JsonObject
        {
            ["supplier"] = "本地",
            ["global_mllm"] = new JsonArray(),
            ["global_llm"] = new JsonArray("local_model"),
            ["chat_mllm"] = new JsonArray(),
            ["chat_mllm_chats"] = new JsonArray(),
            ["chat_llm"] = new JsonArray(),
            ["chat_llm_chats"] = new JsonArray(),
        },
    };

    public string Id => "LMStudio";
    public string Supplier => _supplier;
    public IReadOnlyList<string> AcceptsModels => _accepts;
    /// <summary>声明清单（models 节由宿主默认配置自动补齐；空清单=无模型）。</summary>
    public IReadOnlyList<ModelDecl>? DeclaredModels => _declared;

    private readonly HttpClient _http = new();
    private ILogSink _log = null!;
    private string _baseUrl = "http://localhost:1234";
    private string _apiKey = "";
    private IReadOnlyList<string> _accepts = Array.Empty<string>();
    private IReadOnlyList<ModelDecl> _declared = Array.Empty<ModelDecl>();
    private string _supplier = "本地";

    public Task StartAsync(ModelStartContext context)
    {
        _log = context.Log;
        EnsureConfigTemplate(context);
        ApplyConfig(context);
        context.Log.Info($"LMStudio 端口已初始化: {_baseUrl} (供应商: {_supplier}; 模型: {string.Join(",", _accepts)})");
        return Task.CompletedTask;
    }

    private void ApplyConfig(ModelStartContext context)
    {
        var cfg = context.Config;
        _baseUrl = cfg["connection"]?["base_url"]?.GetValue<string>() ?? "http://localhost:1234";
        _apiKey = cfg["connection"]?["api_key"]?.GetValue<string>() ?? "";

        // ---- 模型声明：models 清单（全局两类 + 指定会话两类，各配「模型名清单 + 会话ID清单」两个输入框）----
        var models = cfg["models"] as JsonObject ?? new JsonObject();
        cfg["models"] = models;
        var parsed = ModelDeclParser.Parse(models, "本地");
        _supplier = parsed.Supplier;
        _declared = parsed.Declared;

        // 支持的模型 = 声明清单；旧版 accepts_models 已废弃（不再读取，并从配置中移除）
        _accepts = parsed.Declared.Select(d => d.Name).ToList();
        cfg.Remove("accepts_models");

        int timeout = cfg["performance"]?["request_timeout"]?.GetValue<int>() ?? 300;
        _http.Timeout = TimeSpan.FromSeconds(timeout);
    }

    private static void EnsureConfigTemplate(ModelStartContext context)
    {
        if (context.Config.Count > 0) return;
        // 单一模板来源：ConfigDefaults 深拷贝（避免两处模板漂移）
        var template = (JsonObject)new LMStudioModel().ConfigDefaults.DeepClone();
        try
        {
            JsonFile.SaveObject(context.ConfigPath, template);
            foreach (var (k, v) in template) context.Config[k] = v?.DeepClone();
        }
        catch (Exception ex) { context.Log.Error($"写入配置模板失败: {ex.Message}"); }
    }

    public async Task<ModelResponseData?> SendRequestAsync(ModelRequestData request)
    {
        try
        {
            var json = request.SessionData.ToJsonString();
            var httpRequest = new HttpRequestMessage(
                HttpMethod.Post, $"{_baseUrl.TrimEnd('/')}/v1/chat/completions")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrEmpty(_apiKey))
                httpRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey);

            var response = await _http.SendAsync(httpRequest);
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                _log.Error($"LMStudio 请求失败 {(int)response.StatusCode}: {body[..Math.Min(body.Length, 200)]}");
                return null;
            }
            return ModelResponseData.Parse(body);
        }
        catch (Exception ex)
        {
            _log.Error($"LMStudio 请求异常: {ex.Message}");
            return null;
        }
    }

    public async Task<bool> IsConnectedAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await _http.GetAsync($"{_baseUrl.TrimEnd('/')}/v1/models", cts.Token);
            return response.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public Task StopAsync()
    {
        _http.Dispose();
        _log.Info("LMStudio 端口已停止");
        return Task.CompletedTask;
    }
}
