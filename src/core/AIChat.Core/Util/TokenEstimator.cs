namespace AIChat.Core.Util;

/// <summary>轻量 token 估算（零依赖，中文 1 字符/token，其余 4 字符/token）。</summary>
public static class TokenEstimator
{
    private const int ImageTokenCost = 1000;

    private static bool IsCjk(char ch)
    {
        var code = (int)ch;
        return (code >= 0x4E00 && code <= 0x9FFF)
            || (code >= 0x3000 && code <= 0x303F)
            || (code >= 0xFF00 && code <= 0xFFEF);
    }

    public static int EstimateText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int cjk = 0;
        foreach (var ch in text)
        {
            if (IsCjk(ch)) cjk++;
        }
        int other = text.Length - cjk;
        return cjk + (other == 0 ? 0 : (other + 3) / 4);
    }

    public static int EstimateEntry(Contracts.ChatEntry entry)
    {
        int total = EstimateText(entry.Role);
        // reasoning_content（思考链）同样占用上下文预算——思考模式会话会随轮次累积思考内容，
        // 不统计会导致请求体积超出设置预算（2026-11 修复）
        total += EstimateText(entry.ReasoningContent);
        switch (entry.Content)
        {
            case string s:
                total += EstimateText(s);
                break;
            case IEnumerable<Contracts.ContentPart> parts:
                foreach (var part in parts)
                {
                    if (part.Type == "text") total += EstimateText(part.Text);
                    else if (part.Type == "image_url") total += ImageTokenCost;
                }
                break;
        }
        return total;
    }

    public static int EstimateMessages(IEnumerable<Contracts.ChatEntry> messages)
        => messages.Sum(EstimateEntry);
}
