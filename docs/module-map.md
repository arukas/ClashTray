# 模块与依赖边界

## 按问题找入口

表中路径从 `src` 开始。先看负责决策的文件，再沿右列找到执行读写或渲染的位置。

| 要查什么 | 从哪里看 | 配合文件的职责 |
|---|---|---|
| 点击托盘与刷新面板 | [桌面命令](../src/ClashTray.App/Shell/App.DesktopCommands.cs) | [快照派发](../src/ClashTray.App/Shell/App.SnapshotDispatch.cs) 合并更新，[窗口导航](../src/ClashTray.App/Shell/MainWindow.Navigation.cs) 决定页面何时创建 |
| 行内容与筛选 | [连接页](../src/ClashTray.App/Pages/ConnectionsPage.xaml.cs)、[日志页](../src/ClashTray.App/Pages/LogsPage.xaml.cs) | [连接行](../src/ClashTray.Presentation/Panel/ConnectionRowViewModel.cs) 和 [日志行](../src/ClashTray.Presentation/Panel/LogRowViewModel.cs) 处理展示值，保留原 XAML 命名空间 |
| 配置导入和订阅恢复 | [订阅操作](../src/ClashTray.Core/Runtime/ClashTrayRuntime.Subscriptions.cs) | [候选校验](../src/ClashTray.Core/Configurations/ConfigurationCandidateValidation.cs) 检查内容，[元数据存储](../src/ClashTray.Core/Configurations/ConfigurationMetadataStore.cs) 处理地址保护和迁移 |
| 运行配置和监听端口 | [运行文件构建](../src/ClashTray.Core/Configurations/RuntimeConfigBuilder.cs) | [TUN 重写](../src/ClashTray.Core/Configurations/TunConfigRewriter.cs) 处理块和行内映射，[监听计划](../src/ClashTray.Core/Configurations/MihomoListenerPlan.cs) 转换绑定，[端口分配](../src/ClashTray.Core/Networking/ControllerPortAllocator.cs) 处理候选选择 |
| 流量、内存和日志 | [控制器客户端](../src/ClashTray.Core/Controller/MihomoApiClient.cs) | [指标首行](../src/ClashTray.Core/Controller/MetricRecordReader.cs) 读取完整 JSON，[进程输出](../src/ClashTray.Core/CoreManagement/MihomoOutputLineReader.cs) 按行截断和排空 |
| 远端数据过期或重试 | [刷新协调](../src/ClashTray.Core/Controller/RemoteControllerRefreshCoordinator.cs) | [快照合成](../src/ClashTray.Core/Controller/RemoteControllerData.cs) 核对代次，[刷新失败](../src/ClashTray.Core/Controller/RemoteRefreshFailure.cs) 决定重读哪些资源，[重连退避](../src/ClashTray.Core/Endpoints/EndpointSessionBackoffPolicy.cs) 控制等待 |
| 系统代理恢复 | [恢复判断](../src/ClashTray.Core/Networking/SystemProxyTransactionRecovery.cs) | [事务日志](../src/ClashTray.Core/Networking/SystemProxyTransactionJournalStore.cs) 保存恢复证据，[注册表访问](../src/ClashTray.Core/Networking/WindowsSystemProxyRegistry.cs) 读写原始值 |
| 服务调用超时 | [服务客户端](../src/ClashTray.Core/ServiceClient/ServicePipeClient.cs) | [协议处理](../src/ClashTray.Core/ServiceClient/ServicePipeProtocol.cs) 核对身份和版本，[管道传输](../src/ClashTray.Core/ServiceClient/NamedPipeRequestTransport.cs) 负责连接和限时读写 |

## 程序集依赖

```mermaid
flowchart LR
    App[App / WinUI] --> Presentation[Presentation / 展示与命令]
    App --> Core
    App --> Contracts
    Presentation --> Core
    Presentation --> Contracts
    Service[Service / 特权入口] --> Core
    Service --> Contracts
    Core --> Contracts
```

| 项目 | 目录 | 归属 |
| --- | --- | --- |
| App | Shell / Pages / Infrastructure | 原生窗口与托盘、WinUI 控件、语言/平台接线；App.xaml/Program 保留入口 |
| Presentation | Commands / Settings / Endpoints / Panel / Shell / Interop | 可直接引用并测试的页面准入、提交草稿、端点编辑、展示投影、位置/退出策略和 Win32 声明；不引用 WinUI |
| Core | Runtime / Operations | 对外用例、生命周期事务、状态提交、退出资源保留、并发准入 |
| Core | Configurations / Yaml | 配置与订阅事务、候选校验、运行配置、共享 YAML 结构 |
| Core | Controller / Endpoints | REST/WebSocket、只读采集、会话代际、目录/凭据/传输 |
| Core | Networking / Settings | 监听与代理所有权、恢复；设置草稿/持久化/journal/提交 |
| Core | CoreManagement / ServiceClient / Windows / Infrastructure / Presentation | 核心文件/进程/更新、窄 IPC、真实 OS 能力、原子文件/有界集合、无 WinUI 的列表/节流策略 |
| Core | NetworkSwitching | 已有网络切换源码；生产未创建 SSID 观察源，入口继续隐藏 |
| Service | Hosting / Dispatch / Updates / Tun | 服务/管道、请求台账与统一串行化、核心更新事务、TUN 事务 |
| Contracts | Models / Snapshots / Service | 稳定状态/数据、展示快照、协议 3 与 IPC 载荷 |

`ArchitectureBoundaryTests` 验证项目引用方向、Core/Contracts/Presentation 不引用 App/Service/WinUI，以及生产不包含 Owned fixture 观察源。行为回归验证不同存储路径仍解析真实控制器端口并拒绝伪造进程身份，显式隔离环境不能访问正式服务、修改 Windows 代理或启动项；不限制合法构造函数的数量。`ServiceArchitectureTests` 禁止服务引用 App/Presentation 和桌面订阅、设置编辑、端点目录等用例。

Service 对 Core 的 friend 访问目前保留：生命周期确认和实际监听策略使用内部类型，共享它们无需公开整个基础设施 API。下面是当前服务源码引用的 Core 类型清单（Contracts 不计入）：

| 边界 | Core 类型 |
| --- | --- |
| 路径、更新、进程 | AppPaths、CorePathPolicy、CoreUpdateManifest、CoreUpdater、ManagedCoreVerifier、ManagedCoreOwnershipException、MihomoProcessManager、LocalCoreProcessIdentity |
| 启动、监听、绑定 | CoreStartupReadiness、CoreStartupObservations、CoreStartupTarget、CoreStartFailure、ControllerPortAllocator、ControllerPortAllocationResult、ListenerOwnerObservation、ListenerOwnerObservationScope、ListenerReadinessCancelledException、LocalPortBinding、MihomoEffectiveListenerPlan、MihomoListenerPlanAnalyzer、MihomoListenerPorts、PortPlanConflict、PortTransport、RuntimeBindingValidator、WindowsListenerOwnerTable |
| 控制器、配置、TUN | MihomoApiClient、MihomoDataParser、MihomoStreamException、EndpointTransportPolicy、RuntimeConfigBuilder、MihomoTunConfiguration |
| 准入、IPC、恢复 | BooleanSingleFlight、OperationBusyException、ServiceCommandException、ServicePipeClient、SystemProxyRecovery、ErrorSanitizer |

新增跨模块使用需要在对应事务中说明所有权、期限与代际判定；上述清单是维护入口，不替代服务自己的路径、ACL、协议及允许命令校验。Runtime 保留操作准入、轮询与最终状态提交；`ConfigurationStartupRecovery` 管理配置恢复重放和日志保留，`ServiceCoreReconciler` 管理已派发启动的限时观察和共用绑定准入。组件不另建操作锁，生命周期副作用仍由 Runtime 的既有门禁保护。

WinUI 主窗口负责控件更新、窗口定位和导航。启动时只构造代理页，规则、连接、日志和设置页首次导航时创建，后续复用。导航与窗口重新显示共用一次当前页面的快照投递。Presentation 中的 `PanelHeaderPresentation` 从当前控制器快照推导按钮状态和提示，模式切换、节点选择和代理组测速使用该快照提供的命令目标。`ProxyPage` 按组名和同名出现次序复用卡片，展开或搜索时才创建节点行。延迟与选中标记在原行更新，Provider 列表单独刷新。`PanelPageRefresh` 合并导航期间排队的刷新，`TrafficSampleBuffer` 在控制器代际变化或流量不可用时清空历史。Shell/SmokeTests 按页面组织 Debug 冒烟场景，Release 构建排除整个目录。WinUI XAML 位于 Pages/Shell 后，其 XBF 也保留相对目录。EXE 发布补拷贝生成资源时递归复制 XBF/PRI 并保留相对路径。

`CoreStartupPlan` 为一次启动保存配置和端口探测预算。服务收到首选端口和冲突策略，本地重试使用同一计划重建运行 YAML。`CoreLifecycleCoordinator` 追踪服务托管状态。已派发的启动结果未确认时，重复点击会继续等待核对。`RuntimeShutdownPlan` 根据核心托管方和网络状态确定退出清理项，执行流程和恢复报告使用同一份计划。

Configurations 中的 ConfigurationStore 负责配置文件与元数据，Subscriptions 和 Backups 分文件负责订阅下载提交与事务备份。候选配置校验、本地启动和服务启动使用 MihomoProcessOptions 构造进程参数，统一传入核心工作目录、配置文件和受管面板目录。

五个主页面只接收由一次 AppSnapshot 生成的 PanelSnapshotContext；页面数据、可写状态、能力、身份和命令代际来自同一观察。SettingsPage 保留普通设置草稿与本机网络开关，Pages/Settings 中的 EndpointSettingsSection、ProviderSettingsSection、CoreUpdateSettingsSection、NetworkRuleSettingsSection 分别拥有自己的控件与编辑状态。各组件复用父页面的命令 runner 和页面代际，离开页面仍抑制迟到的提示；端点与 Provider 使用类型化行模型和 XAML DataTemplate。网络规则入口继续隐藏。

[服务控制器](../src/ClashTray.Service/Dispatch/ServiceRuntimeController.cs) 管理操作串行化和关闭流程。[请求分派](../src/ClashTray.Service/Dispatch/ServiceRequestDispatcher.cs) 处理请求准入和重复请求，[状态查询](../src/ClashTray.Service/Dispatch/ServiceStatusQuery.cs) 检查运行绑定和健康状态。[TUN 后端](../src/ClashTray.Service/Dispatch/ControllerTunTransactionBackend.cs) 负责控制器读写、监听错误和状态修订，[路由表读取](../src/ClashTray.Service/Tun/WindowsTunRouteTableReader.cs) 获取 Windows 原生观测。ServiceCoreLifecycle 仍管理子进程、控制器、运行绑定和启动失败清理，关闭时须先确认 TUN 安全。

SnapshotPublishThrottle 的发布间隔和延时均使用可注入 TimeProvider 的单调时间，UTC 只用于日志/业务时间。节流回归使用手动时钟推进，验证突发合并、系统时间前拨/回拨、取消、故障和释放后请求，不依赖实际睡眠长度。
