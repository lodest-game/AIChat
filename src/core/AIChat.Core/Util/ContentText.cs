using AIChat.Core.Contracts;

namespace AIChat.Core.Util;

/// <summary>消息内容 → 纯文本提取（EssentialsManager 指令判定与 MemoryStore 记忆存档共用）。</summary>
public static class ContentText
{
    /// <summary>string 原样；ContentPart 列表拼接文字部分；imagePlaceholder=true 时图片以 [图片] 占位。</summary>
    public static string Extract(object? content, bool imagePlaceholder = false)
    {
        switch (content)
        {
            case string s:
                return s.Trim();
            case IEnumerable<ContentPart> parts:
                var texts = new List<string>();
                foreach (var p in parts)
                {
                    if (p.Type == "text" && !string.IsNullOrWhiteSpace(p.Text))
                        texts.Add(p.Text.Trim());
                    else if (imagePlaceholder && p.Type == "image_url")
                        texts.Add("[图片]");
                }
                return string.Join(" ", texts);
            default:
                return content?.ToString()?.Trim() ?? "";
        }
    }
}
