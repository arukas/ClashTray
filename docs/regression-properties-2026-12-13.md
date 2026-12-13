# 历史修复的生成性质与验证边界（2026-12-13）

[原索引](regression-history-2026-12-09.md)中 111 条旧修复按原顺序列出，基线后 8 条另列于末尾。16 条补充历史沿用原索引。每行只说明对应修复的一项可核验行为，多问题提交其余部分仍需参照原索引。

旧表中 97 条修复各有至少一项业务行为关联生成或枚举检查，合计 73 个不同的性质方法。其中 59 行沿用已有性质，38 行选用本轮新增的 17 个方法及扩展的 6 个方法。部分提交只覆盖其中一项行为，具体限制见每行末尾。

- 性质按输入集合、组合或事件序列核对同一业务约束。一个方法可以服务多条修复。DataRow 数量、重复运行次数和 TRX 用例数均不计作性质数。
- “本轮性质”表示本轮直接运行并核对的变更。最终定向结果为 Core 29/29、Integration 2/2，按方法和类去重为 23 个。
- 两条安装修复有静态顺序检查和 [511 组保护条件变异](../tests/packaging/Test-InstallerVerificationGuards.ps1)。Windows 拒绝启动模拟服务事务 EXE，六项未执行，保留缺口。外部十二行由 WinUI、构建与 Inno 单独核验。
- 最终用本轮 Release 全量结果核对，单元 1460、集成 91，均零失败零跳过。见[逐次验证记录](verification-2026-12-13.md)。

使用 PowerShell 7 从仓库根目录运行 `./tests/Test-HistoricalRegressionProperties.ps1 -ResultsDirectory <完整结果目录> -IncludeIncremental`，仅查旧表时可省略末尾开关。完整目录需含 core.trx 和 integration.trx。若使用旧基线，另传 `-TargetedDirectory <本轮定向结果目录>`，两份同名 TRX 必须覆盖标为“本轮性质”的方法。校验沿用旧脚本的提交与通过方法解析，检查缺行、重复、外部分类及方法名，不自动判断断言语义。

| 提交 | 类型 | 方法 | 输入域、断言与边界 |
|---|---|---|---|
| `f046435` | 性质 | `GeneratedRulesOnlyMappingsKeepEveryRuleAndOneManagedController` | 规则缩进、键引号与文档标记组合，逐条保留规则且受管控制器唯一。限导入部分，面板生命周期另验 |
| `710c3ff` | 性质 | `MalformedReleaseMetadataIsNeverInterpretedAsAStableUncheckedUpdate` | 畸形发行元数据，不能误认作可免校验的稳定更新 |
| `0b6b3d3` | 缺口 | `UpgradePreservesRegistrationAndFilesUntilNewServiceIsVerified` | 脚本顺序和 511 组保护条件变异通过，服务验证失败须保留卸载信息。模拟事务 EXE 被拒，未验证运行时回滚 |
| `15eef0a` | 缺口 | `UpgradePreservesRegistrationAndFilesUntilNewServiceIsVerified` | 同补丁另一提交，注册及文件提交须晚于服务确认。六项模拟事务均未执行 |
| `0dc6ca2` | 本轮性质 | `OnlyAuthoritativeCatalogRemovalCanForgetSubscriptionAttempts` | 三订阅成功与保留子集，查看部分目录不丢调度记录，只有实际移除再加入才立即重试。限该提交调度变更，延迟服务恢复沿用例测，安装事务未执行 |
| `43dd2f5` | 性质 | `EveryPersistableRefreshTimestampProducesARepresentableDeadline` | 极端上次刷新时间与间隔，截止时间饱和且可表示。安装事务仍缺执行证据 |
| `f794f54` | 性质 | `ProviderEndpointsUpdateIndependentlyInEveryFailureCombination` | 两类提供方独立故障与恢复，本地和远端互不抹除健康数据 |
| `0c60d80` | 性质 | `AuthorityAndEscapedPathSurviveTrimmingForEveryAcceptedScheme` | 协议、主机与转义路径组合，去空白保留地址语义。对话框停留另验 |
| `bf3b36e` | 性质 | `ControllerChangesAndMissingMetricsBreakHistoryInEveryShortEventSequence` | 控制器切换与指标缺失的短序列，历史不得跨会话延续 |
| `8a7c3ab` | 性质 | `ChangingBuildMetadataNeverChangesTheDisplayedReleaseOrPrerelease` | 多补丁号、预发行后缀与构建元数据，显示版号不带构建信息 |
| `334e6ae` | 性质 | `EveryReentrantBurstDeliversTheNewestAppAndNewestPendingLocalRevision` | 回调内多次发布，应用与待发本机修订最终均为最新 |
| `b455557` | 性质 | `ServiceStartAndRestartGrantBoundDesktopIdentityQueriesBeforePublishingReady` | 启动及重启后桌面身份查询和三种模式操作，确认权限后才就绪。沿用官方核心基线 |
| `ad2ec57` | 本轮性质 | `CleanupWaitsForEveryDistinctLeaseInAnyReleaseOrder` | 三租约全排列及重复释放，关闭后拒绝新工作，最后一份释放才接管 |
| `c709a47` | 性质 | `EverySubsetOfCanceledWaitersPreservesTheSharedOperation` | 两类合并入口、取消策略及四等待者取消子集，存活调用共享结果，全部退出按策略收尾 |
| `2a25f75` | 性质 | `SkippingAnUnavailablePageCannotConfirmItsRecovery` | 五组资源非空故障子集与逐项恢复，跳过故障页不能确认恢复 |
| `0cfbbf7` | 本轮性质 | `RemotePageChangesPublishOnlyRequestedListsAndRequireFreshMetricsToRecover` | 五页流量失败再恢复，确认时间冻结、拒写，成功后恢复连接与新读数 |
| `8a65698` | 性质 | `EveryExternalResetAfterCommitPreservesTheEntireState` | 外部重置与恢复或卸载，保留全部外部状态 |
| `3461062` | 本轮性质 | `IndependentTimeoutOverridesCannotDisableAnotherBudget` | 读、写与握手预算各取缺省、正数、零、无限，拒绝非法组合且无隐藏 HTTP 超时。密钥限额另有例测 |
| `fe402e6` | 性质 | `ReleaseRefsVersionsChecksumsAndInstallerMetadataAgree` | 正式与预发行、不同引用和变体，校验链接资产名等于上传资产名 |
| `a69de82` | 本轮性质 | `EveryToggleBurstJoinsOnlyTheOriginalTargetUntilCompletion` | 四个布尔意图全排列，同向共享、反向忙碌、完成后可反转。限并发层 |
| `88f3035` | 性质 | `CatalogCommandPairsKeepPublishedSelectionAndStoredEndpointsInAgreement` | 两种起点与目录命令对，每步应用快照与存储和选择一致 |
| `b0a815c` | 性质 | `BothLanguagesExposeIdenticalKeySetsWithNonEmptyValues` | 全部中英文资源键、值及占位符，集合一致、非空且参数匹配 |
| `31f3008` | 本轮性质 | `OnlySigningRootsAndMatchingLeavesPassTheSocketTrustPolicy` | 多种密钥用途、正确或错误根和 TLS 错误位，通过 API 创建的套接字必须执行自定义信任回调 |
| `3df526c` | 性质 | `RecoveryStateDoesNotOfferEnableThroughTheSettingsSwitch` | 核心状态、忙碌和可写组合，恢复状态不能从设置开关启用 |
| `c201a09` | 性质 | `InitialHistoryPreservesLiveIdentityAcrossEveryBoundedOverlap` | 有界历史与实时日志重叠量，合并保留实时条目身份 |
| `f064f5f` | 本轮性质 | `BackgroundFailurePublishesTheWarningToBothSnapshotConsumers` | 四类故障、四种敏感文本和三个前缀长度，两套快照包含同一告警且不泄露标记 |
| `9ea0265` | 性质 | `EveryCanceledSubsetOfQueuedRuleResumeAndSelectionCommandsPreservesConfirmedState` | 排队的规则、恢复与选择命令取消子集，确认状态仅受有效命令影响 |
| `a77023b` | 外部 | — | WinUI 隔离回放通过，分批派发快照后核对最终面板版本及托盘状态 |
| `439ab8f` | 性质 | `PublishingDuringDebounceNeverPairsANewContextWithAnOlderDecision` | 连续发布网络版本，含订阅重入，已发布的决策版本须与上下文匹配且不倒退 |
| `10a24b6` | 性质 | `EveryCanceledSubsetOfQueuedRuleResumeAndSelectionCommandsPreservesConfirmedState` | 排队取消子集，规则保存与恢复不能绕过设置写入 |
| `f3e3e47` | 性质 | `ReimportingActiveConfigurationRefreshesSnapshotAfterNoOpSelection` | 三次导入或重选的全部序列，磁盘、活动行和桌面所见名称一致 |
| `95b9429` | 本轮性质 | `PageDemandChangesCannotCommitOrWaitOnBlockedRuntimeWrites` | 校验阻塞时遍历页面与显隐，完整和按需刷新可完成，重载前后保留选择 |
| `1ef1cd4` | 本轮性质 | `PageDemandChangesCannotCommitOrWaitOnBlockedRuntimeWrites` | 删除保存阻塞时遍历页面与显隐，释放前仍有活动项，释放后配置清空 |
| `b1c9934` | 本轮性质 | `PageDemandChangesCannotCommitOrWaitOnBlockedRuntimeWrites` | 模拟安装阻塞时遍历页面与显隐，刷新不等安装，安装只派发一次 |
| `3f376b9` | 本轮性质 | `EndpointSelectionDoesNotWaitForLocalControllerMutation` | 本机写回分别晚于连接开始或 A、B、A 选择完成，不阻塞新会话，不改远端模式 |
| `e0fb8f7` | 性质 | `LocalCacheCommandsPublishFreshSnapshotAfterCompletion` | 三次 DNS 或 FakeIP 清理组合，命令完成后指标与两类快照刷新。限缓存写入分支 |
| `d4b394f` | 本轮性质 | `ManualRefreshDoesNotHoldMutationLane` | 阻塞版本读取时遍历三种模式，写入可进入且仅一次，快照与回读一致 |
| `bbce972` | 性质 | `LocalCacheCommandsPublishFreshSnapshotAfterCompletion` | DNS 与 FakeIP 三步序列，逐次核对 HTTP 请求、指标与双快照 |
| `d7d91e8` | 性质 | `RuntimePublishesRemoteSessionStateAndDisconnectsStaleMetadata` | 三个本机模式命令，远端已连接时不增加远端 PATCH，远端模式不变。托盘控件另验 |
| `75f55a2` | 本轮性质 | `RemotePageChangesPublishOnlyRequestedListsAndRequireFreshMetricsToRecover` | 五页即时刷新，逐页检查连接、代理、规则及提供方请求集合与指标 |
| `3f5a9b5` | 性质 | `PanelActionsRequireAKnownEndpointKindAndConfirmedWritableSession` | 端点类型、能力、会话及可写状态组合，远端不获本机网络权限 |
| `df7bf64` | 本轮性质 | `RemotePageChangesPublishOnlyRequestedListsAndRequireFreshMetricsToRecover` | 逐页改变上传量并注入故障，主动刷新只接受确认值，恢复后更新 |
| `4e5e754` | 性质 | `CatalogCommandPairsKeepPublishedSelectionAndStoredEndpointsInAgreement` | 两个初始选择与目录命令对，核对统一应用快照中的选择与目录。原生消费另验 |
| `ed4361a` | 本轮性质 | `EndpointSelectionDoesNotWaitForLocalControllerMutation` | 改变本机回执相对 A、B、A 的到达时机，发布端点与最终会话一致 |
| `142a851` | 本轮性质 | `DemandRefreshDiscardsResponseAfterBindingChangesDuringRequest` | 31 个非空刷新需求，响应前绑定失效不得提交任何旧快照 |
| `272d90b` | 性质 | `ShutdownDuringCallbackCancelsEveryReentrantWaiter` | 三次重入排队或等待组合与终止标志，等待者仅在发布后完成或随关闭取消 |
| `05288ab` | 性质 | `CatalogCommandPairsKeepPublishedSelectionAndStoredEndpointsInAgreement` | 两种起点与目录命令对，逐步核对存储和两类快照 |
| `3e5c968` | 性质 | `StoredTrustAnchorsRequireCaConstraintsAndSigningUsageInBothEncodings` | CA 声明、密钥用途与编码组合，拒绝无效证书且保留旧锚 |
| `4159861` | 本轮性质 | `OnlySigningRootsAndMatchingLeavesPassTheSocketTrustPolicy` | 签名、吊销及证书签名用途组合，不能签证书的根在创建传输时被拒绝 |
| `fb02b06` | 性质 | `StoredCertificateReferencesFollowTheTrustModeRegardlessOfAvailabilityOrSecret` | 信任模式、引用、可用性和密钥组合，不适用证书引用被隔离，原字节保留 |
| `517f3f8` | 本轮性质 | `BothProtocolsStayOnTheValidatedOriginBeforeDispatch` | 协议、三类主机、三端口及混合斜杠和绝对地址，REST 拒绝前零派发，套接字拒绝跨源 |
| `ad5bbc3` | 本轮性质 | `OnlySigningRootsAndMatchingLeavesPassTheSocketTrustPolicy` | 正误信任根与八种 TLS 标志，系统无错也不能信任错误根。限套接字回调，真实 REST 沿用例测 |
| `fb74e3c` | 性质 | `PanelActionsRequireAKnownEndpointKindAndConfirmedWritableSession` | 非法类型与能力组合，面板拒绝未知端点操作。命令层另有例测 |
| `777847c` | 本轮性质 | `BothProtocolsStayOnTheValidatedOriginBeforeDispatch` | HTTP 与 HTTPS、DNS 与两类 IP、默认与显式端口，REST 和 WS 保留配置来源与路径 |
| `b9d3af1` | 本轮性质 | `BothProtocolsStayOnTheValidatedOriginBeforeDispatch` | 各种来源上检查传输绕过系统代理及 API 套接字代理为空 |
| `573fad3` | 性质 | `EveryRuleFieldBoundaryRoundTripsOrPreservesThePreviouslyAcceptedFile` | 字段长度与数量邻域，合法输入往返，拒绝后旧文件不变 |
| `4d2332b` | 本轮性质 | `BothProtocolsStayOnTheValidatedOriginBeforeDispatch` | 两种协议交叉全部传输安全枚举，明文须明确确认，HTTPS 仅接受匹配信任模式 |
| `59017a6` | 性质 | `RouteObservationAgreesWithEveryPossibleIdentityOfTheAdapter` | 适配器身份集合与路由掩码组合，路由归属符合适配器身份。限关闭探测层 |
| `f20327d` | 本轮性质 | `SubscriptionTransactionsPreserveProtectedMetadataAndTheLastAcceptedPair` | 三步接受、拒绝或持久回滚，重开存储后恢复最近接受的内容和元数据 |
| `9ce1721` | 外部 | — | WinUI 隔离回放通过，重载图标与八种核心状态的图标、提示和读屏名称 |
| `e3fb237` | 外部 | — | WinUI 隔离回放通过，五档 DPI、两种主题与七状态下的 HICON 位图尺寸 |
| `d8c6316` | 外部 | — | Inno 正式与 RC 交叉 Full 与 NoCET 四组合编译通过，权限语法通过，未验证事务执行 |
| `d001105` | 性质 | `ShutdownDuringCallbackCancelsEveryReentrantWaiter` | 重入排队与等待组合，非关闭时合并为一次后续发布，关闭时不再发布 |
| `a11be59` | 性质 | `RepeatedRedactionPreservesEveryMaskedUrlAndItsSentencePunctuation` | URL 协议、凭据、查询或片段及标点组合，多层脱敏保持掩码与标点 |
| `50955e1` | 本轮性质 | `SubscriptionTransactionsPreserveProtectedMetadataAndTheLastAcceptedPair` | 三步事务全组合，重开后地址往返，元数据必须有非空保护字段且无明文标记。旧格式迁移另有例测 |
| `0c720e1` | 本轮性质 | `RecoverySharesTheOriginalDeadlineAndNeverRedispatchesAnUncertainCommand` | 八命令与两阶段取消或不取消，恢复共用原期限令牌。具体秒数由原策略例测检查 |
| `83892d5` | 本轮性质 | `QueuedLifecycleCancellationAndFactoryFailuresNeverPublishAProcessIdentity` | 验证阻塞时四种排队命令取消子集，取消等待有界，故障后操作锁可再用。限排队等待，真实进程和继承管道超时沿用例测 |
| `20bcadc` | 性质 | `AllNonObjectJsonRootsAllowStartupAndPreserveTheOriginalForRecovery` | 非对象 JSON 根节点，启动恢复默认且保留原始文件 |
| `8e2a37f` | 本轮性质 | `SharedDelayWaitersObserveOnlyTheirOriginalControllerGeneration` | 两等待者取消子集交叉同地址换代，旧结果被拒绝，存活同代调用共享，之后可再测 |
| `627244d` | 性质 | `EveryInterruptedFileChangeCanBeRecoveredTwice` | 安装或回滚写入进度交叉恢复进度，两次恢复均保留一致代次 |
| `67fb0e1` | 本轮性质 | `SubscriptionTransactionsPreserveProtectedMetadataAndTheLastAcceptedPair` | 三步候选接受、拒绝与回滚，每次校验后清理候选，拒绝不改变任何已接受文件 |
| `90896a7` | 本轮性质 | `UnhealthyCoreNeverReappliesProxyAcrossPreferenceAndRevocationSequences` | 开关及撤销三步穷举，偏好随请求保存，实际代理与快照关闭，无启用调用 |
| `37e048e` | 外部 | — | 退役 Mini 父版和修复版各 96 项已回放，父版 34 项违反前置要求，修复版 0 项 |
| `b9184ef` | 外部 | — | WinUI 隔离回放通过，200 节点列表末组可达及搜索，物理滚轮另验 |
| `f3982b2` | 外部 | — | 构建零警告零错误，应用发布分析器门禁 |
| `7d05b73` | 外部 | — | 构建零警告零错误，Debug 与 Release 应用分析器边界 |
| `d119960` | 外部 | — | 构建零警告零错误，严格可空编译 |
| `1bb9164` | 性质 | `OwnedStartupEntryRequiresTheExactCommandAndRegistryType` | 启动命令文本和注册表类型组合，仅精确匹配才认领 |
| `c95bcbc` | 性质 | `EverySubsetOfSubsequentSettingsEditsSurvivesSaveCompletion` | 保存期间字段编辑子集与完成结果，未提交的新编辑不被覆盖 |
| `cf69b61` | 性质 | `GroupAndSingleMeasurementsAgreeForEveryDelayToken` | 各种延迟令牌，整组与单节点的解析一致。活动项另有名称枚举 |
| `313b66f` | 本轮性质 | `RootPortReplacementLeavesImportedNodesAndGroupMembershipIntact` | 节点名、端口、根键位置与组布局交叉，保留组成员且不注入过滤条件 |
| `e1f7fe6` | 性质 | `ReleaseRefsVersionsChecksumsAndInstallerMetadataAgree` | 正式及预发行与显式版本覆盖，安装器文件版本为纯数字。四种 Inno 编译已通过 |
| `d5b54ac` | 性质 | `ReleaseRefsVersionsChecksumsAndInstallerMetadataAgree` | 分支与标签引用组合，手动发布参数指定版本标签与目标提交 |
| `02b8fb4` | 外部 | — | WinUI 隔离回放通过，删除确认四种交互组合 |
| `29140a1` | 本轮性质 | `RecoverySharesTheOriginalDeadlineAndNeverRedispatchesAnUncertainCommand` | 各命令结果未知与取消时机，最多一次仅恢复请求，保留原标识与已派发状态。运行时回退另有例测 |
| `cbe488a` | 性质 | `MenuResourceAndCommandAgreeForEveryConfirmedState` | 已确认状态组合，菜单资源和可执行命令一致。实际重复点击另验 |
| `a2d64af` | 性质 | `GeneratedChunkPartitionsPreserveTheBoundedLineSequence` | 输入分块组合，有限长度日志行序列不受分块影响 |
| `d35864c` | 性质 | `ProviderCountsAreNonnegativeAndSaturateWithoutDiscardingTheProvider` | 计数字段边界组合，负值归零、溢出饱和且不丢提供方。列表长度另有例测 |
| `f81d7ba` | 性质 | `SavingUnknownFieldsEitherRoundTripsOrLeavesTheReadableOriginalIntact` | 扩展字段大小邻域，可读往返或拒绝且保留旧文件 |
| `542585b` | 外部 | — | WinUI 隔离回放通过，核心停止时三个本机模式命令均显示错误提示 |
| `95126f4` | 性质 | `FirstRepresentableMetricWinsIncludingZero` | 指标别名与取值组合，首个可表示值胜出，包括零 |
| `4b3ffc3` | 本轮性质 | `FailureAfterStagingPreservesTheOriginalAndRemovesOnlyItsOwnTemporaryFile` | 三种配置路径交叉取消或提交失败及普通、GUID 暂存文件的四种子集，只删除自身暂存，原件及其他暂存内容不变 |
| `67c7aaa` | 性质 | `CopiedOrMismatchedProfileMetadataCannotReplaceAnotherProfile` | 复制或错配的元数据标识，不能替换其他配置 |
| `431b00e` | 本轮性质 | `StoppedCoreRejectsBothTunDirectionsAcrossPayloadBoundaries` | TUN 双方向、端口边界、启用位及密钥，非法载荷和无核心分别拒绝 |
| `a4176ff` | 本轮性质 | `CoreUpdaterRejectsOversizedArchiveBeforeDownloadingBody` | 128 MiB 邻域与整数极值，超长声明不得读取正文，不安装核心或元数据 |
| `01159fc` | 性质 | `PersistedManualSuccessResetsOnlyThatSubscriptionsFailureStreak` | 改变连续失败次数与订阅顺序，每次检查原因及退避期限，手动成功只清除目标失败。桌面提示另有回环矩阵 |
| `34c4fea` | 性质 | `EveryRestVerbStopsReadingAtTheFirstExcessByte` | 各 REST 方法与三个长度上界，首个超限字节停止读取 |
| `ec97800` | 性质 | `EveryInvalidFieldIsRejectedBeforeRuntimeOrStorageChangesAndRecoveredFromDisk` | 各设置非法值持久化后重新加载，退回安全设置并报告恢复 |
| `d7d1655` | 性质 | `EveryInvalidFieldIsRejectedBeforeRuntimeOrStorageChangesAndRecoveredFromDisk` | 逐字段非法补丁，在改变运行时或持久化前拒绝 |
| `a36213c` | 性质 | `UnstructuredScalarLogFramesProduceNoEntries` | 标量 JSON 日志帧枚举，解析不抛出也不生成条目 |
| `bf6bc3f` | 性质 | `OnlyStatesReachableByOrderedRegistryWritesCanBeRecovered` | 应用、恢复及释放阶段交叉写入进度与注册表值掩码，只有有序写入可达状态才能恢复 |
| `7926557` | 本轮性质 | `LockedDeleteMarkerCannotDelayOrChangeAnotherProfilesRecovery` | 两份 YAML 存亡与锁定目标组合，可读记录先独立恢复，解锁重开后按 YAML 存亡核对目录和元数据字节 |
| `c9d2570` | 性质 | `LegacySelectionSurvivesRefreshAndDeletionCannotSelectADifferentProfileOnRestart` | 七种旧活动标记组合及多次启动，刷新和删除不误选其他配置 |
| `6cca46e` | 外部 | — | WinUI 隔离回放通过，七状态托盘重建与窗口过程保留，未重启 Explorer |
| `22dc989` | 本轮性质 | `OnlyManagedYamlAndWorkingDirectoryPairsReachCoreVerification` | 配置与工作目录各四种位置交叉三扩展名，仅受管 YAML 对进入核心校验，均不产生绑定 |
| `204ebce` | 本轮性质 | `RootPortReplacementLeavesImportedNodesAndGroupMembershipIntact` | 行内与块节点、端口边界、类似键的名称与根键位置，替换唯一根端口，嵌套文本不变 |
| `8e7bfb1` | 性质 | `BothPipeDirectionsMeasureTheFirstFrameInUtf16Characters` | 请求响应长度邻域及不同换行，按 UTF-16 首帧字符计限 |
| `2a6450c` | 本轮性质 | `QueuedLifecycleCancellationAndFactoryFailuresNeverPublishAProcessIdentity` | 启动、重启、停止、验证交叉取消与工厂失败，未取消的启动各执行一次，失败不生成进程身份或代次 |
| `b2add4f` | 性质 | `OnlyCompleteX64ExecutableImagesPassArchitectureValidation` | 本机映像截断位置与 DLL 对照，架构校验只接受完整 x64 可执行映像 |
| `9863b49` | 性质 | `BothRuleRepresentationsPreserveUnicodeAtEveryDisplayBoundary` | 两种规则格式与 Unicode 显示长度邻域，截断保持字符完整。真实核心互通沿用基线 |
| `c6df142` | 性质 | `NonzeroFractionalDigitsCannotRoundIntoAValidIntegerSetting` | 数字设置字段、区域与小数输入，非零小数不可舍入成有效整数 |

## 基线后修复

增量的 7 个方法在完整 TRX 中共 20 个用例。× 后为最少不同命名用例数。工作流静态检查使用 10 种错误写法，不执行发布。

| 提交 | 类型 | 方法 | 输入域、断言与边界 |
|---|---|---|---|
| `93a712c` | 增量性质 | `DelayFlightsAreIndependentAcrossRepeatedReturns` × 4 | 节点或组在 2 与 5 代会话间交替，只有同代请求共享。 |
| `28bfc2c` | 增量性质 | `ControllerPortRoundTripPreservesEachCommittedSnapshot` × 2 | 两种 TUN 初态走端口 A→B→A，每步核对设置和实际绑定。 |
| `9f76d4d` | 增量性质 | `AdapterHealthTruthTableRequiresPositiveEvidenceForShutdown` × 1 | 7 种状态与 256 组标志，未知路由不能确认关闭。 |
| `5b92efc` | 增量性质 | `RepeatedRefusalsRequireFreshHealthChecks` × 2 | 连续拒停含探测失败，每次都重查，禁止重复停止。 |
| `459b0f8` | 增量性质 | `MissingBackupBlocksBothEntriesUntilRepair` × 4 | 刷新和重导交替，修复备份前不得下载，恢复后再提交。 |
| `5cfd27c` | 增量性质 | `SubscriptionHandshakeMessageIsIndependentOfUrlAndSpecificToTls` × 1 | 全部 HTTP 错误类型与两个地址，外层提示不暴露地址，只有 TLS 分类提示握手失败。 |
| `d78b960` | 静态 | `Test-ReleaseSentryDsn.ps1` | 仅使用根环境中的仓库变量，十种变异均拒绝。 |
| `88c4f8f` | 增量性质 | `ProxyCommitTracksLossAfterObservationAcrossEntries` × 6 | 三个代理入口与两种健康状态转换，核对代理实态、偏好及解绑。 |
