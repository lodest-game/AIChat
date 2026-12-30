using AIChat.Core.Managers;

namespace AIChat.Core.Contracts;

/// <summary>
/// 宿主提供给工具端口的服务：专属提示词管理、长期记忆。
/// 工具在 ToolCallRequest.Host 中拿到本接口。
/// </summary>
public interface IHostServices
{
    string GetCustomPrompt(string chatId);
    string SetCustomPrompt(string chatId, string content);
    string DeleteCustomPrompt(string chatId);

    /// <summary>把消息写入长期记忆（宿主维护，供 memory_search 检索）。</summary>
    void RememberMessage(string chatId, string role, string text);

    /// <summary>检索长期记忆，返回格式化文本。</summary>
    string SearchMemory(string chatId, string query, int maxResults);

    /// <summary>长期记忆统计信息。</summary>
    string MemoryStats(string chatId);

    /// <summary>把本地文件发送到聊天（宿主路由到支持文件发送的客户端端口，如 NapCat）。</summary>
    Task<string> SendFileToChatAsync(string chatId, string filePath, string fileName);

    /// <summary>续答入口（任务循环工具用）：把该会话当前在活的临时快照（含工具调用/结果/思考块）
    /// 与续答指令合成一个新请求重新入列。快照仅内存转交、不落盘；入列后即返回（不等待执行，
    /// 续答请求在该会话队列中排在当前回合之后、后续消息之前）。
    /// 时序契约：必须在工具执行期间调用（此时临时会话仍 Active）；maxHops 为链护栏上限（由工具指定）。</summary>
    Task<string> EnqueueContinuationAsync(string chatId, string instruction, int maxHops = 5);

    /// <summary>读取会话历史中引用过的图片（image_read 工具用）。
    /// 安全边界：仅当 imageId 出现在该会话历史里才返回 data URI，否则返回 null（防任意图片库探测）。</summary>
    string? ReadImageBase64(string chatId, string imageId);

    // ---------------- 任务型 Agent 编排层（4x P0-P5） ----------------

    /// <summary>任务型 Agent（4x 编排层 P0）：该会话（含账号段，天然隔离）的任务清单文本。
    /// 供控制通道「查看任务」与 GUI 面板读取；P1 起由后台执行器写入。</summary>
    string ListTasks(string chatId);

    /// <summary>取消该会话的指定任务（记录级状态 → CANCELED；后台执行器接入后同步停止运行中的子代理）。
    /// 返回是否找到并更新了任务。</summary>
    bool CancelTask(string chatId, string taskId);

    /// <summary>任务型 Agent（4x 编排层 P1/P4/P5）：登记并启动一个后台任务，返回任务编号
    /// （失败时返回「任务登记失败：原因」）。任务在后台执行，完成后自动回注本会话由模型汇报。
    /// subTasks 非空 = 并发 fan-out（父任务只汇总、子任务各自执行，仅父任务回注）；
    /// fireAt/delayMinutes = 定时任务（登记为 PENDING + FireAt，由宿主扫描器到点执行）。</summary>
    string SpawnBackgroundTask(string chatId, string instruction, string? snapshot = null,
        IReadOnlyList<string>? subTasks = null, string? fireAt = null, int delayMinutes = 0);

    /// <summary>任务型 Agent（4x 编排层 P3）：把后台任务的进度文本直接发送到会话
    /// （走响应通道、不进管线、不触发模型）。</summary>
    void ReportTaskProgress(string chatId, string message);

    /// <summary>任务型 Agent（4x 编排层 P5）：全部会话的全部任务记录（GUI 面板用）。</summary>
    IReadOnlyList<TaskRecord> AllTasks();
}
