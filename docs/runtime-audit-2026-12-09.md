# ClashTray 实测与回归审计（2026-12-09）

文中的 TRX、JSON 和基准输出路径均相对于本地验收目录 `artifacts/audit-20261209/`。仓库保留可重跑的测试和基准源码。

基线是 `400147b`（v0.3.12）。本文的数值来自本机 Windows x64、.NET 10.0.15、Release 编译。历史修复的逐提交索引见[回归对照表](regression-history-2026-12-09.md)。

## 性能与选择

三个本地可运行的对照程序接受相同输入，校验输出，按原版/A/B、A/B/原版、B/原版/A 的顺序串行运行。每组预热 3 批、采样 11 批，表中给出三次进程内中位数的中位数，单位为微秒/次。禁用分层编译以固定 JIT 条件。原始文件还记录每批次数、p95 和分配字节数。[基准源码](../tests/ClashTray.PerformanceHarness/RefreshPathBenchmark.cs)

| 输入与操作 | 原版 µs | 候选 A µs | 采用的 B µs | 原版/B |
|---|---:|---:|---:|---:|
| 5000 条规则，同一个列表实例 | 38.459 | 0.012 | 0.002 | 21,366.11× |
| 5000 条规则，新列表且内容相同 | 41.954 | 41.259 | 23.990 | 1.75× |
| 5000 条规则，仅末条变化 | 41.568 | 41.012 | 23.742 | 1.75× |
| 5000 条规则，解析生效监听器 | 335.788 | 147.653 | 74.341 | 4.52× |
| 5000 条规则，源文件到运行文件 | 2,927.000 | 2,726.200 | 2,692.400 | 1.09× |
| 1000 行核心输出，每行 48 字符 | 195.872 | 34.829 | 22.822 | 8.58× |
| 1000 行核心输出，每行 4096 字符 | 8,269.600 | 878.900 | 627.713 | 13.17× |

原版在轮询只更新部分资源时，仍逐条比较沿用的旧规则列表。A 增加同一实例的快速返回，并优化 YAML 文本扫描与分块日志读取。B 对普通值比较改用类型化序列比较，进一步复用 YAML 结构，按单行或跨缓冲区分别处理核心输出。B 在三轮的规则比较、监听器解析和日志基准中都有优势。同一实例比较使用原始纳秒读数计算倍数，耗时接近调用开销，这个倍数仅适用于这条快速返回路径。

完整文件构建包括读源文件、受管字段重写、写入临时文件、ACL 处理与替换。A、B 的整条路径约 2.7 ms，三轮耗时区间重叠。B 的监听器解析分配从 1,762,472 B 降至 1,600 B，完整文件构建从约 3.06 MB 降至 1.35 MB。分配统计对异步文件构建采集整个进程，对纯内存工作负载采集当前线程。日志测试使用内存中的核心输出，省去进程启动与真实管道的波动。最终 Release 复测中，同一列表比较为 1.8 ns，新列表相等为 25.21 µs，完整文件构建为 2.75 ms。每千行 48 字符日志用时 24.07 µs，每千行 4,096 字符日志用时 634.65 µs。以上均为指定负载。最终构建复测数据（`editor-verified-refresh.txt`）

本次工作区保留了三个可执行程序集及依赖，可在相应目录运行 `dotnet ClashTray.PerformanceHarness.dll --refresh-paths`。原版和 A 的测量器仍调用当时用于规则比较的委托重载。继续测当前源码可运行 `dotnet run --project tests/ClashTray.PerformanceHarness -c Release -- --refresh-paths`。原版原始数据（`original/run0.txt`） · A 原始数据（`candidate-a/run0.txt`） · B 原始数据（`candidate-b/run0.txt`）

## 冗余

扫描 `src/**/*.cs`，包括仓库中的原生 UI 诊断代码。按路径排序，去除行首尾空白、空行、独占一行的分隔符、普通 using、指令及单行注释。以连续 8 个剩余文本行为一个窗口，统计与此前完全一致的窗口覆盖的后续行，同一行只计一次。基线为 **297** 行，当前工作树为 **106** 行，减少 **64.3%**。这个口径能复查连续文本重复，对于用不同写法实现的语义重复只能人工核对。[计数脚本](../tests/ClashTray.PerformanceHarness/Measure-SourceDuplication.ps1)

窗口长度会影响结果。同一份代码按 6 行扫描为 543 → 233（减少 57.1%），按 10 行为 143 → 12（减少 91.6%），按 12 行为 123 → 12（减少 90.2%）。6 行的匹配也会计入跨契约重复的参数清单和相似的原生函数签名。

实际合并的代码包括六处有界字节复制、桌面与服务的 IPC 行读取、运行时与面板的代理比较、五处 YAML 引号扫描，以及多个异步操作的结果和取消传播。剩余匹配包含 IPC 契约参数、不同锁域的状态转换及测试钩子。带上新增文件后，计入核心更新恢复、事件处理及原生桌面诊断，`src` 共增加 4,594 行、删除 4,650 行，净减少 56 行。可从仓库根目录对工作树直接运行计数脚本，对归档基线加 `-Root <解压后的目录> -Reference 400147b`。[有界复制](../src/ClashTray.Core/Infrastructure/BoundedStreamCopy.cs) · [YAML 引号状态](../src/ClashTray.Core/Yaml/YamlQuoteState.cs)

## 已跑出的反例

| 原有前提 | 输入或事件 | 修改后的可执行约束 |
|---|---|---|
| 设置了 HTTP 响应上限就能阻止整包缓冲 | 上限 1 B，返回无 Content-Length 的 4096 B。POST、PUT、PATCH 在报错前读完，DELETE 成功 | GET、POST、PUT、PATCH、DELETE 的计数流都恰好在首个超额字节报错，超时覆盖读取响应体 |
| API 数字、别名和日志一定具有预期类型 | 显式零、空值、超范围数字、标量日志、提供方计数相加溢出 | 保留合法零与上次确认读数，隔离损坏字段，计数饱和，标量日志不打断消费 |
| 节点名不区分大小写 | 同时出现 `Node` 与 `node` | 实际被选中的名称须逐字符匹配 |
| 所有能存储的刷新时间都能加上间隔并用于计时器 | 一个订阅的上次刷新时间为 DateTimeOffset.MaxValue，另一个已经到期 | 极端值有可表示的截止时间，等待长度受限，到期的其他订阅仍可刷新 |
| 目录内的元数据各自标识不同且始终对应自己的文件 | 复制元数据为 `backup.json`，或者让一份元数据指向另一项的 YAML | 列表排除副本，删除、更新和恢复都验证配置文件与标识匹配 |
| 可读取的设置继续保存也一定可以读回 | 256 KiB 上限内的未知数组在缩进后超限 | 必要时用紧凑格式，仍超限则保留原始文件 |
| 早期语言读取与完整设置加载天然一致 | 非对象 JSON、大小写不同的重复键、带空白的合法语言值、恢复后复用同一存储实例 | 早期读取遵循同一键名规则，损坏文件可备份，已删除设置的扩展字段不会复活 |
| 只读句柄不会妨碍原子提交 | 切换日志的旧文件仍打开时，字节提交和 JSON 提交立即收到拒绝访问 | 保留旧文件，对 Windows 锁冲突限时重试，取消或长期占用都不会提交半成品 |
| 从磁盘读到的旧订阅在迁移时仍然存在且未更新 | 旧记录读出以后，删除配置或写入新名称，随后恢复旧迁移任务 | 在元数据提交锁内重读当前记录，已删除的配置不会复活，新名称也不会被覆盖 |
| 取消一定会在读取配置元数据时触发 | 空目录，或目录中只有应跳过的文件 | 枚举前与每次迭代检查取消 |
| Explorer 重新注册图标不会改变显示状态 | 向实际已子类化的 WinUI HWND 发送 `TaskbarCreated`，旧版在 Connecting 时变成 Stopped | 七种状态逐一回放，校验提示、窗口过程和释放后的还原。Shell 图标调用由测试记录，桌面 Explorer 保持运行 |

HTTP 计数反例、设置反例及窗口消息回放均保留了修复前记录。HTTP 红测（`red/red5.trx`） · 设置红测（`red/red6.trx`） · 托盘红测（`red-ui/failure.log`）

## 验证边界

基线通过 932 项单元测试和 69 项集成测试。首轮 Debug、Release 均为零警告、零错误。首轮发布门禁连续两次各通过 975 项单元测试和 69 项集成测试，零跳过，较基线增加 43 个单元测试结果。后续桌面轮的完整门禁见下文。另一次独立 Windows 安全能力门禁通过 7 项，这 7 项已计入集成套件。第一轮单元测试（`accepted-1/core.trx`） · 第二轮单元测试（`accepted-2/core.trx`） · 第二轮集成测试（`accepted-2/integration.trx`） · 安全能力门禁（`security-accepted/security.trx`）

确定性属性用例包括 510 种快照重入组合、256 条流量事件轨迹、32 个分块日志种子及边界长度、18 种规则 YAML 结构，以及协议权限、消息大小、发布与恢复矩阵。生成器在比较事件顺序、读取字节数和持久化内容时使用独立期望。可枚举空间的穷举仅对列出的输入长度与状态有效。[发布顺序](../tests/ClashTray.Core.Tests/SnapshotPublicationQueueTests.cs) · [控制器数据](../tests/ClashTray.Core.Tests/ControllerDataPropertyTests.cs) · [有界流](../tests/ClashTray.Core.Tests/BoundedStreamCopyTests.cs)

官方 Mihomo v1.19.34 在隔离目录运行。UI 冒烟通过 WinUI 控件和窗口消息回放，覆盖托盘重建、删除确认四种组合、代理、规则、流量、日志、设置草稿及主题。发布测试使用临时版本项目和虚构的本地发行文件，交叉检查标签、目标提交、安装器数字版本和下载链接。另用已安装的 Inno Setup 7 编译实际安装脚本和隔离测试载荷，四个 Full/NoCET × 正式/RC 组合的 PE 数字版本均为 0.3.12.0。这组离线用例使用本地发行夹具。托盘回放（`ui-accepted/tray-recreation-checks.json`） · 删除确认（`ui-accepted/delete-confirmation-checks.json`） · [离线发布用例](../tests/ClashTray.Core.Tests/ReleaseMetadataProperties.ps1) · Inno 编译结果（`catalog-verified-installer/version-checks.json`）

一次中间全量运行在订阅下载与删除交错用例的临时目录所有权检查处失败。保留原有检查，提高了失败信息的精度，随后同一用例在 12 个独立进程中通过。事后只读检查原始夹具，留存的七个目录均由同一用户拥有，失败时的所有者尚未复现。另一次全量运行捕获切换日志提交被拒绝，独立的四组文件句柄交错用例重现了相同的异常类型和出错位置，随后验证了有限重试与取消。早期清理失败（`verification/core.trx`） · 文件提交红测（`red/red8.trx`） · 迁移红测（`red/red9.trx`）

本机没有执行真实的整机安装、升级和卸载，也没有修改宿主机的系统代理或 TUN 路由。仓库的安装器生命周期脚本要求一次性 GitHub 托管 Windows runner；真实服务控制管理器、Explorer 进程重启、多屏硬件及 Windows 10 的端到端表现仍受对应环境约束。[安装器生命周期脚本](../packaging/Test-InstallerLifecycle.ps1)

## 桌面、注册表与卸载复查

追加修改后，完整 Debug 和 Release 构建均为零警告、零错误。Release 通过 **996 项单元测试、69 项集成测试**，零跳过，单元测试比基线增加 64 个结果。官方 Mihomo 实测覆盖本机服务启动、重启后分别切换并读回三种代理模式。WinUI 隔离进程完成 22 份 JSON 结果；程序从 Windows 读取 70 个图标位图，尺寸符合五档 DPI 的系统小图标指标。单元测试（`verified-release/core.trx`） · 集成测试（`verified-release/integration.trx`） · 原生图标结果（`verified-ui/windows-icon-checks.json`）

| 反例 | 修改与验证 |
|---|---|
| 托盘菜单打开时显示关闭系统代理。命令执行前代理已关闭，旧代码打开了持久偏好 | 菜单记录具体动作。穷举 336 种本地状态组合和 64 个核心状态转换，原生应用再执行四种关闭或恢复交错。宿主代理保持隔离 |
| 启动项文本完全相同，第三方只把类型改为 REG_EXPAND_SZ，旧回滚仍删除该值 | 修复注册表所有权判断。五种初始注册状态 × 两种系统禁用状态 × 两种用户操作，另验证三种回滚前替换 |
| 核心按钮有启动或重启两种动作，但以前向读屏始终报告同一个名称 | 八种核心状态逐个渲染，核对字形、提示与读屏名称，另验证重载配置按钮 |
| Inno 在卸载后无条件按名称删除启动项 | 卸载时读取原始类型、长度和完整命令，只清理当前安装目录的 REG_SZ 启动命令。四个生产脚本发行组合已重新编译。一次性 runner 用例分别检查同文本 REG_EXPAND_SZ 被保留和 REG_SZ 被删除，本机未执行这两次整机卸载 |

托盘反例（`tray-red/failure.log`） · 修复后托盘操作（`verified-ui/tray-proxy-intent-checks.json`） · 启动项反例（`desktop-round/startup-red.trx`） · 读屏名称反例（`icons-red/failure.log`） · 四种安装器编译结果（`installer-ownership-final/version-checks.json`）

原生 Dispatcher 上按 1、2、3、8、32 的批次投递快照，每批都检查最终面板和托盘。三种模式命令在本机核心停止时都显示具体错误。面板权限矩阵覆盖 4 种端点类型、8 种会话状态、4 种权限声明。原实现会对未知类型保留切换模式的能力。现在可执行动作和页面刷新同时检查类型。另有四类后台刷新失败通过两个快照订阅入口验证；三个配置生成入口分别验证提交失败和取消后的临时文件清理。窗口更新（`verified-ui/desktop-dispatch-checks.json`） · 命令错误（`verified-ui/desktop-error-checks.json`） · [临时文件测试](../tests/ClashTray.Core.Tests/RuntimeConfigTemporaryFileTests.cs)

恢复测试曾在运行时还持有配置文件时清理目录，Windows 返回共享冲突。统一了 63 处目录的生命周期；运行时先释放，目录随后清理。修复过程中该故障用例在五个独立测试进程通过，共用夹具改动后一次全量门禁通过 995 项单元测试与 69 项集成测试。失败现场（`final-property-gate/core.trx`） · 共用夹具全量结果（`recovery-final/core.trx`） · 面板权限反例（`panel-policy-red/panel.trx`）

还单独编译了一个使用真实 Inno 事务和模拟服务的低权限夹具。Windows 在启动时返回拒绝访问，随后输出目录已无该 EXE。当前会话也没有 Hyper-V 虚拟机访问权限。六种事务断言在本机未执行，未计为通过。卸载时 `RegGetValueW` 限制为 REG_SZ，显式禁用环境变量展开。[Windows API 参数说明](https://learn.microsoft.com/windows/win32/api/winreg/nf-winreg-reggetvaluew)

真实服务安装、卸载注册表结果与失败回滚都需一次性 Windows runner。发布工作流会自动运行四种安装器版本组合的编译检查。[事务夹具](../tests/packaging/Test-ServiceVerificationTransaction.ps1) · Inno 编译日志（`inno-transaction/compile.log`） · [生产生命周期测试](../packaging/Test-InstallerLifecycle.ps1)

## 单个配置查询

订阅刷新在下载前和提交前按 ID 读取当前配置，手动切换也会按 ID 定位候选。修改前，每次查找都会打开整个目录的元数据、处理订阅地址并排序。512 份配置时，原查找命中耗时 43.69 ms；七组测试还观察到连查找不存在的 ID 都会迁移另一个订阅的旧文件。改前基线（`profile-lookup-before.txt`） · 修复前的七个反例（`lookup-red/lookup.trx`）

最终 Release 门禁和 WinUI 回放结束后，串行启动三个独立基准进程。三种实现读取同一目录，其中一份订阅地址由 Windows DPAPI 保护。每种输入预热三轮，测九轮，每轮四次，轮换测量顺序。本轮加强了基准的正确性断言。早期版本只检查解密后存在地址，当前每次命中逐字符核对夹具写入的地址和 ID，每次未命中核对空结果。下表为三个进程中位数的中位数，单位为微秒。[基准源码](../tests/ClashTray.PerformanceHarness/ProfileLookupBenchmark.cs) · 进程一（`profile-lookup-editor-verified-1.txt`） · 进程二（`profile-lookup-editor-verified-2.txt`） · 进程三（`profile-lookup-editor-verified-3.txt`）

| 配置数与查询 | 枚举、解析、排序、取目标 | 在元数据写锁内读目标 | 直接读目标，旧格式迁移时取锁 | 全目录／直接读 |
|---|---:|---:|---:|---:|
| 1，命中 | 374.27 | 270.80 | 267.77 | 1.40× |
| 32，命中 | 2,395.57 | 274.43 | 273.85 | 8.75× |
| 512，命中 | 29,094.58 | 269.40 | 265.48 | 109.59× |
| 1，未命中 | 371.62 | 29.02 | 19.98 | 18.60× |
| 32，未命中 | 2,356.43 | 30.55 | 20.23 | 116.48× |
| 512，未命中 | 29,578.92 | 35.00 | 20.12 | 1,470.13× |

采用直接读目标。两种单文件方案的命中耗时接近，直接读取让普通查询无需等待其他配置的写锁。旧格式在锁内重读并迁移。完整列表继续负责全目录展示、排序和旧数据迁移。从仓库根目录运行 `dotnet run --project tests/ClashTray.PerformanceHarness -c Release -- --profile-lookup` 可复测三个实现。计时范围为单次查询，下载、核心验证和重启另行执行。

## 配置切换、删除与重启回放

| 复现方式 | 现在验证的行为 |
|---|---|
| 手动或订阅切换已经提升候选配置，随后 Windows 拒绝替换提交记录 | 提交记录写入失败也触发资源回滚。回滚记录写不进去时仍执行补偿，保留上一个可读阶段 |
| 已有恢复记录不可读，但文件共享模式允许替换 | 当前配置重复选择和新选择都保留现有记录并报告需要恢复；启动时也不会据此自动启动核心 |
| 清理时分别锁住订阅备份和事务记录 | 提交、回滚及尚未开始修改内容的三个阶段均先清理自己的备份。下次启动或切换继续收尾，其他备份不受影响 |
| 启动恢复与已受理的操作重叠 | 启动先取得运行时写锁，同一次恢复内复用该锁完成停止、恢复和状态检查 |
| 使用较新日志版本、未知文本阶段或未知数字阶段 | 连续两次读取和一次实际切换请求均保留原始记录，告知用户使用兼容版本恢复 |
| 在七个未完成阶段重启活动订阅 | 已保护的元数据逐字节恢复。旧明文格式恢复原字段并迁移到 DPAPI。运行和停止两种核心状态都先恢复旧订阅内容 |
| 同一内容以 .yaml 和 .yml 先后或同时导入 | 使用同一受管文件并保留首次登记的路径和扩展名。后续导入可更新显示名称 |
| 删除活动配置时，设置不能写入，或正文／元数据被占用 | 仍能读回原选择、正文和元数据；解除故障后可重试。进程在分步删除中断后，依据正文是否仍存在恢复元数据或清理记录，后续登记的版本优先 |

三处旧测试用相同文件内容和不同显示名称构造两个配置。两次导入实际得到同一个内容标识，现在夹具生成不同内容并断言标识不同。文件锁和操作排队使用真实 Windows 文件句柄和运行时的操作锁。重启测试从各个可能落盘的阶段创建新运行时，不包含物理断电实验。切换红测（`switch-red/switch.trx`） · 启动竞态红测（`startup-overlap-red/startup.trx`） · 恢复专项（`switch-final/transactions.trx`） · 扩展名红测（`extension-red/extensions.trx`） · 删除红测（`profile-delete-red/delete.trx`） · 选择持久化红测（`selection-red/selection.trx`） · 未知格式红测（`schema-red/versions.trx`）

一次 Release 全量运行在删除完成后立刻枚举整个临时目录，观察到一个额外条目。增加精确文件名并在新目录重复导入后，捕获到 `<ID>.JSON.tmp`，以及所有者为 Administrators 的 `<ID>.YAML.DELETE-PENDING.tmp`。稍后原目录中后者已消失。ClashTray 自己的原子写入在临时名称里使用 GUID。本机没有确定生成这些短暂文件的进程。配置断言核对两种 YAML、配置元数据与本次删除记录；清理夹具遇到所有者不符时最多等待两秒，每次重新核验整棵目录树的所有权，持续不符则报错并保留文件。全量失败记录（`catalog-release/core.trx`） · 文件名与所有者现场（`store-repeat/repeat.trx`）

最终 Debug 与 Release 完整构建均为零警告、零错误。Release 门禁通过 **1,046 项单元测试和 69 项集成测试**，零跳过；与 932 项单测的基线相比多出 114 个测试结果。集成门禁使用固定版官方 Mihomo v1.19.34。隔离 WinUI 进程正常退出，22 份 JSON 诊断均可解析，包含 5 档 DPI 和 70 个实际加载的图标位图。最终单元测试（`catalog-final-release/core.trx`） · 最终集成测试（`catalog-final-release/integration.trx`） · 最终原生图标结果（`catalog-final-ui/windows-icon-checks.json`） · 删除与读刷新专项（`selection-verified/selection.trx`）

对偶发故障另作三轮独立进程复验。每个进程在 36 个新目录中执行串行、并发重新导入及删除，三轮共 108 个目录；临时所有权不符后消失、持续不符、四种未知日志组合也全部通过。第一轮（`store-stress-final-1/repeat.trx`） · 第二轮（`store-stress-final-2/repeat.trx`） · 第三轮（`store-stress-final-3/repeat.trx`）

## Windows 系统代理恢复

在旧实现上先运行 10 个新增用例，全部失败。桌面和卸载分别运行相同的所有权检查。桌面反例只需让第三方把代理开关改回关，随后执行 ClashTray 的禁用操作，旧代码就会覆盖服务器和绕过列表。卸载反例先成功启用一个端口，再中断切换第二个端口，旧代码会把系统留在第一个 ClashTray 端口。改前 TRX（`proxy-registry-red/proxy.trx`） · [属性与故障注入源码](../tests/ClashTray.Core.Tests/SystemProxyPropertyTests.cs)

| 实际输入或故障 | 检查结果 |
|---|---|
| 第三方将已提交的三个端点字段中的一项或两项改回原值 | 新记录按完整快照确认所有权。桌面与卸载各覆盖六种组合，保留第三方设置和恢复证据 |
| 首次启用、二次配置、恢复和清理在不同位置中断 | 按写入顺序枚举 72 组阶段和字段组合。中断二次配置后，卸载继续恢复到首次启用前的状态 |
| Windows 忽略恢复写入，或者返回成功后文件仍被占用 | 读回未确认时保留备份。确认后持久化完成阶段。分别锁住备份和所有权文件后重试，均保留了第三方在此期间设置的新代理 |
| 缺失 DWORD、未展开的环境变量、二进制、多字符串、64 位数值及 REG_NONE | 使用唯一的 HKCU 临时注册表键经桌面管理器启用，然后用新管理器或卸载路径恢复。核对实际类型、原始载荷和键名集合 |
| 六个管理器竞争，或等待独占操作时取消 | 用 Windows 独占文件句柄串行化参与恢复的程序。首次原始备份保留到最终禁用，取消等待的操作不写注册表 |

每条原生注册表测试都使用单独的易失子键。宿主机的 Internet Settings 和 WinINet 广播均未用于这些写入。恢复文件使用相同的 32 MiB 读写上限，过大或无法识别的记录会保留。卸载路径只在本机普通目录中处理恢复文件，目录句柄覆盖整次恢复。系统代理专项（`proxy-registry-final/proxy.trx`） · [事务回放实现](../src/ClashTray.Core/Networking/SystemProxyTransitionJournal.cs)

Windows 注册表的五个值没有可供其他所有软件共同遵守的所有权标记。如果另一个程序写入与原值完全相同的类型和字节，事后仅凭快照无法识别写入者。ClashTray 的锁约束参与该协议的进程，外部程序仍可在两次 Windows 调用之间写入。上述测试界定了能检测和保留的变化。

旧版四字段所有权记录另有一个可复现的歧义。原代理为关、服务器为 A、绕过列表为 B。ClashTray 要设置开、C、D。进程写完“开、C”后退出，以及完整启用后由其他程序只把 D 改回 B，两条历史最终都留下“开、C、B”和相同的旧备份。当前保留这一代记录原有的恢复规则。新记录以已提交的整份快照判定，两种恢复逻辑均有回归。[旧记录不可区分的反例](../tests/ClashTray.Core.Tests/SystemProxyPropertyTests.cs)

设置页原先在“需要恢复、核心运行、用户可写”的组合下开放了启用开关。现在设置页显示有明确名称的恢复按钮，核心停止和运行均可恢复本机设置，只读远端隐藏该操作。原生 WinUI 检查验证了按钮可见性、可操作性和读屏名称。修复前断言（`proxy-settings-red/proxy.trx`） · WinUI 实测（`proxy-final-ui/settings-sections-checks.json`）

## TUN 停止前的 Windows 路由判断

将旧实现的路由判断原样提取后，输入一条活动路由和空的网卡索引集合，旧代码报告“没有活动路由”。在这个输入下，网卡既可能拥有该路由，也可能是另一块网卡。另一个反例给出“未识别到接口”加上残留地址，旧的停止条件会通过。第一个反例使用路由探测函数，第二个使用探测结果的逻辑模型。两个失败断言（`tun-observation-red/tun.trx`）

发现候选 TUN 网卡时，路由表读取成功且为空即可确认没有活动路由。表非空而接口身份不可读时，探测报告未知，服务等待进一步确认。地址、路由或 DNS 仍活动时，不确认关闭。生成用例交叉检查八种路由集、五种身份输入、两种读取结果和 64 种健康标志组合。停止保护另用真实 Mihomo 客户端和内存 HTTP 响应回放连续采样，验证一旦观察中断，就必须重新取得两次连续确认。Windows 原生路由表读取测试保留，模拟控制器的测试使用独立的网卡状态。[服务判断](../src/ClashTray.Service/Tun/TunNetworkHealthProbe.cs) · [停止与采样检查](../tests/ClashTray.IntegrationTests/TunLifecycleTests.cs) · 17 项专项结果（`tun-observation-green/tun.trx`）

Windows 的接口索引可能在网卡禁用后重新启用时变化，实现在每次观察中重新读取。上述用例和本机的只读路由观察没有安装或切换真实 TUN。[Microsoft 接口索引说明](https://learn.microsoft.com/en-us/windows-hardware/drivers/network/mib-ipinterface-row)

## 被占用的订阅候选文件

全量发布测试中，订阅校验用例在递归删除临时目录时遇到一个仍被其他进程打开的 `.CANDIDATE-…YAML.tmp`。堆栈指向测试清理。本机无法确定占用者。配置存储的 11 处临时目录改用已有的测试夹具，每次重试重新核验目录、所有者和文件类型。拒绝候选的断言现在核对传给验证器的每一个实际候选路径。首次全量失败（`network-final-release/core.trx`）

另外用测试自身的 Windows 文件句柄短暂占住刚拒绝的候选，生产代码也复现了另一个问题：删除临时文件的共享冲突遮住了验证错误。现在清理会有限重试；短暂占用解除后返回原始验证错误，持续占用则把验证与清理两个错误同时报告，活动配置不会被替换。生产路径反例（`candidate-handle-red/proxy.trx`） · [候选配置处理](../src/ClashTray.Core/Configurations/ConfigurationStore.cs)

修复后，配置存储专项在三个独立进程各通过 48 项检查。短暂占用用例在验证器拒绝候选后继续真实持有文件，持续占用用例一直持有到上层观察到两个错误。三种被拒绝的内容各自核对上一次接受的配置与元数据。第一轮（`candidate-repeat-1/store.trx`） · 第二轮（`candidate-repeat-2/store.trx`） · 第三轮（`candidate-repeat-3/store.trx`）

## 设置页在保存期间继续编辑

在真实桌面上，用户可以提交设置后立刻把开关和端口改回原值。旧实现对比当前值和最新快照，第一次保存的回执会覆盖这次改动。围绕提交后的编辑、回显和无关字段，原版出现 8 项失败。第一个可运行修法在快照上叠加待保存的值，最初 29 项均通过。但再加入与草稿恰好相同的外部快照，以及上一笔保存的迟到回执后，又出现 3 项失败。原版结果（`draft-save-red/settings.trx`） · 第一版通过的集合（`draft-save-green/settings.trx`） · 第一版反例（`draft-save-projection/settings.trx`）

采用的实现分别保留本次已提交的值、提交后用户对各字段的最新编辑和确认设置。保存成功只确认本次提交，失败保留可重试的草稿，旧回执不会覆盖新状态。12 个非数值字段的全部 4,096 个子集分别经过成功与失败回执，共 8,192 组；另有 5 个数值字段和快照顺序用例。真实 WinUI 通过短暂持有隔离的设置文件延迟第一次写入，再用按钮操作提交第二次，分别读取磁盘核对。[草稿实现](../src/ClashTray.Core/Settings/SettingsEditModel.cs) · [属性测试](../tests/ClashTray.Core.Tests/SettingsPresentationTests.cs)

HTTP 端口文本 `7892.00000000000000001` 会被双精度解析为整数，法文逗号也能复现。现在控件和保存逻辑共用整数解析。用例在 5 个字段和 2 种区域格式上检查 3 种非零小数尾数，同时保留分组、零小数和 64 字符边界内的合法输入。修复前两种区域的失败结果（`draft-save-matrix/settings.trx`） · 整数格式验证（`draft-number-parser/settings.trx`）

旧配置可以合法包含 `" DaRk "`，但原生下拉框原先会显示成默认主题。修复选项匹配后，另一次真实保存还显示无关操作会去掉绕过列表的首尾空格。现在主题、语言、日志级别和 TUN 栈按有效值选中，用户只改其他字段时保留原字符串。运行时更新、磁盘保存与损坏设置恢复另用 53 组非法字段逐一比较内存状态、磁盘内容与备份。只包含版本号的恢复记录先前触发空引用异常；修复后八种缺失或空快照组合均报告损坏，连续读取保留原件。错误主题的桌面堆栈（`draft-choice-red-ui/failure.log`） · 改写绕过列表的桌面堆栈（`draft-bypass-red-ui/failure.log`） · 损坏记录反例（`draft-journal-red/settings.trx`） · 71 项设置专项（`draft-save-verified/settings.trx`）

## 重复处理日志和面板错误

运行时每次更新快照都会处理已有的错误信息。旧代码把脱敏标记的右方括号当成标点，每次更新都会在 URL 结尾再添一个 `]`。另一个反例中，1,025 个纯空格原样越过了错误输出上限。现在 URL 的身份部分、查询或片段和末尾标点分别处理，超长纯空白仍表示没有错误内容。旧版三个失败断言（`log-shape-red/settings.trx`） · [实现](../src/ClashTray.Core/Infrastructure/ErrorSanitizer.cs)

回归集合覆盖 216 种 URL 组合，每种在首次脱敏后再处理三次，核对完整输出。另有 30 组空白输入和 100 次连续更新运行时快照的检查。[生成式回归](../tests/ClashTray.Core.Tests/ErrorSanitizerTests.cs) · [运行时回放](../tests/ClashTray.Core.Tests/RuntimeStateStoreTests.cs) · 17 项诊断专项（`log-shape-green/settings.trx`）

## 请求合并与取消

节点、代理组测速以及 TUN 开关原先分别维护两份同类逻辑。每个等待者可单独取消，最后一个等待者离开后，是否取消底层操作由调用方配置。正在退出的操作仍然占用位置。两个公开入口在合并前后都跑了 4 个等待者的全部 16 个取消子集，交叉两种入口和两种取消策略，共 64 组。每组检查实际执行次数、共享令牌、后来调用者的结果和最终空闲状态；原有的反向目标拒绝、异常和退出等待测试仍然适用。原版结果（`singleflight-original/settings.trx`） · 30 项最终专项（`singleflight-verified/settings.trx`） · [共享实现](../src/ClashTray.Core/Operations/SingleFlightCoordinator.cs)

单独编译了原版、回调适配方案和共用强类型协调器。Release 串行运行，每个样本 40,000 次立即完成的请求，每个进程预热 3 轮、轮换顺序测 11 轮，表中取 3 个独立进程中位数的中位数。一次增量构建沿用了上个候选的 DLL，该轮数据已排除。下表三个进程均先比对基准目录与发布目录的核心程序集 SHA-256。实际网络延迟不在该测量内。对照程序（`singleflight-comparison/Program.cs`） · 原始数据一（`singleflight-comparison/final-1.csv`） · 原始数据二（`singleflight-comparison/final-2.csv`） · 原始数据三（`singleflight-comparison/final-3.csv`）

| 每个请求 | 原版 | 把测速回调适配成布尔回调 | 采用的共用协调器 |
|---|---:|---:|---:|
| 测速入口，中位耗时 | 75.74 ns | 84.43 ns | 79.14 ns |
| 测速入口，分配 | 192 B | 280 B | 192 B |
| 布尔入口，中位耗时 | 77.27 ns | 沿用原版 | 79.01 ns |
| 布尔入口，分配 | 192 B | 192 B | 192 B |

反方向的适配也实际运行过，把布尔回调改成无目标回调时，每次布尔请求分配 288 B。最终选用共用协调器，仅保留两套公开方法原有的参数校验和目标语义。与原版相比，两种调用分别增加约 3.4 ns 和 1.7 ns，分配持平，全项目八行窗口的重复覆盖从合并前 123 行进一步降至 106 行。反方向适配数据（`singleflight-comparison/closures.csv`）

## 远程控制器接入、恢复和日志归属

同一台机器、同一个官方 Mihomo v1.19.34 可执行文件和隔离配置，旧版用例运行 10.812 秒后失败。流量、内存、配置等请求已返回，启动仍把 `GET /logs` 当成有限的历史文档等待读完。官方实现在这里也可以持续发送日志。现在首次确认控制器状态独立完成，WebSocket 实时接收和可选的有限历史在后台并行运行。同一用例修复后用时 1.857 秒。扩展用例还通过 Mixed 端口向一个临时回环监听器发起连接，确认运行时实际收到带目标地址的日志，随后清空该端点日志，全程用时 1.919 秒。这些是整条测试用例的耗时。旧版 TRX（`remote-official-red/integration.trx`） · 修复后 TRX（`remote-official-green/integration.trx`） · 真实日志回放（`remote-log-delivery/integration.trx`） · [官方路由实现](https://github.com/MetaCubeX/mihomo/blob/v1.19.34/hub/route/server.go#L454-L538)

| 原来的隐藏前提 | 反例与当前检查 |
|---|---|
| 两种 Provider 总是一起成功 | 本地与远程各回放七轮成功和失败组合，健康一侧正常更新，失败一侧保留上次内容。 |
| 本轮没有读到错误，就已经恢复 | 穷举五类资源的 31 个非空故障子集，再依次恢复。跳过的资源保留错误和原确认时间。后台轮询会重读失败的资源组，健康的大列表仍按面板需求读取。 |
| 连接已握手，写入就可用 | 远端快照过期时，模式切换、选节点、测速、刷新 Provider 和关闭连接都不发网络命令。已在途的模式写入可以确认模式，同时保留流量错误。缺少有效模式的回读会报告失败，随后有效的配置响应才恢复可写。 |
| 当前日志页使用本地缓冲区，历史总会先返回 | 清空按当前页面的端点和代次执行。旧代次、本地日志、清空后迟到的历史均有校验。190 组容量与到达数量组合验证旧行在前、实时行身份稳定、长度有界。另验证跨边界折叠与计数饱和。 |
| 已进入发布回调，后续排队通知就都应发出 | 回调执行期间触发关闭后，当前回调完成，重入等待者收到取消。 |

首次完整回归发现，旧的连接关闭测试给出没有行结束符的指标流，却把该端点作为健康样本。修正了夹具的协议帧并增加连接状态前置断言，断流分类和过期端点拒绝写入的独立断言都保留。六种连接、Provider 和维护操作共用目标捕获、共享锁与确认流程，各操作仍有独立命令和结果检查。旧状态反例（`sample-history-red/refresh.trx`） · 写入和清空反例（`remote-mutations-red/runtime.trx`） · 错误回读反例（`remote-readback-red/runtime.trx`） · [控制器实现](../src/ClashTray.Core/Controller/RemoteControllerRefreshCoordinator.cs) · [状态与日志测试](../tests/ClashTray.Core.Tests/RuntimeEndpointTests.cs)

## 切换节点后断开旧连接

旧版把切换节点的 HTTP 成功响应视为操作生效。隔离控制器接受请求后仍报告旧节点或不同的节点，开启“切换后断开旧连接”时，两种情形都发出了关闭全部连接的请求。新实现复用切换后原本就要读取的代理组快照，逐项核对组名和实际选中节点，只有核对成功且当前会话一致才执行关闭。关闭失败时仍会报告已完成的节点切换，以及清理连接的失败原因。远端模式切换用三种合法模式的全部六个不匹配组合，分别核对返回错误以及页面保留的实际值。原程序回放（`switch-ack-red/runtime.trx`） · [节点切换测试](../tests/ClashTray.Core.Tests/RuntimeSubscriptionSwitchTests.cs) · [远端回读测试](../tests/ClashTray.Core.Tests/RuntimeEndpointTests.cs) · [切换实现](../src/ClashTray.Core/Runtime/ProxyOperationCoordinator.cs)

## 核心更新中断、旧配置选择与 Unicode 边界

安装版本 1、2 后锁住当前 EXE，再安装版本 3，旧实现返回安装失败，同时丢失版本 1 的回滚文件。锁住当前清单、回滚清单，或在设置 ACL 时抛出异常也有失败记录。现在当前 EXE、清单和两份回滚文件共同提交。服务运行真实的最小配置检查后才能提交。发生故障时，四个文件恢复到操作前的内容，首次安装失败则恢复为空。测试逐个持有禁止删除的 Windows 文件句柄，逐项比较四份 SHA-256，再通过重开的更新器回滚。旧版失败记录（`generations-red/cases.trx`） · 针对性复测（`generations-green/cases.trx`） · [事务实现](../src/ClashTray.Core/CoreManagement/CoreUpdateTransaction.cs)

使用实际临时文件回放每个写入前缀，再从每个恢复前缀重新打开。首次安装、升级和回滚合计 36 种状态，每次恢复后再恢复一次。复测时发现 Windows 报告目录非空，随即枚举已经为空。复用有界重试后，恢复矩阵在八个独立进程全部通过。另验提交目录改名前后、不同更新器竞争和健康检查取消。文件系统状态回放覆盖进程中断后的可见结果，机器掉电时磁盘缓存的持久性仍需独立验证。目录时序反例（`recovery-repeat-2/cases.trx`） · 第八个进程（`recovery-bounded-8/cases.trx`） · [测试实现](../tests/ClashTray.Core.Tests/CoreUpdaterTests.cs)

旧实现仅凭 PE 签名和机器类型即可接受一个完整的 x64 DLL。测试使用本机系统 DLL 和从可信测试宿主截取的七种长度。现在还检查可执行映像标志、PE32+ 头、节表、实际文件范围和入口所在的可执行节。检查读取的头部数据有固定上限，启动时仍跳过整个二进制的哈希计算。服务安装会继续运行官方核心进行验证。[映像检查](../src/ClashTray.Core/CoreManagement/ManagedCoreVerifier.cs) · [Microsoft PE 格式说明](https://learn.microsoft.com/en-us/windows/win32/debug/pe-format)

旧配置标记可以使界面显示一个选中项，而运行时设置的 ID 仍为空。测试对三份配置的七种非空标记组合分别回放无设置文件和第 3 版设置，再做刷新、删除和重启。第 4 版设置以持久化的 ID 为准，显式取消选择后保留空值。另一个反例中，损坏的设置被移走备份后，第二次启动把旧标记误作首次安装；现在损坏备份也参与迁移判断。重启反例（`generations-restart-replay/cases.trx`） · [配置回归](../tests/ClashTray.Core.Tests/RuntimeSubscriptionSwitchTests.cs)

规则文本在 UTF-16 代理对之间被截断时，旧程序产生了无法严格编码为 UTF-8 的文本。在两种控制器规则表示中，测试把补充平面字符放到 256 和 4096 个码元的截断边界两侧，逐行核对前缀、长度与可编码性。截断反例（`selection-unicode-replay/cases.trx`） · [解析回归](../tests/ClashTray.Core.Tests/ControllerDataPropertyTests.cs)

## 网络规则读取、手动选择与迟到的自动切换

正式桌面入口创建运行时时不传网络事件源，启动仍会读取规则文件。原版遇到规则数组中的 `null` 时跳过隔离，规则控制器随后被释放。另一组测试先保存规则，再修改调用方保留的编辑列表，运行时立即显示未保存内容，磁盘仍是原内容。现在启动对三行规则中七种损坏位置组合均保留逐字节一致的隔离副本，并能在同一次启动内保存新规则。编辑列表长度从 0 到 4 均核对了运行时和磁盘的独立快照。文件不存在、路径不可读与已取消读取分别处理。另对四个字段及规则数量检查空值、最小值、上限前后共 25 组输入，每次拒绝均核对原文件字节。旧版五个反例（`network-rules-before/network.trx`） · [存储实现](../src/ClashTray.Core/NetworkSwitching/NetworkRuleStore.cs) · [存储回归](../tests/ClashTray.Core.Tests/NetworkRuleStoreTests.cs)

在新用例中加载上一轮全量通过的 Release 核心程序集（SHA-256 为 `5EF08869F690D30DB3616BB84D1AE878B5637556F0043A77B728374B2012075C`）。事件源和阻塞校验器来自夹具，配置选择经过实际运行时、操作锁、事务日志和设置文件。两个反例都在设置文件中读到了旧自动规则的目标。一例在候选校验期间更换网络，另一例在手动选择占有操作锁时排入自动请求。现在新通知或手动选择会取消过期评估，自动配置在最后提交前再检查取消。对映射规则、默认规则分别模拟核心停止和正在运行，在提升或启动后作废旧意图，四种组合均走配置事务的恢复路径。原 Release 磁盘结果（`network-selection-original-release/disk.trx`） · 提交边界反例（`network-commit-before/network.trx`） · [运行时回放](../tests/ClashTray.Core.Tests/RuntimeNetworkSwitchTests.cs) · [提交实现](../src/ClashTray.Core/Configurations/ConfigurationSwitchOperations.cs)

三个通知的六种送达顺序都保留最高网络版本。对任意长度的事件序列，初始化时没有版本，唯一赋值处在同一把锁下比较并接受严格更大的版本，显式重评只重复排入当前观测。因此后到的较小版本无法降低已接收版本。冷却按单调时钟的经过时间计算，到期重新评估最新观测。对来源时钟慢一小时、相同及快一小时三种条件都检查了两次切换的顺序和间隔，无需第三个网络通知。校时实验保持来源时间正确。200 毫秒冷却在系统时间后拨一小时后曾用去 3,600,200 毫秒，前拨一小时后仅用去 60 毫秒。修复后的五组条件按相同的单调计时器验收。校时反例（`network-wallclock-before/network.trx`） · [虚拟时钟](../tests/ClashTray.Core.Tests/ManualTestClock.cs)。原程序还曾将版本 1 的决策与版本 2 的网络一起发布。现在上下文和决策在同一把锁内取样，复用快照发布队列处理订阅者重入。五类事务结果都退出“正在切换”，失败提示请用户检查活动配置。原生回放另从 WinUI 控件读回了失败提示，对比展示前后的实际选择、系统代理和 TUN 报告状态。两个 Wi-Fi 设置卡片均为折叠状态。动态网络回放使用隔离事件源，宿主机真实 WLAN、系统代理及 TUN 未参与。原 Release 的时钟与通知回放（`network-rules-original-release/replay.trx`） · 状态版本反例（`network-status-before/network.trx`） · 五类事务反例（`network-terminal-before/network.trx`） · [事件处理](../src/ClashTray.Core/NetworkSwitching/NetworkSwitchEventPipeline.cs) · WinUI 实际文字（`scheduler-selection-final-ui/network-switch-error-checks.json`） · 设置卡片可见性（`scheduler-selection-final-ui/ssid-feature-checks.json`）

## 订阅刷新退避与并发退出

把已到期的两个订阅分别置于 1、2、3、6、8 次连续失败之后。手动刷新其中一个并成功落盘后，这个订阅下次首次失败应从 1 分钟开始重试。改前分别等了 2、4、8、30、30 分钟。旧代码在页面隐藏了过往错误，下一次失败却继续累加旧计数。现在失败记录与该次请求所用的持久化成功时间绑定，同批其他订阅保留各自的退避。连续失败计数从 1 开始，每次加一并在 6 饱和，所以任意长度的连续失败序列都只能选取 1、2、4、8、16、30 分钟这六档退避。用户延长常规刷新间隔时，调度还会遵守新的到期时间。另用真实回环 HTTP 先返回 503，再返回原 YAML。覆盖活动与非活动订阅、手动刷新与再次导入共四种组合，逐一核对磁盘字节、成功时间、下次刷新时间、活动 ID 及桌面错误状态。改前时序（`scheduler-sequence-before/scheduler.trx`） · [回环 HTTP 与存储测试](../tests/ClashTray.Core.Tests/RuntimeSubscriptionRefreshTests.cs)

校时发生在失败后时，旧程序在前拨六小时后提前请求，后拨则在只剩一秒时报告还需六小时零一秒。首次修复曾漏掉下载过程中的校时。同一批两个订阅在第一项下载时后拨六小时，程序把下一次重试安排在五小时后。最终实现从该批被判定到期时开始记录单调时间，保留真实的失败日期供界面显示。测试另覆盖用户延长订阅刷新间隔时的推迟，以及计时器到期时没有任何新通知。目录读取失败后的五分钟等待也可以被配置变更唤醒。并发退出者现在等待同一项清理任务，运行中的刷新完成后才返回。下载期间的反例（`scheduler-inflight-before/cases.trx`） · 并发退出反例（`scheduler-shutdown-before/cases.trx`） · [调度实现](../src/ClashTray.Core/Configurations/SubscriptionScheduler.cs) · [属性回归](../tests/ClashTray.Core.Tests/SubscriptionSchedulerTests.cs)

## 两项历史修复的父提交与修复提交回放

从 Git 独立构建 `38b3657` 与 `bbce972` 的原核心代码，仅在历史测试工程中加入相同的观测。两对历史回放使用的四份 `ClashTrayRuntime.cs` 均逐一核对了对应的 Git blob。对三次 DNS 或 FakeIP 清理穷举八种顺序，每次让控制器返回一个新的流量计数，然后检查命令路径、状态回读和发布给两类订阅者的数值。八种序列在旧实现的第一条命令后均缺少回读，修复提交的 24 次清理全部得到新值。回放使用隔离的 HTTP 处理程序，未更改宿主机 DNS 缓存。修复前（`historical-cache-parent-red/history.trx`） · 修复后（`historical-cache-fixed-test/history.trx`） · [当前缓存回归](../tests/ClashTray.Core.Tests/RuntimeStateCoreTests.cs)

对于活动配置，用相同内容重新导入，或先更新元数据再选择同一 ID，调用都可能得到“当前已经选中”的结果。父提交 `95b9429` 此时磁盘已经写入“开发”，桌面仍发布“old name”。三次操作的八种顺序在父提交全部失败，在 `f3e3e47` 的原生产代码全部通过。历史回放保留同一扩展名，当前测试还以 `.yaml` 与 `.yml` 交替导入，核对受管路径与设置保存次数。修复前（`historical-selection-95b9429-run/history.trx`） · 修复后（`historical-selection-f3e3e47-run/history.trx`） · [当前配置回归](../tests/ClashTray.Core.Tests/RuntimeSubscriptionSwitchTests.cs)

## 核心进程、候选校验与崩溃日志

把已启动的核心留在运行中，用独立进程校验候选配置。改前 31 项进程与日志检查中有 19 项失败。有效候选会把运行中的核心标为已停止，无效候选会标为失败。校验期间让核心退出，还能用校验成功覆盖真正的崩溃。另对停止和重启分别送入迟到的健康回报，原实现四种组合都接受了旧回报。现在校验只向调用方返回候选结果，健康确认只接受当前存活且正处于启动或运行状态的代次。改前 31 项结果（`process-lifecycle-before/cases.trx`） · [进程用例](../tests/ClashTray.Core.Tests/MihomoProcessManagerTests.cs)

在两条输出管道分别写入最后一行，阻塞其中一条的观察者，再让进程以 23 退出。原来退出通知立即取消读取，最后的错误信息可能丢失。现在先报告退出，再给两条管道有界的排空时间。Windows 子进程夹具还复现了另一处资源残留：父进程崩溃三秒后，其所属 Job 中的后代仍存活。现在父进程退出时关闭已分配的 Job。另注入两种订阅者异常，分别复现停止命令中断、日志管道读取中断。当前实现逐个通知订阅者，并为每类回调的首次异常写入脱敏诊断。Job 反例（`process-lifecycle-job-before/cases.trx`） · 回调异常反例（`process-lifecycle-observers-red/cases.trx`） · [进程管理实现](../src/ClashTray.Core/CoreManagement/MihomoProcessManager.cs)

Windows 的 `Process.HasExited` 可以在读取属性的线程内触发退出事件。用两个句柄控制同一个测试进程的退出，再分别通过身份查询与健康确认触发事件。改前，两条路径的通知订阅者都在等另一个线程获取同一把锁，两秒后仍未读到身份。现在在原锁内清除身份，检测到同步重入时将通知交给线程池，订阅者能读到已清除的身份。两种入口的反例（`process-identity-lock-before/cases.trx`） · 修复后专项回放（`process-exit-final-focused/cases.trx`）

从 Git 构建四个历史版本，按仓库行尾规则核对进程管理器源码和各自的 Git blob。缺失可执行文件时，父提交的启动与重启分别留下非失败状态，两项在原修复提交均通过。当前用例另覆盖工作目录创建失败和进程工厂异常，并检查再次启动后的 PID 身份和代次。父提交（`historical-process-b2add4f-run/history.trx`） · 修复提交（`historical-process-2a6450c-run/history.trx`）

日志回放向每条流写入 65,537 个 ASCII 字符、换行、另一整行和一行无终止符的尾部。父提交保留后两行，却超出了单行上限。历史修复截断首行后，两条流均未保全后两行。现版本在相同输入下同时满足长度、顺序和流标记约束。另用三种分块与三个表情字符位置交叉检查 UTF-16 截断，严格 UTF-8 编码器能编码所有输出。父提交（`historical-process-d35864c-run/history.trx`） · 历史修复（`historical-process-a2d64af-run/history.trx`） · [当前日志属性测试](../tests/ClashTray.Core.Tests/MihomoOutputLineReaderTests.cs)

## 端口夹具与实际监听地址

一次官方核心全量集成有 75 项通过、1 项失败。服务预检报告通配 Mixed 端口 52834 的 TCP 绑定被占用。测试选端口时只检查了 `127.0.0.1`。事后无法确定这次占用的进程。另用独占套接字在 `127.0.0.2` 和 `::1` 分别制造 TCP 和 UDP 冲突。四种情况下主回环均能绑定，传入 IPv6 通配监听器时旧夹具仍在三种情况下选中了冲突端口。现在夹具按真实地址和双栈模式同时预订 TCP、UDP，官方用例对控制器与 Mixed 端口分别使用各自地址。端口从夹具释放到核心接管期间仍可能被其他进程抢占，服务继续进行独立的端口及所有者校验。四轮独立进程各通过两个官方绑定用例和 12 个进程、管道及端口交错用例。第四轮官方核心（`process-binding-repeat-service-4/cases.trx`） · 第四轮交错用例（`process-binding-repeat-core-4/cases.trx`） 现场集成结果（`process-exit-final-release/integration.trx`） · 四种冲突的旧结果（`wildcard-reservations-before/cases.trx`） · [测试夹具](../tests/Shared/LoopbackPortReservations.cs)

另一次发布门禁中，这四种冲突用例同时失败。堆栈均指向测试重试时的 UDP 绑定，最后四个 TCP 候选分别是 51335、51366、51397 和 51428。只读查询证实四个端口全部落在 Windows 两个地址族的 UDP 排除区间 51260–51359 或 51360–51459。测试在第一次故意制造冲突后传了端口 0，后续 TCP 端口由系统分配，每个用例耗尽了 32 次。现在自定义测试候选也收到分散的显式端口，分配器在绑定前拒绝端口 0。实际冲突仍由套接字判断，保留原来的 32 次预算。在四个独立的测试进程中，端口选择与调用者取消共 16 项，每轮全过。四个实际失败（`endpoint-disposal-final-release/core.trx`） · IPv4 排除范围（`endpoint-disposal-final-release/ipv4-udp-exclusions.txt`） · IPv6 排除范围（`endpoint-disposal-final-release/ipv6-udp-exclusions.txt`） · 第四轮重放（`explicit-port-and-cancel-4/cases.trx`）

## 已退役 Mini 安装器的历史前置检查

从父提交 `a0050f2` 和修复提交 `37e048e` 分别取出前置检查、初始化和服务安装前的回调，用 Inno Setup 7 编译。夹具替代运行时枚举和服务操作，再将捕获到的原 PowerShell 查询交给 Windows PowerShell，以受控的 Appx 清单和真实临时目录执行。每个版本有 96 项结果。测试覆盖 x64 主机、Core、Desktop 与 Windows App Runtime 的 16 种有无组合，Mini／Full 在安装入口与服务操作前的许可，以及架构、版本、框架类型和目录是否存在的 16 种包组合。

修复前有 34 项与预期不符。仅具备主机、Desktop 和 Windows App Runtime 时，前置检查误放行。Mini 的两个入口对 15 种缺项组合都未拦截，包查询还接受了三个不合格包。历史修复版本 96 项全部符合预期。夹具在初始化阶段主动退出，未调用服务控制管理器。当前 Full／NoCET 的整机安装生命周期仍需一次性 Windows 环境。[可重跑脚本](../tests/packaging/Test-HistoricalMiniPrerequisites.ps1) · [Inno 夹具](../tests/packaging/HistoricalMiniPrerequisites.iss) · 192 项结果（`catalog-verified-mini/results.json`）

## 端点选择、目录通知与重连

通过运行时的选择入口同时操作三个控制器。第一批九个用例改前全部失败。已取消的请求能拆掉现有远程会话，慢速释放旧连接会让已确认新模式的页面退回“连接中”，重入的状态回调能把旧选择留在最后。另有两个用例从订阅者抛出异常，触发了握手错误处理。现在选择与取消共用同一把状态锁，在其中核对当前代次，通知按序在锁外发送，单个订阅者抛错后其他订阅者仍能收到状态。九个改前结果（`endpoint-selection-before/cases.trx`） · 订阅者故障（`endpoint-selection-observer-before/cases.trx`）

页面回调被暂停时，选择曾在首份数据到达前返回。另一次换端点时，已过期的请求向调用者抛出了取消异常。现在同一代会话只有一次首刷，等待者能区分用户取消与会话已替换。重连时实测退避曾达 30.125 秒及 30.2499995 秒，另有不合法的“永久本机”身份通过了校验。修复后用固定随机样本、跨上下限的基础延迟及最长可表示时长核对 30 秒上限，在目录和会话两个入口校验本机身份。首刷反例（`endpoint-selection-refresh-before/cases.trx`） · 退避和身份反例（`endpoint-selection-bounds-before/cases.trx`）

退避的上限也可直接验证。设基础延迟为 `b`，抖动绝对值不超过 `J`，构造器限定 `J ≤ 60 秒`。当 `b > 30 秒 + J` 时，减去最大抖动仍超过 30 秒，因此可以先把 `b` 截至 `30 秒 + J`。截断后再加抖动最多为 150 秒，按 tick 计算不会溢出。带抖动的最终值限制在 1 毫秒至 30 秒；零抖动时直接取基础延迟与 30 秒的较小值，原有正的亚毫秒延迟得以保留。[实现与极值用例](../tests/ClashTray.Core.Tests/EndpointSessionManagerTests.cs)

还在旧传输释放回调中暂停执行，分别从远端切回本机和切向另一个远端。两种情况下，取消后的调用者都等到了测试的两秒超时。现在连接释放可以继续，调用者可先取消自己的等待，随后仍能读回已受理端点的状态并在新远端切换模式。改前两项超时（`endpoint-disposal-before/cases.trx`） · 修复后八项交错（`endpoint-disposal-after/cases.trx`）

首次连接没有旧传输可释放，但“连接中”和“已连接”的页面回调都可以同步阻塞。将同样的取消操作移到这两个回调内，各复现一次两秒超时。现在首次连接也会先返回可取消的等待任务，解除回调阻塞后，原先受理的会话只握手一次。两个首次连接反例（`observer-cancel-before/cases.trx`） · 修复后九项交错（`observer-cancel-after/cases.trx`）

历史修复 `05288ab` 针对端点目录变动后的通知。分别编译父提交与修复提交，对四种命令的全部 16 种两步顺序逐步核对磁盘、页面和旧版通知。父提交的磁盘和页面一致，两个步骤都漏发了旧版通知，结果为 0/16。修复提交为 16/16。当前回归增加本机和远程两种起始状态，共 32 种顺序。父提交（`historical-endpoint-status-85b41c9-run/history.trx`） · 修复提交（`historical-endpoint-status-05288ab-run/history.trx`） · [当前目录属性](../tests/ClashTray.Core.Tests/RuntimeEndpointTests.cs)

使用两个独立的官方 Mihomo 进程，通过不同的回环控制器执行 A → B → A。每次选择都读回该实例的规则，切换模式后直接查询两个实例。对上一次访问持有的旧命令再发起写入，包括重新访问相同 A 的情况，断言写入被拒绝且两个实例模式均保持各自的确认值。整个场景关闭 TUN，以临时目录提供配置。[集成用例](../tests/ClashTray.IntegrationTests/OfficialMihomoInteropTests.cs)

## 测试证书的有效期

历史上的两个修复 `0a6757c`、`34c2503` 处理过测试证书偶尔无法签发的问题。用固定有效期复测发现，单元夹具给签发者的起止时间各留一秒，遇到一秒的证书会把先后顺序颠倒，两秒时会签发零时长证书。集成夹具按机器的当前时钟偏移计算有效期，对有效期在 2000、2049、2050 年开始的签发者全部失败。六个固定输入中有五个在修改前失败。单元反例（`certificate-issuer-before-Core.Tests/cases.trx`） · 集成反例（`certificate-issuer-before-IntegrationTests/cases.trx`）

七个测试夹具共用同一份签发者构造逻辑，两个签发叶证书的入口直接采用签发者已经编码的起止时间。签发者只要有正的、可表示的有效期，两端相同即满足包含关系。六个固定输入覆盖一秒边界和 2049 到 2050 年的切换。另用本机 HTTPS 与 WSS 连接确认临时密钥可用于握手，以及错误 CA 被拒绝。[共享签发逻辑](../tests/Shared/TestCertificateAuthority.cs) · 49 项单元专项（`certificate-issuer-after-Core.Tests/cases.trx`） · 6 项集成专项（`certificate-issuer-after-IntegrationTests/cases.trx`）

## 端点凭据、并发编辑与快照

两个端点可以引用同一份密钥或 CA，引用名称大小写也可以不同。改前 16 个目录与首刷用例中有 8 个失败。编辑、清空或新建一个端点会改动另一个端点下次连接使用的凭据；在首份数据返回前更换认证引用，旧连接仍能被报告为已选中。现在每次更换凭据都写入新引用，提交目录后只回收没有所有者的旧值；活动会话会重新核对端点描述、密钥与证书引用。未更改凭据或只编辑另一个端点时，连接继续使用。改前 16 项（`catalog-material-before/cases.trx`） · [凭据提交](../src/ClashTray.Core/Endpoints/EndpointProvisioningCoordinator.cs)

另有四个改前用例暴露了独立实例同时编辑时丢失已提交操作、改动其他端点时间以及未来创建时间阻止写入。在受保护文件上，八个并发调用方各删除一个旧引用、增加一个新引用，DPAPI 和 CA 两组都出现了 I/O 失败。现有目录和两类受保护存储的读改写都经过同一进程内的事务锁。日期保持单调，写入时也执行读取时的 512 KiB 限制。并发目录与时钟（`catalog-file-before/cases.trx`） · 并发凭据反例（`catalog-protected-before/cases.trx`） · [文件大小与所有权测试](../tests/ClashTray.Core.Tests/EndpointProvisioningRecoveryTests.cs)

让 Windows 文件句柄暂时禁止替换 DPAPI 文件或 CA 文件。改前删除已经落盘，页面仍保留已删除的端点，四种组合全部失败。新实现先在目录内持久化待清理的引用名；重启时查当前所有权，已被其他端点接手的引用会保留。另有两个反例表明，归还凭据后若目录本身只读，清理记录也可能无法改写。当前实现继续提供可读端点，原记录在下次加载时可安全重试。删除后的四种交错（`catalog-retirement-before/cases.trx`） · 只读目录反例（`catalog-receipt-before/cases.trx`） · [清理和恢复](../src/ClashTray.Core/Endpoints/EndpointCredentialCleanup.cs)

页面用三个并发读取者交错执行选择、删除、重建、改名与重新加载。两种初始选择均验证每份快照恰好包含一个与活动控制器相同且已启用的端点。改前两次都能通过列表接口改写已交付的快照。现在合并目录只读，旧快照保留原描述，本机端口改变后下一次读取立即跟随实际绑定。可写快照的反例（`catalog-view-before/cases.trx`） · [页面并发回归](../tests/ClashTray.Core.Tests/RuntimeEndpointTests.cs)

在同一连接上把同一份 CA 的 DER 和 PEM 交替送回编辑入口，两种起始编码都曾触发换引用。现在先解析为 DER 再比较，格式转换保留会话和凭据引用。另从 Git 提取 `b1e6fe9` 与 `3e5c968` 的原始证书存储，核对源码 blob 后执行同一项属性测试。将三种 CA 声明（缺失、否、是）、四种签名用途与 PEM／DER 交叉，每版共 24 项。父提交接受全部输入，18 项失败；原修复 24 项通过。每次拒绝候选也要求原信任锚逐字节保留。编码反例（`catalog-ca-encoding-before/cases.trx`） · 历史父提交（`stored-ca-history-b1e6fe9/cases.trx`） · 原修复（`stored-ca-history-3e5c968/cases.trx`） · [当前属性](../tests/ClashTray.Core.Tests/EndpointStoreTests.cs)

## 页面快照的三版实测

基准从桌面运行时的 `AppSnapshot` 入口读取页面。使用停止的本机核心和预先装载的 0、8、32 个远端；每组先后核对活动端点、目录顺序与成员。每次运行预热 3 批、采样 11 批，三份 Release 核心按轮换顺序在九个独立进程中运行。测量程序集的 SHA-256 全部相同；三份核心程序集的 SHA-256 各不相同。[可直接运行的基准](../tests/ClashTray.PerformanceHarness/RefreshPathBenchmark.cs) · 全部样本与程序集哈希（`editor-snapshot-final-comparison.json`）

| 已存远端 | 改前 ns/次 | A 同时读取目录与会话 ns/次 | B 复用已校验目录 ns/次 | 改前/B | 改前 → B 分配字节/次 |
|---:|---:|---:|---:|---:|---:|
| 0 | 405.1 | 253.2 | 102.0 | 3.97× | 1,056 → 344 |
| 8 | 5767.9 | 5584.6 | 101.9 | 56.60× | 6,232 → 344 |
| 32 | 20623.4 | 20288.3 | 101.2 | 203.79× | 20,512 → 344 |

A 消除了目录与会话跨版本读取的竞态，仍会为每个端点重做 URI 规范化、查重和列表构建。采用的 B 在目录重载或本机端口改变时重建只读列表，其他读取直接复用。每次快照仍投影当前状态与指标。这组实验计时截止于生成页面快照，窗口渲染、网络传输和 Mihomo 转发不在计时范围内。可在仓库根目录运行 `dotnet run --project tests/ClashTray.PerformanceHarness -c Release -- --catalog-snapshot`。

## 设置页的编辑与握手反馈

在连接信息提交前让另一次操作修改端点的启用状态。改前，关闭端点后再完成改名会把它重新启用；三种传输模式均拒绝保存禁用状态的凭据。握手得到 401、403 或 404 时，运行时已有错误状态，表单却把正常返回的空会话当作“已切换”。11 项检查中 10 项失败。当前实现将持久化校验和网络准入分开，表单保存沿用提交时的启用状态，反馈按本次选择在状态机内取得的修订号展示。另在打开表单后分别改掉地址、名称和信任方式，改前三个过期草稿均可覆盖已提交的更改；现在在写入凭据前检查原连接信息。保存与握手反例（`editor-domain-before/cases.trx`） · 并发冲突反例（`editor-conflict-before/cases.trx`） · [设置编辑测试](../tests/ClashTray.Core.Tests/SettingsEndpointEditorTests.cs)

在真实 WinUI 控件中，选中本机和外部删除当前行都曾保留远端密码草稿，禁用行仍可点连接或测试，列表也忽略了刚送达页面的快照。另逐一切换八种会话状态，断开、认证失败、证书失败、不兼容和失败五种状态都无法从原行重新连接。现在控件读取同一份快照的目录和状态。通过实际保存按钮还验证了提交期间继续输入、第二次保存更新同一记录，以及提交期间切换到别的草稿。测试使用独立用户数据目录。四项控件反例（`editor-native-before/endpoint-editor-checks.json`） · 五种重试反例（`editor-retry-before/endpoint-editor-checks.json`） · 最终原生结果（`editor-rendered-final-2/endpoint-editor-checks.json`）

从 Git 编译父提交 `517f3f8` 与修复 `fb02b06`，分别核对证书引用存在或缺失、有无密钥、启用或禁用和三种传输方式的 24 种组合。父提交接受了八种不应引用 CA 的记录。原修复通过全部 24 项；拒绝时还检查隔离文件逐字节保留原内容。父提交（`metadata-trust-history-517f3f8/cases.trx`） · 原修复（`metadata-trust-history-fb02b06/cases.trx`） · [当前属性测试](../tests/ClashTray.Core.Tests/EndpointMetadataTrustTests.cs) · [可重跑的双版本比较](../tests/Test-HistoricalEndpointMetadata.ps1) · 逐项确认的 48 条结果（`editor-history-replay/results.json`）

32 个远端均未改变时，判断设置列表是否需要重绘的三版中位数分别为 3,645.1 ns（拼接字符串）、457.2 ns（通用序列比较）和 125.7 ns（当前实现）。当前实现快 29.0 倍，每次分配从 15,280 B 降至 0 B。测量覆盖比较操作，完整 XAML 渲染另由原生控件回放验证。[基准入口](../tests/ClashTray.PerformanceHarness/RefreshPathBenchmark.cs)

## 最终验收

Debug 和 Release 完整解决方案均为零警告、零错误。最终 Release 通过 **1,391 项单元测试、80 项集成测试**，零跳过。端点、传输、快照与端口专项通过 267 项。另外四个独立进程分别完成 61 项会话与目录回归，各轮两核心 A → B → A 均通过。固定版本 Mihomo v1.19.34 的归档 SHA-256 与发行清单一致，实际启动的 EXE 和归档内的唯一 EXE 哈希也一致。完整单元测试（`editor-verified-final-release/core.trx`） · 完整集成测试（`editor-verified-final-release/integration.trx`） · 专项结果（`editor-verified-final-focused/cases.trx`） · 会话重复第四轮（`editor-verified-repeat-core-4/cases.trx`） · 两核心重复第四轮（`editor-verified-repeat-service-4/cases.trx`） · 归档和执行文件哈希（`catalog-verified-pinned-binary.json`）

基线有 932 项单元测试和 69 项集成测试。逐项比对通过记录的类名、方法名与用例名称，926 项单测和全部 69 项集成仍以原名称通过。其余六项中，四项已展开为数据行，另两项分别追溯到订阅回滚的运行／停止组合，以及旧版系统代理所有权恢复用例。逐项比对与六项映射（`editor-verified-baseline-comparison.json`）

五批 46 份快照在原生 WinUI Dispatcher 上交错送达。本轮逐批读回的端点为 office、local、local、home、office，端点标签、核心管理按钮和托盘状态均符合每批最后一次选择。控件读回（`editor-rendered-final-2/desktop-dispatch-checks.json`）

原生 WinUI 回放核对端点失联与重连时的操作可用状态、日志清空、设置保存期间继续编辑及保留历史格式。隔离进程正常退出，23 份顶层 JSON 诊断可解析。独立诊断模式强制使用简体中文，实际读取了自动切换错误文字与设置卡片可见性，并在五档 DPI 下加载了 70 个图标位图。远端状态（`editor-rendered-final-2/remote-freshness-checks.json`） · 设置页（`editor-rendered-final-2/settings-sections-checks.json`） · 设置草稿（`editor-rendered-final-2/settings-draft-checks.json`） · DPI 和图标（`editor-rendered-final-2/windows-icon-checks.json`）
