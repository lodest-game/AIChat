using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AIChat.Core.Contracts;

namespace AIChat.Ports.WebTools;

/// <summary>
/// 联网检索工具集：网页搜索与网页正文抓取（无需任何 API Key）。
///  - web_search：Bing + DuckDuckGo + 百度 多引擎合并（去重），并自动「深读」前几条结果页
///    提取正文摘要（动态渲染页面按 title/meta/JSON-LD/noscript 分层抽取）；
///  - web_fetch：抓取指定网页并提取纯文本（含 SSRF 防护：默认拦截内网/本机地址）。
/// 配置（Web_tools.json）：
///  - deep_read_top：搜索后自动深读的结果页数量（默认 3，0=关闭）；
///  - allow_private_networks：是否允许抓取内网/本机地址（默认 false，SSRF 防护）。
/// </summary>

/// <summary>安全抓取：SSRF 校验 + 重定向逐跳检查 + 分层正文抽取（两工具共用）。</summary>
internal static class SafeWeb
{
    private static readonly HttpClient FetchHttp = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = false,   // 重定向手动跟随，逐跳做 SSRF 校验
    })
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    private static readonly string[] UserAgents =
    {
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:127.0) Gecko/20100101 Firefox/127.0",
    };

    public static bool AllowPrivateNetworks { get; set; }

    /// <summary>受 SSRF 校验保护的抓取：返回 HTML（失败/超限返回 null）。</summary>
    public static string? FetchHtml(string url, int maxBytes = 512 * 1024)
    {
        var current = url;
        for (int hop = 0; hop <= 5; hop++)
        {
            if (!ValidateUrl(current)) return null;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, current);
                req.Headers.TryAddWithoutValidation("User-Agent", UserAgents[Random.Shared.Next(UserAgents.Length)]);
                req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
                using var resp = FetchHttp.Send(req);
                var code = (int)resp.StatusCode;
                if (code is >= 300 and <= 399 && resp.Headers.Location != null)
                {
                    var loc = resp.Headers.Location;
                    current = loc.IsAbsoluteUri ? loc.ToString() : new Uri(new Uri(current), loc).ToString();
                    continue;
                }
                if (!resp.IsSuccessStatusCode) return null;
                using var reader = new StreamReader(resp.Content.ReadAsStream());
                var text = reader.ReadToEnd();
                return text.Length > maxBytes ? text[..maxBytes] : text;
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>分层抽取网页要点（标题/摘要元信息/正文/JSON-LD/noscript），返回截断文本；失败返回 null。</summary>
    public static string? FetchExtract(string url, int maxChars)
    {
        var html = FetchHtml(url);
        return string.IsNullOrEmpty(html) ? null : FetchExtractFromHtml(html, maxChars);
    }

    /// <summary>从已抓取的 HTML 提取正文（复用已获取内容，避免二次 HTTP 请求）。</summary>
    public static string? FetchExtractFromHtml(string html, int maxChars)
    {
        var parts = new List<string>();
        var title = Regex.Match(html, @"<title[^>]*>(.*?)</title>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (title.Success && Clean(title.Groups[1].Value).Length > 0)
            parts.Add("标题: " + Clean(title.Groups[1].Value));

        foreach (var pat in new[]
                 {
                     @"<meta[^>]+property=""og:description""[^>]+content=""([^""]+)""",
                     @"<meta[^>]+name=""description""[^>]+content=""([^""]+)""",
                 })
        {
            var m = Regex.Match(html, pat, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (m.Success && Clean(m.Groups[1].Value).Length > 10)
            {
                parts.Add("摘要: " + Truncate(Clean(m.Groups[1].Value), 300));
                break;
            }
        }

        var body = ExtractArticleText(html);
        if (body.Length > 0) parts.Add(Truncate(body, maxChars));

        // 动态渲染页面兜底：正文太少时补充 noscript / JSON-LD 结构化数据
        if (body.Length < 200)
        {
            foreach (Match ns in Regex.Matches(html, @"<noscript[^>]*>(.*?)</noscript>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
            {
                var text = Clean(HtmlToText(ns.Groups[1].Value));
                if (text.Length > 20) parts.Add("页面描述: " + Truncate(text, 400));
            }
            foreach (Match ld in Regex.Matches(html, @"<script[^>]+type=""application/ld\+json""[^>]*>(.*?)</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
            {
                var text = Clean(HtmlToText(ld.Groups[1].Value));
                if (text.Length > 20) parts.Add("结构化数据: " + Truncate(text, 400));
            }
        }

        if (parts.Count == 0) return null;
        return Truncate(string.Join("\n", parts), maxChars);
    }

    public static string HtmlToText(string html)
    {
        if (html.Length > 512 * 1024) html = html[..(512 * 1024)];
        html = Regex.Replace(html, @"(?is)<(script|style|noscript)[^>]*>.*?</\1>", " ");
        html = Regex.Replace(html, @"(?i)<(br|/p|/div|/li|/h[1-6]|/tr)[^>]*>", "\n");
        html = Regex.Replace(html, "<[^>]+>", " ");
        html = WebUtility.HtmlDecode(html);
        html = Regex.Replace(html, @"[ \t]+", " ");
        html = Regex.Replace(html, @"\n\s*\n+", "\n");
        return html.Trim();
    }

    /// <summary>
    /// 正文级提取：按段落（p/li/标题/引用/表格单元）切块，过滤导航/页脚/广告等噪音，
    /// 去除重复块后拼接。段落过少（纯 JS 渲染页）时退回整页文本。
    /// </summary>
    private static string ExtractArticleText(string html)
    {
        var blocks = new List<string>();
        foreach (Match m in Regex.Matches(html,
                     @"<(p|li|h[1-6]|blockquote|td|pre)[^>]*>(.*?)</\1>",
                     RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            var text = Clean(HtmlToText(m.Groups[2].Value));
            if (text.Length >= 15) blocks.Add(text);
        }

        if (blocks.Count >= 2)
        {
            var kept = new List<string>();
            var seen = new HashSet<string>();
            foreach (var b in blocks)
            {
                if (seen.Contains(b)) continue;
                if (IsBoilerplate(b)) continue;
                seen.Add(b);
                kept.Add(b);
            }
            if (kept.Count > 0) return string.Join("\n", kept);
        }
        return HtmlToText(html);
    }

    /// <summary>常见导航/页脚/广告噪音块（保守关键词，避免误伤正文）。</summary>
    private static bool IsBoilerplate(string text)
    {
        return Regex.IsMatch(text,
            @"(返回顶部|版权所有|京ICP备|沪ICP备|粤ICP备|隐私政策|用户协议|免责声明|关于我们|联系我们|客服热线|一键登录|扫码登录|立即注册|下载客户端|下载APP|分享到微博|分享到微信|二维码|手机版|电脑版)");
    }

    private static string Clean(string s) => WebUtility.HtmlDecode(Regex.Replace(s ?? "", "<[^>]+>", " ")).Replace("\u00a0", " ").Trim();

    private static string Truncate(string s, int max) => s.Length > max ? s[..max] + "…" : s;

    private static bool ValidateUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        if (AllowPrivateNetworks) return true;
        try
        {
            var addrs = Dns.GetHostAddresses(uri.Host);
            if (addrs.Length == 0) return false;
            foreach (var a in addrs)
                if (IsPrivateAddress(a)) return false;
        }
        catch
        {
            return false;
        }
        return true;
    }

    private static bool IsPrivateAddress(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                || b[0] == 0;
        }
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            bool isLoopbackV6 = true;
            for (int i = 0; i < 15; i++) if (b[i] != 0) { isLoopbackV6 = false; break; }
            if (isLoopbackV6 && b[15] == 1) return true;               // ::1
            return (b[0] & 0xFE) == 0xFC                                // fc00::/7 唯一本地
                || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80);            // fe80::/10 链路本地
        }
        return false;
    }
}

public sealed class WebSearchTool : ITool, IConfigDefaults
{
    /// <summary>配置默认值：宿主加载时补齐缺失键（设置页展示全部配置项）。</summary>
    public JsonObject ConfigDefaults => new()
    {
        ["deep_read_top"] = 3,
        ["deep_read_chars"] = 2000,
        ["allow_private_networks"] = false,
    };

    public string Name => "web_search";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "联网搜索网页信息，返回结果标题、链接与摘要。当需要最新信息、查证事实或本地知识不足时使用。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["chat_id"] = new JsonObject { ["type"] = "string", ["description"] = "对话ID（系统自动注入）" },
                ["query"] = new JsonObject { ["type"] = "string", ["description"] = "搜索关键词" },
                ["max_results"] = new JsonObject { ["type"] = "integer", ["description"] = "最多返回条数（默认5）" },
            },
            ["required"] = new JsonArray("chat_id", "query"),
        },
        TimeoutSeconds = 120,
    };

    private static readonly HttpClient Http = new(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        var query = request.Arguments.TryGetValue("query", out var q) ? q.GetString()?.Trim() ?? "" : "";
        if (string.IsNullOrWhiteSpace(query))
            return Task.FromResult(Result(request, "搜索内容不能为空", false));
        int max = request.Arguments.TryGetValue("max_results", out var m) && m.TryGetInt32(out var mv)
            ? Math.Clamp(mv, 1, 10) : 5;

        try
        {
            SafeWeb.AllowPrivateNetworks = ReadConfigBool("allow_private_networks", false);
            int deepRead = (int)ReadConfigLong("deep_read_top", 3);
            int deepChars = (int)ReadConfigLong("deep_read_chars", 2000);
            const int DeepBudget = 8000;   // 深读内容总预算，防撑爆上下文

            // 多引擎合并（去重，按引擎优先级拼接）：必应中国 + 搜狗 + 360 + DuckDuckGo + 百度
            var merged = new List<(string Title, string Url, string Snippet)>();
            AddEngine(merged, () => SearchBing(query, max));
            AddEngine(merged, () => SearchSogou(query, max));
            AddEngine(merged, () => SearchSo360(query, max));
            AddEngine(merged, () => SearchDuckDuckGo(query, max));
            AddEngine(merged, () => SearchBaidu(query, max));

            if (merged.Count == 0)
                return Task.FromResult(Result(request, "没有搜索到结果（可能被搜索引擎限流，稍后再试）。"));

            var sb = new StringBuilder();
            sb.AppendLine($"「{query}」的搜索结果（{merged.Count} 条，多引擎合并）：");
            for (int i = 0; i < merged.Count; i++)
                sb.AppendLine($"{i + 1}. {merged[i].Title}\n   {merged[i].Url}\n   {merged[i].Snippet}");

            // 深读：打开前几条结果页，提取正文（已去导航/广告噪音），跨来源去重后结构化整理。
            // 候选排序：优先摘要更丰富的结果页，跳过明显噪音（单字字典条目等）。
            if (deepRead > 0)
            {
                var candidates = merged
                    .Where(r => (r.Title ?? "").Trim().Length >= 4 || (r.Snippet ?? "").Length >= 40)
                    .OrderByDescending(r => (r.Snippet ?? "").Length)
                    .ToList();
                var material = new StringBuilder();
                int read = 0, used = 0;
                var seenLines = new HashSet<string>();   // 跨来源重复行去重
                foreach (var r in candidates)
                {
                    if (read >= deepRead || used >= DeepBudget) break;
                    var extract = SafeWeb.FetchExtract(r.Url, deepChars);
                    if (string.IsNullOrEmpty(extract)) continue;

                    var lines = extract.Split('\n')
                        .Select(l => l.Trim())
                        .Where(l => l.Length > 0 && seenLines.Add(l))
                        .ToList();
                    if (lines.Count == 0) continue;

                    string domain;
                    try { domain = new Uri(r.Url).Host; }
                    catch { domain = r.Url; }

                    read++;
                    var block = string.Join("\n", lines);
                    used += block.Length;
                    material.AppendLine($"【资料 {read}】{r.Title}");
                    material.AppendLine($"来源: {domain}（{r.Url}）");
                    material.AppendLine(block);
                    material.AppendLine();
                }
                if (read > 0)
                {
                    sb.AppendLine($"\n━━ 已打开 {read} 个相关网页并提取正文（去除导航/广告噪音与跨来源重复内容）━━");
                    sb.Append(material);
                }
            }

            sb.AppendLine("\n请基于以上搜索结果与已抓取的网页正文，整合去重后给出详细、准确的回答：优先采用已抓取正文中的事实并标注来源，搜索摘要仅作补充；不同来源信息冲突时，说明各自的说法。");
            return Task.FromResult(Result(request, sb.ToString()));
        }
        catch (Exception ex)
        {
            return Task.FromResult(Result(request, $"搜索失败: {ex.Message}", false));
        }
    }

    private static void AddEngine(List<(string Title, string Url, string Snippet)> merged,
        Func<List<(string Title, string Url, string Snippet)>> engine)
    {
        try
        {
            foreach (var r in engine())
                if (r.Url.Length > 0 && merged.All(m => m.Url != r.Url))
                    merged.Add(r);
        }
        catch { /* 单个引擎失败不影响整体 */ }
    }

    private ToolCallResult Result(ToolCallRequest r, string content, bool ok = true) =>
        new() { ToolCallId = r.ToolCallId, Name = Name, Content = content, Success = ok };

    private static string Get(string url)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
        using var resp = Http.Send(req);
        if (!resp.IsSuccessStatusCode) return "";
        using var reader = new StreamReader(resp.Content.ReadAsStream());
        var text = reader.ReadToEnd();
        return text.Length > 500_000 ? text[..500_000] : text;
    }

    private static List<(string Title, string Url, string Snippet)> SearchBing(string query, int max)
    {
        // 必应中国站：中文查询相关性与摘要质量优于国际站
        var html = Get($"https://cn.bing.com/search?q={Uri.EscapeDataString(query)}&count=20&setlang=zh-CN&mkt=zh-CN");
        if (html.Length == 0) return new();

        var results = new List<(string, string, string)>();
        var blockPattern = new Regex(
            @"<li class=""b_algo"".*?<h2[^>]*><a[^>]+href=""([^""]+)""[^>]*>(.*?)</a>.*?(?:<p[^>]*>(.*?)</p>)?",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match m in blockPattern.Matches(html))
        {
            var url = WebUtility.HtmlDecode(m.Groups[1].Value.Trim());
            var title = CleanHtml(m.Groups[2].Value);
            var snippet = CleanHtml(m.Groups[3].Value);
            if (url.Length == 0 || title.Length == 0) continue;
            results.Add((title, url, snippet));
            if (results.Count >= max) break;
        }
        return results;
    }

    private static List<(string Title, string Url, string Snippet)> SearchDuckDuckGo(string query, int max)
    {
        var html = Get($"https://html.duckduckgo.com/html/?q={Uri.EscapeDataString(query)}");
        if (html.Length == 0) return new();

        var results = new List<(string, string, string)>();
        var blockPattern = new Regex(
            @"<a[^>]+class=""result__a""[^>]+href=""([^""]+)""[^>]*>(.*?)</a>.*?<a[^>]+class=""result__snippet""[^>]*>(.*?)</a>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match m in blockPattern.Matches(html))
        {
            var rawUrl = WebUtility.HtmlDecode(m.Groups[1].Value.Trim());
            var url = rawUrl;
            var uddg = Regex.Match(rawUrl, @"[?&]uddg=([^&]+)");
            if (uddg.Success) url = WebUtility.UrlDecode(uddg.Groups[1].Value);
            var title = CleanHtml(m.Groups[2].Value);
            var snippet = CleanHtml(m.Groups[3].Value);
            if (url.Length == 0 || title.Length == 0) continue;
            results.Add((title, url, snippet));
            if (results.Count >= max) break;
        }
        return results;
    }

    /// <summary>搜狗搜索（中文补充源；结果链接为跳转链接，深读时自动跟随）。</summary>
    private static List<(string Title, string Url, string Snippet)> SearchSogou(string query, int max)
    {
        var html = Get($"https://www.sogou.com/web?query={Uri.EscapeDataString(query)}");
        if (html.Length == 0) return new();
        var results = new List<(string, string, string)>();
        var blockPattern = new Regex(
            @"<h3[^>]*>\s*<a[^>]+href=""([^""]+)""[^>]*>(.*?)</a>\s*</h3>(.*?)(?=<h3|\z)",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match m in blockPattern.Matches(html))
        {
            var url = WebUtility.HtmlDecode(m.Groups[1].Value.Trim());
            var title = CleanHtml(m.Groups[2].Value);
            if (url.Length == 0 || title.Length == 0) continue;
            if (url.StartsWith("javascript", StringComparison.OrdinalIgnoreCase)) continue;
            // 搜狗跳转链接解包为绝对地址（深读时自动跟随跳转）
            if (url.StartsWith("/link?"))
                url = "https://www.sogou.com" + url;
            var snippet = TrimSnippetTail(CleanHtml(m.Groups[3].Value));
            if (snippet.Length > 300) snippet = snippet[..300] + "…";
            results.Add((title, url, snippet));
            if (results.Count >= max) break;
        }
        return results;
    }

    /// <summary>360 搜索（中文补充源）。</summary>
    private static List<(string Title, string Url, string Snippet)> SearchSo360(string query, int max)
    {
        var html = Get($"https://www.so.com/s?q={Uri.EscapeDataString(query)}");
        if (html.Length == 0) return new();
        var results = new List<(string, string, string)>();
        var blockPattern = new Regex(
            @"<h3[^>]*class=""[^""]*res-title[^""]*""[^>]*>\s*<a[^>]+href=""([^""]+)""[^>]*>(.*?)</a>\s*</h3>(.*?)(?=<li|<h3|\z)",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match m in blockPattern.Matches(html))
        {
            var url = WebUtility.HtmlDecode(m.Groups[1].Value.Trim());
            var title = CleanHtml(m.Groups[2].Value);
            if (url.Length == 0 || title.Length == 0) continue;
            if (url.StartsWith("javascript", StringComparison.OrdinalIgnoreCase)) continue;
            var snippet = TrimSnippetTail(CleanHtml(m.Groups[3].Value));
            if (snippet.Length > 300) snippet = snippet[..300] + "…";
            results.Add((title, url, snippet));
            if (results.Count >= max) break;
        }
        return results;
    }

    /// <summary>百度搜索（中文场景补充源；结果链接为百度跳转，深读时自动跟随）。</summary>
    private static List<(string Title, string Url, string Snippet)> SearchBaidu(string query, int max)
    {
        var html = Get($"https://www.baidu.com/s?wd={Uri.EscapeDataString(query)}&rn=20");
        if (html.Length == 0) return new();

        var results = new List<(string, string, string)>();
        var blockPattern = new Regex(
            @"<h3[^>]*>\s*<a[^>]+href=""([^""]+)""[^>]*>(.*?)</a>\s*</h3>(.*?)(?=<h3|\z)",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match m in blockPattern.Matches(html))
        {
            var url = WebUtility.HtmlDecode(m.Groups[1].Value.Trim());
            var title = CleanHtml(m.Groups[2].Value);
            var snippet = CleanHtml(m.Groups[3].Value);
            if (url.Length == 0 || title.Length == 0) continue;
            if (snippet.Length > 300) snippet = snippet[..300] + "…";
            results.Add((title, url, snippet));
            if (results.Count >= max) break;
        }
        return results;
    }

    private static string CleanHtml(string html)
    {
        html = Regex.Replace(html, @"(?is)<style[^>]*>.*?</style>", " ");
        html = Regex.Replace(html, "<[^>]+>", " ");
        html = WebUtility.HtmlDecode(html);
        html = Regex.Replace(html, @"\s+", " ");
        return html.Trim().Replace("\u00a0", " ");
    }

    /// <summary>截掉搜索引擎摘要里的尾巴噪音（推荐搜索/CSS 残渣等）。</summary>
    private static string TrimSnippetTail(string snippet)
    {
        foreach (var marker in new[] { "推荐您搜索", "大家还在搜", "相关搜索", " 公众号 ", " 反馈" })
        {
            var idx = snippet.IndexOf(marker, StringComparison.Ordinal);
            if (idx > 0) return snippet[..idx].Trim();
        }
        return snippet.Trim();
    }

    private static long ReadConfigLong(string key, long fallback)
    {
        try
        {
            var configPath = Path.ChangeExtension(typeof(WebSearchTool).Assembly.Location, ".json");
            if (!File.Exists(configPath)) return fallback;
            if (JsonNode.Parse(File.ReadAllText(configPath)) is JsonObject cfg
                && cfg[key] is JsonValue v && v.TryGetValue<long>(out var val))
                return val;
        }
        catch { }
        return fallback;
    }

    private static bool ReadConfigBool(string key, bool fallback)
    {
        try
        {
            var configPath = Path.ChangeExtension(typeof(WebSearchTool).Assembly.Location, ".json");
            if (!File.Exists(configPath)) return fallback;
            if (JsonNode.Parse(File.ReadAllText(configPath)) is JsonObject cfg
                && cfg[key] is JsonValue v && v.TryGetValue<bool>(out var val))
                return val;
        }
        catch { }
        return fallback;
    }
}

public sealed class WebFetchTool : ITool
{
    public string Name => "web_fetch";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "抓取指定网页并提取正文纯文本（按段落提取正文并去除导航/广告噪音；标题/摘要元信息分层抽取，动态渲染页面自动补充 noscript 与结构化数据）。当需要阅读某个链接的完整内容时使用。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["chat_id"] = new JsonObject { ["type"] = "string", ["description"] = "对话ID（系统自动注入）" },
                ["url"] = new JsonObject { ["type"] = "string", ["description"] = "要抓取的网页地址（http/https）" },
            },
            ["required"] = new JsonArray("chat_id", "url"),
        },
        TimeoutSeconds = 120,
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        var url = request.Arguments.TryGetValue("url", out var u) ? u.GetString()?.Trim() ?? "" : "";
        if (string.IsNullOrWhiteSpace(url) || !(url.StartsWith("http://") || url.StartsWith("https://")))
            return Task.FromResult(new ToolCallResult
            {
                ToolCallId = request.ToolCallId, Name = Name,
                Content = "网址无效：只支持 http/https 链接。", Success = false,
            });

        try
        {
            SafeWeb.AllowPrivateNetworks = ReadConfigBool("allow_private_networks", false);
            var html = SafeWeb.FetchHtml(url);
            if (html == null)
                return Task.FromResult(new ToolCallResult
                {
                    ToolCallId = request.ToolCallId, Name = Name,
                    Content = "抓取失败：网络错误、目标拒绝访问或指向内网/本机地址（SSRF 防护拦截；如确需访问，请在 Web_tools 配置中开启 allow_private_networks）。",
                    Success = false,
                });

            var extract = SafeWeb.FetchExtractFromHtml(html, 8000);
            var text = SafeWeb.HtmlToText(html);
            if (extract == null) extract = text;
            if (extract.Length > 8000) extract = extract[..8000] + "\n……（内容过长已截断）";

            var note = text.Length < 200
                ? "\n\n注意：该页面可能为动态渲染（JavaScript 生成正文），已尽力提取标题/摘要元信息与结构化数据；如需完整内容可尝试其它来源。"
                : "";
            return Task.FromResult(new ToolCallResult
            {
                ToolCallId = request.ToolCallId,
                Name = Name,
                Content = $"网页 {url} 的内容：\n{extract}{note}",
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult(new ToolCallResult
            {
                ToolCallId = request.ToolCallId, Name = Name,
                Content = $"抓取失败: {ex.Message}", Success = false,
            });
        }
    }

    private static bool ReadConfigBool(string key, bool fallback)
    {
        try
        {
            var configPath = Path.ChangeExtension(typeof(WebFetchTool).Assembly.Location, ".json");
            if (!File.Exists(configPath)) return fallback;
            if (JsonNode.Parse(File.ReadAllText(configPath)) is JsonObject cfg
                && cfg[key] is JsonValue v && v.TryGetValue<bool>(out var val))
                return val;
        }
        catch { }
        return fallback;
    }
}
