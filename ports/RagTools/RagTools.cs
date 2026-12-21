using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AIChat.Core.Contracts;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace AIChat.Ports.RagTools;

/// <summary>
/// RAG 记忆工具集（语义向量版）：
///  - 默认全局禁用（按会话 #工具启用 memory_search 开启），开启后该会话的消息由宿主全量存档
///    （存档位于本工具目录 Rag_tools_data/，含图片落盘，移除工具即删除存档）；
///  - 语义索引：本地 ONNX 嵌入模型（bge-small-zh，中文语义），首次使用自动下载
///    （hf-mirror 优先，可配置），下载失败自动回退关键词检索（BM25），功能不中断；
///  - 混合检索：语义向量(默认权重 0.65) + 关键词 BM25(0.35)，再叠加
///    "与机器人相关"加权与 30 天半衰期时间衰减；
///  - 索引随消息增量更新（IMessageObserver 钩子），检索时自动补齐缺失向量。
/// </summary>

// ==================== 向量索引与嵌入模型 ====================

internal static class RagVectorIndex
{
    private const int Dim = 512;
    private static readonly object Gate = new();
    private static InferenceSession? _session;
    private static Dictionary<string, int>? _vocab;
    private static bool _downloadAttempted;
    private static string _modelPath = "";
    private static string _vocabPath = "";

    public static string DataDir { get; } =
        Path.Combine(Path.GetDirectoryName(typeof(RagVectorIndex).Assembly.Location)!, "Rag_tools_data");

    private static string ModelDir => Path.Combine(DataDir, "model");

    public static bool VectorSearchEnabled { get; set; } = true;
    public static double VectorWeight { get; set; } = 0.65;
    public static int VectorMaxRecords { get; set; } = 20000;

    public static void ApplyConfig(JsonObject? config)
    {
        var archive = (config?["archive"] as JsonObject) ?? new JsonObject();
        VectorSearchEnabled = archive["vector_search"]?.GetValue<bool>() ?? true;
        VectorWeight = Math.Clamp(archive["vector_weight"]?.GetValue<double>() ?? 0.65, 0.0, 1.0);
        VectorMaxRecords = archive["vector_max_records"]?.GetValue<int>() ?? 20000;
    }

    /// <summary>模型文件是否已就绪（不触发下载，用于消息路径快速判断）。</summary>
    public static bool IsModelReady()
        => File.Exists(Path.Combine(ModelDir, "model_quantized.onnx"))
           && File.Exists(Path.Combine(ModelDir, "vocab.txt"));

    /// <summary>确保模型与词表就绪（首次调用尝试下载）。返回是否可用。</summary>
    public static bool EnsureModel(ILogSink log)
    {
        lock (Gate)
        {
            if (_session != null) return true;
            try
            {
                // 预加载 ONNX 原生库（端口目录下，随端口包分发；按平台选名）
                var nativeName = OperatingSystem.IsWindows() ? "onnxruntime.dll"
                    : OperatingSystem.IsMacOS() ? "libonnxruntime.dylib"
                    : "libonnxruntime.so";
                var native = Path.Combine(Path.GetDirectoryName(typeof(RagVectorIndex).Assembly.Location)!, nativeName);
                if (File.Exists(native))
                {
                    try { NativeLibrary.Load(native); } catch { }
                }

                _modelPath = Path.Combine(ModelDir, "model_quantized.onnx");
                _vocabPath = Path.Combine(ModelDir, "vocab.txt");
                if (!File.Exists(_modelPath) || !File.Exists(_vocabPath))
                {
                    if (!_downloadAttempted)
                    {
                        _downloadAttempted = true;
                        DownloadModel(log);
                    }
                    if (!File.Exists(_modelPath) || !File.Exists(_vocabPath)) return false;
                }

                _vocab = LoadVocab(_vocabPath);
                _session = new InferenceSession(_modelPath);
                log.Info($"RAG 语义模型已就绪: {Path.GetFileName(_modelPath)} ({Dim} 维)");
                return true;
            }
            catch (Exception ex)
            {
                log.Warn($"RAG 语义模型加载失败，将回退关键词检索: {ex.Message}");
                _session?.Dispose();
                _session = null;
                return false;
            }
        }
    }

    private static void DownloadModel(ILogSink log)
    {
        var config = LoadToolConfig();
        var modelUrls = new[]
        {
            config["model_url"]?.GetValue<string>() ?? "https://hf-mirror.com/Xenova/bge-small-zh-v1.5/resolve/main/onnx/model_quantized.onnx",
            config["model_url_backup"]?.GetValue<string>() ?? "https://huggingface.co/Xenova/bge-small-zh-v1.5/resolve/main/onnx/model_quantized.onnx",
        };
        var vocabUrls = new[]
        {
            config["vocab_url"]?.GetValue<string>() ?? "https://hf-mirror.com/Xenova/bge-small-zh-v1.5/resolve/main/vocab.txt",
            config["vocab_url_backup"]?.GetValue<string>() ?? "https://huggingface.co/Xenova/bge-small-zh-v1.5/resolve/main/vocab.txt",
        };
        try
        {
            Directory.CreateDirectory(ModelDir);
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(8) };
            foreach (var (url, target) in new[] { (modelUrls[0], _modelPath), (modelUrls[1], _modelPath),
                                                  (vocabUrls[0], _vocabPath), (vocabUrls[1], _vocabPath) })
            {
                if (File.Exists(target)) continue;
                try
                {
                    log.Info($"RAG 首次使用：下载语义模型 {Path.GetFileName(target)}（约 25MB）: {url}");
                    var data = http.GetByteArrayAsync(url).GetAwaiter().GetResult();
                    var tmp = target + ".tmp";
                    File.WriteAllBytes(tmp, data);
                    File.Move(tmp, target, true);
                    log.Info($"RAG 模型下载完成: {Path.GetFileName(target)}");
                }
                catch (Exception ex)
                {
                    log.Warn($"RAG 模型下载失败 {url}: {ex.Message}");
                }
            }
        }
        catch { /* 下载失败统一回退关键词检索 */ }
    }

    private static JsonObject LoadToolConfig()
    {
        try
        {
            var path = Path.ChangeExtension(typeof(RagVectorIndex).Assembly.Location, ".json");
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject obj) return obj;
        }
        catch { }
        return new JsonObject();
    }

    private static Dictionary<string, int> LoadVocab(string path)
    {
        var vocab = new Dictionary<string, int>();
        var lines = File.ReadAllLines(path);
        for (int i = 0; i < lines.Length; i++)
        {
            var token = lines[i].TrimEnd();
            if (token.Length > 0) vocab[token] = i;
        }
        return vocab;
    }

    // ---------------- 分词（BERT 基础分词：中文按字、英文按 WordPiece） ----------------

    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        text = text.ToLowerInvariant();
        int i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (IsCjk(c))
            {
                tokens.Add(c.ToString());
                i++;
                continue;
            }
            if (char.IsPunctuation(c) || char.IsSymbol(c))
            {
                tokens.Add(c.ToString());
                i++;
                continue;
            }
            // 拉丁字母/数字 → 贪婪最长 WordPiece
            int start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && !IsCjk(text[i])
                   && !char.IsPunctuation(text[i]) && !char.IsSymbol(text[i])) i++;
            var word = text[start..i];
            if (_vocab!.TryGetValue(word, out _)) { tokens.Add(word); continue; }
            int pos = 0;
            while (pos < word.Length)
            {
                var sub = (pos == 0 ? "" : "##") + word[pos..];
                int cut = sub.Length;
                while (cut > 0 && !_vocab.ContainsKey(sub[..cut])) cut--;
                if (cut == 0) { tokens.Add("[UNK]"); pos++; continue; }
                // 护栏：pos>0 时匹配到的子串必须含有效字符（长度 > "##"），否则前进 1 防止死循环
                if (pos > 0 && cut <= 2) { tokens.Add("[UNK]"); pos++; continue; }
                tokens.Add(sub[..cut]);
                pos += cut - (pos == 0 ? 0 : 2);
            }
        }
        return tokens;
    }

    private static bool IsCjk(char c) => c >= '\u4e00' && c <= '\u9fff';

    /// <summary>文本 → 512 维 L2 归一化向量（mean pooling）。</summary>
    public static float[]? Embed(string text)
    {
        lock (Gate)
        {
            if (_session == null || _vocab == null) return null;
            var tokens = new List<string> { "[CLS]" };
            foreach (var t in Tokenize(text))
            {
                tokens.Add(t);
                if (tokens.Count >= 510) break;
            }
            tokens.Add("[SEP]");
            int len = tokens.Count;

            var ids = new long[len];
            var mask = new long[len];
            var types = new long[len];
            for (int i = 0; i < len; i++)
            {
                ids[i] = _vocab.TryGetValue(tokens[i], out var id) ? id : 100;   // [UNK]
                mask[i] = 1;
                types[i] = 0;
            }

            var inputIds = new DenseTensor<long>(ids, new[] { 1, len });
            var attention = new DenseTensor<long>(mask, new[] { 1, len });
            var tokenTypes = new DenseTensor<long>(types, new[] { 1, len });

            var inputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
                NamedOnnxValue.CreateFromTensor("attention_mask", attention),
                NamedOnnxValue.CreateFromTensor("token_type_ids", tokenTypes),
            };
            using var results = _session.Run(inputs);
            var hidden = results.First(r => r.Name == "last_hidden_state").AsTensor<float>();

            var vec = new float[Dim];
            for (int i = 0; i < len; i++)
                for (int d = 0; d < Dim; d++)
                    vec[d] += hidden[0, i, d];
            var norm = (float)Math.Sqrt(vec.Sum(v => (double)v * v));
            if (norm > 0)
                for (int d = 0; d < Dim; d++) vec[d] /= norm;
            return vec;
        }
    }

    // ---------------- 每会话向量文件与增量索引 ----------------

    public static string SafeChat(string chatId)
    {
        var safe = new string(chatId.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
        return safe.Length == 0 ? "default" : safe;
    }

    private static string VectorFile(string chatId) => Path.Combine(DataDir, "vectors", SafeChat(chatId) + ".f32");
    private static string MetaFile(string chatId) => Path.Combine(DataDir, "vectors", SafeChat(chatId) + ".meta.json");

    /// <summary>增量索引：把 jsonl 中尚未嵌入的记录补上向量（按 jsonl 顺序严格对齐）。</summary>
    public static void EnsureIndexed(string chatId, string jsonlPath, ILogSink log)
    {
        if (!File.Exists(jsonlPath)) return;
        lock (Gate)
        {
            try
            {
                var lines = File.ReadAllLines(jsonlPath);
                var firstTs = lines.Length > 0 ? ParseTs(lines[0]) : 0;
                int embedded = 0;

                if (File.Exists(MetaFile(chatId)))
                {
                    var meta = JsonNode.Parse(File.ReadAllText(MetaFile(chatId))) as JsonObject;
                    var metaFirst = meta?["first_ts"]?.GetValue<double>() ?? -1;
                    if (Math.Abs(metaFirst - firstTs) < 0.001)
                        embedded = Math.Min(meta?["count"]?.GetValue<int>() ?? 0, lines.Length);
                }
                // 首条时间戳不一致 → 存档被裁剪过，重建向量
                if (embedded == 0 && File.Exists(VectorFile(chatId)))
                {
                    try { File.Delete(VectorFile(chatId)); } catch { }
                }

                int target = Math.Min(lines.Length, VectorMaxRecords);
                if (embedded >= target) return;

                using var fs = new FileStream(VectorFile(chatId), embedded == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write);
                using var writer = new BinaryWriter(fs);
                for (int i = embedded; i < target; i++)
                {
                    var text = ParseText(lines[i]);
                    var vec = Embed(text);
                    if (vec == null) return;   // 模型不可用：保持现状，检索时回退
                    foreach (var v in vec) writer.Write(v);
                }
                var newMeta = new JsonObject { ["count"] = target, ["first_ts"] = firstTs };
                Directory.CreateDirectory(Path.GetDirectoryName(MetaFile(chatId))!);
                File.WriteAllText(MetaFile(chatId), newMeta.ToJsonString());
            }
            catch (Exception ex)
            {
                log.Warn($"RAG 向量索引更新失败 {chatId}: {ex.Message}");
            }
        }
    }

    private static double ParseTs(string line)
    {
        try
        {
            if (JsonNode.Parse(line) is JsonObject obj) return obj["ts"]?.GetValue<double>() ?? 0;
        }
        catch { }
        return 0;
    }

    private static string ParseText(string line)
    {
        try
        {
            if (JsonNode.Parse(line) is JsonObject obj) return obj["text"]?.GetValue<string>() ?? "";
        }
        catch { }
        return "";
    }

    public static List<float[]> LoadVectors(string chatId, int max)
    {
        var result = new List<float[]>();
        if (!File.Exists(VectorFile(chatId))) return result;
        using var reader = new BinaryReader(File.OpenRead(VectorFile(chatId)));
        long count = reader.BaseStream.Length / (Dim * 4);
        for (long i = 0; i < Math.Min(count, max); i++)
        {
            var vec = new float[Dim];
            for (int d = 0; d < Dim; d++) vec[d] = reader.ReadSingle();
            result.Add(vec);
        }
        return result;
    }

    public static double Cosine(float[] a, float[] b)
    {
        double dot = 0;
        for (int i = 0; i < a.Length; i++) dot += (double)a[i] * b[i];
        return dot;   // 向量已 L2 归一化，点积即余弦
    }
}

// ==================== 混合检索（语义 + 关键词） ====================

internal static class RagHybridSearch
{
    private sealed record Rec(string Role, string Text, double Ts, bool BotRelated);

    public static string Search(string chatId, string query, int maxResults, string jsonlPath, ILogSink log)
    {
        var records = LoadRecords(jsonlPath, 50000);
        if (records.Count == 0)
            return "当前对话还没有长期记忆（开启 RAG 工具后的消息才会被存档，包括被上下文窗口裁剪掉的旧消息）。";
        if (string.IsNullOrWhiteSpace(query)) return "检索内容不能为空";

        var qVec = RagVectorIndex.Embed("为这个句子生成表示以用于检索相关文章：" + query);

        var scored = new List<(Rec rec, double score)>();
        var bm25 = Bm25Score(query, records);
        double bm25Max = bm25.Count > 0 ? bm25.Max(x => x.score) : 0;
        var vecs = qVec != null ? RagVectorIndex.LoadVectors(chatId, records.Count) : new List<float[]>();

        double now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        for (int i = 0; i < records.Count; i++)
        {
            var rec = records[i];
            double score;
            if (qVec != null && i < vecs.Count)
            {
                double cosNorm = (RagVectorIndex.Cosine(qVec, vecs[i]) + 1.0) / 2.0;
                double bm25Norm = bm25Max > 0 && i < bm25.Count ? bm25[i].score / bm25Max : 0;
                score = RagVectorIndex.VectorWeight * cosNorm + (1 - RagVectorIndex.VectorWeight) * bm25Norm;
            }
            else
            {
                score = bm25Max > 0 && i < bm25.Count ? bm25[i].score / bm25Max : 0;
            }
            if (rec.BotRelated) score *= 2.5;
            double ageDays = Math.Max(0, (now - rec.Ts) / 86400.0);
            score *= Math.Pow(0.5, ageDays / 30.0);
            scored.Add((rec, score));
        }

        var top = scored.OrderByDescending(x => x.score)
            .Where(x => x.score > 0)
            .Take(Math.Clamp(maxResults, 1, 10))
            .ToList();
        if (top.Count == 0) return "没有检索到相关的历史记忆。";

        var lines = new List<string>();
        foreach (var (rec, _) in top)
        {
            var when = DateTimeOffset.FromUnixTimeSeconds((long)rec.Ts).LocalDateTime.ToString("yyyy-MM-dd HH:mm");
            var speaker = rec.Role == "user" ? "用户" : "AI";
            var mark = rec.BotRelated ? "⭐" : "";
            var text = rec.Text.Length > 300 ? rec.Text[..300] : rec.Text;
            lines.Add($"[{when}] {speaker}{mark}：{text}");
        }
        var mode = qVec != null ? "语义+关键词混合检索" : "关键词检索";
        return $"以下是检索到的长期历史记忆片段（{mode}，按相关度从高到低，⭐为与机器人直接相关的对话）：\n"
               + string.Join("\n", lines)
               + "\n\n请结合这些历史信息回应用户，注意区分记忆中的旧信息与当前对话。";
    }

    private static List<Rec> LoadRecords(string jsonlPath, int max)
    {
        var result = new List<Rec>();
        if (!File.Exists(jsonlPath)) return result;
        foreach (var line in File.ReadLines(jsonlPath).TakeLast(max))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                if (JsonNode.Parse(line) is not JsonObject obj) continue;
                var text = obj["text"]?.GetValue<string>() ?? "";
                if (string.IsNullOrWhiteSpace(text)) continue;
                result.Add(new Rec(
                    obj["role"]?.GetValue<string>() ?? "user",
                    text,
                    obj["ts"]?.GetValue<double>() ?? 0,
                    obj["bot_related"]?.GetValue<bool>() ?? false));
            }
            catch { }
        }
        return result;
    }

    private static List<(int index, double score)> Bm25Score(string query, List<Rec> records)
    {
        var result = new List<(int, double)>();
        var qTokens = Tokenize(query);
        if (qTokens.Count == 0) return result;
        var docTokens = records.Select(r => Tokenize(r.Text)).ToList();
        int nDocs = Math.Max(1, records.Count);
        var df = new Dictionary<string, int>();
        foreach (var toks in docTokens)
            foreach (var t in toks.Distinct())
                df[t] = df.TryGetValue(t, out var c) ? c + 1 : 1;
        const double k1 = 1.5, b = 0.75;
        double avgLen = Math.Max(1.0, docTokens.Average(t => (double)t.Count));
        for (int i = 0; i < records.Count; i++)
        {
            var tf = docTokens[i].GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
            double score = 0;
            foreach (var qt in qTokens)
            {
                if (!tf.TryGetValue(qt, out var f)) continue;
                int dfCount = df.TryGetValue(qt, out var d) ? d : 0;
                double idf = Math.Log(1 + (nDocs - dfCount + 0.5) / (dfCount + 0.5));
                score += idf * (f * (k1 + 1)) / (f + k1 * (1 - b + b * docTokens[i].Count / avgLen));
            }
            result.Add((i, score));
        }
        return result;
    }

    private static List<string> Tokenize(string text)
    {
        text = text.ToLowerInvariant();
        var tokens = new List<string>();
        foreach (Match m in Regex.Matches(text, "[a-z0-9]+"))
            tokens.Add(m.Value);
        var cjk = Regex.Replace(text, "[^\\u4e00-\\u9fff]", "");
        for (int i = 0; i < cjk.Length - 1; i++) tokens.Add(cjk.Substring(i, 2));
        if (cjk.Length == 1) tokens.Add(cjk);
        return tokens;
    }
}

// ==================== 工具定义 ====================

public sealed class MemorySearchTool : ITool, IMessageObserver, IConfigDefaults
{
    /// <summary>配置默认值：宿主加载时补齐缺失键（设置页展示全部配置项）。</summary>
    public JsonObject ConfigDefaults => new()
    {
        ["archive"] = new JsonObject
        {
            ["max_records_per_chat"] = 50000,
            ["retain_days"] = 365,
            ["max_image_bytes"] = 10 * 1024 * 1024,
            ["bot_related_boost"] = 2.5,
            ["max_search_records"] = 20000,
            ["vector_search"] = true,
            ["vector_weight"] = 0.65,
            ["vector_max_records"] = 20000,
        },
        ["model_url"] = "https://hf-mirror.com/Xenova/bge-small-zh-v1.5/resolve/main/onnx/model_quantized.onnx",
        ["model_url_backup"] = "https://huggingface.co/Xenova/bge-small-zh-v1.5/resolve/main/onnx/model_quantized.onnx",
        ["vocab_url"] = "https://hf-mirror.com/Xenova/bge-small-zh-v1.5/resolve/main/vocab.txt",
        ["vocab_url_backup"] = "https://huggingface.co/Xenova/bge-small-zh-v1.5/resolve/main/vocab.txt",
    };

    public string Name => "memory_search";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "检索当前对话的长期历史记忆（包括已被上下文窗口裁剪掉的旧消息，图片会显示存档路径）。使用语义理解匹配相关内容，当用户询问很久以前说过的事情时使用。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["chat_id"] = new JsonObject { ["type"] = "string", ["description"] = "对话ID（系统自动注入）" },
                ["query"] = new JsonObject { ["type"] = "string", ["description"] = "检索关键词或问题" },
                ["max_results"] = new JsonObject { ["type"] = "integer", ["description"] = "最多返回条数（默认5）" },
            },
            ["required"] = new JsonArray("chat_id", "query"),
        },
        Enabled = false, // 默认全局禁用，用户可用 #工具启用 memory_search 按会话开启
    };

    private static ToolCallResult Make(ToolCallRequest r, string name, string content, bool ok = true)
        => new() { ToolCallId = r.ToolCallId, Name = name, Content = content, Success = ok };

    private static readonly AIChat.Core.Logging.NullLogSink FallbackLog = new();

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        try
        {
            RagVectorIndex.ApplyConfig(LoadToolConfig());
            var jsonlPath = Path.Combine(RagVectorIndex.DataDir, RagVectorIndex.SafeChat(request.ChatId) + ".jsonl");

            var query = request.Arguments.TryGetValue("query", out var q) ? q.GetString() ?? "" : "";
            int max = request.Arguments.TryGetValue("max_results", out var m) && m.TryGetInt32(out var mv)
                ? Math.Clamp(mv, 1, 10) : 5;

            if (!RagVectorIndex.VectorSearchEnabled || !RagVectorIndex.EnsureModel(request.HostLog ?? FallbackLog))
            {
                // 语义模型不可用 → 回退宿主关键词检索（功能不中断）
                if (request.Host != null)
                    return Task.FromResult(Make(request, Name,
                        request.Host.SearchMemory(request.ChatId, query, max)));
                return Task.FromResult(Make(request, Name, "记忆检索服务不可用。", false));
            }

            // 补齐缺失向量（增量索引，首次检索较慢属正常）
            RagVectorIndex.EnsureIndexed(request.ChatId, jsonlPath, request.HostLog ?? FallbackLog);
            return Task.FromResult(Make(request, Name,
                RagHybridSearch.Search(request.ChatId, query, max, jsonlPath, request.HostLog ?? FallbackLog)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(Make(request, Name, $"记忆检索失败: {ex.Message}", false));
        }
    }

    /// <summary>消息观察者：开启 RAG 的会话每来一条消息就增量更新语义索引。</summary>
    public Task OnMessageAsync(MessageData message, ILogSink log)
    {
        try
        {
            if (!RagVectorIndex.VectorSearchEnabled) return Task.CompletedTask;
            var jsonlPath = Path.Combine(RagVectorIndex.DataDir, RagVectorIndex.SafeChat(message.ChatId) + ".jsonl");
            if (!File.Exists(jsonlPath)) return Task.CompletedTask;
            // 模型未就绪时绝不阻塞消息管线：后台下载一次，本消息跳过增量索引
            // （存档由宿主 MemoryStore 全量记录，索引可后续按 jsonl 补齐）
            if (!RagVectorIndex.IsModelReady())
            {
                _ = Task.Run(() => RagVectorIndex.EnsureModel(log));
                return Task.CompletedTask;
            }
            // 索引在后台线程补齐（读取 jsonl 对齐，保证行序一致）
            _ = Task.Run(() => RagVectorIndex.EnsureIndexed(message.ChatId, jsonlPath, log));
        }
        catch { }
        return Task.CompletedTask;
    }

    private static JsonObject LoadToolConfig()
    {
        try
        {
            var path = Path.ChangeExtension(typeof(MemorySearchTool).Assembly.Location, ".json");
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject obj) return obj;
        }
        catch { }
        return new JsonObject();
    }
}

public sealed class MemoryStatsTool : ITool
{
    public string Name => "memory_stats";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "查看当前对话长期记忆的统计信息（条数、时间范围、存档位置与占用空间）",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["chat_id"] = new JsonObject { ["type"] = "string", ["description"] = "对话ID（系统自动注入）" },
            },
        },
        Enabled = false,
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        if (request.Host == null)
            return Task.FromResult(new ToolCallResult
            {
                ToolCallId = request.ToolCallId, Name = Name, Content = "宿主服务不可用", Success = false,
            });
        return Task.FromResult(new ToolCallResult
        {
            ToolCallId = request.ToolCallId,
            Name = Name,
            Content = request.Host.MemoryStats(request.ChatId),
        });
    }
}
