using System.IO;
using System.Text.Json.Nodes;
using AIChat.Core;
using AIChat.Core.Contracts;
using AIChat.Core.Plugins;

namespace AIChat.App.Runtime;

/// <summary>
/// 无界面自检（--selftest）：用假端口跑一遍完整管线并输出结果，
/// 用于验证 exe 在目标机器上能正常启动（不含界面渲染）。
/// </summary>
public static class SelfTest
{
    public static int Run(string baseDir)
    {
        var logPath = Path.Combine(baseDir, "selftest.log");
        var lines = new List<string>();
        int failures = 0;

        void Log(string text)
        {
            lines.Add(text);
            Console.WriteLine(text);
        }

        void Check(bool condition, string name)
        {
            Log($"  [{(condition ? "PASS" : "FAIL")}] {name}");
            if (!condition) failures++;
        }

        try
        {
            var workDir = Path.Combine(baseDir, ".selftest_tmp");
            if (Directory.Exists(workDir)) Directory.Delete(workDir, true);
            Directory.CreateDirectory(workDir);

            var host = new AgentHost(workDir);
            host.EnsureDirectories();
            Check(Directory.Exists(Path.Combine(host.PortsDir, "clients")), "端口目录 clients 已生成");
            Check(Directory.Exists(Path.Combine(host.PortsDir, "models")), "端口目录 models 已生成");
            Check(Directory.Exists(Path.Combine(host.PortsDir, "tools")), "端口目录 tools 已生成");

            Log("== 启动宿主（空端口） ==");
            host.StartAsync().GetAwaiter().GetResult();
            Check(host.IsRunning, "宿主启动");

            var model = new FakeModel();
            var client = new FakeClient();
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

            model.Enqueue("""{"choices":[{"message":{"role":"assistant","content":"自检回复"}}]}""");
            var replyDone = new TaskCompletionSource<ResponseData>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.ResponseSent += r => replyDone.TrySetResult(r);

            host.SubmitMessageAsync(new MessageData
            {
                ChatId = "qq_private_1", Content = "自检消息", IsRespond = true,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            }).GetAwaiter().GetResult();

            var reply = replyDone.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            Check((reply.Content as string) == "自检回复", $"管线回复正确（{reply.Content}）");
            Check(model.Requests.Count >= 1, "模型端口被调用");

            host.StopAsync().GetAwaiter().GetResult();
            Check(!host.IsRunning, "宿主停止");
        }
        catch (Exception ex)
        {
            Log($"自检异常: {ex}");
            failures++;
        }

        Log(failures == 0 ? "SELFTEST ALL PASSED" : $"SELFTEST FAILED: {failures}");
        try { File.WriteAllLines(logPath, lines); } catch { }
        return failures == 0 ? 0 : 1;
    }

    private sealed class FakeModel : IModel
    {
        public string Id => "FakeModel";
        public string Supplier => "自检";
        public IReadOnlyList<string> AcceptsModels { get; } = new[] { "*" };
        public IReadOnlyList<ModelDecl>? DeclaredModels { get; } = new List<ModelDecl>
        {
            new() { Name = "self_test_model", IsMultimodal = false, Global = true },
        };
        public readonly List<JsonObject> Requests = new();
        private readonly Queue<ModelResponseData?> _script = new();

        public void Enqueue(string json) => _script.Enqueue(ModelResponseData.Parse(json));
        public Task StartAsync(ModelStartContext context) => Task.CompletedTask;
        public Task<ModelResponseData?> SendRequestAsync(ModelRequestData request)
        {
            Requests.Add((JsonObject)request.SessionData.DeepClone());
            return Task.FromResult(_script.Count > 0 ? _script.Dequeue() : null);
        }
        public Task<bool> IsConnectedAsync() => Task.FromResult(true);
        public Task StopAsync() => Task.CompletedTask;
    }

    private sealed class FakeClient : IClient
    {
        public string Id => "FakeQQ";
        public IReadOnlyList<string> PlatformPrefixes { get; } = new[] { "qq" };
        public Task StartAsync(ClientStartContext context) => Task.CompletedTask;
        public Task SendMessageAsync(ResponseData response) => Task.CompletedTask;
        public Task<bool> IsConnectedAsync() => Task.FromResult(true);
        public Task StopAsync() => Task.CompletedTask;
    }
}
