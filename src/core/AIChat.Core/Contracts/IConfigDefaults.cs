using System.Text.Json.Nodes;

namespace AIChat.Core.Contracts;

/// <summary>
/// 端口配置默认值模板（可选实现）：宿主加载端口时把缺失的配置键补齐并写回配置文件，
/// 使设置页能够展示全部配置项（配合 .schema.json 说明文件）。
/// 默认值随端口包声明，主程序零绑定。
/// </summary>
public interface IConfigDefaults
{
    /// <summary>配置默认值模板（缺失键才会被并入；用户已有值永远优先）。</summary>
    JsonObject ConfigDefaults { get; }
}
