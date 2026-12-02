# AIChat

跨平台 AI 群聊机器人宿主（C# / .NET 8 + Avalonia）：本体零端口、插件式装载模型/客户端/工具；内置分层回复、人格画像、RAG 长期记忆与多平台 QQ 桥接。

## 特性

- **零策略本体**：主程序不含任何平台/模型/工具专用逻辑，一切能力来自可装卸的「端口」（dll）；
- **三类端口**：
  - 客户端端口：接收聊天平台消息（QQ 等）；
  - 服务端端口：接入大模型 API（DeepSeek、LM Studio 等）；
  - 工具端口：给 AI 提供能力（人格画像、分层回复、RAG 长期记忆、联网检索、沙箱、文件等）；
- **分层回复**：配合专属提示词的长度限制，长回复自动拆成多段短消息逐层发送（任务循环续答，上下文快照保序）；
- **人格体系**：即时情绪判定（WARM/NEUTRAL/RESERVED）+ 按成员长期画像（含期望风格与成熟度渐进启用）+ 友好度记账；
- **RAG 长期记忆**：开启的会话每条消息即时落档 + 消息流驱动增量向量化（本地小模型，ONNX），上下文裁剪后的旧消息仍可语义检索；
- **每会话专属提示词**：人设、长度限制等按群自定义，与全局核心提示词分存、互不干扰；
- **跨平台**：Windows（单文件 exe）/ Linux（AppImage）/ 无界面 Shell。

## 架构

```
AIChat 本体（零策略）
 ├─ 端口扫描器：加载 ports/clients|models|tools/*.dll
 ├─ 消息管道：接收 → 前导（记忆/指令/图片）→ 模型循环 → 工具调用 → 回复
 ├─ 上下文管理：每会话历史 + 双约束修剪 + 滚动摘要
 └─ 续答机制：工具预约 → 快照转交 → 队列保序续写
```

端口之间通过契约接口（`IClient` / `IModel` / `ITool` / `IHostServices` / `IMessageObserver`）与本体交互；策略全部外置在端口与配置中。

## 目录结构

| 目录 | 说明 |
|---|---|
| `src/src/core/AIChat.Core` | 本体核心（管道/上下文/宿主服务/契约） |
| `src/ports/` | 全部端口（16+ 个，按需安装） |
| `src/win/` `src/linux/` | 图形界面（WPF / Avalonia） |
| `src/shell/` | 无界面宿主 |
| `src/ui/AIChat.UI.Core` | 界面共享逻辑 |
| `src/tests/AIChat.SmokeTest` | 冒烟测试（全链路、无真模型） |
| `docs/` | 端口开发指南、指令手册等 |

## 快速开始

### 构建（.NET 8 SDK）

```bash
# 本体（以 Windows 单文件为例）
dotnet publish src/win/AIChat.App/AIChat.App.csproj -c Release -r win-x64 \
  --self-contained true /p:PublishSingleFile=true

# 冒烟测试
dotnet run --project src/tests/AIChat.SmokeTest
```

### 使用

1. 运行本体，首次启动生成 `data/` 配置目录；
2. 将需要的端口 dll 放入 `ports/clients|models|tools/`；
3. 在设置页配置端口（模型 Key、平台连接等），启用客户端后即可聊天；
4. 每会话可用 `#设定提示词` 等指令定制专属提示词（人设/长度限制）。

详见 [docs/指令手册.md](docs/指令手册.md)。

## 版本线

- `main` 分支：**v3 线**（完整 Agent 路线：任务循环分层、人格画像、RAG 等）；
- `v2` 分支：**v2 线**（轻量稳定版，作为旧版本留存）。

## 许可证

[MIT](LICENSE)
