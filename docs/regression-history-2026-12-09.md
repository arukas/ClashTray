# ClashTray 历史回归索引（2026-12-09）

文中的 TRX、JSON 和基准输出路径均相对于本地验收目录 `artifacts/audit-20261209/`。仓库保留可重跑的测试和基准源码。

基线为 `400147b`。本地全部引用可达 265 个非合并提交，其中 111 条标题以 `fix:` 开头。★ 表示当前 HEAD 第一条发行历史可达的 11 条修复提交。部分旧标签和分支包含重复补丁，一条提交也可能修复多个问题。此表按提交统计。

61 条修复可以把当时在测试目录新增的方法与本轮通过的测试按方法名对上。表中另列出新增生成用例和故障回放的方法。其余 50 条逐条列出当前可运行的对应检查或验证缺口。历史上要求全程持锁的操作已演进为按代次提交、读写分别调度，相关行引用当前并发契约。

将下表方法名逐项与最终 Release 两份 TRX 中通过结果的 testId 和 TestMethod.name 核对，111 行中有 99 行至少对应一个通过的测试方法。其余 12 行分别对应 7 个原生 WinUI 回放、3 个编译或分析器门禁、1 个真实 Inno 编译，以及 1 个退役 Mini 安装器的历史前置检查回放。该历史回放分别编译父提交、修复提交，在每版上核对 96 项结果。七份原生回放对应的提交、安装器 PE 版本和 Mini 对照结果均已重新读回。外部门禁读回（`catalog-verified-external-checks.json`） 单元结果（`editor-verified-final-release/core.trx`） · 集成结果（`editor-verified-final-release/integration.trx`）

“当前行为回归”涵盖普通例测、故障注入和状态机测试。“生成式回归”使用可复现的输入集合或事件序列。在仓库根目录运行 `./tests/Measure-HistoricalRegressionCoverage.ps1 -ResultsDirectory <发布测试目录>` 可重新核对本地 Git 提交、索引与两份 TRX。脚本遇到缺行、重复行、找不到或存在歧义的方法，以及未通过的测试都会报错。它还统计每个方法在 TRX 中的独立用例名称数量。最终有 41 条修复至少关联一个含多个独立用例名称的方法。逐条方法与用例数（`editor-verified-history.json`） 同一方法内部穷举的输入合并为一条记录，多个命名用例也可能只是普通样例。安装脚本顺序断言和编译门禁的证据限于各自的边界。

索引还核对附表里 16 条没有 `fix:` 前缀的提交。加 `-IncludeSupplementary` 可同时输出两张表的逐提交结果。旧检查器在附表写入不存在的提交或测试名时都报告成功；现有回归另验证重复列出提交、把修复移入附表也会失败。[四种索引错误的回归](../tests/Test-HistoricalRegressionIndex.ps1) · 新旧运行结果（`catalog-index-proof/results.json`）

| 提交 | 原始修复标题 | 证据类型 | 可检索的测试或核验边界 |
|---|---|---|---|
| `f046435` ★ | harden configuration imports and isolate core and panel lifecycles | 原提交新增的测试仍通过 | `ActingOnPreviouslyActiveProfilePreservesTheCurrentSelection`<br>`SubscriptionWithOnlyRulesImportsAndAnErrorResponsePreservesTheProfile`<br>本轮生成 `GeneratedRulesOnlyMappingsKeepEveryRuleAndOneManagedController`，`IdenticalLocalContentKeepsOneManagedPathAcrossExtensions` |
| `710c3ff` ★ | repair candidate validation and add verified core update checks | 原提交新增的测试仍通过 | `CheckReturnsOfficialLatestReleaseAndChecksum`<br>`CheckReportsNoUpdateWhenInstalledVersionIsCurrentOrNewer`<br>本轮生成 `MalformedReleaseMetadataIsNeverInterpretedAsAStableUncheckedUpdate` |
| `0b6b3d3` ★ | stop failed installer before committing uninstall metadata | 安装脚本顺序断言，另有 CI 生命周期回放 | `UpgradePreservesRegistrationAndFilesUntilNewServiceIsVerified` |
| `15eef0a` | stop failed installer before committing uninstall metadata | 安装脚本顺序断言，另有 CI 生命周期回放 | `UpgradePreservesRegistrationAndFilesUntilNewServiceIsVerified` |
| `0dc6ca2` ★ | verify installer lifecycle and recovery for 0.3.10-rc.1 | 原提交新增的测试仍通过 | `DelayedServiceStartContinuesPollingAfterAStoppedStatus`<br>`ShutdownCancelsManualSubscriptionDownloadBeforeReleasingRuntime`<br>本轮交错 `StoppedThenIncompatibleServiceStatusCannotPublishAControllerBeforeRecovery` |
| `43dd2f5` ★ | harden installer lifecycle and subscription scheduling | 原提交新增的测试仍通过 | `UninstallCleanupRunsAfterConfirmationBeforeFileRemoval`<br>`UpgradePreservesRegistrationAndFilesUntilNewServiceIsVerified`<br>本轮生成 `AnExtremeFutureDateDoesNotBlockSiblingsOrExceedTheTimerBudget` |
| `f794f54` ★ | preserve provider refresh capability state | 原提交新增的测试仍通过 | `ReadOnlyControllerDisallowsActionsEvenWhenCapabilityIsPresent`<br>`MissingCapabilityDisallowsActionsAfterAnOperationCompletes`<br>本轮生成 `EverySingleAndPairedCapabilityHonorsReadOnlyAndMissingPermissions` <br>`ProviderEndpointsUpdateIndependentlyInEveryFailureCombination` 覆盖两种 Provider 在本地、远程的独立失败与恢复 |
| `0c60d80` ★ | keep invalid subscription drafts open with guidance | 原提交新增的测试仍通过 | `AcceptsAbsoluteHttpUrlsAndTrimsInput`<br>`RejectsMissingRelativeOrNonHttpUrls`<br>本轮生成 `AuthorityAndEscapedPathSurviveTrimmingForEveryAcceptedScheme` |
| `bf3b36e` ★ | reset stale traffic history across sessions | 原提交新增的测试仍通过 | `FirstSampleIsImmediateAndSubsecondSampleIsCoalesced`<br>`BufferRetainsOnlyTheMostRecentSixtySamples`<br>本轮生成 `ControllerChangesAndMissingMetricsBreakHistoryInEveryShortEventSequence` |
| `8a7c3ab` ★ | keep footer version display concise | 原提交新增的测试仍通过 | `ApplicationVersionOmitsSourceRevision`<br>`RateFormattingUsesBinaryUnits`<br>本轮生成 `ChangingBuildMetadataNeverChangesTheDisplayedReleaseOrPrerelease` |
| `334e6ae` ★ | preserve snapshot publication order under reentry and concurrency | 原提交新增的测试仍通过 | `ReentrantLegacySubscriberCannotDeliverAnOlderAppSnapshotLast`、`ReadersKeepAnImmutableCatalogAcrossSelectionRenameAndRemoval`<br>`ConcurrentPublisherReturnsWhileSubscriberIsBlockedAndNewestStateIsDeliveredLast`<br>本轮生成 `EveryReentrantBurstDeliversTheNewestAppAndNewestPendingLocalRevision` |
| `b455557` ★ | restore desktop control of service-owned Mihomo (0.3.7) | 原提交新增的测试仍通过 | `ServiceStartAndRestartGrantBoundDesktopIdentityQueriesBeforePublishingReady`<br>`FailedDesktopQueryGrantStopsTheUnpublishedCore`<br>在官方核心上穷举启动/重启后的本机查询与三种模式写入 |
| `ad2ec57` | close remaining runtime concurrency races | 原提交新增的测试仍通过 | `LatestWinsDrainsNewIntentAfterCanceledPendingPromotion`<br>`CleanupOwnershipWaitsForAdmittedOperationAndRejectsNewWork` |
| `c709a47` | remediate operation state concurrency | 原提交新增的测试仍通过 | `CanceledPendingIntentDoesNotCancelTheInFlightCaller`、`ConcurrentReducersCommitBothFactsWithMonotonicRevisions`<br>另用 `EverySubsetOfCanceledWaitersPreservesTheSharedOperation` 穷举两个请求合并入口的等待者取消组合 |
| `2a25f75` | mark stale controller snapshots | 当前行为回归 | `RemoteSnapshotMarksPartialRefreshAsReconnectingAndRecovers` <br>另以 `SkippingAnUnavailablePageCannotConfirmItsRecovery` 穷举 31 个资源故障子集和逐项恢复 |
| `0cfbbf7` | surface stale remote controller data | 原提交新增的测试仍通过 | `RemoteSnapshotMarksPartialRefreshAsReconnectingAndRecovers` <br>`AdmittedModeWriteCannotConfirmAnUnrelatedTrafficFailure` 验证写入回执不覆盖已发生的流量故障 |
| `8a65698` | harden system proxy ownership recovery | 原提交新增的测试仍通过 | `CreatedOwnershipCapturesAllValuesClashTrayLeavesApplied`<br>`OwnershipRejectsCompetingChangesToAnyOwnedValue`<br>新增 `EveryExternalResetAfterCommitPreservesTheEntireState` 和五种真实注册表类型变更 |
| `3461062` | enforce remote controller transport limits | 原提交新增的测试仍通过 | `SecretStoreRejectsSecretBeyondRemoteEndpointLimit`<br>`TransportUsesDocumentedTimeoutPolicyAndDisablesHiddenHttpTimeout` |
| `fe402e6` | correct release checksum links | 离线发布参数矩阵 | 生成的校验链接与上传文件名 · `ReleaseRefsVersionsChecksumsAndInstallerMetadataAgree` |
| `a69de82` | harden rapid interactions and TUN recovery | 原提交新增的测试仍通过 | `TunPatchAcceptsNoContentResponse`<br>`BooleanSingleFlightSharesSameTargetAndRejectsOppositeTarget` |
| `88f3035` | unify app snapshot refresh handling | 当前行为回归 | `RuntimePublishesUnifiedAppSnapshotWhenEndpointCatalogChanges`<br>`CatalogCommandPairsKeepPublishedSelectionAndStoredEndpointsInAgreement` |
| `b0a815c` | localize settings and log filters | 当前行为回归 | `BothLanguagesExposeIdenticalKeySetsWithNonEmptyValues` |
| `31f3008` | route remote websockets through endpoint transport | 原提交新增的测试仍通过 | `ApiClientUsesEndpointTransportForWebSocketPolicy`<br>`ConnectorWiresEndpointTransportIntoApiWebSocketFactory` |
| `3df526c` | publish confirmed network switch state | 当前行为回归 | `NetworkPresentationUsesConfirmedStateAndRestrictsUnavailableActions`；`RecoveryStateDoesNotOfferEnableThroughTheSettingsSwitch` 穷举核心状态、忙碌状态与权限组合，另有原生 WinUI 恢复按钮断言 |
| `c201a09` | publish logs from the shared snapshot path | 当前行为回归 | `ReadsDoNotDrainPendingLogsButTheNextPublishIncludesThem` <br>`InitialHistoryPreservesLiveIdentityAcrossEveryBoundedOverlap` 与 `ClearingRemoteLogsPreservesLocalLogsAndSuppressesLateHistory` 核对晚到历史和日志归属 |
| `f064f5f` | publish background refresh failures | 后台故障注入 | `BackgroundFailurePublishesTheWarningToBothSnapshotConsumers`，四类异常均推送到两类订阅者 |
| `9ea0265` | serialize network switch resume | 历史回归和生成式验证 | `NetworkSwitchManualOverrideClearWaitsForSettingsOperation`；`EveryCanceledSubsetOfQueuedRuleResumeAndSelectionCommandsPreservesConfirmedState` 对三个排队命令的八种取消子集逐一核对。`SupersededAutomaticSwitchNeverOverridesTheConfirmedProfile` 通过实际运行时与设置文件回放手动选择优先和网络变化 |
| `a77023b` | consume latest snapshot on UI dispatch | WinUI Dispatcher 队列回放 | `desktop-dispatch-checks.json`，5 批共 46 次更新，逐批核验面板版本和托盘状态 |
| `439ab8f` | carry network state in app snapshots | 历史回归和生成式验证 | `InitializeLoadsNetworkSwitchRulesIntoSnapshotWithoutNetworkSource`；`PublishingDuringDebounceNeverPairsANewContextWithAnOlderDecision` 验证普通、重入订阅下的版本配对与单调交付，`EverySwitchOutcomeLeavesTheTransientSwitchingState` 覆盖五种事务结果 |
| `10a24b6` | serialize network rule updates | 历史回归和生成式验证 | `NetworkSwitchRuleSaveWaitsForSettingsOperation`；`EveryCanceledSubsetOfQueuedRuleResumeAndSelectionCommandsPreservesConfirmedState`、`EditingTheCallersRuleListAfterSaveCannotChangeConfirmedRules` 核对调用方继续编辑后的磁盘和运行时 |
| `f3e3e47` | refresh no-op configuration selection | 历史父提交与修复提交对照 | `ReimportingActiveConfigurationRefreshesSnapshotAfterNoOpSelection` 穷举三次重新导入与重新选择的八种顺序，逐次核对已保存配置、活动行及桌面收到的名称。历史修复前（`historical-selection-95b9429-run/history.trx`） · 历史修复后（`historical-selection-f3e3e47-run/history.trx`） |
| `95b9429` | serialize configuration reload | 当前行为回归 | `ReloadConfigurationDoesNotHoldReadRefreshDuringValidation` |
| `1ef1cd4` | serialize configuration deletion | 当前行为回归 | `DeleteConfigurationDoesNotHoldReadRefreshBehindSettingsSave` |
| `b1c9934` | serialize core updates with runtime operations | 当前行为回归 | `CoreUpdateDoesNotHoldReadRefreshBehindInstall` |
| `3f376b9` | serialize endpoint selection with controller operations | 当前行为回归 | `EndpointSelectionDoesNotWaitForLocalControllerMutation`<br>`AlreadyCanceledSelectionPreservesTheActiveRemoteController`、`FirstSnapshotWaitDistinguishesCallerCancellationFromSessionReplacement`、`CancelingDuringTransportDisposalEndsOnlyTheCallersWait` 核对受理前、释放旧连接及首刷期间的取消 |
| `e0fb8f7` | centralize controller mutation refresh | 当前行为回归 | `LocalCacheCommandsPublishFreshSnapshotAfterCompletion`、`ValidButDifferentRemoteReadbackReportsTheActualStateAndRejectsTheIntent`、`UnconfirmedNodeSelectionNeverDisconnectsConnections` |
| `d4b394f` | serialize manual controller refresh | 当前行为回归 | `ManualRefreshDoesNotHoldMutationLane` |
| `bbce972` | refresh after local cache commands | 历史父提交与修复提交对照 | `LocalCacheCommandsPublishFreshSnapshotAfterCompletion` 穷举三次 DNS 与 FakeIP 清理的八种顺序，每次核对 HTTP 请求、最新指标与两套快照。八种在父提交全失败，在原修复提交全通过。历史修复前（`historical-cache-parent-red/history.trx`） · 历史修复后（`historical-cache-fixed-test/history.trx`） |
| `d7d91e8` | keep tray mode actions local | 真实运行时与原生菜单命令 | `RuntimePublishesRemoteSessionStateAndDisconnectsStaleMetadata` 对三个本机模式操作核对远端 PATCH 数；`desktop-error-checks.json` 经过实际托盘命令入口 |
| `75f55a2` | refresh pages for remote controllers | 当前行为回归 | `RuntimeRefreshesActiveRemoteSnapshotOnDemand`<br>`SwitchingBetweenTwoPinnedControllersKeepsTheirModesAndRulesIndependent` 在两个官方核心上验证 A → B → A |
| `3f5a9b5` | disable local network toggles for remote targets | 当前行为回归 | `RemoteEndpointRejectsLocalCommandsEvenWhenCapabilitiesAreOverReported`；另有面板权限矩阵 `PanelActionsRequireAKnownEndpointKindAndConfirmedWritableSession` |
| `df7bf64` | refresh active remote snapshot on demand | 原提交新增的测试仍通过 | `RuntimeRefreshesActiveRemoteSnapshotOnDemand` <br>`HiddenRemotePollRechecksFailedMetricsWithoutReloadingHealthyLists` 核对隐藏面板时重试故障组及实际请求路径 |
| `4e5e754` | refresh UI from unified app snapshots | 当前行为回归 | `RuntimePublishesUnifiedAppSnapshotWhenEndpointCatalogChanges`<br>五批 46 份快照交错选择本机和两个远端，逐批核对实际端点标签、核心按钮和托盘状态。WinUI 读回（`editor-rendered-final-2/desktop-dispatch-checks.json`） |
| `ed4361a` | synchronize remote snapshot publication | 当前行为回归 | `RuntimePublishesRemoteSessionStateAndDisconnectsStaleMetadata`<br>`CatalogCommitsDuringTheFirstReadKeepOnlyTheMatchingConnection`、`ReleasingAnOlderTransportCannotResetANewerControllersData`、`SlowPageSubscriberCannotCompleteTheNextSelectionBeforeItsInitialRefresh`、`CancelingWhileAStatusObserverIsBlockedLeavesTheAcceptedSelectionRunning` |
| `142a851` | serialize polling with runtime operations | 当前行为回归 | `DemandRefreshDiscardsResponseAfterBindingChangesDuringRequest` |
| `272d90b` | await snapshot publication after refresh | 原提交新增的测试仍通过 | `RequestAsyncCompletesAfterTheQueuedPublish` <br>`ShutdownDuringCallbackCancelsEveryReentrantWaiter` 验证回调重入和退出交错 |
| `05288ab` | publish legacy snapshots after endpoint updates | 当前行为回归 | `ReentrantLegacySubscriberCannotDeliverAnOlderAppSnapshotLast`<br>`CatalogCommandPairsKeepPublishedSelectionAndStoredEndpointsInAgreement` 覆盖两种起始状态与 16 种目录命令对。父提交 0/16（`historical-endpoint-status-85b41c9-run/history.trx`） · 原修复 16/16（`historical-endpoint-status-05288ab-run/history.trx`） |
| `3e5c968` | validate endpoint ca certificates at storage | 历史父提交与原修复对照 | `CertificateStoreRejectsNonCaCertificates`、`StoredTrustAnchorsRequireCaConstraintsAndSigningUsageInBothEncodings`。三种 CA 声明、四种密钥用途与两种编码交叉为 24 项，逐项核对拒绝后原信任锚是否保留。父提交通过 6/24（`stored-ca-history-b1e6fe9/cases.trx`） · 修复后通过 24/24（`stored-ca-history-3e5c968/cases.trx`） |
| `4159861` | validate custom ca key usage | 当前行为回归 | `CustomCaTransportRequiresCaAndConfiguresBothTransports` |
| `fb02b06` | reject unused endpoint certificates | 历史父提交与原修复对照 | `EndpointStoreRejectsCertificateReferencesForSystemTrustEndpoints`、`StoredCertificateReferencesFollowTheTrustModeRegardlessOfAvailabilityOrSecret`。24 组受管元数据逐项核对是否可用，拒绝时核对隔离文件原字节。父提交 16/24（`metadata-trust-history-517f3f8/cases.trx`） · 修复后 24/24（`metadata-trust-history-fb02b06/cases.trx`） · [双版本回放脚本](../tests/Test-HistoricalEndpointMetadata.ps1) |
| `517f3f8` | keep controller paths on configured origin | 原提交新增的测试仍通过 | `ControllerPathsCannotEscapeConfiguredOrigin` |
| `ad5bbc3` | enforce custom ca trust roots | 当前行为回归 | `WrongCustomCaIsRejectedByTheLiveRestConnection` |
| `fb74e3c` | deny unknown endpoint kinds | 原提交新增的测试仍通过 | `UnknownEndpointKindIsDeniedEvenWhenCapabilitiesAreOverReported`；面板另通过 `PanelActionsRequireAKnownEndpointKindAndConfirmedWritableSession` 检查 128 组快照及各项命令 |
| `777847c` | restrict remote endpoints to controller origin | 原提交新增的测试仍通过 | `ExplicitHttpTransportUsesWsAtControllerOrigin`<br>`NormalizesHttpsHostDefaultPortAndControllerOrigin` |
| `b9d3af1` | isolate endpoint transport from system proxy | 当前行为回归 | `HttpsTransportSharesNormalizedOriginAndBearerAuthorization` |
| `573fad3` | bound network rule identifiers | 历史回归和生成式验证 | `OversizedRuleIdentifiersAndTargetsAreRejectedBeforeWriting`；`EveryRuleFieldBoundaryRoundTripsOrPreservesThePreviouslyAcceptedFile` 检查 25 组长度与数量。`EveryNullRowIsQuarantinedAndRulesCanBeSavedAgainWithoutRestart` 覆盖损坏规则行的七种组合 |
| `4d2332b` | enforce endpoint transport security metadata | 原提交新增的测试仍通过 | `AcceptsLoopbackSystemTrustAndCustomHttpsDescriptors`<br>`AcceptsExplicitHttpOnlyWhenSecurityMetadataConfirmsIt` |
| `59017a6` | guard TUN during core shutdown | 原提交新增的测试仍通过 | `ShutdownGuardDoesNotWriteWhenTunIsAlreadyOff`<br>`ShutdownGuardRequiresConfirmedTunDisable`、`StoppingWaitsForTwoConsecutiveConfirmedCleanSamples`、`RouteObservationAgreesWithEveryPossibleIdentityOfTheAdapter`、`AResidualAddressRouteOrDnsAlwaysPreventsConfirmedShutdown` |
| `f20327d` | restore subscription content on switch failure | 原提交新增的测试仍通过 | `SubscriptionRefreshBackupRestoresContentAndMetadata`<br>七种中断阶段 × 两种元数据格式的 `StartupRestoresPersistedSubscriptionBackupBeforeCompletingRecovery`，以及 `TerminalSubscriptionRetainsCleanupOwnershipUntilItsBackupIsGone` |
| `9ce1721` | refine panel action icons | 原生 WinUI 控件断言 | `windows-icon-checks.json`，配置重载字形、核心按钮在八种状态的字形、提示与读屏名称 |
| `e3fb237` | load tray icons at DPI-aware sizes | 原生 HICON 位图尺寸 | `windows-icon-checks.json`，五档 DPI × 两个主题 × 七种状态，读取 70 个实际加载的彩色位图 |
| `d8c6316` | use valid Inno Setup permissions syntax | 真实 Inno 编译 | 原生编译器编译生产安装脚本，覆盖权限语法。[测试脚本](../tests/packaging/Test-InstallerMetadata.ps1) · 四个 PE 产物的检查（`catalog-verified-installer/version-checks.json`） |
| `d001105` | throttle high-frequency snapshot publishes | 原提交新增的测试仍通过 | `BurstRequestsAreCoalescedToOnePublishPerInterval` <br>`ShutdownDuringCallbackCancelsEveryReentrantWaiter` 核对取消和释放后的回调次数 |
| `a11be59` | redact sensitive error details | 原提交新增的测试仍通过 | `SensitiveErrorPartsAreRedacted`、`RepeatedRedactionPreservesEveryMaskedUrlAndItsSentencePunctuation`、`NullableBlankDiagnosticsStayBlankWithinTheErrorOutputLimit` 和 100 次快照更新回放 |
| `50955e1` | protect subscription metadata with DPAPI | 原提交新增的测试仍通过 | `SubscriptionMetadataStoresUrlAsCurrentUserProtectedData`<br>`LegacyPlaintextSubscriptionMetadataMigratesToProtectedData` |
| `0c720e1` | bound service IPC operations | 原提交新增的测试仍通过 | `CommandTimeoutPolicyUsesBoundedBudgets` |
| `83892d5` | bound Mihomo process waits | 有限等待、取消和排队命令 | `CandidateValidationCannotReplaceTheOwnedCoresState` 核对七种状态与校验结果组合。`ExitedValidatorWithInheritedOutputDoesNotHoldTheOperationLockForever` 与 `DisposalRejectsCommandsAlreadyWaitingBehindValidation` 验证管道和四种排队命令 |
| `20bcadc` | recover corrupt settings safely | 原提交新增的测试仍通过 | `InitializeSurfacesRecoveredSettingsWarning`<br>`CorruptSettingsAreMovedAsideWithRecoveryStatus`<br>本轮生成 `AllNonObjectJsonRootsAllowStartupAndPreserveTheOriginalForRecovery` |
| `8e2a37f` | coordinate controller operations | 原提交新增的测试仍通过 | `ControllerOperationsAreSerialized`<br>`ControllerOperationRejectsResultFromReplacedSession` |
| `627244d` | health check and rollback Mihomo core updates | 原提交新增的测试仍通过 | `CoreUpdaterRollsBackToPreviousVerifiedInstall`；`InterruptedUpgradePreservesBothPreviouslyInstalledGenerations`、`EveryInterruptedFileChangeCanBeRecoveredTwice` 和 `OfficialServiceHealthCheckControlsBothFirstInstallAndUpgradeCommit` |
| `67fb0e1` | validate configuration candidates before commit | 原提交新增的测试仍通过 | `RejectedSubscriptionCandidatePreservesLastAcceptedConfiguration` 的三个拒绝输入，另有 `TemporarilyHeldRejectedCandidatePreservesValidationFailureAndCleansItsOwnFile` 和 `PersistentCandidateLockReportsBothValidationAndCleanupFailures`；`ValidateYamlRejectsInvalidUtf8` |
| `90896a7` | revoke system proxy when core is unavailable | 原提交新增的测试仍通过 | `EnablingSystemProxyBeforeCoreHealthOnlyStoresPreference`<br>`CoreUnavailableRestoresActualProxyButPreservesPreference` |
| `37e048e` | harden Mini prerequisite checks | 历史 Inno 回调与 PowerShell 查询回放 | 父提交与修复提交各核对 96 项。父提交接受了缺失 Core 运行时的组合，安装入口与服务前置检查也未拦截缺项。修复提交全部通过。[可重复运行的夹具](../tests/packaging/Test-HistoricalMiniPrerequisites.ps1) · 原始结果（`catalog-verified-mini/results.json`） |
| `b9184ef` | unify page scrolling | 原生滚动视图与内容检查 | `node-scroll-checks.json`，确认 200 个节点时末组可达及搜索可用，未模拟物理滚轮 |
| `f3982b2` | make App publish analyzer-clean | 构建门禁 | Release 与 Debug 构建 |
| `7d05b73` | satisfy App analyzer boundaries | 构建门禁 | Release 与 Debug 构建 |
| `d119960` | satisfy strict nullable compilation | 构建门禁 | Release 与 Debug 构建 |
| `1bb9164` | repair Windows startup registration and preserve startup preferences | 注册表状态组合与第三方回写 | `OwnedStartupEntryRequiresTheExactCommandAndRegistryType`<br>`RollbackLeavesThirdPartyReplacementsIncludingTypeOnlyChangesIntact`；卸载脚本另有真实 runner 的两种注册表类型用例，本机仅编译安装器 |
| `c95bcbc` | preserve unsaved startup settings during live refresh | 生成式回归与原生 WinUI 回放 | `EverySubsetOfSubsequentSettingsEditsSurvivesSaveCompletion` 穷举 8,192 组，`ReturningToTheOriginalSettingWhileSavingSurvivesEverySnapshotOrder` 验证快照交错，`settings-draft-checks.json` 核对真实控件与两次落盘 |
| `cf69b61` | refresh whole-group latency and identify active proxy members | 原提交新增的测试仍通过 | `HistoryUsesLatestRecordAndPreservesUntestedAndFailedStates`<br>`WholeGroupRequestRefreshesAllMembersAndAutomaticSelection`<br>本轮生成 `GroupAndSingleMeasurementsAgreeForEveryDelayToken` |
| `313b66f` | align proxy defaults and preserve imported group configuration | 原提交新增的测试仍通过 | `FakeIpCacheFlushUsesPostAndOptionalAuthentication`<br>`RuntimeConfigBuilderPreservesInlineProxyGroupWithoutAddingFilters` |
| `e1f7fe6` | use numeric installer version for prereleases | 离线发布参数矩阵 | `ReleaseRefsVersionsChecksumsAndInstallerMetadataAgree` 及 `Test-InstallerMetadata.ps1`，后者校验四个编译产物的 PE 版本 |
| `d5b54ac` | make manual releases create version tags | 离线发布参数矩阵 | 测试手动发布的标签和目标提交参数 · `ReleaseRefsVersionsChecksumsAndInstallerMetadataAgree` |
| `02b8fb4` | confirm configuration deletion | WinUI 四组合回放 | `delete-confirmation-checks.json` |
| `29140a1` | distinguish uncertain service requests | 当前行为回归 | `UnknownServiceResultKeepsItsDispatchStateAndNeverStartsAFallback` |
| `cbe488a` | prevent duplicate tray operations | 托盘状态组合与原生点击后分派 | `MenuResourceAndCommandAgreeForEveryConfirmedState`；`ACoreTransitionCannotTurnAnEarlierStartIntoRestartOrRestartIntoStart`；`tray-proxy-intent-checks.json` |
| `a2d64af` | bound mihomo process log lines | 历史父提交与修复提交回放、生成式回归 | `GeneratedChunkPartitionsPreserveTheBoundedLineSequence`、`OversizedUtf8LineAndBothFollowingLinesSurviveOnEitherPipe`。历史修复限制首行后，两条管道仍会丢后续行。`SplittingSupplementaryCharactersAtTheLogLimitPreservesValidText` 核对代理对边界 |
| `d35864c` | bound mihomo data collections | 原提交新增的测试仍通过 | `ParserBoundsConnectionAndRuleLists`<br>本轮生成 `ProviderCountsAreNonnegativeAndSaturateWithoutDiscardingTheProvider` |
| `f81d7ba` | bound settings persistence | 原提交新增的测试仍通过 | `OversizedSettingsFallBackToDefaults`<br>本轮生成 `SavingUnknownFieldsEitherRoundTripsOrLeavesTheReadableOriginalIntact` |
| `542585b` | surface desktop operation errors | 原生 WinUI 故障检查 | `desktop-error-checks.json`，三个本机模式命令在核心停止时均打开带有错误级别和文案的 InfoBar |
| `95126f4` | preserve zero mihomo traffic totals | 原提交新增的测试仍通过 | `MihomoDataParserPreservesZeroTrafficTotals`<br>本轮生成 `FirstRepresentableMetricWinsIncludingZero` |
| `4b3ffc3` | clean up runtime config temp files | 真实文件与取消交错 | `FailureAfterStagingPreservesTheOriginalAndRemovesOnlyItsOwnTemporaryFile`，常规、启动、候选配置各覆盖取消和提交失败 |
| `67c7aaa` | validate configuration metadata identifiers | 原提交新增的测试仍通过 | `ListIgnoresMetadataWithPathTraversalIdentifier`<br>`DeleteRejectsMetadataPathTraversalIdentifier`<br>本轮生成 `CopiedOrMismatchedProfileMetadataCannotReplaceAnotherProfile`，`PointLookupAgreesWithTheCatalogWithoutMigratingUnrelatedProfiles` |
| `431b00e` | harden tun service boundary | 原提交新增的测试仍通过 | `TunCommandCannotTargetControllerWithoutRunningCore` |
| `a4176ff` | bound mihomo update archives | 原提交新增的测试仍通过 | `CoreUpdaterRejectsOversizedArchiveBeforeDownloadingBody` |
| `01159fc` | report scheduled subscription failures | 生成式调度回归与回环 HTTP | `PersistedManualSuccessResetsOnlyThatSubscriptionsFailureStreak` 验证独立退避与恢复；`FailedSubscriptionRetriesAfterTheElapsedMinuteAcrossClockChanges` 及 `RetryTimerFiresWithoutAnotherCatalogNotification` 核对校时和实际定时器；`ScheduledHttpFailureAndManualRecoveryReachTheDesktopAndDisk` 回放四种选择与手动恢复组合 |
| `34c4fea` | bound mihomo api response bodies | 原提交新增的测试仍通过 | `ApiRejectsOversizedJsonResponse`<br>本轮生成 `EveryRestVerbStopsReadingAtTheFirstExcessByte` |
| `ec97800` | recover invalid persisted settings | 原提交新增的测试仍通过 | `LoadFallsBackToDefaultsForInvalidPersistedSettings`<br>`EveryInvalidFieldIsRejectedBeforeRuntimeOrStorageChangesAndRecoveredFromDisk` 核对 53 组数据及备份字节 |
| `d7d1655` | validate runtime settings values | 原提交新增的测试仍通过 | `RuntimeRejectsInvalidLogLevel`<br>`EveryInvalidFieldIsRejectedBeforeRuntimeOrStorageChangesAndRecoveredFromDisk` 覆盖 53 组运行时拒绝与磁盘恢复 |
| `a36213c` | tolerate malformed mihomo api data | 原提交新增的测试仍通过 | `ParserToleratesUnexpectedJsonShapes`<br>本轮生成 `UnstructuredScalarLogFramesProduceNoEntries` |
| `bf6bc3f` | roll back failed system proxy changes | 当前行为回归 | `ProcessRestartRestoresEveryPossibleRegistryWriteInterruption`、`OnlyStatesReachableByOrderedRegistryWritesCanBeRecovered`、`UninstallAfterInterruptedReconfigurationRestoresThePreClashTrayProxy`，另验证清理失败后第三方接管 |
| `7926557` | harden configuration persistence | 原提交新增的测试仍通过 | `ReloadRejectsConfigurationPathOutsideStore`<br>`FailedDeletePreservesBothConfigurationFilesForRetry`、`InterruptedDeleteReconcilesOnlyItsStagedMetadata`、`FailedActiveDeletionRetainsTheSelectionAndBothFiles` |
| `c9d2570` | normalize active configuration state | 原提交新增的测试仍通过 | `RuntimeInitializationKeepsOnlyOneActiveConfiguration`；`LegacySelectionSurvivesRefreshAndDeletionCannotSelectADifferentProfileOnRestart` 覆盖 7 种旧标记组合和三次启动，另检查损坏设置恢复和 ID 大小写 |
| `6cca46e` | preserve tray subclass across explorer restart | 原生 Windows 消息回放 | `tray-recreation-checks.json` 验证七种状态和窗口过程恢复，Explorer 进程保持运行 |
| `22dc989` | restrict service runtime paths | 当前行为回归 | `ServiceRejectsCoreOutsideManagedProgramDataLocation` |
| `204ebce` | preserve nested mihomo config fields | 原提交新增的测试仍通过 | `RuntimeConfigBuilderPreservesNestedPortFields`<br>本轮生成 `GeneratedRulesOnlyMappingsKeepEveryRuleAndOneManagedController` |
| `8e7bfb1` | bound service pipe messages | 生成式回归 | `BothPipeDirectionsMeasureTheFirstFrameInUtf16Characters` |
| `2a6450c` | harden mihomo process lifecycle | 历史父提交与修复提交回放、Windows 进程测试 | `FailedLaunchPreparationHasNoLiveIdentityAndCanRetry` 对启动和重启分别注入三种失败。`LateHealthConfirmationCannotUndoAnAdmittedStop`、`CrashingCoreReleasesItsJobBeforeAnyNewLifecycleCommand` 回放健康回报和进程退出的时序 |
| `b2add4f` | validate mihomo update architecture | 原提交新增的测试仍通过 | `CoreUpdaterAcceptsVerifiedWindowsAmd64Executable`<br>`CoreUpdaterRejectsArchiveWithoutWindowsExecutable`；`OnlyCompleteX64ExecutableImagesPassArchitectureValidation` 使用本机 x64 EXE 的七个截断位置和系统 DLL |
| `9863b49` | align mihomo controller API behavior | 原提交新增的测试仍通过 | `RulesParserReadsOfficialObjectShape` <br>`PinnedMihomoStartsWithTunDisabledAndServesLoopbackController` 另用官方内核经 Mixed 端口产生并接收实时日志。`BothRuleRepresentationsPreserveUnicodeAtEveryDisplayBoundary` 核对两种规则格式的截断边界 |
| `c6df142` | validate settings input before save | 原提交新增的测试仍通过 | `RuntimeRejectsDuplicatePorts`、`NonzeroFractionalDigitsCannotRoundIntoAValidIntegerSetting`。五种数值设置在两种区域格式中均保留并拒绝非法小数，另核对整数格式与文本上限 |

配置事务另追溯了 `b08ad63` 和 `3bf9ed8`。手动切换与订阅切换共用提交失败补偿，Windows 不可读文件句柄、备份删除冲突和启动时已受理的并发操作均有回归。详见[故障注入与实测结果](runtime-audit-2026-12-09.md)。

当前分支还包含没有使用 `fix:` 前缀的行为改动。例如 `d8ef762` 涉及被占用端口的探测步长，`7bfaa8c` 涉及重复应用主题，`41cb0e8` 涉及代理视图比较。端口用例 `CandidatePortsCoverTheDynamicRangeWithoutRepeatingOrClumping` 对五个起点分别遍历全部 16,384 个候选。`DualStackWildcardRejectsConflictsOutsideThePrimaryLoopback` 对两个地址族和两种传输协议分别占用实际端口，再检查通配监听器能否选中该端口。`ExplicitPortRetriesCannotFallBackToSequentialOsAssignment` 另对本机和通配地址禁止测试重试使用端口 0。对任意合法起点，两个尝试序号产生相同端口就意味着 16,384 整除 997 乘以序号差。997 为奇数，与 2 的 14 次方互素，因此在一个周期内只有相同序号会碰撞。此性质保证探测顺序，端口实际可绑定还取决于操作系统。主题冒烟与快照基准分别覆盖后两条改动。另查到下列没有使用 `fix:` 前缀的行为变更。外部工单和已经丢失的历史缺少可核对的完整清单。

| 提交 | 保留的行为 | 当前证据 |
|---|---|---|
| `6686a69`、`c58cf3c` | 编辑端点只修改自己的元数据与凭据 | `EditingOneEndpointNeverAltersAnotherEndpointsProtectedMaterial`、`IndependentCatalogEditsRetainEveryCommittedChange`、`ValidEndpointIdsAlwaysHaveUsableReferencesAndCannotBeProvisionedTwice`、`ReimportingTheSameCaInEitherEncodingKeepsTheConfirmedSession`、`QueuedFormCannotOverwriteAnotherEditorsConnectionDetailsOrCredentials` |
| `f70d09b`、`df87d92` | 删除端点后清理独占凭据，重载时保留可读目录 | `InterruptedCredentialCleanupReloadsTheCommittedCatalogAndRetriesOnlyUnownedReferences`、`CleanupReceiptOnAReadOnlyCatalogKeepsLiveEndpointsAvailable` |
| `e9e29f5` | 仅在确认新节点后按配置断开旧连接 | `UnconfirmedNodeSelectionNeverDisconnectsConnections` 验证四种回读与设置组合，另回放正常切换及关闭失败的部分成功结果 |
| `b0b64f4` | 过滤后的重复规则仍各自占一行，新的控制器代次重新建行 | `DuplicateRulesRemainDistinctWhenFiltered`、`NewControllerGenerationDoesNotReuseRows` |
| `c5cfcf2`、`86c774f` | 远端失联后禁止维护和写操作，重连时按能力重新开放 | 原生 WinUI 的 远端重连诊断（`switch-ack-final-ui/remote-freshness-checks.json`） 和 `EverySingleAndPairedCapabilityHonorsReadOnlyAndMissingPermissions`。`RemoteSnapshotMarksPartialRefreshAsReconnectingAndRecovers` 还验证五类实际写命令均被拒绝，HTTP 发送次数为零 |
| `5a0d7c9` | 旧配置迁移和新版本未知字段往返 | `SettingsWithoutSchemaVersionLoadAsLegacy020WithoutResettingPreferences`、`SavingUnknownFieldsEitherRoundTripsOrLeavesTheReadableOriginalIntact` |
| `05f0561` | 限制控制器展示字段和标识符长度 | `ParserBoundsUntrustedDisplayFieldsAndIdentifiers` |
| `aa90738`、`ab4b9a7` | 沿用未变化的视图，局部轮询跳过规则和提供程序端点 | `UnchangedControllerDataReusesListSnapshots`、`RefreshWithoutRuleAndProviderDataSkipsTheirEndpoints` |
| `0a6757c`、`34c2503` | 单元和集成测试的叶证书有效期位于签发者的有效期内 | `TestLeafCanBeIssuedThroughoutAnyPositiveIssuerWindow`、`LoopbackLeafValidityFollowsItsIssuerAcrossClockChanges`。六个固定输入中五个曾失败，另通过实际 HTTPS 和 WSS 握手验证日常夹具 |
| `f3d397a` | 调度测试等到后台状态变化再断言 | `FailedRefreshRetriesWithBoundedBackoff` 在收到错误后继续等待退避开始，`RetryTimerFiresWithoutAnotherCatalogNotification` 用实际定时器推进重试 |
| `b8633d7` | 服务只使用受管目录的核心程序 | `ServiceRejectsCoreOutsideManagedProgramDataLocation` |

## 基线后修复

旧表按 `400147bd56b3b3fc8457a678d9e3004d6c42ee19` 的提交者时间截断 `--all --no-merges`，并校验排序后完整提交 ID 的 SHA-256。仅取基线祖先会遗漏 229 条。下表单独核对 `400147b..HEAD` 中以 `fix:` 或 `fix(scope):` 开头的非合并提交。

在原命令加 `-Incremental` 仅输出增量。默认只核对新增测试源码（`PendingTrx`）和当前发布工作流配置（`ConfigChecked`）。另加 `-IncrementalResultsDirectory <新版测试目录>` 才核对新版 `core.trx` 和 `integration.trx`（`Passed`）。配置检查不代表已执行发布。

| 提交 | 回归方法或配置检查 |
|---|---|
| `93a712c` | `DelayCoalescesOnlyWithinTheSameEndpointAndGeneration` |
| `28bfc2c` | `RestartForControllerPortChangeKeepsSavedSettingsWhenRestoringTun` |
| `9f76d4d` | `OnlyDisconnectedAdaptersWithoutRoutesCanIgnoreCachedAddressAndDns` |
| `5b92efc` | `RefusedStopReconfirmsOriginalCoreWithoutAnotherStop` |
| `459b0f8` | `PendingSubscriptionRollbackIsReplayedBeforeDownloading` |
| `5cfd27c` | `SubscriptionTlsFailureExplainsHandshakeWithoutTheAddress` |
| `d78b960` | `ReleaseSentryDsn` |
| `fix(proxy): recheck core liveness after every proxy enable` | `SystemProxyEnableCommitRechecksCoreLiveness` × 3 |

修复和索引同次提交时，第一列可写完整且唯一的提交标题。方法名后的 × 3 要求新版 TRX 至少含三个不同的通过用例，本次分别覆盖手动启用、设置重绑和偏好重放。
