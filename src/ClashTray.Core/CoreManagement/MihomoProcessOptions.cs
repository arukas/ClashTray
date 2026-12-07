using System.Diagnostics;

namespace ClashTray.Core;

public sealed class MihomoProcessOptions
{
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
        info.Environment["SAFE_PATHS"] = ExternalUiDirectory;
        return info;
    }
}
