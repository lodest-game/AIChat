using System.Text.Json.Nodes;

namespace AIChat.Core.Contracts;

/// <summary>服务端（模型）端口上下文。</summary>
public sealed class ModelStartContext
{
    public required JsonObject Config { get; init; }
    public required ILogSink Log { get; init; }
    public required string DataDir { get; init; }
    /// <summary>端口配置文件路径（与 dll 同名的 .json，端口可在此写入配置模板）。</summary>
    public required string ConfigPath { get; init; }
    public CancellationToken Token { get; init; }
}

/// <summary>
/// 模型声明（由服务端端口提供）：裸名 + 识图/纯文本类型 + 可用范围。
/// 宿主据此自动生成「识图/纯文本」清单与「按会话可见」的模型集合。
/// </summary>
public sealed class ModelDecl
{
    /// <summary>模型裸名（端口内唯一，如 deepseek-flash）。</summary>
    public required string Name { get; init; }

    /// <summary>true=识图模型（MLLM），false=纯文本模型（LLM）。</summary>
    public bool IsMultimodal { get; init; }

    /// <summary>true=全局可用（所有会话可见）；false=仅 Chats 列表中的会话可见。</summary>
    public bool Global { get; init; } = true;

    /// <summary>指定会话白名单（Global=false 时生效）。</summary>
    public IReadOnlyList<string> Chats { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 模型服务端口契约。任何 OpenAI 兼容服务（LMStudio/vLLM/Ollama/远程 API）
/// 都只需实现本接口并放入 ports/models/ 目录。
/// </summary>
public interface IModel
{
    /// <summary>唯一标识，如 "DeepSeek"。</summary>
    string Id { get; }

    /// <summary>该服务可处理的模型名列表；["*"] 表示任意模型。</summary>
    IReadOnlyList<string> AcceptsModels { get; }

    /// <summary>
    /// 供应商显示名：模型全名 =「供应商-模型名」（以 "-" 串联，如 官方-deepseek-flash）。
    /// 未实现时宿主按 Id 兜底。
    /// </summary>
    string Supplier { get; }

    /// <summary>
    /// 模型清单声明（类型 + 可用范围），从端口配置的四类清单构建：
    /// global_mllm / global_llm / chat_mllm / chat_llm。
    /// 返回 null 时宿主按 AcceptsModels 兜底：非 "*" 的每个名字视为「全局 LLM」；
    /// 含 "*" 时视为全局放行（无法枚举，不参与 #模型列表）。
    /// </summary>
    IReadOnlyList<ModelDecl>? DeclaredModels { get; }

    Task StartAsync(ModelStartContext context);

    Task<ModelResponseData?> SendRequestAsync(ModelRequestData request);

    Task<bool> IsConnectedAsync();

    Task StopAsync();
}
