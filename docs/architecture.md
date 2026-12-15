# NPMC Launcher 架构

面向 Windows 的非官方 Minecraft Java 版启动器，使用 C#、.NET 8 和 Avalonia 11。本文以 2026-12-16 工作区为准。构建步骤见 [README](../README.md#build-on-windows)，分项验收和未验证项见 [会话清单](TODO.md)。

## 1. 目标与边界

启动器根据版本元数据安装游戏，管理实例、账号和内容，生成启动计划并跟踪 Java 进程。分发材料包含启动器、许可与对应源码，不含游戏本体或个人数据。离线模式保留，服务器的在线验证策略不变。P2P 暂停开发，未纳入解决方案和公开构建。

## 2. 分层与入口

| 工程 | 主要职责 |
|---|---|
| [App](../src/NPMC.Launcher.App/) | Avalonia 桌面入口。`MainWindow.axaml` 使用编译绑定，窗口负责对话框和交互，视图模型维护命令、选中状态与属性通知。 |
| [Cli](../src/NPMC.Launcher.Cli/Program.cs) | `npmc` 解析参数，执行安装、实例管理、账号、启动与诊断命令，独立处理输出和退出码。 |
| [Core](../src/NPMC.Launcher.Core/) | 版本模型、规则、路径、实例与账号目录、启动计划。 |
| [Infrastructure](../src/NPMC.Launcher.Infrastructure/) | HTTP、安装器、运行时、Modrinth、CurseForge、整合包、认证、持久化及进程管理。 |

App 与 CLI 都通过 Infrastructure 使用 Core 能力。[主窗口视图模型](../src/NPMC.Launcher.App/ViewModels/) 的构造函数初始化命令。`Instances` 负责实例操作，`Accounts` 与 `Settings` 管理账号和设置，`ContentViews` 等分部类管理内容，`Launch` 处理启动和退出，`Diagnostics` 展示并导出诊断。目录复制规则由 `InstanceStorage` 实现。

[App 测试](../tests/NPMC.Launcher.App.Tests/) 覆盖视图模型与命令，[Core 测试](../tests/NPMC.Launcher.Core.Tests/) 也覆盖基础设施及发布规则。[Windows 工作流](../.github/workflows/windows.yml) 对整个解决方案执行 Release 构建和测试。真实登录、进入游戏与候选包启动需单独验收。

## 3. 核心域模型

```
VersionJson      id, type, mainClass, inheritsFrom, assets, assetIndex,
                 downloads{client}, libraries[], arguments{game[],jvm[]},
                 minecraftArguments, javaVersion{component,majorVersion},
                 logging{client{argument,file}}, minimumLauncherVersion

Library          name, downloads{artifact,classifiers}, rules[], natives{}

ArgumentEntry    rules?[], values[]      // 字符串或 {rules,value} 多态

Rule             action, os{name,arch,version}, features{}

LaunchContext    playerName, uuid, accessToken, clientId, xuid, userType,
                 launcherName, launcherVersion, width, height

LaunchPlan       javaPath, workingDirectory, mainClass, jvmArguments[], gameArguments[]

RuntimeComponent name, platform, version, manifestUrl, manifestSha1, manifestSize
```

---

## 4. 历史实验（2026 年 10 月）

以下记录保留当时的元数据、网络环境和设计推论。耗时与重定向只代表当次观测，现行下载策略见第 5 节。
### 4.1 1.20.1 元数据【实测】

| 项 | 值 |
|---|---|
| libraries 总数 | 88 |
| Windows x64 按 rules 生效 | **64** |
| classpath 条目 | **65**（64 库 + client.jar） |
| 缺 `downloads.artifact` 的库 | **0**（原版不需要 maven 兜底） |
| 含 `natives` 字段的库 | **0**（现代版本无需解压 natives） |
| client.jar | 21.96 MB |
| libraries 体积 | 58.06 MB |
| assetIndex 对象数 | **3598**，621.54 MB |
| 一次完整安装 | **约 701.55 MB** |
| javaVersion | major **17**，component `java-runtime-gamma` |
| mainClass | `net.minecraft.client.main.Main` |

### 4.2 参数展开基准【实测】

| 项 | 值 |
|---|---|
| JVM 参数（含 -Xms/-Xmx/log4j） | **12** |
| 游戏参数 | **26** |
| 未解析占位符 | **0** |

命中与排除（已验证）：
- `-XX:HeapDumpPath=...`（`os.name=windows` 命中）✅
- `-XstartOnFirstThread`（`os.name=osx`）正确排除 ✅
- `-Xss1M`（`os.arch=x86`）正确排除 ✅
- `--width 1280 --height 720` 仅在 `has_custom_resolution` feature 为真时出现 ✅
- `--demo` 与 quickPlay 系列正确排除 ✅

### 4.3 Java 运行时【实测】

| 项 | 值 |
|---|---|
| 清单入口 | `launchermeta.mojang.com/v1/products/java-runtime/<hash>/all.json` |
| 清单结构 | `all[platform][component][0]` → `{manifest{url,sha1,size}, version{name}}` |
| windows-x64 组件 | `jre-legacy`(8) / `java-runtime-alpha`(16) / `-beta`(17) / `-gamma`(17) / `-delta`(21) / `-epsilon`(25) |
| gamma 体量 | **486 条目 = 403 file + 83 directory + 0 link**，**86.9 MB** |
| delta 体量 | 484 条目 / 94.5 MB |
| 串行下载耗时 | **116.9 秒**（≈3.4 文件/秒）→ 必须并发 |
| 可迁移性 | **通过**：移到带空格与中文的路径后仍可运行 |
| 入口 | `<root>\runtime\<component>\bin\java.exe`（仅 38.5 KB，是 stub） |

**三个必须遵守的结论：**
1. `bin\java.exe` 是 stub，真正的 JVM 在同目录 `bin\server\jvm.dll` → **必须整包安装、整包迁移**
2. 进度必须按**字节**统计（`legal\` 下 150+ 个几 KB 文件会让"文件数进度"假性卡死）
3. `legal\` 目录是 GPLv2+CE 分发要求的许可证文本，**不要为了减体积删掉**

### 4.4 下载源【实测】

| 源 | 形态 | 关键结论 |
|---|---|---|
| Mojang 官方 | 直连静态文件 | 支持 Range（206） |
| **BMCLAPI** | **302 重定向链 + 签名 URL** | 不能当字符串替换用 |
| Modrinth | 直连 JSON | 免 key，字段完备 |
| CurseForge | 直连 JSON | **必须申请 apiKey**（无 key 返回 403） |
| Fabric meta | 直连 JSON | 免 key，直接给 mainClass 与库清单 |

BMCLAPI 拓扑（实测）：

```
/mc/game/version_manifest_v2.json → 302 签名节点(bmclapiN.*.sld.tw / .hurtmc.com)
/version/<id>/json                → 302 /v1/packages/<sha1>/<id>.json → 签名节点
/maven/<path> ＝ /libraries/<path> → 302 mirrors.cernet.edu.cn/bmclapi/<path>
                                     → 302 mirror.nju.edu.cn/... （CERNET 负载均衡）
/assets/<前2位>/<hash>            → 302 签名节点
/v1/packages/<sha1>/<file>        → 302 签名节点（assetIndex 可走这里）
/v1/objects/<sha1>/client.jar     → 302 piston-data.mojang.com（回源官方）
/v1/objects/<sha1>/client-1.12.xml→ 404（log4j 配置必须走官方！）
```

### 4.4.1 实测补充（2026-10，`npmc mirror test` 采集）

| 资源 | BMCLAPI 行为 | 结论 |
|---|---|---|
| 版本清单 | 1 跳 302 → `bmclapiN.sakura.sld.tw` | 可用 |
| 版本 JSON | 1～2 跳 → 签名节点 → 有时再跳 S3 预签名 | 可用但不稳定 |
| client.jar | 1 跳 302 → **`piston-data.mojang.com`** | **走镜像零收益**，只多一次往返 |
| 库 | 1 跳 302 → 志愿者节点（`*.openbmclapi.933.moe:4000` 等） | 可用 |
| assetIndex | 1 跳 302 → 签名节点 | 可用 |
| 资源对象 | 1 跳 302 → 签名节点 | 可用 |
| log4j 配置 | — | **404，必须官方** |

由此新增四条约束：

1. **分发节点每次不同**（`bmclapi1/2/6/17/19/24.sakura.sld.tw`、`openbmclapi.933.moe`、`minio.*.xyz`），
   且 URL 带 `?name=&s=&e=` 签名与过期时间 → **最终地址绝不可缓存**，每次都要从入口重新解析。
2. **`client.jar` 必须直连官方**：镜像只是把它 302 回 `piston-data`，反而多一跳。
3. **Range 支持因节点而异**：实测有节点对同名请求返回 `200` 而非 `206` →
   断点续传必须能容忍"服务端不支持 Range，退回整包重下"。
4. **镜像节点偶发 TLS 握手失败**：全新安装 1.20.1 时，66 个可镜像文件里有 **4～7 个
   （约 6%～11%）** 首次请求报 `The SSL connection could not be established`。
   同一文件重试或退回官方即可成功。**没有候选回退的镜像实现会随机装坏** ——
   这也是 `HttpFileDownloader.EnsureFromAsync` 存在的直接原因；
   `npmc install` 会打印"镜像 N / 官方 M"和逐条回退记录。
4. **代理环境会干扰判断**：本机挂 TUN 时 DNS 会返回 `198.18.0.0/15` 的 fake-IP，
   但这**只说明 TUN 接管了 DNS**，不代表流量走代理 —— DIRECT 规则下 DNS 依然返回假地址
   （`fake-ip-filter` 才影响 DNS 答案，规则只影响走向）。
   判断规则是否生效要看实测延迟，或代理软件的连接日志。`npmc doctor` 会同时打印
   "系统解析（可能是 fake-IP）"与"公共 DoH 解析（真实 A 记录）"以便对照。

## 5. 下载子系统

[HTTP 实现](../src/NPMC.Launcher.Infrastructure/Http/) 按一次游戏安装组织请求。

1. `GameDownloadSession` 让客户端、库、日志配置和资源索引共享请求额度。资源对象等待索引。`AdaptiveRequestGate` 在 429、503 或短时连续网络错误后降低并发，成功后逐步恢复。
2. 新配置默认官方源，允许选择 BMCLAPI 或智能模式，失败回退单独配置。智能模式下元数据走官方，`SmartSourcePolicy` 对需要下载且有哈希的文件按主机探测，结合实际传输结果选择来源，失败时冷却。可选本地复用要求 SHA-1 匹配。
3. `HttpFileDownloader` 使用临时文件，按预期哈希校验后替换目标。游戏文件跨候选源最多尝试三次，取消会停止重试。已知大小和 SHA-1 的合格大文件可分片，单文件最多占四个请求名额。`cache/tmp/ranges` 保存已完成分片，不支持 Range 时回退整文件下载。
4. `TransferCounters` 记录传输量，失败尝试读到的正文也计入。缓存命中、探测和外部安装器流量不计入。阈值和统计口径见 [下载说明](../README.md#download-performance)。

## 6. 启动流水线

安装阶段负责准备版本、依赖和运行时。启动时根据实例布局和版本继承关系确定游戏目录与客户端，解析 Java、内存和账号，按规则筛选库并展开参数。[启动计划](../src/NPMC.Launcher.Core/Launch/LaunchPlan.cs) 与 [进程执行](../src/NPMC.Launcher.Infrastructure/Launch/GameLauncher.cs) 分离。App 可归档启动日志、显示失败诊断，进程退出后恢复界面状态。安装成功与实际进入游戏分开记录。

### rules 求值语义（最容易写错的地方）

1. 无 rules（null 或空数组）→ **允许**
2. 有 rules → 从 `false` 开始
3. 按数组顺序逐条判断，命中的条目把结果**覆盖**为 `action == "allow"`
   —— 后续命中优先，不是 allow 简单压过 disallow
4. `os.version` 是**正则**（`^10\.` 匹配 `10.0`），不是等值比较
5. `features` 里为 `true` 的键必须被 FeatureSet 启用

### 常用占位符

`${auth_player_name}` `${version_name}` `${game_directory}` `${assets_root}`
`${assets_index_name}` `${auth_uuid}` `${auth_access_token}` `${clientid}`
`${auth_xuid}` `${user_type}` `${version_type}` `${natives_directory}`
`${launcher_name}` `${launcher_version}` `${classpath}` `${classpath_separator}`
`${library_directory}` `${resolution_width}` `${resolution_height}`
`${quickPlayPath}` `${quickPlaySingleplayer}` `${quickPlayMultiplayer}` `${quickPlayRealms}`

> 每次组装完都应做一次残留检查（`FindUnresolvedPlaceholders`），有残留即视为 bug。
>
> **Forge 1.17+ 会用 `${library_directory}` 与 `${classpath_separator}`**（拼 `-p` 模块路径和
> `-DignoreList`）。这两个占位符 2026-10-26 才真正在 `ArgumentBuilder.CreateDefault` 里设上 ——
> 在那之前文档列了、代码没设，表现是 Forge 装好了也起不来（JVM 收到字面量 `${...}`）。

### 进程参数传递示意

```csharp
var psi = new ProcessStartInfo(javaPath)
{
    WorkingDirectory = gameDir,
    UseShellExecute = false,
    RedirectStandardOutput = true,
    RedirectStandardError = true,
    StandardOutputEncoding = Encoding.UTF8,   // 否则中文日志乱码
    StandardErrorEncoding = Encoding.UTF8,
};
foreach (var a in plan.ToProcessArguments()) psi.ArgumentList.Add(a);
```

---

## 7. 实例与隔离（已实现）

三级隔离，**默认「版本隔离」**：

| 级别 | gameDir | mods / 资源包 / 光影 / 存档 | versions / libraries / assets |
|---|---|---|---|
| 无隔离 `None` | 游戏根目录 | 共享 | 共享 |
| **版本隔离 `Version`（默认）** | `instances\<Id>\` | **独立** | 共享 |
| 完全隔离 `Full` | `instances\<Id>\` | 独立 | **独立** |

### 实现结构

| 文件 | 职责 |
|---|---|
| `Core/Instances/LauncherInstance.cs` | 实例模型 + `IsolationLevel` + `InstanceSettings` |
| `Core/Instances/InstanceId.cs` | 显示名 → 目录名（保留中文，只替换非法字符）、同名去重、合法性校验 |
| `Core/Instances/InstanceLayout.cs` | 由实例推导全部路径：`GameDirectory` / `SharedRoot` / 各子目录 |
| `Core/Instances/InstanceCatalog.cs` | 增删改查 + 校验（纯逻辑，无 I/O） |
| `Core/Abstractions/IInstanceStore.cs` | 持久化抽象（Core 不关心落盘格式） |
| `Infrastructure/Storage/JsonInstanceStore.cs` | JSON 落盘，枚举与中文都保持可读 |
| `Infrastructure/Storage/AtomicFile.cs` | 临时文件 + rename 的原子写入 |

### 关键设计点
- `Root` 放配置和日志，`GameRoot` 放 runtime、instances，`SharedRoot` 放 versions、libraries、assets。完全隔离只把 `SharedRoot` 指向实例目录。
- `OwnsGameDirectory` 决定能否删除游戏目录。无隔离实例共享游戏根，移除记录时必须保留共享文件。
- 从无隔离迁移到版本隔离时，主窗口先预览再确认。复制保留共享源，相同内容复用，冲突停止。详见 [迁移测试](../tests/NPMC.Launcher.App.Tests/IsolationMigrationTests.cs)。
- **`instances.json` 可手改**：缩进 + 枚举写成字符串 + 中文不转义（`UnsafeRelaxedJsonEscaping`）。
- **列表顺序 = `SortIndex` → 名称**：`SortIndex` 由界面拖动写入（0..n-1），旧数据全为 0 时
  按名称排序。
- **Id 就是实例目录名**：改名会同时改显示名与目录（`InstanceCatalog.Relocate` +
  `Directory.Move`，失败回滚）；纯改显示名的旧行为已废弃，旧数据里"名字与目录不一致"的实例，
  再保存一次同名即可把目录同步过去。
- **目录里的 `.nmpc-instance.json` 是身份标记**：`InstanceReconciler` 用它把
  "用户在资源管理器里改的文件夹名"反向同步成实例 Id / 显示名（应用启动与 CLI `instance`
  命令都会先对账）；没有标记、又不在列表里的目录只报告"未纳管"，不会自动收编。

### 目录访问入口

`mods` / `resourcepacks` / `shaderpacks` / `saves` / `config` / `logs` / `crash-reports`
全部由 `InstanceLayout` 推导，UI 侧「打开文件夹」直接取这些属性。


## 8. 设置与持久化

[LauncherSettings](../src/NPMC.Launcher.Core/Settings/LauncherSettings.cs) 定义全局默认值。[存储层](../src/NPMC.Launcher.Infrastructure/Storage/) 使用 JSON 存储和临时文件替换。以下路径相对 `Root`。

| 文件 | 内容 |
|---|---|
| `settings.json` | 下载源、回退、并发、复用目录、代理、超时、默认账号、Java、内存和隔离等。新配置并发 32，可设 1–64。下载设置在下次安装时使用，代理和超时更改需重启。 |
| `instances.json` | 实例 ID、显示名、排序、版本、隔离与实例设置。可分别指定 Java、内存、窗口和额外 JVM 参数。 |
| `accounts.json` | 账号档案，令牌另存。 |

## 9. 账号与皮肤

- 离线账号或默认 Player 可离线启动。没有已保存的微软游戏档案时，App 和 CLI 按同一数据根的偏好显示正版提示。勾选“下次不再提示”并继续才保存，取消或关闭不会保存。已有档案免提示不能证明当前权益。
- [微软登录](../src/NPMC.Launcher.Infrastructure/Auth/) 使用设备码授权，依次获取 Xbox Live、XSTS 和 Minecraft 会话，检查权益并读取档案。账号页支持登录和取消。刷新令牌由 [MicrosoftTokenStore](../src/NPMC.Launcher.Infrastructure/Accounts/MicrosoftTokenStore.cs) 使用当前 Windows 用户的 DPAPI 加密，保存在 `microsoft-tokens/<账号 ID>.bin`。复制文件到另一用户环境后可能需要重新登录。
- CurseForge 优先读取 `CURSEFORGE_API_KEY`，命中时保留原文件。否则读取 `%APPDATA%\NPMC-Launcher\curseforge.key`，旧明文密钥在读取时迁移至 DPAPI。分享日志前仍要检查脱敏结果。
- 微软账号使用在线档案，离线皮肤按版本选择兼容方案。四个内嵌 JAR 的构建依赖见 README，实测范围见 [皮肤兼容性](skin-compatibility.md)。

**历史记录。** 2026-10-27 的设备码探针曾跑通至游戏档案，早期审批问题已解除。会话 03 用模拟响应和测试凭据验收登录、刷新与本地退出，未重做真实授权。

## 10. 数据根与便携布局

[App](../src/NPMC.Launcher.App/App.axaml.cs) 通过 [LauncherRoot](../src/NPMC.Launcher.App/LauncherRoot.cs) 解析目录，再由 [LauncherPaths](../src/NPMC.Launcher.Core/Paths/LauncherPaths.cs) 决定布局。

| 入口 | 路径选择与布局 |
|---|---|
| 主窗口显式指定 | `--root` 优先于 `NPMC_ROOT`。三个根均指向指定目录。`--no-remember` 可阻止写入 `%APPDATA%\NPMC-Launcher\last-root.txt`。 |
| 主窗口未指定 | exe 旁已有 data 或 minecraft 时优先用 exe 目录，否则用仍存在的记忆目录，最后回到 exe 目录。新布局为 `data/` 存配置、缓存和日志，`minecraft/` 存游戏文件。发现旧布局标记（如顶层 settings.json 或 instances）时沿用单根，不自动搬迁。 |
| CLI | `--root` 或 CLI 程序所在目录，使用单根。与主窗口共用测试数据时，两边显式指定相同的单根目录。 |
| App 无窗口清单 | [InstanceDump](../src/NPMC.Launcher.App/InstanceDump.cs) 在 Avalonia 初始化前执行，解析根后调用 `Portable`，同样识别旧布局。 |

## 11. 历史环境问题与排查线索

早期受限工作区出现过并行构建失败、VSTest 无法打开父进程和临时目录不可写。当前入口使用 `Directory.Build.rsp` 和 README 的串行命令。首次还原需能读取 NuGet 配置并获取依赖。提交前核对忽略规则，游戏数据目录应锚定仓库根，避免误排除源码中的 Instances 和 Runtime。

本机曾遇到低完整性目录中的 apphost 无法打开资源管理器、Java 无法写入 Fabric 缓存。开发启动与单文件解包见 [工具说明](../tools/README.md)。下方附录保存当时的排查过程。

## 12. 里程碑与验证边界

| 阶段 | 当前实现 |
|---|---|
| M0–M2 | 启动计划、Java 运行时、原版安装、桌面启动和日志、下载源与窗口设置均已接入。下载 P0–P3 已完成。 |
| M3 | 实例管理、三级隔离和共享数据迁移已实现。会话 02 在临时目录验证冲突和恢复。 |
| M4 | Modrinth 搜索、依赖安装和用户提供密钥的 CurseForge 接入已实现。 |
| M5 | 微软账号与离线账号均已接入，验证边界见第 9 节。 |
| M6 | 支持 Fabric、Quilt、Forge 和 NeoForge 安装。会话 04 的启动记录按具体游戏和加载器版本列出。 |
| M7 | 已有 Modrinth、CurseForge 和 MultiMC 系整合包导入代码，格式识别与具体包成功启动需分别验证。 |

后续候选包与发布检查见 [会话 08](TODO.md)。构建通过不代表已经签名或发布。

## 附录 · 启动链路历史排查（2026-10-25）

### 已修复

| 问题 | 症状 | 结论 |
|---|---|---|
| classpath 只收 `downloads` 的库 | `找不到主类 …KnotClient` | Fabric/Quilt 的库只有 `name`（Maven 坐标）+ `url`，必须按坐标推路径；名字不是坐标时跳过，不能抛异常 |
| client jar 放在 classpath 最前 | 同上（顺序影响 Fabric 定位游戏 jar） | 与官方启动器一致，放**最后** |
| 子进程 stdout/stderr 被丢弃 | 只看得到"退出码 1" | 早期 JVM 失败不写 `latest.log`；现在落盘 `logs/nmpc-stdout.log` / `nmpc-stderr.log`，失败时显示尾部 |
| 同一实例可被启动两次 | 第二个进程拿不到 `session.lock`，退出码 1 | 实例目录下 `.nmpc-running` 记录启动器 PID，启动前检查、退出时释放，残留锁按 PID 判活 |
| Fabric 重映射留下半成品 `*.tmp` | 后续启动全部在同一处失败 | 启动前发现 `*.tmp` 就删掉整个 `.fabric/remappedJars`（可重建） |
| 子进程工作目录没设成 gameDir | 实例目录里的 `logs/latest.log` 永远是旧的（游戏的相对路径日志落到启动器自己的 CWD） | `ProcessStartInfo.WorkingDirectory = Plan.WorkingDirectory`；客户端 log4j 配置写的是相对路径 `logs/latest.log` |
| Java 以 Low 完整性运行 | Fabric 重映射报 `client-intermediary.jar.tmp can't be written`（详见下一节） | `IntegrityGuard` 在启动前把 `java.exe` 的完整性标签提升到 Medium，修不了则给可操作的错误 |

### 已解决：Fabric 重映射写不出缓存（根因：Java 以 Low 完整性运行）

```
java.lang.RuntimeException: error remapping game jars [versions\1.21.6\1.21.6.jar]
Caused by: java.io.IOException: the jar file
  instances\<实例>\.fabric\remappedJars\minecraft-<版本>-<loader>\client-intermediary.jar.tmp can't be written
```

落点固定是一个 **22 字节**的 tmp（空 zip 的结尾记录）。**不是 Fabric、classpath 或杀软的问题**，
而是三层叠加：

1. Windows 创建进程时取「令牌完整性级别」与「镜像文件标签」中较低者。本机工作区
   `D:\Agents` 被标为 `Low`（`S-1-16-4096`，`NO_WRITE_UP`）并继承给整棵子树，
   `.data/runtime/**/bin/java.exe` 因此带 Low 标签 —— 即使启动器是 Medium
   （`dotnet` 宿主），JVM 也**永远以 Low 运行**。实测：`icacls java.exe` 显示
   `Mandatory Label\Low Mandatory Level`，进程令牌为 `S-1-16-4096`。
2. JDK 21 的 `Files.isWritable` 在 Windows 上走
   `WindowsAclFileAttributeView.getFileSecurity(path, 7)`（只取 OWNER/GROUP/DACL）
   再 `AccessCheck`。安全描述符里**没有完整性标签**，`AccessCheck` 把对象当默认
   （Medium）级别；Low 进程请求写权限就命中"禁止向上写"，**对所有文件都返回 false**
   ——包括它刚创建、刚写成功的文件。实测：Low 进程
   `Files.isWritable(<自己刚写的文件>) = false`，但 `Files.write` 追加成功；
   同一 DACL 换成 Medium 令牌做 `AccessCheck` 则返回允许。
3. JDK 21 的 `ZipFileSystem` 用 `readOnly = !Files.isWritable(zfpath)`
   （`ZipFileSystem` 第 173 行）决定只读标志；tinyremapper 的 `OutputConsumerPath`
   第 102 行看到 `isReadOnly()` 就抛 "can't be written"。22 字节正是它在检查前
   写入的空 zip 结尾记录。

**对照实测**（同一 launcher、同一实例、同一命令行，只改 `java.exe` 的标签）：

| java.exe 标签 | `Files.isWritable` | zipfs `isReadOnly` | 重映射 |
|---|---|---|---|
| Low | false | true | 失败（上述异常） |
| Medium | true | false | 成功：`client-intermediary.jar` 30,653,581 字节；stderr 0 字节；stdout 出现 `Setting user` / `Sound engine started`（进主菜单） |

同样的对照在 `1.20.1 + fabric-loader 0.20.1 + java-runtime-gamma`（Java 17）上复现并验证：
重映射产物 24,733,509 字节、stderr 0 字节、同样进主菜单；`IntegrityGuard` 在该实例首次
启动时把 gamma 的 `java.exe` 从 Low 提到 Medium。

**代码侧修复**：`GameLauncher.Prepare` 调用 `IntegrityGuard`：读启动器令牌级别与
`java.exe` 的标签，取较低者；低于 Medium 且启动器 ≥ Medium 时，把标签提升到 Medium
（`SetFileSecurity` + mandatory label ACE，等价于
`icacls java.exe /setintegritylevel Medium`），结果写进 `PreparedLaunch.Notices` 与
启动器日志。Fabric/Quilt 版本若无法提升（例如双击带 Low 标签的 apphost），
会直接给出可操作的错误，而不是让 tinyremapper 的栈去误导人。

一次性修复本机已有运行时：

```powershell
icacls ".data\runtime\java-runtime-delta\bin\java.exe" /setintegritylevel Medium
icacls ".data\runtime\java-runtime-gamma\bin\java.exe" /setintegritylevel Medium
```

> 运行时若从 Low 目录重新解压，`java.exe` 会重新继承 Low 标签 —— 启动时的
> `IntegrityGuard` 会再修一次；但 **apphost `NPMC.Launcher.App.exe` 自己带 Low
> 标签时无法自救**（Low 进程不能提升别人），此时用 `launch.cmd`（dotnet 宿主）
> 或先对 exe 执行同样的 `icacls`。

**已排除**（都不是原因）：客户端 jar 损坏（28 MB，正常）、intermediary / sponge-mixin
缺失、classpath 缺库与顺序、`CreateNoWindow`、磁盘空间（498 GB）、目录可写性
（同目录手动写 28 MB 成功）、残留 tmp（每次启动前已清理）、Defender 受控文件夹访问。
