using ClashTray.Contracts;

namespace ClashTray.Core;

internal sealed record RemoteControllerData(
    long Generation,
    long SelectionRevision,
    MihomoControllerSnapshotData Snapshot)
{
    internal bool Matches(EndpointSessionStatusEventArgs status) =>
        Generation == status.Generation && SelectionRevision == status.SelectionRevision;

    internal RemoteControllerData WithLogs(IReadOnlyList<LogEntry> logs) =>
        ReferenceEquals(Snapshot.Logs, logs) ? this : this with { Snapshot = Snapshot with { Logs = logs } };

    internal static MihomoControllerSnapshotData CurrentOrBaseline(
        RemoteControllerData? current, EndpointSessionStatusEventArgs sessionStatus, EndpointSession session)
    {
        if (current is not null && current.Matches(sessionStatus)) { return current.Snapshot; }
        CoreStatus status = MihomoControllerSnapshotData.InitialStatus(CoreState.Running, session.Handshake.Version);
        return new MihomoControllerSnapshotData(status, [], [], [], [], [], [], [], null, null);
    }

    internal static ControllerSessionSnapshot Compose(
        ControllerSessionSnapshot snapshot, MihomoControllerSnapshotData? remoteData)
    {
        if (remoteData is null)
        {
            return snapshot.State == EndpointSessionState.Connected
                ? snapshot with { State = EndpointSessionState.Connecting }
                : snapshot;
        }

        return snapshot with
        {
            State = remoteData.ErrorMessage is null
                ? snapshot.State
                : snapshot.State == EndpointSessionState.Connected
                    ? EndpointSessionState.Reconnecting
                    : snapshot.State,
            LastConfirmedAt = remoteData.LastConfirmedAt ?? snapshot.LastConfirmedAt,
            Status = remoteData.Status,
            ProxyGroups = remoteData.ProxyGroups,
            ProxyNodes = remoteData.ProxyNodes,
            Connections = remoteData.Connections,
            Rules = remoteData.Rules,
            ConnectionsSummary = remoteData.ConnectionsSummary,
            RulesSummary = remoteData.RulesSummary,
            Providers = remoteData.Providers,
            RuleProviders = remoteData.RuleProviders,
            Logs = remoteData.Logs,
            ErrorMessage = remoteData.ErrorMessage ?? snapshot.ErrorMessage,
            ErrorCode = remoteData.ErrorMessage is null
                ? snapshot.ErrorCode
                : ErrorCode.EndpointStaleResult
        };
    }
}
