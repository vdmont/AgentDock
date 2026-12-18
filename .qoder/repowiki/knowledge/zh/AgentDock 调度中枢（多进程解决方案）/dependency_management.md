## 1. 系统/工具
AgentDock 是一个多语言混合仓库，依赖管理按语言边界拆成三条线索：
- **.NET（C#）**：使用 NuGet，通过项目文件 `<PackageReference>` 行内声明版本，不使用 `PackageReference` 的 `VersionOverride`/central 方式，也没有 `.csproj.nuget.*`、`packages.lock.json` 或私有 registry 配置。
- **Node.js（连接器运行时与文档桥）**：每个 npm 包各自维护独立的 `package.json`，使用 npm 原生语义化版本；不共享 monorepo manifest。未检出 `pnpm-lock.yaml` / yarn.lock / npm-shrinkwrap，也未在仓库根存在 `package.json` 顶层入口。
- **DSH/MCP 打包层**：`dsh/agentdock-mcp-bundle/package.json` 描述一个“bundle”包，通过字段 `dsh.bundle.patch` 指向 `cordis.patch.yml`，由 DeepSeek Harness 的打包流程消费。这里没有第三方 JS 依赖，仅充当 DSH 元数据容器。

## 2. 关键文件
- `src/AgentDock.App/AgentDock.App.csproj` — WinUI 3 前端宿主依赖项集中处（参考）。其中列出 `Microsoft.WindowsAppSDK` `WinUIEx` `Microsoft.AspNetCore.SignalR.Client` `Microsoft.Windows.SDK.BuildTools*` 等 `PackageReference`。
- `src/AgentDock.Service/AgentDock.Service.csproj` — ASP.NET Core WebAssembly 服务依赖项（引用 `Microsoft.Data.Sqlite` `ModelContextProtocol.AspNetCore` 等）。
- `connector/package.json` — `@agentdock/connector` 包清单，只声明 `name` / `version` / `private` / `type: module` / `main` / `exports`，**无任何 `dependencies`**。三个适配器模块（`adapters/codex`、`adapters/manual-inbox`、`adapters/runner`）通过 `exports` 映射对外暴露，本身是纯实现代码而非依赖消费者。
- `dsh/agentdock-mcp-bundle/package.json` — 同名 bundle 清单，同样无 `dependencies`，只携带 `files` 白名单与 `dsh.bundle.patch`。

## 3. 架构与约定
- **`.NET 依赖即版本化源码引用`**：所有 NuGet 包版本以字符串字面量写进 `<PackageReference Version="..." />`，每个项目独立持有一份版本号列表。当前可见的 .NET SDK 目标为 `net11.0-windows`（见 `.gitignore` 中 `**/node_modules/` 排除规则之外的 `.slnx` 解聚合方案）。
- **Node 包无运行时依赖**：`connector/package.json` 和 `dsh/agentdock-mcp-bundle/package.json` 都是 `private: true` 且 `dependencies` 为空。`connector` 是 AgentDock 自身的连接器运行时源码包，其适配器逻辑直接读取本机文件系统（例如 connector 通过 `./vendor-icon.mjs` 与 PowerShell 脚本配合生成图标），不在启动时安装第三方包。
- **`exports` 子路径契约**：两个 npm 包都显式用 `exports` 把内部文件（如 `./adapters/codex`）提升到受控子路径入口，避免外部 `require("connector/adapters/")` 之类的裸路径访问。这是仓库里除 `.gitignore` 之外唯一能观察到的 Node 模块发布约定。
- **DSH bundle 走 patch 机制**：`dsh/agentdock-mcp-bundle/package.json` 中的 `dsh.bundle.patch = "./cordis.patch.yml"` 表示该包对上游 DSH bundle 进行增量修补（参考 `docs/wiki/04-history.md` 与 `05-environment-notes.md` 关于 app.asar / node_modules link 的说明）。

## 4. 约定与约束
- **npm 锁定文件不在仓库中**：未发现 `node_modules`、`package-lock.json`、`pnpm-lock.yaml`、`yarn.lock`；`.gitignore` 中显式忽略 `**/node_modules/`，表明 npm 包管理器产生的中间态与锁文件不被纳入版本控制（`docs/wiki/05-environment-notes.md` 也指出 DSH bundle 的安装位置位于 profile 目录并通过 symlink 指向仓库，属于运行期产物）。
- **NuGet 未启用 Central Package Management**：没有 `Directory.Packages.props`（搜索未命中），因此无法要求统一版本来源；各项目的 `PackageReference` 可自由指定不同版本号。
- **未见私有 NuGet 源配置**：不存在 `nuget.config` / `NuGet.Config` / `NUGET_REPOSITORY` / `GOPRIVATE` 类文件。当前全部 `PackageReference` 均引用 nuget.org 公共包。
- **npm 包均为私有工作区产物**：`connector/package.json` 与 `dsh/agentdock-mcp-bundle/package.json` 皆标注 `"private": true`，不向公网 registry 发布，仅作为本机构建与测试的本地包名存在。
- **连接器运行时通过 ESM 导出契约对外暴露能力**：`connector/package.json` 的 `exports` 字段是唯一允许的外部接入点（`"."` 以及 `"./adapters/codex" | "./adapters/manual-inbox" | "./adapters/runner"`），适配器扩展需遵循此 schema，否则不会被 `import` 解析。这一约束来源于 npm `exports` 的解析器行为，而非项目自定义脚本。