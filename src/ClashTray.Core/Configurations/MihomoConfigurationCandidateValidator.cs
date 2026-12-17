using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed class MihomoConfigurationCandidateValidator : IConfigurationCandidateValidator
{
    private readonly AppPaths _paths;
    private readonly Func<AppSettings> _settingsProvider;
    private readonly Func<string?> _executableProvider;

    public MihomoConfigurationCandidateValidator(
        AppPaths paths,
        Func<AppSettings> settingsProvider,
        Func<string?> executableProvider)
    {
        _paths = paths;
        _settingsProvider = settingsProvider;
        _executableProvider = executableProvider;
    }

    public async Task ValidateAsync(string candidatePath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidatePath);

        string? executablePath = _executableProvider();
        if (executablePath is null)
        {
            return;
        }

        await ManagedCoreVerifier.ValidateAsync(_paths, cancellationToken);
        BundledGeoData.EnsureProvisioned(_paths, cancellationToken);
        string runtimeDirectory = _paths.MihomoWorkingDirectory;
        string runtimeCandidatePath = Path.Combine(
            runtimeDirectory,
            $"candidate-config-{Guid.NewGuid():N}.yaml");
        try
        {
            await RuntimeConfigBuilder.BuildAsync(
                candidatePath,
                runtimeCandidatePath,
                _settingsProvider(),
                externalUiPath: _paths.ExternalUiRoot,
                cancellationToken: cancellationToken);

            await using MihomoProcessManager validator = new MihomoProcessManager();
            MihomoProcessOptions options = new(executablePath, runtimeCandidatePath, runtimeDirectory, _paths.ExternalUiRoot);
            options.AddSafePaths(MihomoSafePaths.Collect(
                await BoundedYamlReader.ReadFileAsync(runtimeCandidatePath, cancellationToken),
                cancellationToken));
            MihomoValidationResult validation = await validator.ValidateWithDetailsAsync(options, cancellationToken);
            if (!validation.IsValid)
            {
                string message = string.IsNullOrWhiteSpace(validation.Details)
                    ? "Mihomo 拒绝了候选配置。"
                    : $"Mihomo 拒绝了候选配置：{validation.Details}";
                throw new InvalidDataException(message);
            }
        }
        finally
        {
            if (File.Exists(runtimeCandidatePath))
            {
                File.Delete(runtimeCandidatePath);
            }
        }
    }
}
