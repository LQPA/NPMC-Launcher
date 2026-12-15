# NPMC Launcher 后续会话清单

更新于 2026-12-16。会话 02–10 基于本地 `56446b0` **及其未提交工作区**。每个编号可单独开一个会话。复选框表示验收进度，待验证项不代表已经发现缺陷。

## 从这里开始

**01–10 已完成， [v1.0.0-beta.3](https://github.com/LQPA/NPMC-Launcher/releases/tag/v1.0.0-beta.3) 已在 GitHub 公开预发布。** 请下载完整 Windows x64 未签名 ZIP 和同名校验文件。本地对应目录为 `dist/beta3-0c789ed/`。下文候选包为历史记录，发布哈希和 CI 结果见文末。另见[发布说明](RELEASE-1.0.0-beta.3.md)。

后续新任务可沿用以下约定。

> 请阅读 docs/TODO.md，先检查 git status 和相关代码，保留已有改动，只处理本次指定范围。完成后运行相关测试，在该节记录结果、未验证项和剩余阻碍，全部满足验收条件后再勾选。未经我明确要求，不提交、不推送、不发版。

### 已完成与保留的决定

- 下载 P0–P3 专项结束。26.4 + Fabric、并发 32 的两次本地安装，官方约 112 秒，智能约 106 秒。智能模式下资源文件的镜像请求失败 26/238，触发两次冷却，安装完成。这是单次观测，不作为速度门槛。保留官方默认、BMCLAPI、智能三种选项。
- 会话 10 工作区 Release 测试通过 655 项（App 79、Core 576）。会话 08 的 beta.3 对应源码通过 630 项（App 62、Core 568）。P3 为早期本地验证包。安装成功与进入游戏分开验收。
- 保留离线启动、启动器风格的正版提示和“下次不再提示”。不改服务器验证策略。P2P 暂停开发，继续排除在公开构建之外。
- 以当前代码及测试为准。[架构文档](architecture.md)已区分当前实现与历史实验。排查回归时可查本地 `dist/verification-p3/data/logs/launcher.log`，不要将个人日志、账号、游戏目录或构建产物提交到仓库。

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

- [x] **2026-12-15 已通过临时实例验收。** 从主窗口的 `MigrateIsolationAsync`、`DeleteInstanceAsync` 入手，修复同名覆盖和误删共享目录的风险。同步更新 [beta.3 草稿](RELEASE-1.0.0-beta.3.md)。
- 用临时目录中的实例副本准备共享存档、模组、配置、资源包及同名目标文件。验证切换版本隔离、重启、重复迁移、文件占用导致失败，以及删除测试实例对另一实例的影响。不要操作用户原实例。
- **验收** 对比迁移前后文件清单和哈希，源文件完整，目标冲突有明确处理，失败后可恢复，两个实例能分别读取预期数据。记录实测环境和未覆盖场景。

### 验证结果与复现范围

- Windows NT 10.0.26200，.NET SDK **8.0.428**。使用独立临时目录创建 A、B 两个未隔离实例，覆盖旧单根布局和便携 `data + minecraft` 布局。未读取或修改用户原实例。新增 [InstanceStorage.cs](../src/NPMC.Launcher.Infrastructure/Storage/InstanceStorage.cs) 和 [IsolationMigrationTests.cs](../tests/NPMC.Launcher.App.Tests/IsolationMigrationTests.cs)。
- 7 类目录和根目录选项、服务器列表共 13 个样本，含中文存档路径和嵌套区块文件。按相对路径及 SHA-256 比对游戏文件，排除实例清单、独立实例树和身份标记。共享版本文件保留在原处。

| 场景 | 实测结果 |
| --- | --- |
| 二次确认与重载 | 主窗口命令首次点击只预览，切换选中项取消确认。二次确认后重建路径、存储及主窗口 ViewModel，A 为 Version，B 为 None。修改 B 配置后 A 仍读到原值。缺少创建时间的旧清单也可迁移。 |
| 冲突与重复迁移 | 目标 `options.txt` 不同，停止并提示路径，源和目标文件清单及哈希不变。移走冲突文件后复制 12 个、复用同内容模组 1 个。旧实例对象再次请求迁移被拒绝，A 单独修改的存档保留。 |
| 占用与恢复 | 用 `FileShare.None` 独占共享 `level.dat`，失败后目标无残留文件，解锁重试复制 13 个。另行占用 `instances.json.tmp` 使清单写入失败，原清单逐字节不变，重试复用 13 个文件。 |
| 删除 | 删除已迁移的 A 只删独立目录，B 的共享文件清单与哈希保持一致。另测主窗口删除未隔离的 B，只移除记录，A 及共享文件保留。 |

- 执行 `dotnet build NPMC.Launcher.sln -c Release -m:1 --no-restore -t:Rebuild`，0 错误、34 条警告。执行 `dotnet test NPMC.Launcher.sln -c Release --no-build -m:1`，**601/601 通过**（App 46，含新增 7 项，Core 555），0 失败、0 跳过。专项可用 `dotnet test tests/NPMC.Launcher.App.Tests -c Release --filter FullyQualifiedName~IsolationMigrationTests`。
- 本节无剩余验收阻断。重启覆盖重新从磁盘加载，未实测关闭再启动发布版进程、图形界面交互或游戏内读档。未覆盖大存档磁盘耗尽、断电、外部进程并发改写。迁移按文件合并，目标独有文件保留，遇到同名异内容需手动备份并移走后重试。

## 会话 03 · 验证账号、离线提示与凭据迁移

- [x] **2026-12-15 已通过隔离验证。** 检查 `OfflineNotice.cs`、`OfflineNoticeWindow.axaml`、`MainWindowViewModel.Accounts.cs`、`MicrosoftAccountService.cs` 和 `CurseForgeKeyStore.cs`。保留离线启动、已有档案免提示及原有服务器验证策略。
- 在隔离配置下覆盖默认 Player、离线账号、有已保存正版档案三种情况。验证未勾选时下次仍提示，勾选后跨重启生效，关闭弹窗行为清楚，浅色和深色主题可读。
- 用测试凭据覆盖旧明文迁移、环境变量优先、解密失败和日志脱敏。用模拟响应验证微软登录、刷新、退出及无游戏所有权的处理。真实账号授权若未进行就单列说明。
- **验收** 离线启动仍可用，提示按选择显示。测试日志及导出诊断不含令牌或密钥，旧配置迁移失败不会破坏原数据。

### 验证结果与复现范围

Windows NT 10.0.26200，.NET SDK **8.0.428**，Avalonia 11.3.2。使用临时目录、虚构凭据、模拟 HTTP 响应和本机 Windows DPAPI。原有账号、发布策略和诊断相关测试先回归 25 项通过。新增 [AccountLaunchTests.cs](../tests/NPMC.Launcher.App.Tests/AccountLaunchTests.cs) 4 项、[CredentialTests.cs](../tests/NPMC.Launcher.Core.Tests/CredentialTests.cs) 7 项。主窗口测试显式传入空的初始 CurseForge 密钥，避免读取默认用户密钥文件。

| 场景 | 实测结果 |
| --- | --- |
| 离线启动与持久化 | 临时探针分 5 次启动独立进程，调用主窗口启动命令，用替身进程核对参数。取消时没有子进程，未勾选继续收到 Player，下次仍提示。离线 Alex 勾选继续后重启不提示。移除免提示标记并加入有效微软档案，选 Alex 仍不提示。4 次继续均传入 legacy 和占位令牌 0，替身正常退出。 |
| 弹窗 | 真实 Avalonia 窗口离屏渲染，分别强制 Light 和 Dark，检查正文、说明、复选框及按钮。默认不勾选。两种主题各测窗口关闭、右上角、取消、仅本次继续及勾选继续，前 3 种均返回 Cancel，已勾选也不保存。主应用仍默认深色。 |
| CurseForge | 环境变量优先，未改写旧文件。旧明文可转为 DPAPI 密文。锁住原文件让替换失败，原文保留且无临时文件残留，解锁后重试成功。无效 Base64 及不可解密的密文均保留。 |
| 微软账号 | 模拟设备码、令牌轮询、Xbox Live、XSTS、Minecraft、权益和档案。验证 DPAPI 保存、刷新轮换、替换失败保留旧值、本地退出后要求重新登录、损坏密文保留。权益为空且档案 404 时提示核对购买或订阅。档案可用但权益为空时沿用登录成功并提醒核实的行为。认证异常不回显远端错误正文。 |
| 日志和诊断 | 原命令记录会写入实际令牌，归档会原样复制日志。现由 [LogRedactor.cs](../src/NPMC.Launcher.Core/Launch/LogRedactor.cs) 处理展示命令、标准输出和错误、启动器日志、归档和 ZIP 文本。验证进程参数仍含所需令牌，逐文件检查模拟日志、崩溃报告、诊断 JSON 及 ZIP 解压内容，测试令牌和密钥均未检出，原游戏日志未改写。 |

- 执行 `dotnet build NPMC.Launcher.sln -c Release -m:1 --no-restore -t:Rebuild`，0 错误、34 条警告。执行 `dotnet test NPMC.Launcher.sln -c Release --no-build -m:1`，**612/612 通过**（App 50、Core 562），0 失败、0 跳过。专项命令如下，离屏渲染和跨进程探针为本地额外验证，不计入测试数。

```powershell
dotnet test NPMC.Launcher.sln -c Release --no-build -m:1 --filter 'FullyQualifiedName~CredentialTests|FullyQualifiedName~AccountLaunchTests|FullyQualifiedName~ReleasePolicyTests'
```

- 本节无剩余验收阻断。**未做真实微软授权、在线权益核验、远端令牌撤销或真实 CurseForge 请求**。退出只验证本地令牌删除。未验证浏览器跳转、不同 Windows 用户间迁移和实际进入游戏，游戏启动留给 04。脱敏覆盖当前游戏令牌及常见带字段名的凭据，未扫描历史日志、任意第三方编码和 Mixin 的二进制 class 文件，分享诊断前仍需检查。

## 会话 04 · 验证游戏启动、加载器与皮肤

- [x] **2026-12-15 已通过。** 先在测试副本验证 26.4 原版和 Fabric 0.20.1，从 Java 选择、进入主菜单到退出重启，检查日志归档和本地皮肤。对照 [皮肤记录](skin-compatibility.md) 更新覆盖范围。
- 有条件时补测一组已知兼容的 Quilt、Forge 或 NeoForge 实例。不要假设每个加载器都支持 26.4。沿用此前跳过 1.21.6 的决定。
- **验收** 用表格记录游戏、加载器、Java 版本、启动结果、皮肤和退出状态。只有安装日志时标为“未验证启动”。失败时提供脱敏复现步骤和针对性测试。

### 启动验证结果

Windows，SDK 8.0.428。在忽略目录 `dist/s04` 复制 verification-p3 的版本、库、资源和 Java 8，从 verification-p1 补入 Java 25。新建版本隔离实例，不复制个人账号、存档或整合包模组。临时程序调用当前 Release 的 `GameLauncher.TryLoadInstalledVersionAsync → Prepare → Start` 和 `LaunchLogSession.Create/Capture`，不指定 Java 路径。使用离线测试账号和自制 64×64 classic PNG。额外 JVM 探针检查游戏当前界面，读取本地玩家皮肤，再调用游戏退出方法。每次重启沿用同一实例。

| 游戏 | 加载器 | 自动选择的 Java | 首启及重启 | 本地皮肤 | 退出码 |
|---|---|---|---|---|---|
| 26.4 | 原版 | java-runtime-epsilon 25.0.5.1 | 两次 TitleScreen，加载遮罩已消失 | 两次返回本地 PlayerSkin，WIDE | 0 / 0 |
| 26.4 | Fabric 0.20.1 | java-runtime-epsilon 25.0.5.1 | 两次 TitleScreen，加载遮罩已消失 | 两次返回本地 PlayerSkin，WIDE | 0 / 0 |
| 1.12.2 | Forge 14.23.5.2864 | jre-legacy 1.8.0_51 | 补齐副本后两次 GuiMainMenu | 两次 getTextures 返回本地 SKIN | 0 / 0 |

- **26.4 修复。** 旧代码用含 `com.mojang:authlib:13.0.85` 的版本和自定义离线皮肤调用 `Prepare` 时，主版本上限 12 会跳过代理。用 `javap` 核对 getPackedTextures、unpackTextures 和 SkinManager.get 签名后将上限调为 13，保留 14 拒绝和 host 覆盖范围。实测六次纹理 URL 均指向回环地址且文件名匹配 PNG 的 SHA-1，26.4 皮肤缓存与源文件 SHA-256 相同。详见[皮肤记录](skin-compatibility.md)。
- **副本问题。** 首次复制排除了 natives，1.12.2 Forge 报 `no lwjgl64 in java.library.path`，退出 1。将原安装的 `versions/1.12.2/natives/*.dll` 补回副本，核对 lwjgl64.dll 哈希后连测两次通过。七次归档均有 launch.json、result.json、latest.log、命令及标准输出和错误日志，六次正常归档均含主菜单和皮肤记录。
- **回归。** Release 增量构建 0 错误、2 条 xUnit1031 警告。执行 `dotnet test NPMC.Launcher.sln -c Release --no-build -m:1`，**614/614 通过**（App 50、Core 564），0 跳过。追加筛选 `--filter 'FullyQualifiedName~SkinAgentProviderTests|FullyQualifiedName~NativeLibraryCacheTests'` 通过 23 项，覆盖 13.0.85、14.0.0 边界和本机库缓存。实机探针另计。
- **范围。** 无剩余会话 04 阻断。离线运行时在线服务出现 HTTP 401，未影响菜单、皮肤或退出。未通过启动器界面点选、未进世界目视核对角色、未测联机或原整合包，按约定跳过 1.21.6。测试副本与探针仅留本机，候选包验证留给 08。

## 会话 05 · 处理构建警告并补回归测试

- [x] **2026-12-16 已通过。** 先以干净构建重采警告。P3 测试日志曾出现 CS8618 × 26、CS8604 × 2、CA1416 × 3、CS1998 × 1、xUnit1031 × 2，增量构建数量可能不同。
- 先排查空值和初始化顺序，再看 Windows 专用调用、异步方法和 `MultiMcPackTests.cs` 中的阻塞等待。按根因修复，避免全局关闭警告或批量添加空值断言。
- **验收** 记录前后警告数量、剩余原因及测试结果。新增行为测试覆盖实际修复的边界情况。

### 重建与回归结果

Windows，.NET SDK 8.0.428。修复前后均执行 `dotnet build NPMC.Launcher.sln -c Release -m:1 --no-restore -t:Rebuild`，复用已还原依赖，6 个项目完整重建。**警告 34 → 0，错误 0 → 0**。没有关闭诊断或新增空值断言。

| 警告 | 修复前 → 后 | 原因和处理 |
|---|---|---|
| CS8618 | 26 → 0 | 构造函数已依次调用各分部类的命令初始化方法。用 `MemberNotNull` 声明并由编译器检查赋值，移除地图、导出和取消安装命令的旧空值断言。 |
| CS8604 | 2 → 0 | 内容目录可能因未选世界而为空，打开命令和可用状态共用目录判断，切换世界时通知界面。SkinPort 只复制存在且适用的皮肤文件，微软账号清理后不再写回本地缓存，无有效端口时关闭旧服务配置。 |
| CA1416 | 3 → 0 | 浏览器下载目录探测仅在 Windows 访问注册表和 Shell。其他平台回退到用户目录下的 Downloads。 |
| CS1998 | 1 → 0 | 删除世界的回调改为同步方法，保留运行中保护和二次确认。 |
| xUnit1031 | 2 → 0 | MultiMC 解包与路径越界测试改用 `async Task` 和 `await`，保留文件断言及清理。 |

- 新增 6 项用例。[WindowCommandTests](../tests/NPMC.Launcher.App.Tests/WindowCommandTests.cs) 验证构造后创建与取消账号草稿、进入和退出世界的数据包管理、两次确认删除临时存档。[SkinPortProvisionerTests](../tests/NPMC.Launcher.Core.Tests/SkinPortProvisionerTests.cs) 覆盖空路径、文件缺失、本地双份缓存、有无代理端口及切换微软账号后的清理。
- 执行 `dotnet test NPMC.Launcher.sln -c Release --no-build -m:1`，**620/620 通过**（App 52、Core 568），0 失败、0 跳过。加 `--filter 'FullyQualifiedName~WindowCommandTests|FullyQualifiedName~SkinPortProvisionerTests|FullyQualifiedName~MultiMcPackTests'` 专项 **14/14 通过**。
- 无剩余构建警告或本节阻断。VSTest 提示未设置 `VSTEST_ARTIFACTS_DIRECTORY`，使用用户临时目录，不影响测试结果。未在非 Windows 系统实测回退路径，未启动真实 SkinPort 整合包或手动操作界面。

## 会话 06 · 分批拆分主窗口与重复逻辑

- [x] **2026-12-16 已通过。** 先查 `src/NPMC.Launcher.App/ViewModels/MainWindowViewModel.cs` 与现有 Accounts、Settings、ContentViews 等分部类。第一轮只处理实例管理，第二轮单独处理启动与诊断，之后再评估 `MainWindow.axaml` 和 CLI 的 `Program.cs`。
- 每轮先列出重复逻辑和调用点，区分界面状态与可复用业务逻辑。仅在行为相同且有测试时合并。检查 `InstanceDump.cs` 的职责及调用路径后再决定是否拆分。
- **验收** 每轮独立构建和测试，验证命令绑定、属性通知、取消与异常提示。保持存储格式、CLI 参数和界面行为兼容，记录消除的具体重复点。

### 分轮改动和验证结果

Windows，SDK 8.0.428。两轮分别执行 `dotnet build NPMC.Launcher.sln -c Release --no-restore -m:1 -t:Rebuild` 和 `dotnet test NPMC.Launcher.sln -c Release --no-build -m:1`。保留原构造函数的命令初始化顺序，沿用 Accounts、Settings、ContentViews 等分部类的组织方式。

| 轮次 | 调用点与重复逻辑 | Release 重建 | 全量测试 |
|---|---|---|---|
| 1 实例管理 | [Instances](../src/NPMC.Launcher.App/ViewModels/MainWindowViewModel.Instances.cs) 管理加载、选中、搜索、收藏、排序、改名、迁移、删除和复制。拖动、恢复选中、迁移和两处安装完成后的查找共用 `FindInstance`。保留过滤后的可见列表查找和复制后精确匹配。改名、复制、删除共用启用条件。[InstanceStorage](../src/NPMC.Launcher.Infrastructure/Storage/InstanceStorage.cs) 负责目录复制，目录和文件共用日志及崩溃报告排除规则。 | 0 警告，0 错误 | **622/622**（App 54、Core 568） |
| 2 启动与诊断 | [Launch](../src/NPMC.Launcher.App/ViewModels/MainWindowViewModel.Launch.cs) 负责启动前检查、离线确认、进程和退出处理。普通及详细启动复用第一轮的实例空闲判断。[Diagnostics](../src/NPMC.Launcher.App/ViewModels/MainWindowViewModel.Diagnostics.cs) 管理诊断展示、日志读取和导出。显示和清除诊断共用 13 项属性通知，重复关闭不发通知。 | 0 警告，0 错误 | **626/626**（App 58、Core 568） |

- **异常回归。** 在临时根目录用普通文件占用 `logs/launches`，以测试版本和占位 Java 执行详细启动。修复前归档创建抛错后 `IsGameRunning` 仍为 true，无法重试。将创建归档放入启动失败处理范围后，运行状态从 true 恢复为 false，显示失败诊断并重新启用启动按钮。未执行占位程序。
- **测试。** [WindowCommandTests](../tests/NPMC.Launcher.App.Tests/WindowCommandTests.cs) 新增改名冲突、取消与属性通知，以及复制后的选中和目录过滤。[LaunchCommandTests](../tests/NPMC.Launcher.App.Tests/LaunchCommandTests.cs) 新增两种启动缺版本、离线取消及归档失败，共新增 6 项。用 [CommandTestHelper](../tests/NPMC.Launcher.App.Tests/CommandTestHelper.cs) 统一等待异步命令。以上两组与 IsolationMigrationTests、InstanceOrderTests、InstanceSearchTests、LaunchDiagnosticsTests 专项 **32/32** 通过。两轮均无失败或跳过。
- **兼容性。** 主文件 8369 → 7437 → 6860 行。对比原文件和拆出后的四个文件，353 行公开成员声明一致。静态核对 12 个 XAML 命令绑定及构造赋值，Avalonia 编译通过。`git diff --check` 通过。用独立根目录执行 CLI `instance create Smoke06 --version 26.4`、`instance list`、`instance paths Smoke06`（均带 `--root`），再用 App `--dump-instances <输出> --root <目录> --no-remember` 读到同一实例，创建后至检查结束 `instances.json` 的 SHA-256 未变。
- **拆分边界。** 本轮保留 MainWindow.axaml 的绑定和视图结构。CLI Program.cs 的启动参数、输出和退出码有独立语义，保留其入口和已有的共享服务。[InstanceDump](../src/NPMC.Launcher.App/InstanceDump.cs) 由 App Program.Main 在 Avalonia 初始化前调用，负责无窗口清单、启动计划和多种可选演练，依赖共享的视图模型及执行顺序。只验证了基础清单，暂不拆分演练分支。
- **未验证。** 未手动操作图形界面、重跑真实游戏或微软登录，未遍历所有 CLI 子命令。VSTest 仍提示使用临时目录。本节无剩余验收阻断。

## 会话 07 · 更新架构文档与自动化检查

- [x] **2026-12-16 已通过本地验收。** 更新 [架构文档](architecture.md)、[README](../README.md#build-on-windows) 和 [工具说明](../tools/README.md)，核对前端、账号、配置布局、下载策略和里程碑。将早期网络与启动实验单列，区分已接入功能与真实环境验证。
- 新增 [Windows 工作流](../.github/workflows/windows.yml)。推送、拉取请求或手动触发，在 Windows 上安装 .NET 8 SDK，按 README 构建并测试整个解决方案。仅申请仓库内容读取权限，不使用真实游戏账号，不签名、不上传发布包。

### 验证结果与复现范围

- 在 `56446b0` 及现有未提交工作区执行会话 01 的三条命令，`DOTNET_CLI_HOME` 指向仓库内 `.dotnet-home`。沙箱首次还原无法读取用户 NuGet 配置，获准在沙箱外重跑后成功。Windows 上使用 .NET SDK **8.0.428**，6 个项目 Release 构建 **0 警告、0 错误**，**626/626 通过**（App 58、Core 568），0 失败、0 跳过。
- 在仓库根运行 `dotnet .\src\NPMC.Launcher.Cli\bin\Release\net8.0-windows\npmc.dll settings show --root .\.dotnet-home\smoke07`，确认新配置默认官方源、关闭回退、并发 32、超时 600 秒。`pwsh -NoProfile -File tools/verify-commit.ps1` 返回 0，暂存区为空，未检查待提交内容。
- 检查以上三份文档及本清单的相对链接与标题锚点，官方商店链接可打开。工具目录 5 个 PowerShell 脚本语法解析通过。`git diff --check` 通过，仅有换行符提示。核对解决方案和发布脚本，P2P 继续暂停并排除在公开构建之外，已跟踪的历史设计文档未改动。
- **未验证。** 本地静态核对工作流触发条件、权限和三条命令，命令与 README 一致。未运行远端 GitHub Actions，干净检出、托管运行器还原与测试仍待首次触发，当前未提交的源码及测试也需随对应变更入库。未重编 JAR、使用真实账号、打包或签名。候选包留给会话 08，本节无剩余本地阻断。

## 会话 08 · 准备 beta.3 候选包与发布检查

> 以下为第一轮历史记录，旧包未覆盖。含会话 09、10 的最终候选包见文末。

- [x] **2026-12-16 已通过本地候选包验收。** [beta.3 说明](RELEASE-1.0.0-beta.3.md) 已更新下载、离线提示、配置与实例迁移、模组及 Forge 发布时间和已知限制。公开发布另行授权。
- Windows x64，PowerShell 7.7.0，.NET SDK 8.0.428。复用 `.dotnet-home/.nuget/packages`，执行 `./tools/publish.ps1 -NoSign -OutDir dist/verification-beta3`。首轮发现单文件发布警告 IL3000，修正 [BuildInfo](../src/NPMC.Launcher.App/BuildInfo.cs) 的开发宿主时间读取并更新脚本的便携路径提示。首轮移至 `dist/verification-beta3-pass1`，仅供排查。最终重打包无编译警告。
- 最终目录 `dist/verification-beta3/`，完整压缩包 `dist/NPMC-Launcher-1.0.0-beta.3-win-x64-unsigned.zip`（42,635,357 字节），旁附同名 `.sha256`。主程序保留 `NPMC.Launcher.App.exe` 供 `start.cmd` 调用。核对产品版本 `1.0.0-beta.3+56446b04fa8ace92412f15da3a0e4847a8d37742`、文件版本 `1.0.0.3`，窗口标题由同一产品版本去掉提交后缀生成。Authenticode 为 **NotSigned**。

### 校验结果

逐项重算并核对 `SHA256SUMS.txt`、exe 旁的校验文件及外层 ZIP 校验文件。外层 ZIP 解压后 40 个文件逐一与最终目录比对，SHA-256 全部一致。

| 文件 | SHA-256 |
|---|---|
| Windows x64 未签名 ZIP | `e623aca4aa0d8c009ead8d3ddd98391a0cc1a94933131f1a48328c7f88f71422` |
| NPMC.Launcher.App.exe | `09003cc459076621028c635b548bfdb9fc822e3b58ed75587806b9d539c282ed` |
| SOURCE.zip | `842f9c16e37fd2fd8973fe624abec7fcb3aa8c05719a6081a556e570c1ab3a6e` |
| start.cmd | `45353ac586501688055897e33e7232107c8ac72fc535f4f7268b2e4cd3401b86` |

- **材料。** 检查 [发布脚本](../tools/publish.ps1)、[源码与许可清单脚本](../tools/release-materials.ps1) 和 [第三方声明](../THIRD-PARTY-NOTICES.md)。AGPL、第三方声明和仓库 5 份许可文件哈希一致。`licenses/` 共 32 个文件，PACKAGES.txt 的 27 项与发布依赖图及 win-x64 运行时 8.0.34 一致。SOURCE.txt 标明 `56446b0` 和工作区变更。
- **源码。** 以 Git 跟踪及未忽略的新文件排除 docs、.github、.gitignore、工具说明、签名和提交检查脚本，280 个路径及逐文件哈希均与 SOURCE.zip 一致。含 8 份 Java 源码、4 个皮肤 JAR 和构建脚本。核对 JAR 条目、路径及常见凭据格式，未发现个人数据、游戏文件、密钥或 P2P 模块。保留禁用的联机入口及 CLI 拒绝逻辑。`git diff --check` 通过，仅换行符提示。
- **独立复现。** 在仓库外的新临时目录解压 SOURCE.zip，使用独立 DOTNET_CLI_HOME 和已有 NuGet 包缓存，运行会话 01 的 Release 命令。首轮 App 61/62，Core 568/568。`Archive_creation_failure_releases_the_instance_for_retry` 的运行状态通知列表意外为空。仅在临时副本加入额外诊断断言后，启动命令专项 4/4、App 10 轮均通过。重新解压未经修改的归档，6 个项目构建 **0 警告、0 错误**，**630/630 通过**（App 62、Core 568），0 跳过。[ReleasePolicyTests](../tests/NPMC.Launcher.Core.Tests/ReleasePolicyTests.cs) 专项 **5/5**，原样 App 再跑 10 轮均为 62/62。首轮原因未查明，未放宽断言。
- **首次启动。** 在全新临时目录解压外层 ZIP，预建空 `data/` 避免读回上次目录，清除子进程的 NPMC_ROOT 和 CurseForge 环境密钥，使用 `--no-remember --exercise-memory --memory-out <报告路径>`。真实 Avalonia 主窗口最小化启动，加载空实例概览，生成 `minecraft/` 和 `data/export-rules.txt`，取得 baseline 后退出码 0。未使用真实账号或启动游戏。
- **限制与发布阻断。** 工作区 `icacls` 设置 Medium 标签返回拒绝访问（5），普通临时目录解压启动已通过，未验证工作区双击或全新 Windows 环境。未手动核对界面、重编 Java、空缓存还原或重测真实登录。发布前需关注首次偶发测试失败，核对待提交新文件及远端 CI。当前为本地未签名工作区快照，未提交、推送、签名、打标签或发布。源码或签名变化后须重新打包并校验。

## 会话 09 · 可选的整合包与搜索体验改进

- [x] **2026-12-16 已通过本地验收。** 按“选择一项”的范围改进 Modrinth 详情的翻译限流回退。保留平台分类与模组更新来源规则，分别补充清空筛选和手动模组检查的回归测试。
- **交互。** 打开详情只查缓存，点击「机翻这段简介」才发请求。原文始终保留。服务限流、本地每小时配额耗尽和普通失败分别提示，失败或译文不完整时可以手动重试。切换项目清除旧提示。未增加翻译服务或后台自动重试。

### 复现与验证结果

[翻译客户端](../src/NPMC.Launcher.Infrastructure/Translation/TranslationClient.cs) 使用模拟 HTTP 响应和可控时钟验证。修复前先运行 [TranslationFallbackTests](../tests/NPMC.Launcher.Core.Tests/TranslationFallbackTests.cs) 的前四项，**4 项均复现**。修复后连同新增边界用例共 **8/8 通过**。

| 样本 | 修改前 | 修改后 |
|---|---|---|
| 四个端点先返回 503，再恢复 | 相同原文命中内存中的空值，重试仍为空 | 第 5 个请求取得译文，再次点击命中缓存 |
| 第一段成功、第二段失败 | 半截译文被内存缓存命中，按钮消失 | 显示未译完标记，可重试。完整译文可由新客户端从磁盘读回 |
| MyMemory 的第二个子请求失败 | 把第一个片段当完整结果返回 | 丢弃未完成的子段，不写入缓存 |
| 四个端点均返回 429 | Bing 网页请求未进入冷却，整体冷却状态为假 | 冷却中再点或换原文不会增加请求，模拟经过 10 分钟后同一原文可重试成功 |

- **额外边界。** 端点超时可回退，调用方主动取消立即停止。验证词典端点的两种响应结构，避免语言代码附在译文末尾。超过 6 段时标明未翻完，不缓存截断结果。
- **界面与规则。** [SearchExperienceTests](../tests/NPMC.Launcher.App.Tests/SearchExperienceTests.cs) 用固定英文简介确认限流后原文可见、可重试且切换项目清空提示。Modrinth 科技标签仍按平台定义，与其他标签取交集，点「清空选择」后所选项归零。临时 CurseForge 整合包包含自带和手动添加的两个模拟 JAR，折叠及展开时手动文件 SHA-1 均进入 Modrinth 更新请求，自带文件不进入该请求。手动文件先查 Modrinth，未匹配时才由可用的 CurseForge 补查。
- **测试稳定性。** 首次编写更新测试时缺少加载器元数据，补入测试用 Fabric 版本后，复跑发现图标识别与更新检查都查询哈希。改为等待首次后台识别，再单独断言更新请求与报告。最终 App 专项 4 项连续 10 轮通过。
- **全量验证。** Windows，SDK 8.0.428，执行 `dotnet build NPMC.Launcher.sln -c Release --no-restore -m:1 -t:Rebuild` 和 `dotnet test NPMC.Launcher.sln -c Release --no-build -m:1`。6 个项目重建 0 警告、0 错误，**642/642 通过**（App 66、Core 576），0 失败、0 跳过。VSTest 仍提示临时目录。`git diff --check` 通过，仅换行符提示。
- **边界。** 未调用真实翻译和模组平台、未目视检查界面、未清理旧版可能已写入的截断译文。科技标签的范围未细分。会话 08 的 ZIP 哈希未变，如需纳入本轮修改须重新打包并复验。无本节剩余验收阻断。

## 会话 10 · 游戏启动进度与长时间无窗口提示

- [x] **2026-12-16 已通过本地验收。** 区分「Java 进程已启动」「正在加载模组」「游戏窗口已出现」，显示已等待时间和脱敏的实时日志摘要。无法判断具体阶段时，显示最近一次可确认的进展。
- **案例** 在 verification-p3 启动 Minecraft 1.12.2 + Forge 14.23.5.2864 时，游戏窗口尚未出现，Forge 主线程进入 I18nUpdateMod 3.7.0，最后一条日志显示正在下载汉化资源包。用户手动结束进程（退出码 1），随后再次启动成功。首次等待可能与下载有关，未确认死锁。
- 长时间未出现窗口时，提供「继续等待」「查看日志」「结束进程」。识别到汉化包下载等日志时，提示模组可能正在等待网络。仅凭资源占用低或日志暂时无更新，不判定卡死，也不自动终止进程。
- **验收** 用隔离实例或模拟日志覆盖正常启动、下载等待后出现窗口、长时间无日志、用户手动结束和异常退出。窗口出现后撤销等待提示，日志摘要不泄露凭据，结束操作仅作用于本次启动的进程。手动结束与异常退出有明确区分，退出原因不明时不凭退出码 1 推断崩溃。

### 实现与交互

- [启动流程](../src/NPMC.Launcher.App/ViewModels/MainWindowViewModel.Launch.cs) 按实例关联本次 Java 进程。[进度卡片](../src/NPMC.Launcher.App/ViewModels/LaunchProgress.cs) 位于实例页签上方，每秒刷新。用单调时钟累计等待时间，显示阶段、分秒和 PID。检测到该进程的主窗口后停止计时和轮询，收起摘要、提示及操作，保留窗口出现用时。
- [GameLauncher](../src/NPMC.Launcher.Infrastructure/Launch/GameLauncher.cs) 将本次 stdout、stderr 先按启动计划脱敏，再交给 [LaunchOutput](../src/NPMC.Launcher.App/Diagnostics/LaunchOutput.cs)。摘要提取 log4j 消息，隐藏链接、命令及常见认证字段，单行最多保留 240 个字符加省略号。窗口出现前「查看日志」进入当前实例日志页，显示最近 80 行摘要。窗口出现后日志页恢复读取游戏的 latest.log。原始游戏日志仍须检查后再分享。
- **本轮采用的时间规则。** 未检测到窗口满 60 秒显示三个操作。「继续等待」推迟 60 秒再提醒，累计时间不重置。「结束进程」须在 10 秒内再次确认，切换实例、查看日志、继续等待、窗口出现或进程退出都会取消确认。仅对当前实例本次启动持有的 Process 调用 `Kill(entireProcessTree: false)`，执行前再次检查窗口和进程状态。不会自动结束进程。
- **退出归档。** [LaunchLogSession](../src/NPMC.Launcher.App/Diagnostics/LaunchLogSession.cs) 在 result.json 保留实际退出码，outcome 分为 normal、manual、unknown 和有诊断依据的 crash。仅启动器确认并成功发出结束操作时标记 manual。外部结束与原因不明的非零退出无法仅凭退出码区分。[诊断](../src/NPMC.Launcher.App/Diagnostics/LaunchDiagnostics.cs) 对无证据的退出显示「游戏已退出，原因未明」，不生成推断性的 crash.log。跳过本次启动前的旧日志和旧崩溃报告。

### 验证结果与复现范围

| 场景 | 验证结果 |
|---|---|
| 启动及窗口出现 | 模拟 Java 启动、log4j XML 模组加载消息、无关消息和窗口出现。保留最近可确认阶段，窗口出现后用时固定，按钮和网络提示消失。 |
| 1.12.2 + Forge 历史案例 | 只读回放 verification-p3 两次已归档的 stdout。两次均识别到 Minecraft-Mod-Language-Modpack.zip 下载。第一次结束时仍在等待，用其 latest.log、stderr 和退出码 1 重新分析得到「原因未明」。第二次识别到 Synchronized 后清除网络提示，原退出码 0。未改写旧归档。 |
| 静默等待及手动结束 | 模拟时钟覆盖 59 秒、60 秒、延后提醒及超过一小时无日志。零自动结束。两个模拟进程验证切换选中、二次确认过期、窗口抢先出现、结束失败和重复点击，只有目标回调被执行一次。 |
| 日志与退出 | 在临时目录运行只输出测试字符串的 Windows 子进程，经真实管道验证当前令牌、刷新令牌和 API 密钥未进入摘要。测试 80 行上限、旧日志隔离、正常退出、手动结束和未知退出。普通 OpenGL 信息和下载行不作为崩溃依据，模拟 Java 堆内存不足仍生成诊断和报告。 |
| 界面 | 在忽略目录 dist/s10 的独立副本用虚拟时间及模拟窗口状态离屏渲染 1000 × 620 布局。核对等待、确认和窗口出现三个状态，调整重复的下载提示。测试副本和截图未加入交付源码。 |

- **构建与测试。** Windows，SDK 8.0.428。执行 `dotnet build NPMC.Launcher.sln -c Release --no-restore -m:1 -t:Rebuild` 和 `dotnet test NPMC.Launcher.sln -c Release --no-build -m:1`。6 个项目重建 0 警告、0 错误，**655/655 通过**（App 79、Core 576），0 失败、0 跳过。新增 [LaunchProgressTests](../tests/NPMC.Launcher.App.Tests/LaunchProgressTests.cs) 13 项，与 LaunchCommandTests、LaunchDiagnosticsTests、AccountLaunchTests 合计 **30/30** 通过。VSTest 仍提示临时目录。`git diff --check` 通过，仅有换行符提示。
- **未验证与限制。** 未实际启动或强制结束用户游戏，窗口探测和进程结束用模拟状态及回调验证。Java 的启动画面或错误窗口也可能成为主窗口，检测到窗口不代表已进入主菜单。仅写入文件的模组消息可能无法进入实时摘要，无法识别的输出保留上一阶段。未验证真实网络或所有模组日志格式。会话 08 的 ZIP 哈希保持不变，未重打包、签名、提交或发布。本节无剩余本地验收阻断。

## beta.3 第二轮候选包 · 发布前验收

- [x] **2026-12-16 本地验收通过。** Windows x64，PowerShell 7.7.0，.NET SDK 8.0.428。包含会话 09、10 和下述测试修复。会话 08 的原包保留，`dist/beta3-rc2/` 为复现偶发失败的中间包，两者均不用于交付。
- 在工作区执行 `./tools/publish.ps1 -NoSign -OutDir dist/beta3-final/package`，补入[发布说明](RELEASE-1.0.0-beta.3.md)后压缩。最终文件为 `dist/beta3-final/NPMC-Launcher-1.0.0-beta.3-win-x64-unsigned.zip`（42,662,245 字节），旁附同名 `.sha256`。产品版本 `1.0.0-beta.3+56446b04fa8ace92412f15da3a0e4847a8d37742`，文件版本 `1.0.0.3`，Authenticode 为 NotSigned。SOURCE.txt 注明基线提交外还包含工作区改动。

| 文件 | SHA-256 |
|---|---|
| Windows x64 未签名 ZIP | `49e72bf137491a1848dd6482029c66044b0fe8b9cebad33a1d40a2be3c63a737` |
| NPMC.Launcher.App.exe | `dec38004d43e15d02ff54e04b536ffa800e503bbef42173c3f6ac073c5eb9777` |
| SOURCE.zip | `9529160ef2f1e854b92f9a7e76fd94b9611a135478cb7d6e9c5dcc0d9aa8ef24` |
| start.cmd | `45353ac586501688055897e33e7232107c8ac72fc535f4f7268b2e4cd3401b86` |

### 复测与交付核对

- **偶发失败。** 中间包第 6 轮 App 复测重现会话 08 的 `Archive_creation_failure_releases_the_instance_for_retry` 失败。诊断副本记录到状态仍为“正在准备启动 A…”时测试已读取空通知列表。后台刷新也能发出 CanExecuteChanged，旧辅助方法可能提前返回。[异步命令](../src/NPMC.Launcher.App/ViewModels/RelayCommand.cs)和[测试辅助方法](../tests/NPMC.Launcher.App.Tests/CommandTestHelper.cs)现共用可等待的执行方法，完成后检查可用状态。保留 5 秒超时和原场景断言。临时诊断副本 4 轮各额外重复 150 次，全部通过。诊断代码未打包。
- **独立构建。** 工作区 Release 重建及从最终 ZIP 解出 SOURCE.zip 在仓库外独立构建均为 6 个项目，0 警告、0 错误，各 **655/655**（App 79、Core 576），0 跳过。独立目录使用新的 DOTNET_CLI_HOME 和已有 NuGet 缓存。发布策略专项 **5/5**，SearchExperienceTests、TranslationFallbackTests、LaunchProgressTests 合计 **25/25**，未经修改的包内源码再跑 App **10 轮各 79/79**。工作区 VSTest 提示使用用户临时目录。
- **完整性。** 重算外层 ZIP、exe 旁校验文件及 SHA256SUMS.txt 所列哈希，解压后 41 个文件与打包目录逐一一致。单文件 exe 内 App、Infrastructure 和 Core 三个程序集解压后与本轮发布构建输出哈希一致。按会话 08 的排除规则核对 285 个源码路径及哈希全部一致，含 8 份 Java 源码、4 个皮肤 JAR 和构建脚本。核查路径、JAR 条目和常见凭据特征，未发现个人数据、密钥或 P2P 模块。许可与第三方声明匹配，licenses 目录 32 个文件，依赖清单 27 项与发布依赖及运行时 8.0.34 匹配。
- **启动。** 按会话 08 的空便携目录方法从最终 ZIP 解压，在同一临时目录首次及再次启动真实 Avalonia 主窗口，均取得空实例概览 baseline，退出码 0。确认生成 minecraft/ 和 data/export-rules.txt。
- **边界。** 工作区 icacls 设置 Medium 完整性标签仍被拒绝（退出码 5），临时目录解压启动通过。未验证工作区双击、全新 Windows、空缓存还原、真实账号登录、游戏进程和在线翻译，未重编 Java。未检查远端 CI。公开发布前仍需核对待提交文件及 CI，变更源码或签名后重新打包验收。本次未提交、推送、签名、打标签或发布。

## beta.3 · GitHub 预发布与最终验证

- [x] **2026-12-16 01:20（北京时间）已发布。** [GitHub 预发布页](https://github.com/LQPA/NPMC-Launcher/releases/tag/v1.0.0-beta.3) 的标签 `v1.0.0-beta.3` 已拉回核对，指向 `0c789ed7810d118c8b7769548aad293f8bd58a21`。发布记录另行提交，不移动标签。
- **提交检查。** 核对 36 个修改和 22 个新增文件，按凭据、日志与皮肤（`dbda642`）、实例迁移与翻译等基础功能（`c5457e5`）、主窗口与 App 测试（`e87c637`）、CI 与发布材料（`674f96a`）四批提交并推送 main。每批运行暂存差异检查和 tools/verify-commit.ps1，未提交构建产物、游戏目录或个人凭据。
- **首轮失败和修复。** [首轮 CI](https://github.com/LQPA/NPMC-Launcher/actions/runs/49599405593) 构建通过，App 78/79，Core 576/576。离线取消测试清理目录时 test.json 仍被占用。`2b251d1` 让测试等待选中实例后的刷新完成，[第二轮 CI](https://github.com/LQPA/NPMC-Launcher/actions/runs/49600035520) 655/655 通过。
- **日志复测。** 第二轮包在本地第 6 轮 App 复测时发现短进程退出后 nmpc-stderr.log 仍被占用。`0c789ed` 让标准输出和错误流各自在读到末尾时关闭日志，增加独占打开两个日志及核对落盘脱敏内容的断言。两个修复均单独检查、提交并推送。
- **发布依据。** [发布提交的 Windows CI](https://github.com/LQPA/NPMC-Launcher/actions/runs/49600460540) 在公开发布前通过。SDK 8.0.428，Release 构建 0 警告、0 错误，App 79/79、Core 576/576，0 跳过。从干净提交执行 `./tools/publish.ps1 -NoSign -OutDir dist/beta3-0c789ed/package`，加入发布说明后压缩。SOURCE.txt 与产品版本指向同一提交。
- **独立验收。** 核对 285 份源码、27 项依赖、32 份 licenses 文件及交付清单。ZIP 解压后 41 个文件哈希一致，临时便携目录两次启动均退出 0。复用 NuGet 缓存独立构建包内源码，0 警告、0 错误，655/655 通过，发布策略 5/5，会话 09、10 专项 25/25，App 额外连续 15 轮各 79/79。
- **发布验证。** 完整 ZIP 为 42,662,602 字节。核对 GitHub 草稿附件大小和摘要后公开为预发布，匿名回下载 ZIP 与同名 .sha256，两个文件均与本地哈希一致。仍未签名，工作区设置 Medium 标签受限，未在全新 Windows、真实账号或实际游戏中验证。

| 发布文件 | SHA-256 |
|---|---|
| [Windows x64 ZIP](https://github.com/LQPA/NPMC-Launcher/releases/download/v1.0.0-beta.3/NPMC-Launcher-1.0.0-beta.3-win-x64-unsigned.zip) | `f47bcb4b9cc2452856e529d246d1e02a6b59f32618249d78f57979f8f26f29f5` |
| NPMC.Launcher.App.exe | `99a033c7b17ee3dcf2740b93f95573c48b4f02c9280ffd44492bd78ec5efed36` |
| SOURCE.zip | `4b152fa83025419a611727deceaf29ccb73c88a98095145908b5c1d12fe4e703` |
