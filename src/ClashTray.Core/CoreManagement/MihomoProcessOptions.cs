using System.Diagnostics;

namespace ClashTray.Core;

public sealed class MihomoProcessOptions
{
    private readonly List<string> _safePaths = [];

    public MihomoProcessOptions(string executablePath, string configurationPath, string workingDirectory, string externalUiDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(configurationPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(externalUiDirectory);
        ExecutablePath = executablePath;
        ConfigurationPath = configurationPath;
        WorkingDirectory = workingDirectory;
        ExternalUiDirectory = externalUiDirectory;
    }

    public string ExecutablePath { get; }
    public string ConfigurationPath { get; }
    public string WorkingDirectory { get; }
    public string ExternalUiDirectory { get; }

    // Mihomo 1.19.31+ refuses provider files outside its home directory unless
    // their absolute paths are listed in SAFE_PATHS. The managed UI root is
    // always allowed; config-referenced provider paths join it per config.
    public IReadOnlyList<string> SafePaths => _safePaths.Count == 0
        ? [ExternalUiDirectory]
        : [ExternalUiDirectory, .. _safePaths];

    internal void AddSafePaths(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        foreach (string path in paths)
        {
            if (!string.IsNullOrWhiteSpace(path)
                && !_safePaths.Contains(path, StringComparer.OrdinalIgnoreCase)
                && !string.Equals(path, ExternalUiDirectory, StringComparison.OrdinalIgnoreCase))
            {
                _safePaths.Add(path);
            }
        }
    }

    internal ProcessStartInfo CreateStartInfo(bool validateOnly)
    {
        ProcessStartInfo info = new(ExecutablePath)
        {
            WorkingDirectory = WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (validateOnly)
        {
            info.ArgumentList.Add("-t");
        }

        info.ArgumentList.Add("-d");
        info.ArgumentList.Add(WorkingDirectory);
        info.ArgumentList.Add("-f");
        info.ArgumentList.Add(ConfigurationPath);
        info.Environment["SAFE_PATHS"] = string.Join(Path.PathSeparator, SafePaths);
        return info;
    }
}
