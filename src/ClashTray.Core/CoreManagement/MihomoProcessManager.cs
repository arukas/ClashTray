using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed class MihomoProcessManager : IAsyncDisposable
{
    private const int MaxLogLineCharacters = 64 * 1024;
    private static readonly TimeSpan DefaultValidationTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(10);
    // A granted operation occupies the slot until it releases it. Completion rejects queued
    // admissions and waits for the current owner before shutdown touches the process.
    private readonly Channel<byte> _operations = Channel.CreateBounded<byte>(1);
    private readonly object _processGate = new();
    private readonly SnapshotPublicationQueue _stateEvents;
    private readonly TimeSpan _validationTimeout;
    private readonly TimeSpan _stopTimeout;
    private readonly Func<ProcessStartInfo, Process> _processStartInfoFactory;
    private readonly Func<ProcessStartInfo, Process> _validationProcessFactory;
    private ChildProcess? _child;
    private Task? _shutdown;
    private volatile CoreState _state = CoreState.Stopped;
    private long _generation;
    private int _reportedObserverFailures;
    private Guid _instanceId;
    private readonly Guid _ownerInstanceId = Guid.NewGuid();

    public CoreState State => _state;

    /// <summary>
    /// Monotonically increasing process generation. Controller and TUN
    /// transactions capture this value so a late response from an older
    /// Mihomo process cannot commit state for a newer process.
    /// </summary>
    public long Generation => Interlocked.Read(ref _generation);

    public Guid InstanceId
    {
        get
        {
            lock (_processGate)
            {
                return _instanceId;
            }
        }
    }

    public Guid OwnerInstanceId => _ownerInstanceId;

    public event EventHandler<CoreState>? StateChanged;

    public event Action<string, bool>? LogLineReceived;

    public MihomoProcessManager()
        : this(DefaultValidationTimeout, DefaultStopTimeout)
    {
    }

    internal MihomoProcessManager(TimeSpan validationTimeout, TimeSpan stopTimeout)
        : this(validationTimeout, stopTimeout, null)
    {
    }

    internal MihomoProcessManager(
        TimeSpan validationTimeout,
        TimeSpan stopTimeout,
        Func<ProcessStartInfo, Process>? processStartInfoFactory,
        Func<ProcessStartInfo, Process>? validationProcessFactory = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(validationTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(stopTimeout, TimeSpan.Zero);

        _stateEvents = new SnapshotPublicationQueue(_processGate);
        _validationTimeout = validationTimeout;
        _stopTimeout = stopTimeout;
        _processStartInfoFactory = processStartInfoFactory ?? (startInfo => new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        });
        _validationProcessFactory = validationProcessFactory ?? (startInfo => new Process { StartInfo = startInfo });
    }

    public async Task<bool> ValidateAsync(MihomoProcessOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        await EnterOperationAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            bool publishValidation = !await HasLiveChildAsync().ConfigureAwait(false);
            void Report(CoreState state)
            {
                if (publishValidation) { SetState(state); }
            }

            Report(CoreState.Validating);
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_validationTimeout);
            try
            {
                int result = await RunOneShotAsync(options, timeout.Token).ConfigureAwait(false);
                Report(result == 0 ? CoreState.Stopped : CoreState.Failed);
                return result == 0;
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                Report(CoreState.Failed);
                throw new TimeoutException($"Mihomo 配置验证超过 {_validationTimeout.TotalSeconds:0} 秒。", exception);
            }
            catch (OperationCanceledException)
            {
                Report(CoreState.Stopped);
                throw;
            }
            catch
            {
                Report(CoreState.Failed);
                throw;
            }
        }
        finally { _operations.Reader.TryRead(out _); }
    }

    public async Task StartAsync(MihomoProcessOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        await EnterOperationAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await HasLiveChildAsync().ConfigureAwait(false))
            {
                await StartProcessAsync(options).ConfigureAwait(false);
            }
            else if (State == CoreState.Failed)
            {
                throw new InvalidOperationException("请先停止尚未退出的 Mihomo 进程。");
            }
        }
        finally { _operations.Reader.TryRead(out _); }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await EnterOperationAsync(cancellationToken).ConfigureAwait(false);
        try { await StopCoreAsync().ConfigureAwait(false); }
        finally { _operations.Reader.TryRead(out _); }
    }

    internal bool TryMarkReady(long expectedGeneration)
    {
        lock (_processGate)
        {
            if (_state is not (CoreState.Starting or CoreState.Running)
                || expectedGeneration != _generation || _child is null || HasExited(_child.Process))
            {
                return false;
            }
            if (_state == CoreState.Running) { return true; }
            _state = CoreState.Running;
        }
        OnStateChanged();
        return State == CoreState.Running && expectedGeneration == Generation;
    }

    public async Task RestartAsync(MihomoProcessOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        await EnterOperationAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SetState(CoreState.Restarting);
            await StopCoreAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await StartProcessAsync(options).ConfigureAwait(false);
        }
        finally { _operations.Reader.TryRead(out _); }
    }

    private async ValueTask EnterOperationAsync(CancellationToken token)
    {
        try { await _operations.Writer.WriteAsync(0, token).ConfigureAwait(false); }
        catch (ChannelClosedException) { throw new ObjectDisposedException(nameof(MihomoProcessManager)); }
    }

    public ValueTask DisposeAsync()
    {
        lock (_processGate)
        {
            _operations.Writer.TryComplete();
            return new ValueTask(_shutdown ??= FinishShutdownAsync());
        }
    }

    private async Task FinishShutdownAsync()
    {
        // Even an idle manager must release the gate before calling state subscribers.
        await _operations.Reader.Completion.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try { await StopCoreAsync().ConfigureAwait(false); }
        catch
        {
            lock (_processGate) { _shutdown = null; }
            throw;
        }
    }

    private async Task<bool> HasLiveChildAsync()
    {
        ChildProcess? child = _child;
        if (child is null) { return false; }
        if (!HasExited(child.Process)) { return true; }
        await ReleaseExitedChildAsync(child).ConfigureAwait(false);
        return false;
    }

    private async Task StopCoreAsync()
    {
        SetState(CoreState.Stopping);
        ChildProcess? child = _child;
        if (child is not null)
        {
            Process process = child.Process;
            try
            {
                if (!HasExited(process))
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(_stopTimeout).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                if (!HasExited(process))
                {
                    SetState(CoreState.Failed);
                    throw new TimeoutException("停止 Mihomo 进程失败，进程仍可重试停止。", exception);
                }
            }
            await ReleaseExitedChildAsync(child).ConfigureAwait(false);
        }
        SetState(CoreState.Stopped);
    }

    internal LocalCoreProcessIdentity? CaptureRunningProcessIdentity()
    {
        lock (_processGate)
        {
            Process? process = _child?.Process;
            if (process is null || HasExited(process)) { return null; }
            LocalCoreProcessIdentity identity = WindowsListenerOwnerTable.CaptureProcessIdentity(process.Id);
            return HasExited(process) ? null : identity;
        }
    }

    internal void GrantIdentityQueryAccess(string managedUserSid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(managedUserSid);
        lock (_processGate)
        {
            if (_child is null || HasExited(_child.Process))
            {
                throw new InvalidOperationException("The managed Mihomo process exited before desktop query access was granted.");
            }
            WindowsProcessSecurity.GrantIdentityQueryAccess(_child.Process.SafeHandle, new SecurityIdentifier(managedUserSid));
        }
    }

    private async Task StartProcessAsync(MihomoProcessOptions options)
    {
        SetState(CoreState.Starting);
        ChildProcess? child = null;
        bool started = false;
        try
        {
            Directory.CreateDirectory(options.WorkingDirectory);
            Process process = _processStartInfoFactory(options.CreateStartInfo(validateOnly: false));
            child = new(process);
            started = process.Start();
            if (!started) { throw new InvalidOperationException("Unable to start Mihomo."); }
            lock (_processGate)
            {
                _child = child;
                _instanceId = Guid.NewGuid();
                Interlocked.Increment(ref _generation);
            }
            process.Exited += ProcessExited;
            process.EnableRaisingEvents = true;
            bool assigned;
            lock (_processGate) { assigned = child.TryAssignJob(); }
            if (!assigned && !HasExited(process))
            {
                PublishLogLine("[ClashTray] 无法为 Mihomo 进程分配 Job Object，宿主被强制终止时核心可能残留。", true);
            }

            child.Output = Task.WhenAll(DrainAsync(process.StandardOutput, false, child.Lifetime.Token),
                DrainAsync(process.StandardError, true, child.Lifetime.Token));
            if (HasExited(process)) { ProcessExited(process, EventArgs.Empty); }
            else { OnStateChanged(); }
        }
        catch
        {
            try
            {
                if (started) { await StopCoreAsync().ConfigureAwait(false); }
                else { child?.Dispose(); }
            }
            finally { SetState(CoreState.Failed); }
            throw;
        }
    }

    private async Task ReleaseExitedChildAsync(ChildProcess child)
    {
        lock (_processGate)
        {
            child.Process.Exited -= ProcessExited;
            _child = null;
            _instanceId = Guid.Empty;
        }
        child.CloseJob();
        child.Lifetime.CancelAfter(_stopTimeout);
        try { await child.Output.WaitAsync(child.Lifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (child.Lifetime.IsCancellationRequested) { }
        finally { child.Dispose(); }
    }

    private sealed class ChildProcess(Process process) : IDisposable
    {
        public Process Process { get; } = process;
        public CancellationTokenSource Lifetime { get; } = new();
        private ProcessJobObject? _job;
        public bool TryAssignJob() => ProcessJobObject.TryCreate(Process, out _job);
        public void CloseJob() => Interlocked.Exchange(ref _job, null)?.Dispose();
        public Task Output { get; set; } = Task.CompletedTask;
        public void Dispose()
        {
            CloseJob();
            Process.Dispose();
            Lifetime.Dispose();
        }
    }

    private async Task<int> RunOneShotAsync(MihomoProcessOptions options, CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = options.CreateStartInfo(validateOnly: true);
        using Process process = _validationProcessFactory(startInfo);
        if (!process.Start())
        {
            throw new InvalidOperationException("Unable to start Mihomo validation.");
        }

        using CancellationTokenSource drainCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task standardOutput = DrainValidationOutputAsync(process.StandardOutput, drainCancellation.Token);
        Task standardError = DrainValidationOutputAsync(process.StandardError, drainCancellation.Token);
        Task drains = Task.WhenAll(standardOutput, standardError);
        ProcessJobObject? job = null;
        using CancellationTokenSource cleanup = new();
        try
        {
            if (!ProcessJobObject.TryCreate(process, out job) && !process.HasExited)
            {
                throw new InvalidOperationException("无法为配置验证进程建立受管进程边界。");
            }

            await process.WaitForExitAsync(cancellationToken);
            await drains.WaitAsync(cancellationToken);
            return process.ExitCode;
        }
        catch (Exception failure)
        {
            cleanup.CancelAfter(_stopTimeout);
            job?.Dispose();
            job = null;
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }

                await process.WaitForExitAsync(cleanup.Token);
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
            {
                failure.Data["ValidationProcessCleanup"] = ErrorSanitizer.Sanitize(exception);
                PublishLogLine($"配置验证进程清理未确认：{ErrorSanitizer.Sanitize(exception)}", true);
            }

            await drainCancellation.CancelAsync();
            process.StandardOutput.Dispose();
            process.StandardError.Dispose();
            try
            {
                await drains.WaitAsync(cleanup.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // Cancellation/closing our redirected handles stops pipe readers. If they
                // finish after the cleanup deadline, still observe any terminal failure.
                _ = drains.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            throw;
        }
        finally
        {
            job?.Dispose();
        }
    }

    private static async Task DrainValidationOutputAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        char[] buffer = new char[8 * 1024];
        while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken) > 0)
        {
        }
    }

    private async Task DrainAsync(StreamReader reader, bool isError, CancellationToken cancellationToken)
    {
        // Either pipe can already be readable. A log subscriber must not delay attaching the other reader.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await DrainOutputAsync(
            reader,
            isError,
            PublishLogLine,
            cancellationToken).ConfigureAwait(false);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031",
        Justification = "Report read failures from redirected process output after bounded pipe cleanup.")]
    internal static async Task DrainOutputAsync(
        TextReader reader,
        bool isError,
        Action<string, bool> logLine,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(logLine);
        try
        {
            await DrainLinesAsync(reader, isError, logLine, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            logLine(
                $"[ClashTray] Mihomo 输出读取中断：{ErrorSanitizer.Sanitize(exception)}",
                true);
        }
    }

    private static async Task DrainLinesAsync(
        TextReader reader, bool isError, Action<string, bool> logLine, CancellationToken cancellationToken)
    {
        char[] buffer = new char[4096];
        StringBuilder pending = new();
        bool truncated = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            int count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (count == 0)
            {
                EmitPending();
                return;
            }

            ReadOnlySpan<char> remaining = buffer.AsSpan(0, count);
            while (!remaining.IsEmpty && !cancellationToken.IsCancellationRequested)
            {
                int newline = remaining.IndexOf('\n');
                ReadOnlySpan<char> part = newline < 0 ? remaining : remaining[..newline];
                if (newline >= 0 && pending.Length == 0)
                {
                    part = part.TrimEnd('\r');
                    if (!part.IsWhiteSpace()) { logLine(part.ToString(), isError); }
                    remaining = remaining[(newline + 1)..];
                    continue;
                }

                int retained = Math.Min(part.Length, MaxLogLineCharacters - pending.Length);
                pending.Append(part[..retained]);
                truncated |= retained != part.Length;
                if (newline < 0)
                {
                    break;
                }

                EmitPending();
                remaining = remaining[(newline + 1)..];
            }
        }

        void EmitPending()
        {
            while (pending.Length > 0 && pending[^1] == '\r') { pending.Length--; }
            if (truncated)
            {
                if (pending.Length > 0 && char.IsHighSurrogate(pending[^1])) { pending.Length--; }
                pending.Append(" … [日志行已截断]");
            }
            string line = pending.ToString();
            if (!string.IsNullOrWhiteSpace(line)) { logLine(line, isError); }
            pending.Clear();
            truncated = false;
        }
    }

    private void ProcessExited(object? sender, EventArgs e)
    {
        if (sender is not Process process)
        {
            return;
        }

        lock (_processGate)
        {
            if (_child?.Process != process) { return; }
            _instanceId = Guid.Empty;
            _child.CloseJob();
            if (_state is not (CoreState.Starting or CoreState.Running)) { return; }
            _state = CoreState.Failed;
            // EOF normally drains the final error. A descendant may still hold the pipe open.
            _child.Lifetime.CancelAfter(_stopTimeout);
        }
        // Process.HasExited can invoke this handler inline during a locked identity check.
        // Commit the exit immediately, but deliver the notification outside that caller's lock.
        if (Monitor.IsEntered(_processGate))
        {
            ThreadPool.QueueUserWorkItem(static manager => manager.OnStateChanged(), this, preferLocal: false);
        }
        else { OnStateChanged(); }
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private void SetState(CoreState state)
    {
        lock (_processGate) { _state = state; }
        OnStateChanged();
    }

    private void OnStateChanged() => _stateEvents.PublishSingle(() =>
    {
        CoreState snapshot = _state;
        return () => PublishState(snapshot);
    });

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "A failed observer must not interrupt process termination or prevent delivery to the next observer.")]
    private void PublishState(CoreState state)
    {
        foreach (EventHandler<CoreState> observer in Delegate.EnumerateInvocationList(StateChanged))
        {
            try { observer(this, state); }
            catch (Exception failure) { ReportObserverFailure(failure, isLog: false); }
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "A failed observer must not stop draining either redirected pipe.")]
    private void PublishLogLine(string line, bool isError)
    {
        foreach (Action<string, bool> observer in Delegate.EnumerateInvocationList(LogLineReceived))
        {
            try { observer(line, isError); }
            catch (Exception failure) { ReportObserverFailure(failure, isLog: true); }
        }
    }

    private void ReportObserverFailure(Exception failure, bool isLog)
    {
        int flag = isLog ? 1 : 2;
        if ((Interlocked.Or(ref _reportedObserverFailures, flag) & flag) == 0)
        {
            string source = isLog ? nameof(LogLineReceived) : nameof(StateChanged);
            Trace.TraceError("Mihomo {0} observer failed: {1}", source, ErrorSanitizer.Sanitize(failure));
        }
    }
}
