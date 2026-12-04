# AIChat v2（轻量稳定线）

> 本分支为 **v2 线**（轻量稳定版），作为旧版本留存。当前主线开发见 `main` 分支（v3 线）。

- **轻量稳定**：本体 + 按需端口，无任务循环分层、人格画像升级等 v3 Agent 特性；
- 核心提示词保留「决策信心度」保守条款——适合追求稳定、少工具动作的场景。

## 构建

```bash
dotnet publish src/win/AIChat.App/AIChat.App.csproj -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true
```

## 许可证

[MIT](LICENSE)