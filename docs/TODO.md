# NPMC Launcher 后续会话清单

更新于 2026-12-15。基于本地 `main` 的 `96bd3a4` **及其未提交工作区**。每个编号可单独开一个会话。复选框表示验收进度，待验证项不代表已经发现缺陷。

## 从这里开始

**01 已通过**，接下来做 **02–04**。若目标是尽快发布，完成这些验证并处理阻断问题后即可做 **08**。**05–07** 是维护工作，可另排时间，**09** 为可选体验改进。02、03、05、06 都可能改到主窗口，避免同时编辑同一份工作区。

复制下面这段到新会话，替换编号即可。

> 请阅读 docs/TODO.md，执行会话 02。先检查 git status 和相关代码，保留已有改动，只处理该会话范围。完成后运行相关测试，在该节记录结果、未验证项和剩余阻碍，全部满足验收条件后再勾选。未经我明确要求，不提交、不推送、不发版。

### 已完成与保留的决定

- 下载 P0–P3 专项结束。26.4 + Fabric、并发 32 的两次本地安装，官方约 112 秒，智能约 106 秒。智能模式下资源文件的镜像请求失败 26/238，触发两次冷却，安装完成。这是单次观测，不作为速度门槛。保留官方默认、BMCLAPI、智能三种选项。
- 上次 .NET 8 Release 测试通过 594 项（App 39、Core 555）。P3 为本地未签名验证包。安装成功与进入游戏分开验收。
- 保留离线启动、启动器风格的正版提示和“下次不再提示”。不改服务器验证策略。P2P 暂停开发，继续排除在公开构建之外。
- 以当前代码及测试为准。[架构文档](architecture.md)中的部分里程碑已过期。排查回归时可查本地 `dist/verification-p3/data/logs/launcher.log`，不要将个人日志、账号、游戏目录或构建产物提交到仓库。

## 会话 01 · 确认可复现的构建基线

- [x] **2026-12-15 已通过。** 检查 `git status --short`、`git diff --check` 和忽略规则。核对解决方案、SDK 配置、下载器新增类、离线弹窗、许可证、测试和发布脚本。
- 对照 [构建说明](../README.md#build-on-windows) 在独立目录验证拟交付源码，列出遗漏和按功能分组的提交建议。不要清理原工作区或将整个目录直接打包。
- **验收** 独立目录使用 8.0 SDK，Release 构建和测试通过，记录 SDK、测试数和警告。新会话能从清单找到所需文件，未混入密钥、实例和缓存。

```powershell
dotnet --version
dotnet build NPMC.Launcher.sln -c Release -m:1
dotnet test NPMC.Launcher.sln -c Release --no-build -m:1
```

### 验证结果与复现范围

- Windows，基于 `96bd3a4` 的工作区。用 `git status --short -uall` 展开后有 30 个已修改、25 个未跟踪文件，无暂存改动。`git diff --check` 返回 0，仅提示 `.gitignore` 下次由 Git 写入时 LF 将转为 CRLF。
- 从 `git ls-files -co --exclude-standard` 的 275 个路径中排除 `docs/`、`.gitignore`、`tools/README.md`、`tools/sign-local.ps1` 和 `tools/verify-commit.ps1`。按相对路径复制工作区实际内容到新建的临时源码目录，逐文件比对 SHA-256。共 264 个文件（根目录 8、licenses 5、src 171、tests 68、tools 12），与 [release-materials.ps1](../tools/release-materials.ps1) 的 `$inputs` 路径集合一致。保留 4 个皮肤 JAR 和 8 个 Java 源文件。
- 核对路径、JAR 条目及常见密钥格式，未发现私钥、真实令牌、账号数据、游戏实例、缓存、旧构建输出或 P2P 文件。根目录数据忽略规则不影响源码中的 Instances 和 Runtime。`git ls-files -ci --exclude-standard` 发现 `docs/p2p/DESIGN-OUTLINE.md` 仍受跟踪，已从副本排除，原文件未动。
- 在副本根目录执行上方三条命令，`DOTNET_CLI_HOME` 指向源码外的新临时目录，`NUGET_PACKAGES` 复用原工作区的 `.dotnet-home/.nuget/packages`。SDK **8.0.428**，Release 构建 6 个项目，0 错误、34 条警告（CS8618 × 26、CS8604 × 2、CA1416 × 3、CS1998 × 1、xUnit1031 × 2）。**594/594 通过**（App 39、Core 555），0 失败、0 跳过。
- 本会话无构建阻断。未验证空 NuGet 缓存还原、JAR 重编、实际发布包及其 SOURCE.zip 解压构建。警告留给 05，打包验收留给 08。

### 遗漏风险与建议提交顺序

只复制已跟踪文件会漏掉下表 **24 个新增交付文件**。另一个未跟踪文件是本清单 `docs/TODO.md`，可单独作为交接文档处理。下表路径中 App、Cli、Core、Infrastructure 对应 `src/NPMC.Launcher.*`，测试位于 `tests/NPMC.Launcher.Core.Tests/`。共享文件按改动块拆分，尤其是 `Program.cs`、主窗口、各 ViewModel 和 README。尚未暂存或提交。

| 分组 | 必须补入的未跟踪文件 | 一并核对的已有改动 |
| --- | --- | --- |
| 1. 构建与移除 P2P 引用（2） | `NPMC.Launcher.sln`、`global.json` | `.gitignore` 放行解决方案，Cli 项目与 Program、App 启动和主窗口移除相关入口，App 项目依赖更新 |
| 2. 下载与安装（10） | Infrastructure 下 `Http/{AdaptiveRequestGate,GameDownloadSession,HttpFileDownloader.Ranges,SmartSourcePolicy,TransferCounters}.cs`、`Minecraft/{InstallMonitor,LoaderProfileInstaller}.cs`，测试 `{DownloadOptimization,GameDownload,InstallMonitor}Tests.cs` | Infrastructure 项目测试可见性、下载器、各安装器、Core 的 MirrorRouter 和 LauncherSettings、SettingsTests、CLI 与界面设置及进度 |
| 3. 离线提示与凭据（5） | App 的 `OfflineNoticeWindow.axaml` 及 `.axaml.cs`，Infrastructure 的 `Accounts/OfflineNotice.cs`、`CurseForge/CurseForgeKeyStore.cs`，测试 `ReleasePolicyTests.cs` | 弹窗样式和启动流程、账号与整合包设置、MicrosoftAccountService、CurseForgeClient |
| 4. 发布材料（7） | `THIRD-PARTY-NOTICES.md`、`licenses/{ASM,Avalonia,DBus,Inter,MicroCom}.txt`、`tools/release-materials.ps1` | 保留根目录 LICENSE，配套更新 tools 下的 publish.ps1、skin-agent/build.ps1 及两份 README。MrpackExporter 的重复 using 清理可另交 |

## 会话 02 · 验证实例隔离迁移与数据保留

- [ ] **发布前验证。** [beta.3 草稿](RELEASE-1.0.0-beta.3.md)标注迁移只做过逻辑验证。从 `MainWindowViewModel.cs` 的 `MigrateIsolationAsync`、`DeleteInstanceAsync` 入手，先确认现状。
- 用临时目录中的实例副本准备共享存档、模组、配置、资源包及同名目标文件。验证切换版本隔离、重启、重复迁移、文件占用导致失败，以及删除测试实例对另一实例的影响。不要操作用户原实例。
- **验收** 对比迁移前后文件清单和哈希，源文件完整，目标冲突有明确处理，失败后可恢复，两个实例能分别读取预期数据。记录实测环境和未覆盖场景。

## 会话 03 · 验证账号、离线提示与凭据迁移

- [ ] **发布前验证。** 从 `OfflineNotice.cs`、`OfflineNoticeWindow.axaml`、`MainWindowViewModel.Accounts.cs`、`MicrosoftAccountService.cs` 和 `CurseForgeKeyStore.cs` 入手。已有实现先做回归。
- 在隔离配置下覆盖默认 Player、离线账号、有已保存正版档案三种情况。验证未勾选时下次仍提示，勾选后跨重启生效，关闭弹窗行为清楚，浅色和深色主题可读。
- 用测试凭据覆盖旧明文迁移、环境变量优先、解密失败和日志脱敏。用模拟响应验证微软登录、刷新、退出及无游戏所有权的处理。真实账号授权若未进行就单列说明。
- **验收** 离线启动仍可用，提示按选择显示。测试日志及导出诊断不含令牌或密钥，旧配置迁移失败不会破坏原数据。

## 会话 04 · 验证游戏启动、加载器与皮肤

- [ ] **发布前验证。** 先在测试副本验证 26.4 原版和 Fabric 0.20.1，从 Java 选择、进入主菜单到退出重启，检查日志归档和本地皮肤。对照 [皮肤记录](skin-compatibility.md) 更新覆盖范围。
- 有条件时补测一组已知兼容的 Quilt、Forge 或 NeoForge 实例。不要假设每个加载器都支持 26.4。沿用此前跳过 1.21.6 的决定。
- **验收** 用表格记录游戏、加载器、Java 版本、启动结果、皮肤和退出状态。只有安装日志时标为“未验证启动”。失败时提供脱敏复现步骤和针对性测试。

## 会话 05 · 处理构建警告并补回归测试

- [ ] **维护。** 先以干净构建重采警告。P3 测试日志曾出现 CS8618 × 26、CS8604 × 2、CA1416 × 3、CS1998 × 1、xUnit1031 × 2，增量构建数量可能不同。
- 先排查空值和初始化顺序，再看 Windows 专用调用、异步方法和 `MultiMcPackTests.cs` 中的阻塞等待。按根因修复，避免全局关闭警告或批量添加空值断言。
- **验收** 记录前后警告数量、剩余原因及测试结果。新增行为测试覆盖实际修复的边界情况。

## 会话 06 · 分批拆分主窗口与重复逻辑

- [ ] **维护，可再拆会话。** 先查 `src/NPMC.Launcher.App/ViewModels/MainWindowViewModel.cs` 与现有 Accounts、Settings、ContentViews 等分部类。第一轮只处理实例管理，第二轮单独处理启动与诊断，之后再评估 `MainWindow.axaml` 和 CLI 的 `Program.cs`。
- 每轮先列出重复逻辑和调用点，区分界面状态与可复用业务逻辑。仅在行为相同且有测试时合并。检查 `InstanceDump.cs` 的职责及调用路径后再决定是否拆分。
- **验收** 每轮独立构建和测试，验证命令绑定、属性通知、取消与异常提示。保持存储格式、CLI 参数和界面行为兼容，记录消除的具体重复点。

## 会话 07 · 更新架构文档与自动化检查

- [ ] **维护。** 更新 [architecture.md](architecture.md) 中前端、账号、配置、下载和里程碑的旧状态，区分历史实验与当前实现。核对 README、工具说明及 P2P 暂停状态。
- 仓库当前未见 `.github/workflows`。可单独增加 Windows + .NET 8 构建和测试工作流，覆盖 App 和 Core，默认不签名、不上传发布包、不使用真实账号。
- **验收** 文档命令在本地能执行，链接有效。若新增工作流，记录本地验证与尚未运行的远端检查。

## 会话 08 · 准备 beta.3 候选包与发布检查

- [ ] **依赖 01–04 的验证结果。** 当前 App 项目版本仍为 `1.0.0-beta.2`，[beta.3 说明](RELEASE-1.0.0-beta.3.md)仍是草稿。先确认目标版本，再统一项目版本、界面、更新说明和产物命名。补充下载优化、离线提示、配置迁移及已知限制。
- 检查 `tools/publish.ps1`、`tools/release-materials.ps1`、[第三方声明](../THIRD-PARTY-NOTICES.md)和 `ReleasePolicyTests.cs`。用 PowerShell 7 执行 `./tools/publish.ps1 -NoSign -OutDir dist/verification-beta3`，选择未被占用的新目录。
- **验收** 重新计算 SHA256，核对许可证、第三方材料、`SOURCE.txt`、`SOURCE.zip` 和 Java 构建所需文件。解压源码独立构建并测试，确认没有个人数据或 P2P 模块，验证候选包首次启动。记录未签名状态及发布阻断项。签名、打标签和公开发布另行授权。

## 会话 09 · 可选的整合包与搜索体验改进

- [ ] **按需选择一项。** 复核 beta.3 草稿列出的翻译限流回退、搜索类别过宽、整合包自带模组与手动添加模组的更新来源差异。先确认当前行为是否仍存在，再决定产品规则。
- **验收** 用固定样本或模拟响应复现，记录改动前后结果。翻译失败仍能看到原文，分类过滤可清除，更新检查不漏掉手动添加的模组。
