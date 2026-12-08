using System.Text.Json;
using System.Text.Json.Serialization;
using ClashTray.Contracts;

namespace ClashTray.Core;

public enum ConfigurationSwitchSource
{
    Manual,
    SubscriptionRefresh,
    NetworkRule,
    NetworkDefault,
    Recovery
}

public enum ConfigurationSwitchStage
{
    Prepared,
    CandidateValidated,
    NetworkStateSafeguarded,
    RuntimePromoted,
    CoreRestarted,
    Committed,
    RollingBack,
    RollbackFailed,
    PreparingBackup,
    RolledBack
}

public sealed record ConfigurationSwitchJournal(
    int SchemaVersion,
    Guid OperationId,
    ConfigurationSwitchSource Source,
    ConfigurationSwitchStage Stage,
    string? PreviousConfigurationId,
    string CandidateConfigurationId,
    bool PreviousCoreWasRunning,
    bool PreviousSystemProxyPreference,
    SystemProxyState PreviousSystemProxyState,
    bool PreviousTunPreference,
    TunState PreviousTunState,
    long PreviousControllerGeneration,
    DateTimeOffset StartedAtUtc,
    Guid? ContentBackupId = null)
{
    public const int CurrentSchemaVersion = 1;

    internal bool OnlyCleanupRemains => Stage is ConfigurationSwitchStage.Committed
        or ConfigurationSwitchStage.RolledBack or ConfigurationSwitchStage.PreparingBackup;

    internal static ConfigurationSwitchJournal Create(Guid operationId, ConfigurationSwitchSource source,
        string candidateId, ConfigurationSwitchRuntimeState previous) =>
        Create(operationId, source, previous.ActiveConfigurationId, candidateId, previous.CoreWasRunning,
            previous.SystemProxyPreference, previous.SystemProxyState, previous.TunPreference,
            previous.TunState, previous.ControllerGeneration);

    public static ConfigurationSwitchJournal Create(
        ConfigurationSwitchSource source,
        string? previousConfigurationId,
        string candidateConfigurationId,
        bool previousCoreWasRunning,
        bool previousSystemProxyPreference,
        SystemProxyState previousSystemProxyState,
        bool previousTunPreference,
        TunState previousTunState,
        long previousControllerGeneration) =>
        Create(
            Guid.NewGuid(),
            source,
            previousConfigurationId,
            candidateConfigurationId,
            previousCoreWasRunning,
            previousSystemProxyPreference,
            previousSystemProxyState,
            previousTunPreference,
            previousTunState,
            previousControllerGeneration);

    public static ConfigurationSwitchJournal Create(
        Guid operationId,
        ConfigurationSwitchSource source,
        string? previousConfigurationId,
        string candidateConfigurationId,
        bool previousCoreWasRunning,
        bool previousSystemProxyPreference,
        SystemProxyState previousSystemProxyState,
        bool previousTunPreference,
        TunState previousTunState,
        long previousControllerGeneration) =>
        new(
            CurrentSchemaVersion,
            operationId,
            source,
            ConfigurationSwitchStage.Prepared,
            previousConfigurationId,
            candidateConfigurationId,
            previousCoreWasRunning,
            previousSystemProxyPreference,
            previousSystemProxyState,
            previousTunPreference,
            previousTunState,
            previousControllerGeneration,
            DateTimeOffset.UtcNow);

    public ConfigurationSwitchJournal WithStage(ConfigurationSwitchStage stage) =>
        this with { Stage = stage };

    public ConfigurationSwitchJournal WithContentBackup(Guid? contentBackupId) =>
        this with { ContentBackupId = contentBackupId };

    internal void Validate()
    {
        if (SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidDataException($"Unsupported configuration switch journal schema: {SchemaVersion}.");
        }

        if (OperationId == Guid.Empty)
        {
            throw new InvalidDataException("Configuration switch journal operation ID is missing.");
        }

        if (string.IsNullOrWhiteSpace(CandidateConfigurationId))
        {
            throw new InvalidDataException("Configuration switch journal candidate ID is missing.");
        }

        if (PreviousControllerGeneration < 0)
        {
            throw new InvalidDataException("Configuration switch journal generation is invalid.");
        }

        if (ContentBackupId is Guid backupId && backupId == Guid.Empty)
        {
            throw new InvalidDataException("Configuration switch journal backup ID is invalid.");
        }
    }
}

public sealed record ConfigurationSwitchJournalLoadResult(
    ConfigurationSwitchJournal? Journal,
    bool WasQuarantined,
    string? Message);

public sealed class ConfigurationSwitchJournalStore
{
    private const int MaxJournalBytes = 64 * 1024;
    private readonly AppPaths _paths;
    private readonly JsonSerializerOptions _options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public ConfigurationSwitchJournalStore(AppPaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _paths.EnsureDirectories();
    }

    public async Task<ConfigurationSwitchJournalLoadResult> LoadAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using FileStream stream = File.OpenRead(_paths.ConfigurationSwitchJournalFile);
            if (stream.Length > MaxJournalBytes)
            {
                throw new InvalidDataException("Configuration switch journal exceeds the supported size.");
            }

            using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            JsonElement root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in root.EnumerateObject())
                {
                    if (property.Name.Equals(nameof(ConfigurationSwitchJournal.SchemaVersion), StringComparison.OrdinalIgnoreCase)
                        && property.Value.Deserialize<int>(_options) > ConfigurationSwitchJournal.CurrentSchemaVersion)
                    {
                        return UnsupportedJournal();
                    }
                }
            }
            ConfigurationSwitchJournal? journal = root.Deserialize<ConfigurationSwitchJournal>(_options);
            if (journal is null)
            {
                throw new InvalidDataException("Configuration switch journal is empty.");
            }

            if (!Enum.IsDefined(journal.Stage) || !Enum.IsDefined(journal.Source)) { return UnsupportedJournal(); }

            journal.Validate();
            return new ConfigurationSwitchJournalLoadResult(journal, false, null);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ConfigurationSwitchJournalLoadResult(null, false, null);
        }
        catch (JsonException exception) when (string.Equals(exception.Path, "$.stage", StringComparison.OrdinalIgnoreCase)
            || string.Equals(exception.Path, "$.source", StringComparison.OrdinalIgnoreCase))
        {
            return UnsupportedJournal();
        }
        catch (JsonException)
        {
            return QuarantineCorruptJournal("配置切换记录格式无效，原文件已隔离。");
        }
        catch (InvalidDataException)
        {
            return QuarantineCorruptJournal("配置切换记录无效，原文件已隔离。");
        }
        catch (IOException)
        {
            return new ConfigurationSwitchJournalLoadResult(
                null,
                false,
                "配置切换记录无法读取，已跳过恢复；请检查用户目录权限。");
        }
        catch (UnauthorizedAccessException)
        {
            return new ConfigurationSwitchJournalLoadResult(
                null,
                false,
                "配置切换记录无权读取，已跳过恢复；请检查用户目录权限。");
        }
    }

    internal async Task<ConfigurationSwitchJournalLoadResult> LoadPendingAsync(CancellationToken cancellationToken)
    {
        ConfigurationSwitchJournalLoadResult loaded = await LoadAsync(cancellationToken);
        if (loaded.Journal is not { OnlyCleanupRemains: true } terminal)
        {
            return loaded;
        }

        string? error = await TryClearCompletedAsync(terminal);
        return new ConfigurationSwitchJournalLoadResult(error is null ? null : terminal, false, error);
    }

    internal async Task<string?> TryClearCompletedAsync(ConfigurationSwitchJournal journal)
    {
        if (!journal.OnlyCleanupRemains)
        {
            throw new InvalidOperationException("Configuration recovery has not finished.");
        }

        try
        {
            // Keep the durable owner until its backup is gone. Either deletion may be retried.
            if (journal.ContentBackupId is Guid backupId)
            {
                await AtomicFile.DeleteAsync(_paths.ConfigurationSwitchBackupFile(backupId));
            }

            await ClearAsync();
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"配置切换记录清理未完成，将重试：{ErrorSanitizer.Sanitize(exception)}";
        }
    }

    public async Task SaveAsync(
        ConfigurationSwitchJournal journal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(journal);
        journal.Validate();
        await AtomicFile.WriteJsonAsync(
            _paths.ConfigurationSwitchJournalFile,
            journal,
            _options,
            cancellationToken);
    }

    public Task ClearAsync() => AtomicFile.DeleteAsync(_paths.ConfigurationSwitchJournalFile);

    private static ConfigurationSwitchJournalLoadResult UnsupportedJournal() =>
        new(null, false, "配置切换恢复记录使用当前版本不支持的格式或阶段。原记录已保留，请使用兼容版本恢复。");

    private ConfigurationSwitchJournalLoadResult QuarantineCorruptJournal(string message)
    {
        string backupPath =
            $"{_paths.ConfigurationSwitchJournalFile}.corrupt-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}";
        try
        {
            File.Move(_paths.ConfigurationSwitchJournalFile, backupPath);
            return new ConfigurationSwitchJournalLoadResult(null, true, message);
        }
        catch (IOException)
        {
            return new ConfigurationSwitchJournalLoadResult(
                null,
                false,
                "配置切换记录损坏且无法隔离，已跳过恢复；原文件未覆盖。");
        }
        catch (UnauthorizedAccessException)
        {
            return new ConfigurationSwitchJournalLoadResult(
                null,
                false,
                "配置切换记录损坏但无权隔离，已跳过恢复；原文件未覆盖。");
        }
    }
}
