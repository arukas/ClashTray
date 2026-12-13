namespace ClashTray.Core;

internal sealed record LocalCoreProcessIdentity(
    int ProcessId,
    long StartTimeUtcTicks,
    string ExecutablePath)
{
    public bool HasValidFields() =>
        ProcessId > 0
        && StartTimeUtcTicks > DateTime.MinValue.Ticks
        && StartTimeUtcTicks < DateTime.MaxValue.Ticks
        && !string.IsNullOrWhiteSpace(ExecutablePath)
        && Path.IsPathFullyQualified(ExecutablePath);
}
