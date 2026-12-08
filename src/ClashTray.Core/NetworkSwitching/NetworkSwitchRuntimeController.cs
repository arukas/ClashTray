using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed class NetworkSwitchRuntimeController : IAsyncDisposable
{
    private readonly NetworkRuleStore _store;
    private readonly SnapshotPublicationQueue _publications;
    private readonly INetworkContextSource? _source;
    private readonly Func<NetworkContextSnapshot, NetworkSwitchRuleSet, NetworkSwitchPolicyInput> _inputFactory;
    private readonly Func<ConfigurationSwitchRequest, CancellationToken, Task<ConfigurationSwitchResult>> _switchExecutor;
    private readonly TimeSpan? _debounce;
    private readonly TimeSpan? _cooldown;
    private readonly TimeProvider? _timeProvider;
    private readonly object _stateGate = new();
    private NetworkSwitchEventPipeline? _pipeline;
    private NetworkSwitchRuleSet _rules = new(false, null, []);
    private NetworkSwitchStatus _status = new(
        false,
        NetworkSwitchState.Disabled,
        NetworkPermissionState.Unknown,
        null,
        null,
        null);
    private bool _initialized;
    private bool _disposed;

    public NetworkSwitchRuntimeController(
        NetworkRuleStore store,
        INetworkContextSource? source,
        Func<NetworkContextSnapshot, NetworkSwitchRuleSet, NetworkSwitchPolicyInput> inputFactory,
        Func<ConfigurationSwitchRequest, CancellationToken, Task<ConfigurationSwitchResult>> switchExecutor,
        TimeSpan? debounce = null,
        TimeSpan? cooldown = null,
        TimeProvider? timeProvider = null)
    {
        _publications = new(_stateGate);
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _source = source;
        _inputFactory = inputFactory ?? throw new ArgumentNullException(nameof(inputFactory));
        _switchExecutor = switchExecutor ?? throw new ArgumentNullException(nameof(switchExecutor));
        _debounce = debounce;
        _cooldown = cooldown;
        _timeProvider = timeProvider;
    }

    [SuppressMessage(
        "Design",
        "CA1003:Use generic event handler instances",
        Justification = "The immutable network status is the event payload and is intentionally not modeled as mutable EventArgs.")]
    public event EventHandler<NetworkSwitchStatus>? StatusChanged;

    public NetworkSwitchRuleSet Rules
    {
        get
        {
            lock (_stateGate)
            {
                return _rules;
            }
        }
    }

    public NetworkSwitchStatus Status
    {
        get
        {
            lock (_stateGate)
            {
                return _status;
            }
        }
    }

    public bool IsInitialized
    {
        get
        {
            lock (_stateGate)
            {
                return _initialized && !_disposed;
            }
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Initialization is an isolation boundary; unexpected failures disable network switching and are surfaced as a sanitized status.")]
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_initialized)
            {
                throw new InvalidOperationException("Network switch runtime controller has already been initialized.");
            }

            _initialized = true;
        }

        NetworkSwitchEventPipeline? pipeline = null;
        try
        {
            NetworkRuleStoreLoadResult loaded = await _store.LoadAsync(cancellationToken);
            lock (_stateGate)
            {
                _rules = loaded.Rules;
            }

            PublishStatus(CreateStatusFromRules(loaded.Message));
            if (_source is null)
            {
                return;
            }

            pipeline = new NetworkSwitchEventPipeline(
                _source,
                CreatePolicyInput,
                ExecuteDecisionAsync,
                _debounce,
                _cooldown,
                _timeProvider);
            pipeline.DecisionChanged += OnDecisionChanged;
            lock (_stateGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _pipeline = pipeline;
            }

            await pipeline.StartAsync(cancellationToken);
            PublishStatus();
        }
        catch (OperationCanceledException)
        {
            await DisposeAsync();
            throw;
        }
        catch (Exception exception)
        {
            PublishStatus(CreateUnavailableStatus(ErrorSanitizer.Sanitize(exception)));
            await DisposeAsync();
        }
    }

    public async Task SetRulesAsync(
        NetworkSwitchRuleSet rules,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        EnsureInitialized();
        rules = await _store.SaveSnapshotAsync(rules, cancellationToken);

        NetworkSwitchEventPipeline? pipeline;
        lock (_stateGate)
        {
            _rules = rules;
            pipeline = _pipeline;
        }

        if (pipeline is null)
        {
            PublishStatus();
            return;
        }

        if (!rules.AutomaticSwitchingEnabled)
        {
            pipeline.ClearManualOverride();
        }
        else { pipeline.ReevaluateCurrentContext(); }
        PublishStatus();
    }

    public bool SetManualOverrideForCurrentNetwork(string configurationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configurationId);
        EnsureInitialized();

        NetworkSwitchEventPipeline? pipeline;
        lock (_stateGate)
        {
            pipeline = _pipeline;
        }

        if (pipeline?.TrySetManualOverrideForCurrentNetwork(configurationId) != true)
        {
            return false;
        }

        PublishStatus();
        return true;
    }

    public void ClearManualOverride()
    {
        EnsureInitialized();

        NetworkSwitchEventPipeline? pipeline;
        lock (_stateGate)
        {
            pipeline = _pipeline;
        }

        if (pipeline is null)
        {
            return;
        }

        pipeline.ClearManualOverride();
        PublishStatus();
    }

    public async ValueTask DisposeAsync()
    {
        NetworkSwitchEventPipeline? pipeline;
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            pipeline = _pipeline;
            _pipeline = null;
        }

        if (pipeline is not null)
        {
            pipeline.DecisionChanged -= OnDecisionChanged;
            await pipeline.DisposeAsync();
        }
        else if (_source is not null)
        {
            await _source.DisposeAsync();
        }
    }

    private NetworkSwitchPolicyInput CreatePolicyInput(NetworkContextSnapshot context)
    {
        lock (_stateGate)
        {
            return _inputFactory(context, _rules);
        }
    }

    private async Task<NetworkSwitchExecutionResult> ExecuteDecisionAsync(
        NetworkSwitchDecision decision,
        CancellationToken cancellationToken)
    {
        ConfigurationSwitchRequest? request = NetworkSwitchPolicyEngine.CreateSwitchRequest(decision);
        if (request is null)
        {
            return NetworkSwitchExecutionResult.NotAttempted;
        }

        ConfigurationSwitchResult result = await _switchExecutor(request, cancellationToken);
        return result.Outcome switch
        {
            ConfigurationSwitchOutcome.NoOp => new(false, true),
            ConfigurationSwitchOutcome.Committed => new(true, true),
            _ => new(true, false)
        };
    }

    private void OnDecisionChanged(object? sender, NetworkSwitchDecision decision) => PublishStatus();

    private NetworkSwitchStatus CreateStatusFromRules(string? errorMessage)
    {
        NetworkSwitchRuleSet rules = Rules;
        return new(
            false,
            rules.AutomaticSwitchingEnabled
                ? NetworkSwitchState.WaitingForNetwork
                : NetworkSwitchState.Disabled,
            NetworkPermissionState.Unknown,
            null,
            null,
            errorMessage);
    }

    private NetworkSwitchStatus CreateStatusFromPipeline(
        NetworkSwitchEventPipeline pipeline)
    {
        NetworkSwitchRuleSet rules = Rules;
        (NetworkContextSnapshot? context, NetworkSwitchDecision? lastDecision) = pipeline.ReadState();
        NetworkSwitchState state = lastDecision?.State
            ?? (rules.AutomaticSwitchingEnabled
                ? NetworkSwitchState.WaitingForNetwork
                : NetworkSwitchState.Disabled);
        string? errorMessage = lastDecision?.State == NetworkSwitchState.Failed
            ? lastDecision.Message
            : null;
        ErrorCode errorCode = lastDecision?.Reason switch
        {
            NetworkSwitchReason.PermissionRequired => ErrorCode.NetworkPermissionRequired,
            NetworkSwitchReason.AmbiguousNetwork => ErrorCode.NetworkAmbiguous,
            NetworkSwitchReason.MissingTarget => ErrorCode.NetworkRuleTargetMissing,
            NetworkSwitchReason.ExecutionFailed => ErrorCode.ConfigurationSwitchFailed,
            _ => ErrorCode.None
        };
        return new(
            true,
            state,
            context?.PermissionState ?? NetworkPermissionState.Unknown,
            context,
            lastDecision,
            errorMessage,
            errorCode);
    }

    private static NetworkSwitchStatus CreateUnavailableStatus(string errorMessage) => new(
        false,
        NetworkSwitchState.Disabled,
        NetworkPermissionState.Unknown,
        null,
        null,
        errorMessage);

    private void PublishStatus(NetworkSwitchStatus? reported = null)
    {
        _publications.PublishSingle(() =>
        {
            if (_disposed) { return static () => { }; }
            NetworkSwitchStatus current = reported ?? (_pipeline is { } pipeline
                ? CreateStatusFromPipeline(pipeline) : CreateStatusFromRules(null));
            _status = current;
            EventHandler<NetworkSwitchStatus>? handler = StatusChanged;
            return () => handler?.Invoke(this, current);
        });
    }

    private void EnsureInitialized()
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_initialized)
            {
                throw new InvalidOperationException("Network switch runtime controller has not been initialized.");
            }
        }
    }
}
