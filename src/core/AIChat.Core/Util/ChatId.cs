using System.Text.RegularExpressions;

namespace AIChat.Core.Util;

/// <summary>
/// 会话 ID 约定（核心唯一认可的平台接入规范，不绑定任何具体平台）：
///   单账号形式：{平台前缀}_{private|group|channel}_{数字ID}
///     示例：qq_private_10001、qq_group_20002、tg_private_123、dc_channel_456
///   多账号形式（一个端口承载多个账号时，由端口注入账号段）：
///     {平台前缀}_{账号ID}_{private|group|channel}_{数字ID}
///     示例：qq_100000000_private_10001、qq_100000000_group_20002
/// 新客户端端口只需遵循该约定，即可自动接入指令权限分级、管理员远程管理、
/// 回复路由（PlatformPrefixes）与工具双重权限等全部核心逻辑。
/// </summary>
public static class ChatId
{
    public enum Kind { Unknown, Private, Group, Channel }

    private static readonly Regex SessionIdPattern = new(
        @"^[A-Za-z0-9]+(?:_[A-Za-z0-9]+)?_(private|group|channel)_\d+$",
        RegexOptions.Compiled);

    /// <summary>是否为合法会话 ID（任意平台的 private/group/channel，兼容单账号与多账号形式）。</summary>
    public static bool IsSessionId(string? s)
        => !string.IsNullOrEmpty(s) && SessionIdPattern.IsMatch(s);

    /// <summary>会话类型：private=单人，group/channel=多人（按后两段判定，兼容账号段）。</summary>
    public static Kind KindOf(string? chatId)
    {
        if (string.IsNullOrEmpty(chatId)) return Kind.Unknown;
        if (chatId.Contains("_private_")) return Kind.Private;
        if (chatId.Contains("_group_")) return Kind.Group;
        if (chatId.Contains("_channel_")) return Kind.Channel;
        return Kind.Unknown;
    }

    /// <summary>是否单人会话（私聊）。</summary>
    public static bool IsPrivate(string? chatId) => KindOf(chatId) == Kind.Private;

    /// <summary>平台前缀（qq_100000000_group_123 -> qq；无下划线返回 null）。</summary>
    public static string? PlatformOf(string? chatId)
    {
        if (string.IsNullOrEmpty(chatId)) return null;
        var i = chatId.IndexOf('_');
        return i > 0 ? chatId[..i] : null;
    }
}
