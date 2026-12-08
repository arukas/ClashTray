using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core;

internal interface ISettingsStore
{
    public Task<SettingsLoadResult> LoadWithStatusAsync(CancellationToken cancellationToken = default);

    public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);
}

public enum SettingsLoadStatus
{
    FirstRun,
    Loaded,
    Recovered,
    ReadFailed,
    RecoveryFailed
}

public sealed record SettingsLoadResult(
    AppSettings Settings,
    SettingsLoadStatus Status,
    string? Message)
{
    internal bool MayHaveLegacySelection { get; init; } = Status == SettingsLoadStatus.FirstRun;
}

public sealed class SettingsStore : ISettingsStore
{
    private sealed record StartupPreferences(string? Language);

    private const int MaxSettingsBytes = 256 * 1024;
    private readonly AppPaths _paths;
    private static readonly JsonSerializerOptions IndentedJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private IDictionary<string, JsonElement>? _preservedFields;

    public SettingsStore(AppPaths paths)
    {
        _paths = paths;
        _paths.EnsureDirectories();
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) =>
        (await LoadWithStatusAsync(cancellationToken)).Settings;

    public async Task<SettingsLoadResult> LoadWithStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using FileStream stream = File.OpenRead(_paths.SettingsFile);
            if (stream.Length > MaxSettingsBytes)
            {
                throw new InvalidDataException("设置文件超过支持的大小限制。");
            }

            SettingsFileDto dto = await JsonSerializer.DeserializeAsync<SettingsFileDto>(stream, IndentedJson, cancellationToken)
                ?? throw new InvalidDataException("设置文件必须包含 JSON 对象。");
            AppSettings settings = dto.ToDomain();
            SettingsValidator.Validate(settings);
            _preservedFields = dto.AdditionalFields is null
                ? null
                : new Dictionary<string, JsonElement>(dto.AdditionalFields);
            return new SettingsLoadResult(settings, SettingsLoadStatus.Loaded, null) { MayHaveLegacySelection = dto.SchemaVersion < SettingsFileDto.ExplicitSelectionSchemaVersion };
        }
        catch (IOException exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            _preservedFields = null;
            // A previous recovery also leaves the main file absent, across any number of launches.
            bool firstRun;
            try { firstRun = !Directory.EnumerateFiles(_paths.LocalRoot, "settings.json.corrupt-*").Any(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { firstRun = false; }
            return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.FirstRun, null) { MayHaveLegacySelection = firstRun };
        }
        catch (JsonException)
        {
            return RecoverCorruptSettings();
        }
        catch (ArgumentException)
        {
            return RecoverCorruptSettings();
        }
        catch (InvalidDataException)
        {
            return RecoverCorruptSettings();
        }
        catch (UnauthorizedAccessException)
        {
            return new SettingsLoadResult(
                new AppSettings(),
                SettingsLoadStatus.ReadFailed,
                "设置文件无法读取，已保留原文件；当前使用默认设置。请检查权限后重试。");
        }
        catch (IOException)
        {
            return new SettingsLoadResult(
                new AppSettings(),
                SettingsLoadStatus.ReadFailed,
                "设置文件无法读取，已保留原文件；当前使用默认设置。请检查磁盘或文件权限。");
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();
        SettingsValidator.Validate(settings);
        SettingsFileDto dto = SettingsFileDto.FromDomain(settings, _preservedFields);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(dto, IndentedJson);
        if (bytes.Length > MaxSettingsBytes)
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(dto, JsonSerializerOptions.Web);
            if (bytes.Length > MaxSettingsBytes) { throw new InvalidDataException("设置文件超过支持的大小限制。"); }
        }
        await AtomicFile.WriteBytesAsync(_paths.SettingsFile, bytes, cancellationToken);
    }

    /// <summary>
    /// Best-effort synchronous read of the configured UI language, used before
    /// any window, tray menu or notification exists. Returns null for missing,
    /// unreadable or corrupt files; the full async load reports those states
    /// with proper status later during initialization.
    /// </summary>
    public static string? ReadLanguageOverride(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        try
        {
            using FileStream stream = File.OpenRead(paths.SettingsFile);
            if (stream.Length > MaxSettingsBytes)
            {
                return null;
            }

            StartupPreferences? preferences = JsonSerializer.Deserialize<StartupPreferences>(stream, JsonSerializerOptions.Web);
            string? language = SettingsValidator.NormalizeLanguage(preferences?.Language);
            return language == "system" ? null : language;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private SettingsLoadResult RecoverCorruptSettings()
    {
        string backupPath = $"{_paths.SettingsFile}.corrupt-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}";
        try
        {
            File.Move(_paths.SettingsFile, backupPath);
            _preservedFields = null;
            return new SettingsLoadResult(
                new AppSettings(),
                SettingsLoadStatus.Recovered,
                $"设置文件已损坏，原文件已备份为 {Path.GetFileName(backupPath)}；当前使用默认设置，请重新保存。");
        }
        catch (UnauthorizedAccessException)
        {
            return new SettingsLoadResult(
                new AppSettings(),
                SettingsLoadStatus.RecoveryFailed,
                "设置文件损坏，但无法安全备份；当前使用默认设置，未覆盖原文件。");
        }
        catch (IOException)
        {
            return new SettingsLoadResult(
                new AppSettings(),
                SettingsLoadStatus.RecoveryFailed,
                "设置文件损坏，但无法安全备份；当前使用默认设置，未覆盖原文件。");
        }
    }
}


