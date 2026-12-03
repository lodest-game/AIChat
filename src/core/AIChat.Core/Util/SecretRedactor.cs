using System.Text.Json.Nodes;

namespace AIChat.Core.Util;

/// <summary>
/// 敏感信息脱敏：收集端口配置中的密钥字段（api_key/token/password/secret），
/// 在工具结果、过程消息与最终回复发送前替换为 [已脱敏]，
/// 防止 AI 通过沙箱等工具读取到密钥后泄露到聊天。
/// 注意：沙箱命令在本机以当前用户权限执行，脱敏只覆盖"已知密钥"，无法替代系统级隔离——
/// 请仅在可信会话启用沙箱工具（详见 README 安全说明）。
/// </summary>
public static class SecretRedactor
{
    private static readonly object Gate = new();
    private static readonly List<string> Secrets = new();

    /// <summary>
    /// 更新脱敏清单：端口配置中的密钥（api_key/token/password/secret 字段）
    /// 以及端口配置文件路径/端口目录（防止模型借沙箱定位并修改工具配置）。
    /// </summary>
    public static void UpdateSecrets(IEnumerable<JsonObject> configs, IEnumerable<string>? configPaths = null)
    {
        lock (Gate)
        {
            Secrets.Clear();
            foreach (var config in configs)
                Collect(config);
            if (configPaths != null)
            {
                foreach (var p in configPaths)
                {
                    if (string.IsNullOrWhiteSpace(p)) continue;
                    Secrets.Add(p);                              // 完整路径
                    Secrets.Add(Path.GetFileName(p));             // 文件名（防只用文件名定位）
                }
            }
        }
    }

    private static void Collect(JsonObject obj)
    {
        foreach (var (key, value) in obj)
        {
            switch (value)
            {
                case JsonObject child:
                    Collect(child);
                    break;
                case JsonArray arr:
                    foreach (var item in arr.OfType<JsonObject>()) Collect(item);
                    break;
                case JsonValue val when IsSensitiveKey(key) && val.TryGetValue<string>(out var s) && s.Length >= 6:
                    Secrets.Add(s);
                    break;
            }
        }
    }

    private static bool IsSensitiveKey(string key)
    {
        // 精确匹配密钥字段名（避免误伤 max_context_tokens 等含 token 字样的普通配置）
        var k = key.ToLowerInvariant();
        return k is "api_key" or "apikey" or "token" or "access_token" or "password" or "secret";
    }

    /// <summary>替换文本中出现的所有已知密钥。</summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        lock (Gate)
        {
            foreach (var s in Secrets)
                text = text.Replace(s, "[已脱敏]");
        }
        return text;
    }
}
