using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AIChat.Core.Contracts;
using AIChat.Core.Util;

namespace AIChat.Core.Managers;

/// <summary>
/// 长期记忆存储（RAG 蓝图版）：
///  - 存档目录位于 RAG 工具所在目录下的 &lt;工具名&gt;_data 文件夹
///    （如 ports/tools/Rag_tools_data/），移除 RAG 工具时随工具一并删除；
///  - 全量落盘：每条记录带 时间戳 / 角色（用户|AI）/ 是否与机器人相关；
///  - 图片落盘到 images/ 子目录，记录文本中引用图片存档路径；
///  - BM25 关键词检索 + 与机器人相关加权（群聊噪音压制）+ 时间衰减；
///  - 保留策略：每会话条数上限 + 保留天数，防止存档无限膨胀；
///  - 仅当会话启用了 RAG 工具时才记录（开关职责在工具侧，宿主负责执行）。
/// </summary>
public sealed class MemoryStore
{
    private sealed record MemoryRecord(string Role, string Text, double Ts, bool BotRelated);

    private readonly ILogSink _log;
    private HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private string? _archiveDir;

    private long _maxImageBytes = 10L * 1024 * 1024;
    private int _maxRecordsPerChat = 50000;
    private int _retainDays = 365;
    private double _botRelatedBoost = 2.5;
    private int _maxSearchRecords = 20000;
    private const int MaxTextLength = 2000;

    public MemoryStore(ILogSink log) => _log = log;

    /// <summary>设置/清除存档根目录（宿主在扫描到 RAG 工具时设置，未安装则不做任何记录）。</summary>
    public void SetArchiveDir(string? dir) => _archiveDir = dir;

    public string? ArchiveDir => _archiveDir;

    /// <summary>应用 RAG 工具配置（Rag_tools.json 的 archive 段），缺失键用默认值。</summary>
    public void ApplyConfig(JsonObject? config)
    {
        var archive = (config?["archive"] as JsonObject) ?? new JsonObject();
        _maxRecordsPerChat = archive["max_records_per_chat"]?.GetValue<int>() ?? 50000;
        _retainDays = archive["retain_days"]?.GetValue<int>() ?? 365;
        if (archive["max_image_bytes"] is JsonValue bv && bv.TryGetValue<long>(out var bytes))
            _maxImageBytes = bytes;
        _botRelatedBoost = archive["bot_related_boost"]?.GetValue<double>() ?? 2.5;
        _maxSearchRecords = archive["max_search_records"]?.GetValue<int>() ?? 20000;
        // HttpClient 一旦发起过请求就不能再改 Timeout：重新创建实例
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    private string? FileFor(string chatId)
        => _archiveDir == null ? null : Path.Combine(_archiveDir, SafePath.ForFile(chatId) + ".jsonl");

    private string ImagesDir => Path.Combine(_archiveDir!, "images");

    /// <summary>记录一条完整消息（含图片落盘）。</summary>
    public void Record(MessageData msg)
    {
        if (FileFor(msg.ChatId) is not { } path) return;

        var text = ExtractText(msg.Content);
        var botRelated = msg.Role == "assistant" || msg.IsRespond;

        var imagePaths = new List<string>();
        if (msg.Content is IEnumerable<ContentPart> parts)
        {
            foreach (var p in parts.Where(p => p.Type == "image_url" && !string.IsNullOrEmpty(p.ImageUrl?.Url)))
            {
                var saved = TrySaveImage(msg.ChatId, p.ImageUrl!.Url);
                if (saved != null) imagePaths.Add(saved);
            }
        }

        if (string.IsNullOrWhiteSpace(text) && imagePaths.Count == 0) return;
        if (text.Length > MaxTextLength) text = text[..MaxTextLength];
        if (imagePaths.Count > 0)
            text += $" [图片 {imagePaths.Count} 张，存档路径: {string.Join("; ", imagePaths)}]";

        AppendRecord(path, msg.ChatId, new MemoryRecord(msg.Role, text, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), botRelated));
    }

    /// <summary>记录一条纯文本消息（AI 回复等）。</summary>
    public void RecordMessage(string chatId, string role, string text, bool botRelated = true)
    {
        if (FileFor(chatId) is not { } path) return;
        text = ExtractText(text);
        if (string.IsNullOrWhiteSpace(text)) return;
        if (text.Length > MaxTextLength) text = text[..MaxTextLength];
        AppendRecord(path, chatId, new MemoryRecord(role, text, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), botRelated));
    }

    private static readonly System.Text.Json.JsonSerializerOptions CompactLine = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private void AppendRecord(string path, string chatId, MemoryRecord record)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // 存档行必须紧凑单行（多行缩进会破坏逐行读取）
            var line = new JsonObject
            {
                ["role"] = record.Role,
                ["text"] = record.Text,
                ["ts"] = record.Ts,
                ["bot_related"] = record.BotRelated,
            }.ToJsonString(CompactLine) + Environment.NewLine;
            File.AppendAllText(path, line);

            // 保留策略：文件超过 4MB 时按条数上限裁剪一次（低成本触发）
            if (new FileInfo(path).Length > 4 * 1024 * 1024)
            {
                ApplyRetention(path);
            }
        }
        catch (Exception ex) { _log.Error($"长期记忆写入失败 {chatId}: {ex.Message}"); }
    }

    private void ApplyRetention(string path)
    {
        try
        {
            var records = LoadRecords(path, int.MaxValue);
            if (records.Count <= _maxRecordsPerChat) return;
            var keep = records
                .OrderByDescending(r => r.Ts)
                .Take(_maxRecordsPerChat)
                .OrderBy(r => r.Ts)
                .ToList();
            WriteAll(path, keep);
        }
        catch (Exception ex) { _log.Error($"长期记忆裁剪失败: {ex.Message}"); }
    }

    private static void WriteAll(string path, List<MemoryRecord> records)
    {
        var lines = records.Select(r => new JsonObject
        {
            ["role"] = r.Role,
            ["text"] = r.Text,
            ["ts"] = r.Ts,
            ["bot_related"] = r.BotRelated,
        }.ToJsonString(CompactLine));
        File.WriteAllLines(path, lines);
    }

    private List<MemoryRecord> LoadRecords(string path, int max)
    {
        var result = new List<MemoryRecord>();
        if (!File.Exists(path)) return result;
        foreach (var line in File.ReadLines(path).TakeLast(max))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                if (JsonNode.Parse(line) is not JsonObject obj) continue;
                var text = obj["text"]?.GetValue<string>() ?? "";
                if (string.IsNullOrWhiteSpace(text)) continue;
                result.Add(new MemoryRecord(
                    obj["role"]?.GetValue<string>() ?? "user",
                    text,
                    obj["ts"]?.GetValue<double>() ?? 0,
                    obj["bot_related"]?.GetValue<bool>() ?? false));
            }
            catch { /* 跳过损坏行 */ }
        }
        return result;
    }

    // ---------------- 检索 ----------------

    public string Search(string chatId, string query, int maxResults)
    {
        if (FileFor(chatId) is not { } path)
            return "长期记忆未启用：请先安装 RAG 工具并用 #工具启用 memory_search。";
        var records = LoadRecords(path, _maxSearchRecords);
        if (records.Count == 0)
            return "当前对话还没有长期记忆（开启 RAG 工具后的消息才会被存档，包括被上下文窗口裁剪掉的旧消息）。";
        if (string.IsNullOrWhiteSpace(query)) return "检索内容不能为空";

        // 保留天数过滤
        if (_retainDays > 0)
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-_retainDays).ToUnixTimeSeconds();
            records = records.Where(r => r.Ts >= cutoff).ToList();
        }

        var scored = KeywordScore(query, records)
            .OrderByDescending(x => x.score)
            .Take(Math.Clamp(maxResults, 1, 10))
            .ToList();
        if (scored.Count == 0) return "没有检索到相关的历史记忆。";

        var lines = new List<string>();
        foreach (var (record, _) in scored)
        {
            var when = DateTimeOffset.FromUnixTimeSeconds((long)record.Ts).LocalDateTime.ToString("yyyy-MM-dd HH:mm");
            var speaker = record.Role == "user" ? "用户" : "AI";
            var mark = record.BotRelated ? "⭐" : "";
            var text = record.Text.Length > 300 ? record.Text[..300] : record.Text;
            lines.Add($"[{when}] {speaker}{mark}：{text}");
        }
        return "以下是检索到的长期历史记忆片段（按相关度从高到低，⭐为与机器人直接相关的对话）：\n"
               + string.Join("\n", lines)
               + "\n\n请结合这些历史信息回应用户，注意区分记忆中的旧信息与当前对话。";
    }

    public string Stats(string chatId)
    {
        if (FileFor(chatId) is not { } path)
            return "长期记忆未启用：请先安装 RAG 工具并用 #工具启用 memory_search。";
        var records = LoadRecords(path, _maxSearchRecords);
        if (records.Count == 0) return "当前对话还没有长期记忆。";
        int userCount = records.Count(r => r.Role == "user");
        int botCount = records.Count(r => r.BotRelated);
        var ts = records.Select(r => r.Ts).ToList();
        var from = DateTimeOffset.FromUnixTimeSeconds((long)ts.Min()).LocalDateTime.ToString("yyyy-MM-dd");
        var to = DateTimeOffset.FromUnixTimeSeconds((long)ts.Max()).LocalDateTime.ToString("yyyy-MM-dd");
        long size = 0;
        try
        {
            foreach (var f in Directory.GetFiles(_archiveDir!, "*", SearchOption.AllDirectories))
                size += new FileInfo(f).Length;
        }
        catch { }
        return $"长期记忆共 {records.Count} 条（用户 {userCount} 条 / AI {records.Count - userCount} 条，其中与机器人直接相关 {botCount} 条）；"
               + $"时间范围：{from} ~ {to}；"
               + $"存档位置：{_archiveDir}（占用 {size / 1024.0 / 1024.0:F1} MB）；"
               + $"检索模式：关键词检索 (BM25) + 相关对话加权。";
    }

    // ---------------- 图片落盘 ----------------

    private string? TrySaveImage(string chatId, string url)
    {
        try
        {
            Directory.CreateDirectory(ImagesDir);
            byte[] data;
            var ext = "";

            if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                var local = new Uri(url).LocalPath;
                var fi = new FileInfo(local);
                if (!fi.Exists) return null;
                if (fi.Length > _maxImageBytes) { _log.Warn($"图片超过存档大小上限被跳过: {local}"); return null; }
                data = File.ReadAllBytes(local);
                ext = Path.GetExtension(local);
            }
            else if (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                var comma = url.IndexOf(',');
                if (comma < 0) return null;
                data = Convert.FromBase64String(url[(comma + 1)..]);
            }
            else if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                var resp = _http.GetAsync(url).GetAwaiter().GetResult();
                if (!resp.IsSuccessStatusCode) return null;
                data = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                if (data.LongLength > _maxImageBytes)
                {
                    _log.Warn($"图片超过存档大小上限被跳过: {url[..Math.Min(url.Length, 60)]}");
                    return null;
                }
            }
            else
            {
                return null;
            }

            if (string.IsNullOrEmpty(ext)) ext = GuessExtension(data);
            var name = $"{SafePath.ForFile(chatId)}_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}_{Guid.NewGuid():N}{ext}";
            var path = Path.Combine(ImagesDir, name);
            File.WriteAllBytes(path, data);
            return path;
        }
        catch { return null; }
    }

    private static string GuessExtension(byte[] data)
    {
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) return ".png";
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return ".jpg";
        if (data.Length >= 6 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F') return ".gif";
        if (data.Length >= 2 && data[0] == (byte)'B' && data[1] == (byte)'M') return ".bmp";
        return ".jpg";
    }

    // ---------------- BM25 + 加权 ----------------

    private List<(MemoryRecord record, double score)> KeywordScore(string query, List<MemoryRecord> records)
    {
        var qTokens = Tokenize(query);
        if (qTokens.Count == 0) return records.Select(r => (r, 0.0)).ToList();

        var docTokens = records.Select(r => Tokenize(r.Text)).ToList();
        int nDocs = Math.Max(1, records.Count);
        var df = new Dictionary<string, int>();
        foreach (var toks in docTokens)
            foreach (var t in toks.Distinct())
                df[t] = df.TryGetValue(t, out var c) ? c + 1 : 1;

        const double k1 = 1.5, b = 0.75;
        double avgLen = Math.Max(1.0, docTokens.Average(t => (double)t.Count));
        double now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var result = new List<(MemoryRecord, double)>();
        for (int i = 0; i < records.Count; i++)
        {
            var tf = docTokens[i].GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
            double docLen = docTokens[i].Count;
            double score = 0;
            foreach (var qt in qTokens)
            {
                if (!tf.TryGetValue(qt, out var f) || f <= 0) continue;
                int dfCount = df.TryGetValue(qt, out var d) ? d : 0;
                double idf = Math.Log(1 + (nDocs - dfCount + 0.5) / (dfCount + 0.5));
                score += idf * (f * (k1 + 1)) / (f + k1 * (1 - b + b * docLen / avgLen));
            }
            // 与机器人直接相关的对话加权（群聊噪音压制）
            if (records[i].BotRelated) score *= _botRelatedBoost;
            // 时间衰减：半衰期 30 天
            double ageDays = Math.Max(0, (now - records[i].Ts) / 86400.0);
            score *= Math.Pow(0.5, ageDays / 30.0);
            result.Add((records[i], score));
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

    private static string ExtractText(object? content) => ContentText.Extract(content, imagePlaceholder: true);
}
