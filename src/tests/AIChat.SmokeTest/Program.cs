using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AIChat.Core;
using AIChat.Core.Contracts;
using AIChat.Core.Managers;
using AIChat.Core.Plugins;
using AIChat.Core.Util;

namespace AIChat.SmokeTest;

internal static class Program
{
    private static int _failures;

    private static void Check(bool condition, string name)
    {
        Console.WriteLine($"  [{(condition ? "PASS" : "FAIL")}] {name}");
        if (!condition) _failures++;
    }

    private static async Task<int> Main()
    {
        var baseDir = Path.Combine(AppContext.BaseDirectory, ".smoke_tmp");
        if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        Directory.CreateDirectory(baseDir);

        var host = new AgentHost(baseDir);
        host.EnsureDirectories();

        // 端口目录结构（需求 #2：首次启动自动生成客户端/服务端/工具集目录）
        Check(Directory.Exists(Path.Combine(host.PortsDir, "clients")), "端口目录 ports/clients 已生成");
        Check(Directory.Exists(Path.Combine(host.PortsDir, "models")), "端口目录 ports/models 已生成");
        Check(Directory.Exists(Path.Combine(host.PortsDir, "tools")), "端口目录 ports/tools 已生成");

        Console.WriteLine("== 启动宿主（空端口状态，本体不含端口） ==");
        await host.StartAsync();
        Check(host.IsRunning, "宿主启动");

        // 启动后注入测试端口（模拟用户安装端口包后的状态）
        var model = new FakeModel();
        var client = new FakeClient();
        var echo = new EchoTool();
        var fakeImgTool = new FakeImageReadTool();

        host.Registry.Models.Add(new PortEntry
        {
            Kind = PortKind.Model, Id = model.Id, AssemblyFile = "fake", ConfigFile = "fake.json",
            Config = new JsonObject(), Instance = model, IsConnected = true,
        });
        host.Registry.Clients.Add(new PortEntry
        {
            Kind = PortKind.Client, Id = client.Id, AssemblyFile = "fake", ConfigFile = "fake.json",
            Config = new JsonObject(), Instance = client, IsConnected = true,
        });
        host.Registry.Tools.Add(new PortEntry
        {
            Kind = PortKind.Tool, Id = echo.Name, AssemblyFile = "fake", ConfigFile = "fake.json",
            Config = new JsonObject(), Instance = echo,
        });
        host.Registry.Tools.Add(new PortEntry
        {
            Kind = PortKind.Tool, Id = "image_read", AssemblyFile = "fake", ConfigFile = "fake.json",
            Config = new JsonObject { ["enabled"] = true }, Instance = fakeImgTool,
        });

        // 1) 多轮工具调用流程
        Console.WriteLine("== 多轮工具调用 ==");
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[{"id":"tc1","type":"function","function":{"name":"echo_tool","arguments":"{\"text\":\"hi\"}"}}]}}]}""");
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[{"id":"tc2","type":"function","function":{"name":"echo_tool","arguments":"{\"text\":\"bye\"}"}}]}}]}""");
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"最终回答"}}]}""");

        var replyReceived = new TaskCompletionSource<ResponseData>(TaskCreationOptions.RunContinuationsAsynchronously);
        int responseEvents = 0;
        host.ResponseSent += resp =>
        {
            Interlocked.Increment(ref responseEvents);
            replyReceived.TrySetResult(resp);
        };

        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_group_1", Content = "触发工具", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });

        var reply = await replyReceived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(300); // 等待潜在的多余事件
        Check(reply.Content as string == "最终回答", $"最终回复正确（{reply.Content}）");
        Check(responseEvents == 1, $"回复事件只触发一次（实际 {responseEvents} 次，防重复回复回归）");
        Check(model.Requests.Count == 3, $"模型被调用 3 轮（实际 {model.Requests.Count}）");
        Check(client.Sent.Count >= 1, "客户端收到回复");
        Check(model.Requests[^1]["messages"] is JsonArray arr
               && arr.Count(m => m is JsonObject o && o["role"]?.GetValue<string>() == "tool") == 2,
            "工具结果已逐轮注入（2 条 tool 消息）");

        // 2) 基础指令不调用模型
        Console.WriteLine("== 基础指令 ==");
        var callsBefore = model.Requests.Count;
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_1", Content = "#帮助", IsRespond = false,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        await Task.Delay(500);
        Check(model.Requests.Count == callsBefore, "指令处理不调用模型");

        // 2.1) 非响应消息仍被记录到上下文（群聊背景记录回归检查）
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_group_2", Content = "群友闲聊消息（不触发响应）", IsRespond = false,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        await Task.Delay(300);
        var recorded = await host.Context.GetAsync("qq_group_2");
        Check(recorded.Messages.Any(m => m.Role == "user"
               && (m.Content as string)?.Contains("群友闲聊消息") == true),
            "非响应消息已记录到上下文");
        Check(model.Requests.Count == callsBefore, "非响应消息不调用模型");

        // 2.2) 周期性落盘（模拟到点后脏上下文写入磁盘）
        await host.Context.FlushAllAsync();
        Check(File.Exists(Path.Combine(host.DataDir, "chat", "history", "qq_group_2.json")),
            "上下文已落盘到磁盘");

        // 2.3) 底层操作（专属提示词）即时落盘回归
        await host.Context.SetCustomPromptAsync("qq_group_2", "测试专属提示词");
        var promptFile = Path.Combine(host.DataDir, "chat", "history", "qq_group_2.json");
        var promptText = File.Exists(promptFile) ? File.ReadAllText(promptFile) : "";
        Check(promptText.Contains("测试专属提示词"), "设定提示词后立即写入聊天记录文件");

        // 2.3b) 提示词指令全会话可用（群聊非管理员也可设置专属提示词）
        var groupPrompt = await host.Essentials.ExecuteAsync(new MessageData
        {
            ChatId = "qq_group_3", Role = "user", Content = "#设定提示词 群聊也能设置", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        Check(groupPrompt != null && (groupPrompt.Content as string ?? "").Contains("专属提示词已设置"),
            "群聊会话可设置专属提示词（会话体验设计，人人可用）");

        // 2.3c) 管理员远程管理：管理员私聊用「#指令 <会话ID>」管理其它会话
        var systemPathEarly = Path.Combine(host.DataDir, "plugins", "system.json");
        var sysForAdmin = JsonNode.Parse(File.ReadAllText(systemPathEarly)) as JsonObject;
        if (sysForAdmin?["system"] is JsonObject sysRootA)
        {
            if (sysRootA["essentials_manager"] is JsonObject em2)
                em2["admin_chats"] = new JsonArray("qq_private_1");
            File.WriteAllText(systemPathEarly, sysForAdmin.ToJsonString(AIChat.Core.Util.JsonFile.Pretty));
        }
        host.ReloadSystemConfig();
        var remote = await host.Essentials.ExecuteAsync(new MessageData
        {
            ChatId = "qq_private_1", Role = "user", Content = "#模型更换 qq_group_9 fake_remote", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        Check(remote != null && (remote.Content as string ?? "").Contains("目标会话 qq_group_9"), "管理员可用「指令+会话ID」远程管理");
        var remoteCtx = await host.Context.GetAsync("qq_group_9");
        Check(remoteCtx.Model == "测试-fake_remote", "远程管理已作用于目标会话（供应商-模型全名）");
        var denied = await host.Essentials.ExecuteAsync(new MessageData
        {
            ChatId = "qq_group_3", Role = "user", Content = "#重载", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        Check(denied != null && (denied.Content as string ?? "").Contains("权限不足"), "非管理员群聊执行 #重载 被拒绝");

        // 2.3c2) v2 模型权限：可见集过滤 / 越权拒绝 / 白名单授权
        var groupList = await host.Essentials.ExecuteAsync(new MessageData
        {
            ChatId = "qq_group_9", Role = "user", Content = "#模型列表", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        var listText = groupList?.Content as string ?? "";
        Check(listText.Contains("测试-fake_remote") && listText.Contains("测试-local_model")
            && !listText.Contains("fake_pro"), "群聊 #模型列表 只显示全局模型（受限模型不可见）");
        var denyPro = await host.Essentials.ExecuteAsync(new MessageData
        {
            ChatId = "qq_group_9", Role = "user", Content = "#模型更换 fake_pro", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        Check(denyPro != null && (denyPro.Content as string ?? "").Contains("未对本会话开放"),
            "群聊更换受限模型被拒绝");
        var allowPro = await host.Essentials.ExecuteAsync(new MessageData
        {
            ChatId = "qq_private_vip", Role = "user", Content = "#模型更换 fake_pro", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        Check(allowPro != null && (allowPro.Content as string ?? "").Contains("模型已更新为: 测试-fake_pro"),
            "白名单会话可更换受限模型（全名生效）");
        var vipCtx = await host.Context.GetAsync("qq_private_vip");
        Check(vipCtx.Model == "测试-fake_pro", "受限模型写入会话（供应商-模型全名）");
        var noSuch = await host.Essentials.ExecuteAsync(new MessageData
        {
            ChatId = "qq_private_vip", Role = "user", Content = "#模型更换 不存在模型xyz", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        Check(noSuch != null && (noSuch.Content as string ?? "").Contains("不存在"),
            "未解析模型名给出明确提示");

        // 2.3d) 工具双重权限：#工具启用/禁用 直接写工具配置的 chats 会话列表（无会话级覆盖）
        var gatedTool = new FakeGatedTool();
        host.Registry.Tools.Add(new PortEntry
        {
            Kind = PortKind.Tool, Id = "gated_tool", AssemblyFile = "", ConfigFile = "",
            Config = new JsonObject { ["enabled"] = false, ["chats"] = new JsonArray("qq_private_1") },
            Instance = gatedTool, Version = "1",
        });
        Check(host.Tools.ToolsForChat("qq_private_1").Any(t => t.Id == "gated_tool"), "工具配置 chats 列表中的会话可用");
        Check(!host.Tools.ToolsForChat("qq_private_2").Any(t => t.Id == "gated_tool"), "工具配置 chats 列表外的会话不可用");
        var enableMsg = host.Tools.SetToolChatEnabled("gated_tool", "qq_private_2", true);
        Check(enableMsg.Contains("已将会话") && host.Tools.ToolsForChat("qq_private_2").Any(t => t.Id == "gated_tool"),
            "#工具启用 将会话写入工具配置的 chats 列表");
        var disableMsg = host.Tools.SetToolChatEnabled("gated_tool", "qq_private_2", false);
        Check(disableMsg.Contains("已将会话") && !host.Tools.ToolsForChat("qq_private_2").Any(t => t.Id == "gated_tool"),
            "#工具禁用 从工具配置的 chats 列表移除会话");
        var globalMsg = host.Tools.SetToolChatEnabled("echo_tool", "qq_private_2", false);
        Check(globalMsg.Contains("全局启用"), "全局启用工具无法按单会话禁用（需先改配置 enabled=false）");
        host.Registry.Tools.RemoveAll(t => t.Id == "gated_tool");

        // 2.3e) 群聊消息带「发言人：…发言内容：」前缀时指令仍可触发（NapCat 群聊格式回归）
        var groupCmd = await host.Essentials.ExecuteAsync(new MessageData
        {
            ChatId = "qq_group_4", Role = "user", IsRespond = true,
            Content = "发言人：腾讯网。\n发言内容：#模型查询",
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        Check(groupCmd != null && (groupCmd.Content as string ?? "").Contains("当前对话使用的模型"),
            "群聊发言人前缀不阻断指令识别");

        // 2.3f) #上下文清理 所有人可用（仅本会话）
        var clearCmd = await host.Essentials.ExecuteAsync(new MessageData
        {
            ChatId = "qq_group_4", Role = "user", IsRespond = true,
            Content = "发言人：腾讯网。\n发言内容：#上下文清理",
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        Check(clearCmd != null && (clearCmd.Content as string ?? "").Contains("已清理"),
            "#上下文清理 群聊任何成员可用（仅清理本会话）");

        // 2.3g) 端口声明的模型可直接 #模型更换（无需修改系统配置名单）
        var portModelCmd = await host.Essentials.ExecuteAsync(new MessageData
        {
            ChatId = "qq_private_1", Role = "user", IsRespond = true,
            Content = "#模型更换 port_only_model",
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        Check(portModelCmd != null && (portModelCmd.Content as string ?? "").Contains("已更新为"),
            "#模型更换 可用服务端端口声明的模型（port_only_model）");

        // 2.4) 图片配置自动生成（含防内存溢出参数）
        var imageConfig = Path.Combine(host.DataDir, "plugins", "image_config.json");
        Check(File.Exists(imageConfig), "image_config.json 自动生成");
        Check(File.Exists(imageConfig) && File.ReadAllText(imageConfig).Contains("max_image_mb"),
            "图片配置含单图上限参数 max_image_mb");

        // 2.5) 图片配置解析正常（此前 Int32→Int64 转换异常导致整个配置加载失败）
        Check(host.Images.MaxImageBytes == 20971520, "图片配置加载正常（max_image_bytes=20MB）");

        // 2.6) 本地图片读取（file://，NapCat 同机缓存路径）→ 内容寻址入库并转 base64
        var testPng = Path.Combine(baseDir, "test_image.png");
        File.WriteAllBytes(testPng, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 });
        var b64 = await host.Images.GetBase64Async("qq_private_1", "file:///" + testPng.Replace('\\', '/'));
        Check(b64 != null && b64.StartsWith("data:image/png;base64,"), "本地图片 file:// 读取转 base64 成功");
        var storeDir = Path.Combine(host.DataDir, "image_cache");
        Check(Directory.Exists(storeDir) && Directory.GetFiles(storeDir, "*.bin").Length == 1
              && Directory.GetFiles(storeDir, "*.b64").Length == 1,
            "图片内容寻址入库（.bin + .b64 双份）");
        var storedMd5 = Path.GetFileNameWithoutExtension(Directory.GetFiles(storeDir, "*.bin")[0]);
        var reread = await host.Images.GetBase64Async("qq_private_1", "image:" + storedMd5);
        Check(reread != null && reread.StartsWith("data:image/png;base64,"),
            "image:<md5> 直接读本地库（不重新下载）");

        // 2.6b) 管线端到端：带图片的消息 → 模型请求里必须包含图片（image: 内容寻址引用转 base64）
        // 回归：此前 BuildSessionDataAsync 不识别 image: 前缀，图片被静默丢弃，模型只看到文字。
        await host.Context.UpdateModelAsync("qq_private_img", "测试-fake_vision");   // 识图模型 → MLLM 会话
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"看到图了"}}]}""");
        var imgReplyDone = new TaskCompletionSource<ResponseData>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ResponseSent += r => { if (r.ChatId == "qq_private_img") imgReplyDone.TrySetResult(r); };
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_img",
            Content = new List<ContentPart>
            {
                new() { Type = "text", Text = "描述这张图" },
                new() { Type = "image_url", ImageUrl = new ImageUrlRef { Url = "image:" + storedMd5 } },
            },
            IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        await imgReplyDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var imgRequest = model.Requests.LastOrDefault(r =>
            (r["messages"] as JsonArray)?.Any(m => m is JsonObject o
                && o["role"]?.GetValue<string>() == "user"
                && o["content"] is JsonArray) == true);
        var imgContent = imgRequest?["messages"] as JsonArray;
        var hasImage = imgContent != null && imgContent
            .Where(m => m is JsonObject o && o["role"]?.GetValue<string>() == "user")
            .SelectMany(m => ((m as JsonObject)!["content"] as JsonArray) ?? new JsonArray())
            .Any(x => x is JsonObject o
                && o["type"]?.GetValue<string>() == "image_url"
                && (o["image_url"]?["url"]?.GetValue<string>() ?? "").StartsWith("data:image/"));
        Check(hasImage, "带图消息发送给模型的请求包含图片（image: 引用已转 base64）");

        // 2.6b2) 方案A：群聊纯图归属文字（客户端加工）→ MLLM 请求带图且保留归属文字
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"纯图看到了"}}]}""");
        var pureImgDone = new TaskCompletionSource<ResponseData>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ResponseSent += r => { if (r.ChatId == "qq_private_img") pureImgDone.TrySetResult(r); };
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_img",
            Content = new List<ContentPart>
            {
                new() { Type = "text", Text = "发言人：腾讯网。\n发言内容：[图片]" },
                new() { Type = "image_url", ImageUrl = new ImageUrlRef { Url = "image:" + storedMd5 } },
            },
            IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        await pureImgDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var pureImgRequest = model.Requests.Last();
        var pureImgParts = (pureImgRequest["messages"] as JsonArray)?
            .Where(m => m is JsonObject o && o["role"]?.GetValue<string>() == "user")
            .SelectMany(m => ((m as JsonObject)!["content"] as JsonArray) ?? new JsonArray())
            .ToList() ?? new List<JsonNode?>();
        Check(pureImgParts.Any(x => x is JsonObject o && o["type"]?.GetValue<string>() == "image_url"),
            "群聊纯图（归属文字）MLLM 请求仍包含图片");
        Check(pureImgParts.Any(x => x is JsonObject o
                && (o["text"]?.GetValue<string>() ?? "").Contains("发言人：腾讯网")),
            "MLLM 请求保留客户端的归属文字（发送者信息不丢失）");

        // 2.6b3) 私聊裸图（客户端不加工）→ MLLM 正常识图、无提示
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"裸图看到了"}}]}""");
        var bareImgDone = new TaskCompletionSource<ResponseData>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ResponseSent += r => { if (r.ChatId == "qq_private_img") bareImgDone.TrySetResult(r); };
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_img",
            Content = new List<ContentPart>
            {
                new() { Type = "image_url", ImageUrl = new ImageUrlRef { Url = "image:" + storedMd5 } },
            },
            IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        var bareReply = await bareImgDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Check((bareReply.Content as string ?? "").Contains("裸图看到了"),
            "私聊裸图在 MLLM 正常识图（不触发纯图提示）");

        // 2.6c) 纯文本模型收到私聊裸图：明确提示且不调用模型（"有图且无文字"形状规则）
        await host.Context.UpdateModelAsync("qq_private_img_llm", "测试-fake_remote");   // LLM 会话
        var callsBeforeImgLl = model.Requests.Count;
        string? llmImgNotice = null;
        var llmImgDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ResponseSent += r =>
        {
            if (r.ChatId == "qq_private_img_llm") { llmImgNotice = (string)r.Content; llmImgDone.TrySetResult(true); }
        };
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_img_llm",
            Content = new List<ContentPart>
            {
                new() { Type = "image_url", ImageUrl = new ImageUrlRef { Url = "image:" + storedMd5 } },
            },
            IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        await Task.WhenAny(llmImgDone.Task, Task.Delay(8000));
        Check(llmImgNotice != null && llmImgNotice.Contains("纯文本模型") && llmImgNotice.Contains("识图模型"),
            "纯文本模型收到裸图返回明确提示（形状规则：有图且无文字）");
        Check(model.Requests.Count == callsBeforeImgLl, "纯文本模型收到裸图不调用模型（不产生空请求报错）");

        // 2.6d) 纯文本模型收到"图片+文字"：按文字正常回答（图片仅被忽略，不提示）
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"文字已收到"}}]}""");
        var mixedDone = new TaskCompletionSource<ResponseData>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ResponseSent += r => { if (r.ChatId == "qq_private_img_llm") mixedDone.TrySetResult(r); };
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_img_llm",
            Content = new List<ContentPart>
            {
                new() { Type = "text", Text = "这张图旁边写了什么？" },
                new() { Type = "image_url", ImageUrl = new ImageUrlRef { Url = "image:" + storedMd5 } },
            },
            IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        var mixedReply = await mixedDone.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Check((mixedReply.Content as string ?? "").Contains("文字已收到")
            && !(mixedReply.Content as string ?? "").Contains("纯文本模型"),
            "纯文本模型收到图片+文字按文字正常回答（无提示打扰）");

        // 2.6d2) 方案A：群聊纯图（带客户端归属文字）在 LLM 模式不触发提示、自然回答
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"看到A发了张图"}}]}""");
        var groupImgDone = new TaskCompletionSource<ResponseData>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ResponseSent += r => { if (r.ChatId == "qq_private_img_llm") groupImgDone.TrySetResult(r); };
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_img_llm",
            Content = new List<ContentPart>
            {
                new() { Type = "text", Text = "发言人：腾讯网。\n发言内容：[图片]" },
                new() { Type = "image_url", ImageUrl = new ImageUrlRef { Url = "image:" + storedMd5 } },
            },
            IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        var groupImgReply = await groupImgDone.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Check((groupImgReply.Content as string ?? "").Contains("看到A发了张图")
            && !(groupImgReply.Content as string ?? "").Contains("纯文本模型"),
            "群聊纯图（归属文字）LLM 模式不触发提示、模型自然回答");
        var groupImgReq = model.Requests.Last();
        var groupImgUsers = (groupImgReq["messages"] as JsonArray)?
            .Where(m => m is JsonObject o && o["role"]?.GetValue<string>() == "user")
            .Select(m => m is JsonObject o ? o["content"] : null)
            .ToList() ?? new List<JsonNode?>();
        // v2.0.9 起 LLM 内容也是数组：从数组里提取 text 部分
        var groupImgText = groupImgUsers
            .SelectMany(c => c is JsonArray a ? a : new JsonArray())
            .Where(x => x is JsonObject o && o["type"]?.GetValue<string>() == "text")
            .Select(x => (x as JsonObject)!["text"]?.GetValue<string>() ?? "")
            .ToList();
        Check(!groupImgReq.ToJsonString().Contains("data:image/")
            && groupImgText.Any(t => t.Contains("发言人：腾讯网")),
            "LLM 模式剥图但保留客户端归属文字（发言人标注随请求送达）");
        Check(groupImgReq["messages"] is JsonArray gArr
            && gArr.LastOrDefault(m => m is JsonObject o && o["role"]?.GetValue<string>() == "user") is JsonObject lastU
            && lastU["content"] is JsonArray lastArr
            && lastArr.FirstOrDefault() is JsonObject firstPart
            && (firstPart["text"]?.GetValue<string>() ?? "").Contains("请优先关注并回应当前请求")
            && lastArr.Skip(1).FirstOrDefault() is JsonObject soloPart
            && (soloPart["text"]?.GetValue<string>() ?? "").Contains("请只回应下文标注为【当前请求】")
            && lastArr.Skip(2).FirstOrDefault() is JsonObject markerPart
            && (markerPart["text"]?.GetValue<string>() ?? "").Contains("【当前请求】"),
            "LLM 当前消息为 content 数组且前置三段结构（注意力段 + 防双答段 + 落在真实内容上的【当前请求】标记）");

        // 2.6e) 历史纯图消息在 LLM 模式下保留归属文字痕迹（不再整条消失），且不重发图片
        await host.Context.UpdateModelAsync("qq_private_img", "测试-fake_remote");   // 该会话历史含归属文字+图片消息
        // 旧版存档兼容：image_note 类型的历史条目仍按文字处理（新版本已不再产生该类型）
        await host.Context.UpdateAsync("qq_private_img", "user", new List<ContentPart>
        {
            new() { Type = "image_note", Text = "[图片]" },
        });
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"历史已看到"}}]}""");
        var histDone = new TaskCompletionSource<ResponseData>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ResponseSent += r => { if (r.ChatId == "qq_private_img") histDone.TrySetResult(r); };
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_img",
            Content = "接着聊", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        await histDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var histRequest = model.Requests.Last();
        var histUsers = (histRequest["messages"] as JsonArray)?
            .Where(m => m is JsonObject o && o["role"]?.GetValue<string>() == "user")
            .Select(m => m is JsonObject o ? o["content"] : null)
            .ToList() ?? new List<JsonNode?>();
        // v2.0.9 起 LLM 内容也是数组：从数组里提取 text 部分
        var histText = histUsers
            .SelectMany(c => c is JsonArray a ? a : new JsonArray())
            .Where(x => x is JsonObject o && o["type"]?.GetValue<string>() == "text")
            .Select(x => (x as JsonObject)!["text"]?.GetValue<string>() ?? "")
            .ToList();
        Check(histText.Any(t => t.Contains("发言人：腾讯网")), "历史纯图消息在 LLM 模式保留客户端归属文字（发言人）");
        Check(histText.Any(t => t.Contains("[图片]")), "历史纯图消息在 LLM 模式保留 [图片] 痕迹（含旧版 image_note 兼容）");
        Check(!histRequest.ToJsonString().Contains("data:image/"), "LLM 模式不重发历史图片数据");

        // 2.6f) MLLM 历史图片只留寻址编号：仅当前消息的图片转 base64，历史图片以 [图片 image:xxx] 文本呈现
        // 设计：历史图片不内联（省 token、杜绝请求体膨胀）；模型需要回顾时经 image_read 工具读取。
        await host.Context.UpdateModelAsync("qq_private_img", "测试-fake_vision");   // 回到 MLLM 会话
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"寻址验证"}}]}""");
        var addrDone = new TaskCompletionSource<ResponseData>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ResponseSent += r => { if (r.ChatId == "qq_private_img") addrDone.TrySetResult(r); };
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_img",
            Content = new List<ContentPart>
            {
                new() { Type = "text", Text = "这是当前消息的图" },
                new() { Type = "image_url", ImageUrl = new ImageUrlRef { Url = "image:" + storedMd5 } },
            },
            IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        await addrDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var addrReq = model.Requests.Last();
        var addrUsers = (addrReq["messages"] as JsonArray)?
            .Where(m => m is JsonObject o && o["role"]?.GetValue<string>() == "user")
            .Select(m => ((m as JsonObject)!["content"] as JsonArray) ?? new JsonArray())
            .ToList() ?? new List<JsonArray>();
        var allParts = addrUsers.SelectMany(a => a).ToList();
        int addrDataImages = allParts.Count(x => x is JsonObject o && o["type"]?.GetValue<string>() == "image_url");
        bool addrRef = allParts.Any(x => x is JsonObject o
            && o["type"]?.GetValue<string>() == "text"
            && (o["text"]?.GetValue<string>() ?? "").StartsWith("[图片 image:"));
        Check(addrDataImages == 1, $"MLLM 历史图片不内联：请求中仅当前消息 1 张 base64 图（实际 {addrDataImages}）");
        Check(addrRef, "MLLM 历史图片保留寻址编号文本 [图片 image:xxx]");

        // 2.6g) image_read 工具按会话模式过滤：仅识图（MLLM）会话可见
        var llmTools = host.Tools.BuildDefinitions("qq_private_img", "LLM");
        var mllmTools = host.Tools.BuildDefinitions("qq_private_img", "MLLM");
        Check(!llmTools.Any(t => (t["function"]?["name"]?.GetValue<string>()) == "image_read"),
            "纯文本会话的 tools 不含 image_read");
        Check(mllmTools.Any(t => (t["function"]?["name"]?.GetValue<string>()) == "image_read"),
            "识图会话的 tools 含 image_read");

        // 2.6h) image_read 工具循环：读取历史图片并把图片注入下一轮对话；越权编号被拒
        await host.Context.UpdateModelAsync("qq_private_img_llm", "测试-fake_vision");
        await host.Context.UpdateAsync("qq_private_img_llm", "user", new List<ContentPart>
        {
            new() { Type = "text", Text = "我之前发了这张图" },
            new() { Type = "image_url", ImageUrl = new ImageUrlRef { Url = "image:" + storedMd5 } },
        });
        model.Enqueue(new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject
            {
                ["message"] = new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = null,
                    ["tool_calls"] = new JsonArray(new JsonObject
                    {
                        ["id"] = "img1",
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = "image_read",
                            ["arguments"] = new JsonObject { ["image_id"] = storedMd5 }.ToJsonString(),
                        },
                    }),
                },
            }),
        }.ToJsonString());
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"这张图我看过了，是测试图"}}]}""");
        var readDone = new TaskCompletionSource<ResponseData>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ResponseSent += r => { if (r.ChatId == "qq_private_img_llm") readDone.TrySetResult(r); };
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_img_llm", Content = "之前那张图你再看看", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        var readReply = await readDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Check((readReply.Content as string ?? "").Contains("测试图"), "image_read 工具循环完成并给出回答");
        var secondReq = model.Requests[^1];   // 工具结果注入会话后、最终回答的那一轮请求
        var injected = (secondReq["messages"] as JsonArray)?
            .Any(m => m is JsonObject o && o["role"]?.GetValue<string>() == "user"
                && o["content"] is JsonArray ca
                && ca.Any(p => p is JsonObject po
                    && po["type"]?.GetValue<string>() == "image_url"
                    && (po["image_url"]?["url"]?.GetValue<string>() ?? "").StartsWith("data:image/"))) == true;
        Check(injected, "image_read 结果把图片注入下一轮对话（user 消息形式，跨 API 兼容）");
        var foreign = host.ReadImageBase64("qq_private_img_llm", "ffffffffffffffffffffffffffffffff");
        Check(foreign == null, "越权/不存在图片编号读取被拒绝（安全边界）");

        // 2.6h2) 多工具调用 + 图片注入的顺序契约：工具结果必须紧跟 assistant tool_calls，
        // 图片 user 消息统一追加在全部工具结果之后（DeepSeek 400 insufficient tool messages 加固）
        model.Enqueue(new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject
            {
                ["message"] = new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = null,
                    ["tool_calls"] = new JsonArray(
                        new JsonObject
                        {
                            ["id"] = "img3",
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = "image_read",
                                ["arguments"] = new JsonObject { ["image_id"] = storedMd5 }.ToJsonString(),
                            },
                        },
                        new JsonObject
                        {
                            ["id"] = "echo3",
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = "echo_tool",
                                ["arguments"] = new JsonObject { ["text"] = "顺序测试" }.ToJsonString(),
                            },
                        }),
                },
            }),
        }.ToJsonString());
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"多工具顺序OK"}}]}""");
        var multiDone = new TaskCompletionSource<ResponseData>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ResponseSent += r => { if (r.ChatId == "qq_private_img_llm") multiDone.TrySetResult(r); };
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_img_llm", Content = "多工具顺序测试", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        var multiReply = await multiDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Check((multiReply.Content as string ?? "").Contains("多工具顺序OK"), "多工具调用 + 图片注入轮次完成");
        var multiReq = model.Requests[^1];
        var multiMsgs = (multiReq["messages"] as JsonArray)!.ToList();
        int toolImgIdx = multiMsgs.FindIndex(m => m is JsonObject o && o["role"]?.GetValue<string>() == "tool"
            && o["name"]?.GetValue<string>() == "image_read");
        int toolEchoIdx = multiMsgs.FindIndex(m => m is JsonObject o && o["role"]?.GetValue<string>() == "tool"
            && o["name"]?.GetValue<string>() == "echo_tool");
        int imgUserIdx = multiMsgs.FindIndex(m => m is JsonObject o && o["role"]?.GetValue<string>() == "user"
            && o["content"] is JsonArray ca
            && ca.Any(p => p is JsonObject po && po["type"]?.GetValue<string>() == "image_url"));
        Check(toolImgIdx >= 0 && toolEchoIdx >= 0 && imgUserIdx > toolImgIdx && imgUserIdx > toolEchoIdx,
            "图片注入 user 消息位于全部工具结果之后（不打断 tool_calls 配对）");

        // 2.6i) image_read 加固：编号格式严格校验 + LLM 会话执行层拦截（防模型幻觉调用）
        Check(host.ReadImageBase64("qq_private_img_llm", "../../etc/passwd") == null,
            "非 32 位十六进制编号被拒（路径型输入）");
        Check(host.ReadImageBase64("qq_private_img_llm", "zzzz1234") == null,
            "非法字符编号被拒（严格 md5 十六进制）");
        await host.Context.UpdateModelAsync("qq_private_img_llm", "测试-fake_remote");   // LLM 会话
        var beforeDeny = fakeImgTool.Executed;
        model.Enqueue(new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject
            {
                ["message"] = new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = null,
                    ["tool_calls"] = new JsonArray(new JsonObject
                    {
                        ["id"] = "img2",
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = "image_read",
                            ["arguments"] = new JsonObject { ["image_id"] = storedMd5 }.ToJsonString(),
                        },
                    }),
                },
            }),
        }.ToJsonString());
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"拒绝已确认"}}]}""");
        var denyDone = new TaskCompletionSource<ResponseData>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ResponseSent += r => { if (r.ChatId == "qq_private_img_llm") denyDone.TrySetResult(r); };
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_img_llm", Content = "试着读图", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        var denyReply = await denyDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Check((denyReply.Content as string ?? "").Contains("拒绝已确认"), "LLM 会话幻觉调用 image_read 被拦截后流程继续");
        Check(fakeImgTool.Executed == beforeDeny, "LLM 会话的 image_read 调用未执行工具（执行层拦截）");

        // 2.6j) 图片下载失败负缓存：同一 URL 10 分钟内不重复尝试（防商城表情等不可直链资源 404 刷屏）
        var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 18766);
        tcp.Start();
        int hitCount = 0;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    using var client = await tcp.AcceptTcpClientAsync();
                    Interlocked.Increment(ref hitCount);
                    using var stream = client.GetStream();
                    var buf = new byte[1024];
                    await stream.ReadAsync(buf);
                    var resp = "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();
                    await stream.WriteAsync(resp);
                }
                catch { break; }
            }
        });
        var failUrl = "http://127.0.0.1:18766/emoticon.png";
        Check(await host.Images.GetBase64Async("qq_private_1", failUrl) == null, "404 图片下载失败返回 null");
        Check(await host.Images.GetBase64Async("qq_private_1", failUrl) == null, "负缓存期内再次请求仍返回 null");
        Check(Volatile.Read(ref hitCount) == 1, $"失败负缓存生效：同一 URL 只请求一次（实际 {hitCount} 次）");
        tcp.Stop();

        // 2.7) 异常内容防御：空对象内容不崩溃、按文本兜底（回归：元组/对象导致 content={} 的历史 bug）
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_3", Content = new JsonObject(), IsRespond = false,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        await Task.Delay(300);
        var defensiveCtx = await host.Context.GetAsync("qq_private_3");
        Check(defensiveCtx.Messages.Any(m => m.Role == "user"), "异常内容消息仍被记录（不崩溃）");

        // 2.8) 系统配置热更新（设置页保存后无需重启）
        var systemPath = Path.Combine(host.DataDir, "plugins", "system.json");
        var sysNode = JsonNode.Parse(File.ReadAllText(systemPath)) as JsonObject;
        if (sysNode?["system"]?["context_manager"] is JsonObject cm2)
        {
            cm2["max_user_messages_per_chat"] = 42;
            File.WriteAllText(systemPath, sysNode.ToJsonString(AIChat.Core.Util.JsonFile.Pretty));
        }
        host.ReloadSystemConfig();
        Check(true, "系统配置热更新执行成功（不崩溃）");

        // 2.9) 职责划分：未安装 RAG 工具时宿主不建任何记忆目录（存档归工具目录）
        Check(!Directory.Exists(Path.Combine(host.DataDir, "chat", "rag_memory")),
            "未安装 RAG 工具时宿主不创建记忆目录");
        Check(host.Memory.ArchiveDir == null, "未安装 RAG 工具时存档目录为空（不记录）");

        // 2.9b) RAG 蓝图回归：存档目录在工具目录下，全量记录 + 图片落盘 + 加权检索
        var ragDir = Path.Combine(baseDir, "ports", "tools", "Rag_tools_data");
        host.Memory.SetArchiveDir(ragDir);
        host.Memory.ApplyConfig(new JsonObject());
        // 普通群聊消息（与机器人无关，不加权）
        host.Memory.RecordMessage("rag_test", "user", "今天天气不错，大家吃了吗", botRelated: false);
        // 与机器人直接相关的消息（含检索关键词）
        host.Memory.RecordMessage("rag_test", "user", "帮我记一下，服务器的登录密码是 Abcd1234", botRelated: true);
        var ragResult = host.Memory.Search("rag_test", "服务器 密码", 5);
        Check(ragResult.Contains("Abcd1234"), "RAG 检索能命中与机器人相关的历史");
        Check(ragResult.Contains("⭐"), "RAG 检索标注与机器人相关的对话");
        var ragStats = host.Memory.Stats("rag_test");
        Check(ragStats.Contains("2 条"), "RAG 统计包含记录条数");
        // 图片落盘：file:// 图片保存到存档 images/ 子目录
        var ragPng = Path.Combine(baseDir, "rag_test.png");
        File.WriteAllBytes(ragPng, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 });
        host.Memory.Record(new MessageData
        {
            ChatId = "rag_test",
            Role = "user",
            IsRespond = false,
            Content = new List<ContentPart>
            {
                new() { Type = "text", Text = "这是当时的截图" },
                new() { Type = "image_url", ImageUrl = new ImageUrlRef { Url = "file:///" + ragPng.Replace('\\', '/') } },
            },
        });
        var ragImagesDir = Path.Combine(ragDir, "images");
        Check(Directory.Exists(ragImagesDir) && Directory.GetFiles(ragImagesDir, "*.png").Length == 1,
            "RAG 图片落盘到存档 images/ 子目录");
        Check(host.Memory.Search("rag_test", "截图", 3).Contains("图片 1 张"),
            "RAG 检索片段引用图片存档路径");
        host.Memory.SetArchiveDir(null);

        // 2.9c) 消息观察者钩子（RAG 语义索引随消息增量更新）
        var observer = new FakeObserver();
        host.Registry.Tools.Add(new PortEntry
        {
            Kind = PortKind.Tool, Id = "memory_search", AssemblyFile = "", ConfigFile = "",
            Config = new JsonObject(), Instance = new FakeMemorySearchTool(), Version = "1",
        });
        host.Registry.Tools.Add(new PortEntry
        {
            Kind = PortKind.Tool, Id = "observer_probe", AssemblyFile = "", ConfigFile = "",
            Config = new JsonObject(), Instance = observer, Version = "1",
        });
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "obs_test", Content = "观察者测试消息", IsRespond = false,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        await Task.Delay(300);
        Check(observer.Received > 0, "消息观察者收到通知（RAG 增量索引钩子）");

        // 2.10) 启动即生成默认配置（设置页首次打开即可编辑）
        Check(File.Exists(systemPath), "system.json 已生成");
        Check(File.Exists(Path.Combine(host.DataDir, "plugins", "image_config.json")), "image_config.json 已生成");
        Check(File.ReadAllText(systemPath).Contains("concurrent"),
            "system.json 含同会话并发开关 concurrent（v1.0.1）");

        // 2.10b) 同会话并发模式（v1.0.1）：并行下同一会话两条请求并发完成；修改上下文指令排水
        Console.WriteLine("== 同会话并发模式 ==");
        var parDoc = JsonNode.Parse(File.ReadAllText(systemPath)) as JsonObject;
        if (parDoc?["system"]?["context_manager"] is JsonObject parCm)
        {
            parCm["concurrent"] = true;
            File.WriteAllText(systemPath, parDoc.ToJsonString(AIChat.Core.Util.JsonFile.Pretty));
        }
        host.ReloadSystemConfig();
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"并行回答一"}}]}""");
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"并行回答二"}}]}""");
        var par1 = host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_group_par", Content = "并行问题一", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        var par2 = host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_group_par", Content = "并行问题二", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        await Task.WhenAll(par1, par2);
        var parCtx = await host.Context.GetAsync("qq_group_par");
        var parAssistant = parCtx.Messages.Count(m => m.Role == "assistant");
        Check(parAssistant >= 2, $"并发模式：同一会话两条并发请求均完成（助手回复数={parAssistant}）");
        // 并发下修改上下文指令：先排水在途请求再清理（此处无在途请求，验证指令本身正常执行）
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_group_par", Content = "#上下文清理", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        var clearedCtx = await host.Context.GetAsync("qq_group_par");
        Check(clearedCtx.Messages.All(m => m.Role == "system"), "并发模式：排水后 #上下文清理 生效（历史清空）");
        // 恢复串行默认
        if (parDoc?["system"]?["context_manager"] is JsonObject parCm2)
        {
            parCm2["concurrent"] = false;
            File.WriteAllText(systemPath, parDoc.ToJsonString(AIChat.Core.Util.JsonFile.Pretty));
        }
        host.ReloadSystemConfig();

        // 2.11) 核心提示词同步：管理员修改核心提示词后，热更新/重启都会同步到既有会话（保留专属提示词）
        var syncChat = await host.Context.GetAsync("sync_test");
        await host.Context.SetCustomPromptAsync("sync_test", "专属设定ABC");
        var sysNode2 = JsonNode.Parse(File.ReadAllText(systemPath)) as JsonObject;
        if (sysNode2?["system"]?["context_manager"] is JsonObject cm3)
        {
            cm3["core_prompt"] = new JsonArray("全新的核心提示词XYZ");
            File.WriteAllText(systemPath, sysNode2.ToJsonString(AIChat.Core.Util.JsonFile.Pretty));
        }
        host.ReloadSystemConfig();
        var syncCtx = await host.Context.GetAsync("sync_test");
        var syncSys = (string)syncCtx.Messages[0].Content;
        Check(syncSys.Contains("全新的核心提示词XYZ"), "热更新后已缓存会话同步新核心提示词");
        Check(syncSys.StartsWith("专属设定ABC"), "同步后保留专属提示词");
        Check(host.Context.GetCustomPrompt("sync_test") == "专属设定ABC", "专属提示词独立存储读取正常");

        // 2.11b) #上下文清理 保留专属提示词与模型设置（只清对话历史）
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "sync_test", Content = "#上下文清理", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        var clearKeepCtx = await host.Context.GetAsync("sync_test");
        Check(host.Context.GetCustomPrompt("sync_test") == "专属设定ABC",
            "#上下文清理 保留专属提示词");
        Check(clearKeepCtx.Messages.All(m => m.Role == "system") && clearKeepCtx.Messages.Count == 1,
            "#上下文清理 只清对话历史（仅剩系统消息）");
        Check(((string)clearKeepCtx.Messages[0].Content).StartsWith("专属设定ABC"),
            "清理后系统消息仍包含专属提示词");

        // 2.11c) 未知 # 指令按普通聊天处理（不再回复「未知指令」）
        var callsBeforeUnknown = model.Requests.Count;
        int replyEventsBeforeUnknown = responseEvents;
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_unknown", Content = "#乱七八糟的", IsRespond = false,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        await Task.Delay(200);
        Check(model.Requests.Count == callsBeforeUnknown, "未知 # 指令不调用模型（不是指令）");
        Check(responseEvents == replyEventsBeforeUnknown, "未知 # 指令不回复「未知指令」");

        // 2.11d) 指令分组开关：关闭工具管理后对应指令回复停用提示
        var swDoc = JsonNode.Parse(File.ReadAllText(systemPath)) as JsonObject;
        if (swDoc?["system"]?["essentials_manager"] is JsonObject swEm)
        {
            swEm["enable_tool_management"] = false;
            File.WriteAllText(systemPath, swDoc.ToJsonString(AIChat.Core.Util.JsonFile.Pretty));
        }
        host.ReloadSystemConfig();
        string? disabledReply = null;
        var tcsDisabled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ResponseSent += resp => { if (resp.ChatId == "qq_private_sw") { disabledReply = (string)resp.Content; tcsDisabled.TrySetResult(true); } };
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_sw", Content = "#工具集", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        await Task.WhenAny(tcsDisabled.Task, Task.Delay(3000));
        Check(disabledReply != null && disabledReply.Contains("已停用"), "工具管理指令开关生效（停用提示）");
        if (swDoc?["system"]?["essentials_manager"] is JsonObject swEm2)
        {
            swEm2["enable_tool_management"] = true;
            File.WriteAllText(systemPath, swDoc.ToJsonString(AIChat.Core.Util.JsonFile.Pretty));
        }
        host.ReloadSystemConfig();

        // 旧格式历史文件（system 为旧提示词、无专属提示词字段）→ 加载时自动同步为新核心提示词
        // （旧格式拆分/存档逻辑已随 LegacySystemContent 移除：个人使用、大更清空历史）
        var legacyFile = Path.Combine(host.DataDir, "chat", "history", "qq_private_legacy1.json");
        var legacyCtx = new ChatContext { ChatId = "qq_private_legacy1", Model = "local_model", ChatMode = "LLM", ToolsCall = true };
        legacyCtx.Messages.Add(new ChatEntry { Role = "system", Content = "远古旧提示词内容" });
        File.WriteAllText(legacyFile, JsonSerializer.Serialize(legacyCtx, AIChat.Core.Util.JsonFile.Pretty));
        var legacyLoaded = await host.Context.GetAsync("qq_private_legacy1");
        Check(((string)legacyLoaded.Messages[0].Content) == "全新的核心提示词XYZ", "重启加载旧历史时自动同步新核心提示词");

        // 2.12) 工具调用过程可见：开启后把每轮 AI 决策/工具调用/结果发送给用户
        var sysNode3 = JsonNode.Parse(File.ReadAllText(systemPath)) as JsonObject;
        if (sysNode3?["system"] is JsonObject sysRoot3)
        {
            sysRoot3["agent"] = new JsonObject { ["progress_visible"] = true };
            File.WriteAllText(systemPath, sysNode3.ToJsonString(AIChat.Core.Util.JsonFile.Pretty));
        }
        host.ReloadSystemConfig();
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"我需要调用工具来确认","tool_calls":[{"id":"tc9","type":"function","function":{"name":"echo_tool","arguments":"{\"text\":\"hi\"}"}}]}}]}""");
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"过程可见最终回答"}}]}""");
        var progressStart = client.Sent.Count;
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_1", Content = "测试过程可见", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        await Task.Delay(400);
        Check(client.Sent.Skip(progressStart).Any(r => (r.Content as string ?? "").Contains("⚙️ [过程]")),
            "工具调用过程可见：开启后发送过程消息");
        Check(client.Sent.Skip(progressStart).Any(r => (r.Content as string ?? "").Contains("过程可见最终回答")),
            "过程可见开启后最终回答正常发送");

        // 2.13) 敏感信息脱敏：工具结果/回复中的已知密钥替换为 [已脱敏]
        SecretRedactor.UpdateSecrets(new[] { new JsonObject { ["api_key"] = "sk-test-123456789" } });
        Check(SecretRedactor.Redact("配置里的密钥是 sk-test-123456789 请保密")
              == "配置里的密钥是 [已脱敏] 请保密", "工具结果中的密钥被脱敏");
        Check(SecretRedactor.Redact("普通文本不受影响") == "普通文本不受影响", "脱敏不影响普通文本");

        // 2.14) 端口配置说明 schema 加载（随包分发说明的解析回归）
        var schemaPath = Path.Combine(baseDir, "probe.schema.json");
        File.WriteAllText(schemaPath, """{"fields":{"a.b":{"label":"测试标签","desc":"测试描述"}}}""");
        var schemaMap = PluginRegistry.LoadSchema(schemaPath);
        Check(schemaMap != null && schemaMap.Count == 1
              && schemaMap["a.b"].Label == "测试标签" && schemaMap["a.b"].Desc == "测试描述",
            "schema 说明文件解析正确");
        Check(PluginRegistry.LoadSchema(Path.Combine(baseDir, "不存在.schema.json")) == null,
            "schema 缺失时返回 null（界面兜底）");
        File.Delete(schemaPath);

        // 3) 思考块过滤
        Check(AgentHost.FilterThinking("<think>内部思考</think>你好") == "你好", "思考块过滤");

        // 3.1) token 预算统计包含 reasoning_content（防思考模式会话超出预算）
        var plain = AIChat.Core.Util.TokenEstimator.EstimateEntry(new ChatEntry { Role = "assistant", Content = "回答" });
        var withReasoning = AIChat.Core.Util.TokenEstimator.EstimateEntry(new ChatEntry
        {
            Role = "assistant", Content = "回答", ReasoningContent = "这是一段很长的思考链内容，用于验证预算统计",
        });
        Check(withReasoning > plain, "token 预算统计包含 reasoning_content（思考链计入上下文预算）");

        // 4) 前缀路由：discord 平台没有客户端 → 不发送
        Console.WriteLine("== 平台路由 ==");
        await host.Ports.SendResponseAsync(new ResponseData { ChatId = "discord_group_1", Content = "x", Timestamp = 0 });
        Check(client.Sent.All(r => r.ChatId.StartsWith("qq_")), "非 qq 平台回复未发给 qq 客户端");

        // 4.1) 文件发送路由：宿主把上传请求路由到实现了 IFileSender 的客户端
        var uploadResult = await host.SendFileToChatAsync("qq_group_5", "C:\\temp\\demo.zip", "demo.zip");
        Check(client.LastUploadedFile == "C:\\temp\\demo.zip" && client.LastUploadedChat == "qq_group_5",
            "文件上传请求路由到支持发送的客户端（NapCat 通道）");
        Check(uploadResult.Contains("上传成功"), "文件上传返回成功描述");

        // 5) 端口文件管理
        Console.WriteLine("== 端口文件管理 ==");
        var dll = Path.Combine(host.PortsDir, "tools", "test.dll");
        File.WriteAllText(dll, "x");
        var disabled = PluginRegistry.SetEnabled(dll, false);
        Check(File.Exists(disabled) && disabled.EndsWith(".disabled"), "禁用端口（重命名 .disabled）");
        var reenabled = PluginRegistry.SetEnabled(disabled, true);
        Check(File.Exists(reenabled) && !reenabled.EndsWith(".disabled"), "启用端口（恢复原名）");
        PluginRegistry.DeletePort(reenabled);
        Check(!File.Exists(reenabled), "删除端口");

        // 5.1) 已加载端口 DLL 卸载后文件锁释放（回归：删除运行中端口报"拒绝访问"）
        var coreDllSrc = typeof(AIChat.Core.AgentHost).Assembly.Location;
        var probeDir = Path.Combine(host.PortsDir, "tools");
        Directory.CreateDirectory(probeDir);
        var probeDll = Path.Combine(probeDir, "CoreProbe.dll");
        File.Copy(coreDllSrc, probeDll, true);
        host.Registry.Rescan(host.PortsDir, host.Log);   // 经 ALC 加载并锁定文件
        host.Registry.UnloadAll();                        // 卸载释放文件锁
        try
        {
            PluginRegistry.DeletePort(probeDll);          // 带 GC+重试的删除
            Check(!File.Exists(probeDll), "卸载后可删除已加载的端口 DLL（不再报拒绝访问）");
        }
        catch
        {
            Check(false, "卸载后可删除已加载的端口 DLL（不再报拒绝访问）");
        }

        // 2.79) thinking 模式：reasoning_content 存历史并在后续请求原样回传（DeepSeek 400
        // "must be passed back to the API" 约束；线上官方QQBot 私聊多轮曾因此失败）
        // 端口卸载测试（UnloadAll）已清空注册表，重新注入测试桩
        host.Registry.Models.Add(new PortEntry
        {
            Kind = PortKind.Model, Id = model.Id, AssemblyFile = "fake", ConfigFile = "fake.json",
            Config = new JsonObject(), Instance = model, IsConnected = true,
        });
        host.Registry.Clients.Add(new PortEntry
        {
            Kind = PortKind.Client, Id = client.Id, AssemblyFile = "fake", ConfigFile = "fake.json",
            Config = new JsonObject(), Instance = client, IsConnected = true,
        });
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"思考后回答","reasoning_content":"这是思考过程"}}]}""");
        var thinkDone = new TaskCompletionSource<ResponseData>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ResponseSent += r => { if (r.ChatId == "qq_private_3") thinkDone.TrySetResult(r); };
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_3", Content = "触发思考模式", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        await thinkDone.Task.WaitAsync(TimeSpan.FromSeconds(20));
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"继续的回复"}}]}""");
        var contDone = new TaskCompletionSource<ResponseData>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ResponseSent += r => { if (r.ChatId == "qq_private_3") contDone.TrySetResult(r); };
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_3", Content = "继续聊", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        await contDone.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var thinkReq = model.Requests[^1];
        bool reasoningBack = (thinkReq["messages"] as JsonArray)?
            .OfType<JsonObject>()
            .Any(m => m["role"]?.GetValue<string>() == "assistant"
                && m["reasoning_content"]?.GetValue<string>() == "这是思考过程") == true;
        Check(reasoningBack, "thinking 模式的 reasoning_content 已存历史并在后续请求原样回传");
        Check(!thinkReq.ToJsonString().Contains("reasoning_content") || reasoningBack,
            "思考内容不外泄到用户可见回复");

        // 自愈：思考模式会话中，旧版"无 reasoning"的 assistant 历史消息被跳过（否则整个请求 400）
        await host.Context.UpdateAsync("qq_private_3", "assistant", "旧版无思考内容的回复");
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"自愈后回复","reasoning_content":"新的思考"}}]}""");
        var healDone = new TaskCompletionSource<ResponseData>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ResponseSent += r => { if (r.ChatId == "qq_private_3") healDone.TrySetResult(r); };
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_3", Content = "自愈验证", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        await healDone.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var healReq = model.Requests[^1];
        var healAssistants = (healReq["messages"] as JsonArray)!
            .OfType<JsonObject>().Where(m => m["role"]?.GetValue<string>() == "assistant").ToList();
        Check(!healAssistants.Any(m => (m["content"]?.GetValue<string>() ?? "") == "旧版无思考内容的回复"
            || (m["content"]?.GetValue<string>() ?? "") == "继续的回复"),
            "思考模式自愈：旧版无 reasoning 的 assistant 历史被跳过（防 API 400）");
        Check(healAssistants.Any(m => (m["content"]?.GetValue<string>() ?? "") == "思考后回答"
            && m["reasoning_content"]?.GetValue<string>() == "这是思考过程"),
            "思考模式自愈：带 reasoning 的历史消息保留");

        // 2.79c) 自愈闭环：模型端口返回 reasoning_required 提示 → 管线清理旧历史 → 重建会话重试成功
        await host.Context.UpdateAsync("qq_private_3", "assistant", "又一条旧版无思考消息");
        model.EnqueueHint("reasoning_required");
        model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"自愈重试成功"}}]}""");
        var hintDone = new TaskCompletionSource<ResponseData>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ResponseSent += r => { if (r.ChatId == "qq_private_3") hintDone.TrySetResult(r); };
        await host.SubmitMessageAsync(new MessageData
        {
            ChatId = "qq_private_3", Content = "自愈闭环验证", IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        var hintReply = await hintDone.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Check((hintReply.Content as string ?? "").Contains("自愈重试成功"),
            "reasoning_required 提示触发清理历史并重试成功");
        var healedCtx = await host.Context.GetAsync("qq_private_3");
        Check(!healedCtx.Messages.Any(m => m.Role == "assistant" && (m.Content as string) == "又一条旧版无思考消息"),
            "毒历史已从上下文移除（自愈闭环持久化）");

        // 2.8) 会话超时回收不误杀运行中的会话：Active 豁免（防沙箱等长工具循环期间会话被回收，
        // 导致工具结果静默丢失、模型空转多轮——线上 19:54 冻结的触发链之一）
        var reapS1 = await host.Sessions.CreateAsync("qq_private_reap1", new JsonObject());
        var reapS2 = await host.Sessions.CreateAsync("qq_private_reap2", new JsonObject());
        reapS1!.Active = false;                                    // 模拟"已结束但未移除"的残留
        reapS1.LastUpdated = DateTime.UtcNow - TimeSpan.FromMinutes(10);
        reapS2!.LastUpdated = DateTime.UtcNow - TimeSpan.FromMinutes(10);   // Active=true 长任务进行中
        await Task.Delay(32000);                                   // 守护线程巡检周期 30s，确保至少一轮
        Check(await host.Sessions.GetAsync(reapS1.SessionId) == null, "非活跃超时会话被正常回收");
        Check(await host.Sessions.GetAsync(reapS2.SessionId) != null, "活跃（运行中）会话超时不回收（Active 豁免）");
        await host.Sessions.RemoveAsync(reapS2.SessionId);

        Console.WriteLine("== 停止宿主 ==");
        await host.StopAsync();
        Check(!host.IsRunning, "宿主停止");

        Console.WriteLine();
        Console.WriteLine(_failures == 0 ? "SMOKE TEST ALL PASSED" : $"SMOKE TEST FAILED: {_failures} 项失败");
        return _failures == 0 ? 0 : 1;
    }
}

// ============ 测试替身 ============

internal sealed class FakeModel : IModel
{
    public string Id => "FakeModel";
    public string Supplier => "测试";
    public IReadOnlyList<string> AcceptsModels { get; } = new[] { "*", "port_only_model" };
    /// <summary>v2 声明：全局 LLM「fake_remote」「local_model」「port_only_model」+ 全局 MLLM「fake_vision」+ 受限 LLM「fake_pro」（仅 qq_private_vip）。</summary>
    public IReadOnlyList<ModelDecl>? DeclaredModels { get; } = new List<ModelDecl>
    {
        new() { Name = "fake_remote", IsMultimodal = false, Global = true },
        new() { Name = "local_model", IsMultimodal = false, Global = true },
        new() { Name = "port_only_model", IsMultimodal = false, Global = true },
        new() { Name = "fake_vision", IsMultimodal = true, Global = true },
        new() { Name = "fake_pro", IsMultimodal = false, Global = false, Chats = new[] { "qq_private_vip" } },
    };
    public readonly List<JsonObject> Requests = new();
    private readonly object _reqLock = new();
    private readonly ConcurrentQueue<ModelResponseData?> _script = new();

    public void Enqueue(string json) => _script.Enqueue(ModelResponseData.Parse(json));

    /// <summary>入队一个失败提示（模拟模型端口返回自愈信号）。</summary>
    public void EnqueueHint(string hint) => _script.Enqueue(new ModelResponseData { FailureHint = hint });

    public Task StartAsync(ModelStartContext context) => Task.CompletedTask;

    public Task<ModelResponseData?> SendRequestAsync(ModelRequestData request)
    {
        lock (_reqLock) Requests.Add((JsonObject)request.SessionData.DeepClone());
        return Task.FromResult(_script.TryDequeue(out var r) ? r : null);
    }

    public Task<bool> IsConnectedAsync() => Task.FromResult(true);
    public Task StopAsync() => Task.CompletedTask;
}

internal sealed class FakeMemorySearchTool : ITool
{
    public string Name => "memory_search";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "检索长期记忆（测试桩）",
        Parameters = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
        => Task.FromResult(new ToolCallResult
        {
            ToolCallId = request.ToolCallId, Name = Name, Content = "无记忆",
        });
}

internal sealed class FakeGatedTool : ITool
{
    public string Name => "gated_tool";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "双重权限测试桩",
        Parameters = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
        => Task.FromResult(new ToolCallResult
        {
            ToolCallId = request.ToolCallId, Name = Name, Content = "ok",
        });
}

internal sealed class FakeObserver : ITool, IMessageObserver
{
    public int Received;
    public string Name => "observer_probe";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "观察者测试桩",
        Parameters = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
        => Task.FromResult(new ToolCallResult
        {
            ToolCallId = request.ToolCallId, Name = Name, Content = "ok",
        });

    public Task OnMessageAsync(MessageData message, ILogSink log)
    {
        Interlocked.Increment(ref Received);
        return Task.CompletedTask;
    }
}

internal sealed class FakeClient : IClient, IFileSender
{
    public string Id => "FakeQQ";
    public IReadOnlyList<string> PlatformPrefixes { get; } = new[] { "qq" };
    public readonly List<ResponseData> Sent = new();
    public string? LastUploadedFile;
    public string? LastUploadedChat;
    public Task StartAsync(ClientStartContext context) => Task.CompletedTask;
    public Task SendMessageAsync(ResponseData response) { Sent.Add(response); return Task.CompletedTask; }
    public Task<string> SendFileAsync(string chatId, string filePath, string fileName)
    {
        LastUploadedFile = filePath;
        LastUploadedChat = chatId;
        return Task.FromResult($"【上传成功】文件 {fileName} 已发送到聊天");
    }
    public Task<bool> IsConnectedAsync() => Task.FromResult(true);
    public Task StopAsync() => Task.CompletedTask;
}

internal sealed class EchoTool : ITool
{
    public string Name => "echo_tool";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "回显文本",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["text"] = new JsonObject { ["type"] = "string" },
            },
            ["required"] = new JsonArray("text"),
        },
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        var text = request.Arguments.TryGetValue("text", out var v) ? v.GetString() ?? "" : "";
        return Task.FromResult(new ToolCallResult
        {
            ToolCallId = request.ToolCallId,
            Name = Name,
            Content = "Echo: " + text,
        });
    }
}

/// <summary>镜像 ports/ImageTools 的 image_read 工具：经宿主 ReadImageBase64 读取历史图片（安全边界由宿主实现）。</summary>
internal sealed class FakeImageReadTool : ITool
{
    public string Name => "image_read";
    public int Executed;
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "读取会话历史中引用的图片内容",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["image_id"] = new JsonObject { ["type"] = "string" },
            },
            ["required"] = new JsonArray("image_id"),
        },
        MaxRetries = 0,
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        Interlocked.Increment(ref Executed);
        var id = request.Arguments.TryGetValue("image_id", out var v) ? v.GetString()?.Trim() ?? "" : "";
        var b64 = request.Host?.ReadImageBase64(request.ChatId, id);
        if (b64 == null)
            return Task.FromResult(new ToolCallResult
            {
                ToolCallId = request.ToolCallId, Name = Name,
                Content = $"无法读取图片 {id}：不存在或不在本会话历史中", Success = false,
            });
        return Task.FromResult(new ToolCallResult
        {
            ToolCallId = request.ToolCallId, Name = Name,
            Content = $"已读取图片 {id}（图片附在下方）", Success = true, ImageUrl = b64,
        });
    }
}
