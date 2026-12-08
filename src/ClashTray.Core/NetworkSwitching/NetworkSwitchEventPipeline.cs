using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed record NetworkSwitchExecutionResult(bool Attempted, bool Succeeded)
{
    public static NetworkSwitchExecutionResult NotAttempted { get; } = new(false, false);
}

public sealed class NetworkSwitchEventPipeline : IAsyncDisposable
{
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromSeconds(30);

    private readonly INetworkContextSource _source;
    private readonly Func<NetworkContextSnapshot, NetworkSwitchPolicyInput> _inputFactory;
    private readonly Func<NetworkSwitchDecision, CancellationToken, Task<NetworkSwitchExecutionResult>> _decisionHandler;
    private readonly TimeSpan _debounce;
    private readonly TimeSpan _cooldown;
    private readonly TimeProvider _timeProvider;
    private readonly Channel<NetworkContextSnapshot> _contexts = Channel.CreateBounded<NetworkContextSnapshot>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
    private readonly CancellationTokenSource _cancellation = new();
    private readonly object _stateGate = new();
    private Task? _worker;
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
        Justification = "EvaluateStableContextAsync owns and disposes this borrowed source after its cancellation callbacks finish.")]
    private CancellationTokenSource? _evaluation;
    private Task? _cancelEvaluation;
    private NetworkSwitchDecision? _lastDecision;
    private NetworkContextSnapshot? _latestContext;
    private long? _lastAttemptTimestamp;
    private string? _manualOverrideConfigurationId;
    private long? _manualOverrideRevision;
    private long _lastProcessedRevision = -1;
    private bool _started;
    private bool _disposed;

    public NetworkSwitchEventPipeline(
        INetworkContextSource source,
        Func<NetworkContextSnapshot, NetworkSwitchPolicyInput> inputFactory,
        Func<NetworkSwitchDecision, CancellationToken, Task<NetworkSwitchExecutionResult>> decisionHandler,
        TimeSpan? debounce = null,
        TimeSpan? cooldown = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(inputFactory);
        ArgumentNullException.ThrowIfNull(decisionHandler);
        if (debounce is not null && debounce <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(debounce));
        }

        if (cooldown is not null && cooldown <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(cooldown));
        }

        _source = source;
        _inputFactory = inputFactory;
        _decisionHandler = decisionHandler;
        _debounce = debounce ?? DefaultDebounce;
        _cooldown = cooldown ?? DefaultCooldown;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    [SuppressMessage(
        "Design",
        "CA1003:Use generic event handler instances",
        Justification = "The immutable network decision is the event payload and is intentionally not modeled as mutable EventArgs.")]
    public event EventHandler<NetworkSwitchDecision>? DecisionChanged;

    public NetworkSwitchDecision? LastDecision
    {
        get
        {
            lock (_stateGate)
            {
                return _lastDecision;
            }
        }
    }

    public NetworkContextSnapshot? LatestContext
    {
        get
        {
            lock (_stateGate)
            {
                return _latestContext;
            }
        }
    }

    internal (NetworkContextSnapshot? Context, NetworkSwitchDecision? Decision) ReadState()
    {
        lock (_stateGate) { return (_latestContext, _lastDecision); }
    }

    public void ReevaluateCurrentContext()
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            QueueCurrentLocked();
        }
    }

    private void QueueCurrentLocked()
    {
        if (_latestContext is not { } context) { return; }
        _lastDecision = null;
        _lastProcessedRevision = context.Revision - 1;
        _cancelEvaluation ??= _evaluation?.CancelAsync();
        _contexts.Writer.TryWrite(context);
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                throw new InvalidOperationException("Network switch event pipeline has already started.");
            }

            _started = true;
            _source.ContextChanged += OnContextChanged;
            _worker = ProcessAsync(_cancellation.Token);
        }

        try
        {
            NetworkContextSnapshot current = await _source.GetCurrentAsync(cancellationToken);
            Enqueue(current);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    internal bool TrySetManualOverrideForCurrentNetwork(string configurationId)
    {
        lock (_stateGate)
        {
            if (_disposed || _latestContext is null) { return false; }
            SetManualOverride(configurationId, _latestContext.Revision);
            return true;
        }
    }

    public void SetManualOverride(string configurationId, long networkRevision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configurationId);
        ArgumentOutOfRangeException.ThrowIfNegative(networkRevision);

        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _manualOverrideConfigurationId = configurationId;
            _manualOverrideRevision = networkRevision;
            if (_latestContext?.Revision == networkRevision) { QueueCurrentLocked(); }
        }
    }

    public void ClearManualOverride()
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _manualOverrideConfigurationId = null;
            _manualOverrideRevision = null;
            QueueCurrentLocked();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? worker;
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _source.ContextChanged -= OnContextChanged;
            _contexts.Writer.TryComplete();
            worker = _worker;
        }

        await _cancellation.CancelAsync();

        if (worker is not null)
        {
            try
            {
                await worker;
            }
            catch (OperationCanceledException)
            {
            }
        }

        await _source.DisposeAsync();
        _cancellation.Dispose();
    }

    private void OnContextChanged(object? sender, NetworkContextSnapshot context) => Enqueue(context);

    private void Enqueue(NetworkContextSnapshot context)
    {
        if (context.Revision < 0)
        {
            return;
        }

        lock (_stateGate)
        {
            if (_disposed || (_latestContext is { } latest && context.Revision <= latest.Revision)) { return; }
            _latestContext = context;
            QueueCurrentLocked();
        }
    }

    private async Task ProcessAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _contexts.Reader.WaitToReadAsync(cancellationToken))
            {
                NetworkContextSnapshot latest = await _contexts.Reader.ReadAsync(cancellationToken);
                latest = await WaitForStableContextAsync(latest, cancellationToken);
                await EvaluateStableContextAsync(latest, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task<NetworkContextSnapshot> WaitForStableContextAsync(
        NetworkContextSnapshot latest,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task delay = Task.Delay(_debounce, _timeProvider, wait.Token);
            Task<bool> changed = _contexts.Reader.WaitToReadAsync(wait.Token).AsTask();
            await Task.WhenAny(delay, changed);
            await wait.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
            if (!_contexts.Reader.TryRead(out NetworkContextSnapshot? newer)) { return latest; }
            // An observation arriving at the timer boundary needs its own full stability interval.
            latest = DrainLatest(newer);
        }
    }

    private NetworkContextSnapshot DrainLatest(NetworkContextSnapshot latest)
    {
        while (_contexts.Reader.TryRead(out NetworkContextSnapshot? newer))
        {
            latest = newer ?? latest;
        }

        return latest;
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The execution delegate is an isolation boundary; every failure must become a failed decision so the event worker remains alive.")]
    private async Task EvaluateStableContextAsync(
        NetworkContextSnapshot context,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource evaluation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_stateGate)
        {
            if (_disposed || _latestContext?.Revision != context.Revision || context.Revision <= _lastProcessedRevision)
            {
                return;
            }
            if (_manualOverrideRevision < context.Revision)
            {
                _manualOverrideConfigurationId = null;
                _manualOverrideRevision = null;
            }
            _lastProcessedRevision = context.Revision;
            _evaluation = evaluation;
        }

        try
        {
            while (!evaluation.IsCancellationRequested)
            {
                NetworkSwitchPolicyInput input = _inputFactory(context);
                lock (_stateGate)
                {
                    input = input with
                    {
                        ManualOverrideConfigurationId = _manualOverrideConfigurationId,
                        ManualOverrideRevision = _manualOverrideRevision
                    };
                }
                TimeSpan remaining = _lastAttemptTimestamp is long started
                    ? _cooldown - _timeProvider.GetElapsedTime(started) : TimeSpan.Zero;
                NetworkSwitchDecision decision = NetworkSwitchPolicyEngine.Evaluate(input, remaining > TimeSpan.Zero);
                if (!PublishDecision(decision, evaluation.Token)) { return; }
                if (decision.State == NetworkSwitchState.CoolingDown)
                {
                    await Task.Delay(remaining, _timeProvider, evaluation.Token);
                    continue;
                }
                if (decision.Kind is not (NetworkSwitchDecisionKind.SwitchToMappedConfiguration
                    or NetworkSwitchDecisionKind.SwitchToDefaultConfiguration)) { return; }

                evaluation.Token.ThrowIfCancellationRequested();
                NetworkSwitchExecutionResult execution;
                try { execution = await _decisionHandler(decision, evaluation.Token); }
                catch (Exception)
                {
                    evaluation.Token.ThrowIfCancellationRequested();
                    execution = new NetworkSwitchExecutionResult(true, false);
                }

                if (execution.Attempted)
                {
                    _lastAttemptTimestamp = _timeProvider.GetTimestamp();
                }
                if (execution.Succeeded)
                {
                    PublishDecision(decision with
                    {
                        Kind = NetworkSwitchDecisionKind.NoAction,
                        State = NetworkSwitchState.WaitingForNetwork,
                        Reason = NetworkSwitchReason.TargetAlreadyActive,
                        Message = "目标配置已生效。"
                    }, evaluation.Token);
                }
                else if (execution.Attempted)
                {
                    PublishDecision(decision with
                    {
                        Kind = NetworkSwitchDecisionKind.KeepCurrentWithWarning,
                        State = NetworkSwitchState.Failed,
                        Reason = NetworkSwitchReason.ExecutionFailed,
                        Message = "自动切换失败，请检查当前配置。"
                    }, evaluation.Token);
                }
                return;
            }
        }
        catch (OperationCanceledException) when (evaluation.IsCancellationRequested)
        {
            // A newer observation or manual choice owns the next evaluation.
        }
        finally
        {
            Task? cancellation;
            lock (_stateGate)
            {
                _evaluation = null;
                cancellation = _cancelEvaluation;
                _cancelEvaluation = null;
            }
            if (cancellation is not null) { await cancellation; }
        }
    }

    private bool PublishDecision(NetworkSwitchDecision decision, CancellationToken token)
    {
        lock (_stateGate)
        {
            if (_disposed || token.IsCancellationRequested) { return false; }
            _lastDecision = decision;
        }

        DecisionChanged?.Invoke(this, decision);
        return true;
    }
}
