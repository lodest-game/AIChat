# AIChat 端口工具开发指南（主框架配套工具 · 给 AI 看的工作手册）

本手册只讲一件事：开发 **AIChat 主框架的「配套端口工具」**（实现 ITool 契约、由宿主动态加载的 dll）。

## 0. 动手前先澄清（必做）

用户说"帮我开发一个工具"时，**先确认是哪种**：

- **A. 框架内配套端口工具** → 按本手册开发（ITool 契约、宿主加载、工具描述引导层）；
- **B. 独立程序/脚本/其它项目**（如 MC 服务器管理面板、普通 CLI 工具、网页等）→ 与 AIChat 无关，走沙箱普通开发流程（写代码、跑命令、交产物），**不套用本手册的端口结构**。

两种思路完全不同——**不确定就问用户一句，别擅自套用**。

## 1. 环境布局（已就绪，不要重建）

```
挂载点 tools → 你的 ports/tools 目录（工具文件夹）
├── _build-env/
│   ├── .dotnet/        ← .NET 8 SDK（如已装好，勿重建）
│   ├── .nuget/         ← NuGet 缓存（如已配置）
│   ├── src/            ← 源码工作树（ports/ + src/core/ + tests/ + NuGet.Config + 端口开发指南.md）
│   └── build.sh        ← 构建脚本（用法见下）
├── <各端口>.dll        ← 运行时加载的编译产物
└── <各端口>.json/.schema.json / *_data/   ← 配置与数据
```

> 若 _build-env 不存在：在 tools 目录内自建（安装 .NET 8 SDK 到 _build-env/.dotnet、配置 NuGet 到 _build-env/.nuget、放一份 AIChat 源码树到 _build-env/src、编写 build.sh）——**环境只建在 tools 内，保持隔离**。

## 2. 标准开发流程（新端口工具）

1. **先读** `tools/_build-env/src/端口开发指南.md`（契约接口与项目结构）与 `tools/<已有端口>/design.md`（风格范例）；
2. 在 `tools/_build-env/src/ports/<新工具名>/` 创建项目（csproj + 源码；csproj 必须 ProjectReference 到 `..\..\src\core\AIChat.Core`）；
3. 构建：`bash tools/_build-env/build.sh <新工具名>`（脚本自动把 dll/schema 复制到 tools 根目录）；
4. 生效：告诉用户执行 `#重载`（或等待宿主自动加载）。

## 3. 修改现有端口工具

- 源码在 `tools/_build-env/src/ports/<名称>/`，改完跑 build.sh 即可；
- 改**版本号**：csproj 的 `<Version>` 每次修改都要 +0.0.1（这是用户要求的迭代纪律）。

## 4. 硬性规则（违反会破坏环境）

1. **不要重新安装/下载 .NET SDK 或重建 _build-env**——如环境已就绪（环境未就绪则按上节自建）；
2. **不要修改 _build-env/.dotnet、.nuget 内的任何文件**；
3. 编译产物只能由 build.sh 复制到 tools 根目录，不要手抄到别处；
4. 数据目录（*_data/）与源码分离：运行数据写 *_data，源码写 _build-env/src；
5. 新工具默认 `Enabled = false`（安全敏感工具必须如此），由用户在会话里 `#工具启用`；
6. 工具的引导文案（Description）写清触发时机与参数，保持中文；
7. 安装系统软件包需要 sudo 权限时，密码按本会话专属提示词提供（不要询问用户、不要写在代码或文档里）。

## 5. 沙箱挂载的使用

- `sandbox_list_files` 会显示挂载点（tools 等）；
- 挂载目录用 `tools/相对路径` 读写（如 `sandbox_read_file tools/_build-env/src/端口开发指南.md`）；
- 沙箱的 `sandbox_clean` 只清沙箱自身工作区，不会动挂载目录。
