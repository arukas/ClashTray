using System.Text.Json.Serialization;

namespace ClashTray.Core;

internal enum SystemProxyTransitionStage
{
    Prepared,
    Applying,
    Restoring,
    Committed,
    Releasing,
    Released,
    RolledBack
}

internal enum SystemProxyRegistryField
{
    None,
    ProxyEnable,
    ProxyServer,
    ProxyOverride
}

internal sealed record SystemProxyTransitionJournal(
    Guid OperationId,
    [property: JsonRequired] SystemProxyTransitionStage Stage,
    [property: JsonRequired] SystemProxyRegistryField LastWriteStarted,
    ProxyRegistryState PreviousState,
    ProxyRegistryState IntendedState,
    ProxyOwnershipState? PreviousOwnership,
    [property: JsonRequired] bool CreatedBackup)
{
    public int Version { get; init; } = 1;

    public static SystemProxyTransitionJournal Create(
        ProxyRegistryState previousState,
        ProxyRegistryState intendedState,
        ProxyOwnershipState? previousOwnership,
        bool createdBackup) =>
        new(
            Guid.NewGuid(),
            SystemProxyTransitionStage.Prepared,
            SystemProxyRegistryField.None,
            previousState,
            intendedState,
            previousOwnership,
            createdBackup);

    public void Validate()
    {
        bool releasing = Stage is SystemProxyTransitionStage.Releasing or SystemProxyTransitionStage.Released;
        if (Version != 1 || OperationId == Guid.Empty
            || !Enum.IsDefined(Stage)
            || !Enum.IsDefined(LastWriteStarted)
            || PreviousState is null || IntendedState is null
            || (Stage == SystemProxyTransitionStage.Prepared && LastWriteStarted != SystemProxyRegistryField.None)
            || (Stage == SystemProxyTransitionStage.Committed && LastWriteStarted != SystemProxyRegistryField.ProxyOverride)
            || PreviousOwnership is { IsConsistent: false }
            || (!releasing && (string.IsNullOrWhiteSpace(IntendedState.ProxyServer) || IntendedState.ProxyEnable != 1)))
        {
            throw new InvalidDataException("系统代理恢复事务记录无效。");
        }

        PreviousState.ValidateNativeValues();
        IntendedState.ValidateNativeValues();
        if (releasing && (!CreatedBackup || PreviousOwnership is not null || LastWriteStarted != SystemProxyRegistryField.ProxyOverride))
        {
            throw new InvalidDataException("系统代理释放事务记录无效。");
        }
        if (CreatedBackup && PreviousOwnership is not null)
        {
            throw new InvalidDataException("新建的系统代理备份不能已有 ClashTray 所有权记录。");
        }
    }
}
