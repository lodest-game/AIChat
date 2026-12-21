using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIChat.Core.Util;

/// <summary>JSON 文件读写与路径安全工具。</summary>
public static class JsonFile
{
    /// <summary>可读化输出选项：中文等非 ASCII 字符不转义为 \uXXXX。</summary>
    public static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static JsonObject LoadOrCreateObject(string path, Func<JsonObject> defaultFactory)
    {
        try
        {
            if (File.Exists(path))
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path));
                if (node is JsonObject obj) return obj;
            }
        }
        catch { /* 损坏则重建 */ }

        var defaults = defaultFactory();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, defaults.ToJsonString(Pretty));
        return defaults;
    }

    public static void SaveObject(string path, JsonObject obj)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, obj.ToJsonString(Pretty));
    }

    /// <summary>递归深合并：把 override 合并到 base 副本上（base 缺的键保留默认值）。</summary>
    public static JsonObject DeepMerge(JsonObject @base, JsonObject @override)
    {
        var result = (JsonObject)@base.DeepClone();
        foreach (var (key, value) in @override)
        {
            if (value is JsonObject overrideObj
                && result[key] is JsonObject baseObj)
            {
                result[key] = DeepMerge(baseObj, overrideObj);
            }
            else
            {
                result[key] = value?.DeepClone();
            }
        }
        return result;
    }
}

/// <summary>chat_id 到安全文件名的转换。</summary>
public static class SafePath
{
    public static string ForFile(string name)
    {
        var safe = Regex.Replace(name ?? "", @"[<>:""/\\|?*]", "_");
        if (safe.Length > 200)
        {
            var hash = Convert.ToHexString(
                System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(name!)))
                .ToLowerInvariant()[..8];
            safe = safe[..150] + "_" + hash;
        }
        return string.IsNullOrEmpty(safe) ? "_" : safe;
    }
}
