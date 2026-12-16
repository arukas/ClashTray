using ClashTray.Contracts;
using System.Diagnostics;
using System.Collections.Concurrent;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class MihomoProcessManagerTests
{
    [TestMethod]
    public async Task QueuedLifecycleCancellationAndFactoryFailuresNeverPublishAProcessIdentity()
    {
        await using TestFixtureDirectory fixture = new();
        MihomoProcessOptions options = new("unused.exe", "unused.yaml", fixture.Root, fixture.Root);
        TimeSpan limit = TimeSpan.FromSeconds(3);
        for (int mask = 0; mask < 16; mask++)
        {
            using ManualResetEventSlim release = new();
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int validations = 0;
            int launches = 0;
            await using MihomoProcessManager manager = new(limit, limit, _ =>
            {
                Interlocked.Increment(ref launches);
                throw new InvalidOperationException("launch preparation");
            }, _ =>
            {
                if (Interlocked.Increment(ref validations) == 1)
                {
                    entered.SetResult();
                    if (!release.Wait(TimeSpan.FromSeconds(10))) { throw new TimeoutException("Fixture gate"); }
                }
                throw new InvalidDataException("validation preparation");
            });
            Task first = Task.Run(() => manager.ValidateAsync(options));
            using CancellationTokenSource cancel = new();
            CancellationToken Token(int bit) => (mask & bit) == 0 ? CancellationToken.None : cancel.Token;
            Task[] queued;
            try
            {
                await entered.Task.WaitAsync(limit);
                queued = [manager.StartAsync(options, Token(1)), manager.RestartAsync(options, Token(2)),
                    manager.StopAsync(Token(4)), manager.ValidateAsync(options, Token(8))];
                await cancel.CancelAsync();
                for (int i = 0; i < queued.Length; i++)
                {
                    if ((mask & (1 << i)) != 0)
                    {
                        await Assert.ThrowsAsync<OperationCanceledException>(() => queued[i].WaitAsync(limit));
                    }
                    else { Assert.IsFalse(queued[i].IsCompleted); }
                }
                Assert.AreEqual(CoreState.Validating, manager.State);
            }
            finally { release.Set(); }
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => first.WaitAsync(limit));
            for (int i = 0; i < queued.Length; i++)
            {
                if ((mask & (1 << i)) != 0) { continue; }
                Task call = queued[i].WaitAsync(limit);
                if (i < 2) { await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => call); }
                else if (i == 2) { await call; }
                else { await Assert.ThrowsExactlyAsync<InvalidDataException>(() => call); }
            }
            Assert.AreEqual(((mask & 1) == 0 ? 1 : 0) + ((mask & 2) == 0 ? 1 : 0), launches);
            Assert.AreEqual((mask & 8) == 0 ? 2 : 1, validations);
            Assert.AreEqual(0L, manager.Generation);
            Assert.AreEqual(Guid.Empty, manager.InstanceId);
            Assert.IsNull(manager.CaptureRunningProcessIdentity());
            await manager.StopAsync().WaitAsync(limit);
            Assert.AreEqual(CoreState.Stopped, manager.State);
        }
    }

    [TestMethod]
    public void ValidationAndLaunchUseTheSameDirectoriesAndConfigArgument()
    {
        MihomoProcessOptions options = new("mihomo.exe", @"D:\profiles\my config.yml", @"D:\core data", @"D:\managed UI");
        ProcessStartInfo validation = options.CreateStartInfo(validateOnly: true);
        ProcessStartInfo launch = options.CreateStartInfo(validateOnly: false);

        string[] expected = ["-d", options.WorkingDirectory, "-f", options.ConfigurationPath];
        CollectionAssert.AreEqual(expected, launch.ArgumentList.ToArray());
        CollectionAssert.AreEqual(expected.Prepend("-t").ToArray(), validation.ArgumentList.ToArray());
        foreach (ProcessStartInfo info in new[] { validation, launch })
        {
            Assert.AreEqual(options.WorkingDirectory, info.WorkingDirectory);
            Assert.AreEqual(options.ExecutablePath, info.FileName);
            Assert.AreEqual(options.ExternalUiDirectory, info.Environment["SAFE_PATHS"]);
        }
    }

    [TestMethod]
    public async Task RunningStateIsPublishedOnlyAfterCurrentProcessGenerationIsReady()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string configurationPath = Path.Combine(root, "config.yaml");
        await File.WriteAllTextAsync(configurationPath, string.Empty);
        await using MihomoProcessManager manager = new(
            validationTimeout: TimeSpan.FromSeconds(1),
            stopTimeout: TimeSpan.FromSeconds(1),
            processStartInfoFactory: CreateLongRunningProcess);
        List<CoreState> observed = [];
        manager.StateChanged += (_, state) => observed.Add(state);

        try
        {
            await manager.StartAsync(new("test-core", configurationPath, root, Path.Combine(root, "ui")));
            long generation = manager.Generation;

            Assert.AreEqual(CoreState.Starting, manager.State);
            Assert.IsFalse(observed.Contains(CoreState.Running));
            Assert.IsFalse(manager.TryMarkReady(generation - 1));
            Assert.IsTrue(manager.TryMarkReady(generation));
            Assert.AreEqual(CoreState.Running, manager.State);
            Assert.IsTrue(observed.Contains(CoreState.Running));

            await manager.StopAsync();
        }
        finally
        {
            if (manager.State is not CoreState.Stopped)
            {
                await manager.StopAsync();
            }

            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ExitedValidatorWithInheritedOutputDoesNotHoldTheOperationLockForever()
    {
        TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool spawnChild = true;
        await using MihomoProcessManager manager = new(
            TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), null,
            startInfo =>
            {
                startInfo.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                startInfo.ArgumentList.Clear();
                startInfo.Arguments = spawnChild
                    ? "/d /c start \"\" /b ping.exe -t 127.0.0.1 & exit /b 0"
                    : "/d /c exit /b 0";
                Process process = new() { StartInfo = startInfo, EnableRaisingEvents = true };
                process.Exited += (_, _) => exited.TrySetResult();
                return process;
            });
        MihomoProcessOptions options = new("test-validator", "test.yaml", Path.GetTempPath(), AppContext.BaseDirectory);
        Task<bool> validation = manager.ValidateAsync(options);
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => validation.WaitAsync(TimeSpan.FromSeconds(8)));
        Assert.AreEqual(CoreState.Failed, manager.State);
        spawnChild = false;
        Assert.IsTrue(await manager.ValidateAsync(options).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(CoreState.Stopped, manager.State);
    }

    [TestMethod]
    public async Task ValidationCallerCancellationRemainsCancellationAndAllowsAnotherValidation()
    {
        using CancellationTokenSource caller = new();
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using MihomoProcessManager manager = new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2), null,
            startInfo =>
            {
                startInfo.FileName = Path.Combine(Environment.SystemDirectory, "ping.exe");
                startInfo.ArgumentList.Clear();
                startInfo.Arguments = "-t 127.0.0.1";
                started.TrySetResult();
                return new Process { StartInfo = startInfo };
            });
        Task<bool> validation = manager.ValidateAsync(new("test-validator", "test.yaml", Path.GetTempPath(), AppContext.BaseDirectory), caller.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await caller.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => validation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(CoreState.Stopped, manager.State);
        await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task ValidationTimeoutLeavesManagerInFailedState()
    {
        string ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
        Assert.IsTrue(File.Exists(ping));
        await using MihomoProcessManager manager = new MihomoProcessManager(
            validationTimeout: TimeSpan.FromMilliseconds(100),
            stopTimeout: TimeSpan.FromSeconds(1),
            processStartInfoFactory: null,
            validationProcessFactory: startInfo =>
            {
                startInfo.ArgumentList.Clear();
                startInfo.ArgumentList.Add("-t");
                startInfo.ArgumentList.Add("127.0.0.1");
                return new Process { StartInfo = startInfo };
            });

        TimeoutException exception = await Assert.ThrowsExactlyAsync<TimeoutException>(() =>
            manager.ValidateAsync(new(ping, "test.yaml", Path.GetTempPath(), AppContext.BaseDirectory)));

        StringAssert.Contains(exception.Message, "配置验证超过", StringComparison.Ordinal);
        Assert.AreEqual(CoreState.Failed, manager.State);

        await manager.StopAsync();
        Assert.AreEqual(CoreState.Stopped, manager.State);
    }

    [TestMethod]
    public async Task UnexpectedExitIsReportedAndStopRemainsRecoverable()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string configurationPath = Path.Combine(root, "config.yaml");
        await File.WriteAllTextAsync(configurationPath, string.Empty);
        await using MihomoProcessManager manager = new MihomoProcessManager();
        TaskCompletionSource<bool> failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.StateChanged += (_, state) =>
        {
            if (state == CoreState.Failed)
            {
                failed.TrySetResult(true);
            }
        };

        try
        {
            string commandProcessor = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            await manager.StartAsync(new(commandProcessor, configurationPath, root, Path.Combine(root, "ui")));

            await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(CoreState.Failed, manager.State);

            await manager.StopAsync();
            Assert.AreEqual(CoreState.Stopped, manager.State);
        }
        finally
        {
            if (manager.State is not CoreState.Stopped)
            {
                await manager.StopAsync();
            }

            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false, "valid")]
    [DataRow(true, "valid")]
    [DataRow(false, "invalid")]
    [DataRow(true, "invalid")]
    [DataRow(false, "cancel")]
    [DataRow(true, "timeout")]
    [DataRow(true, "crash")]
    public async Task CandidateValidationCannotReplaceTheOwnedCoresState(bool ready, string outcome)
    {
        using CancellationTokenSource caller = new();
        TaskCompletionSource crashed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Process? owned = null;
        await using MihomoProcessManager manager = new(TimeSpan.FromMilliseconds(600), TimeSpan.FromSeconds(3),
            info => owned = CreateLongRunningProcess(info), info =>
            {
                if (outcome == "crash")
                {
                    owned!.Kill();
                    crashed.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                }
                if (outcome == "cancel") { caller.Cancel(); }
                if (outcome is "cancel" or "timeout") { return CreateLongRunningProcess(info); }
                return CreateExitProcess(info, outcome == "invalid" ? 1 : 0);
            });
        MihomoProcessOptions options = TestOptions();
        await manager.StartAsync(options);
        long generation = manager.Generation;
        if (ready) { Assert.IsTrue(manager.TryMarkReady(generation)); }
        Guid instance = manager.InstanceId;
        LocalCoreProcessIdentity? identity = manager.CaptureRunningProcessIdentity();
        ConcurrentQueue<CoreState> seen = new();
        manager.StateChanged += (_, state) =>
        {
            seen.Enqueue(state);
            if (state == CoreState.Failed) { crashed.TrySetResult(); }
        };

        if (outcome == "timeout") { await Assert.ThrowsExactlyAsync<TimeoutException>(() => manager.ValidateAsync(options)); }
        else if (outcome == "cancel") { await Assert.ThrowsAsync<OperationCanceledException>(() => manager.ValidateAsync(options, caller.Token)); }
        else { Assert.AreEqual(outcome != "invalid", await manager.ValidateAsync(options)); }

        CoreState expected = outcome == "crash" ? CoreState.Failed : ready ? CoreState.Running : CoreState.Starting;
        Assert.AreEqual(expected, manager.State, string.Join(", ", seen));
        Assert.IsFalse(seen.Contains(CoreState.Validating), "A separate validation process was published as the owned core.");
        Assert.AreEqual(generation, manager.Generation);
        Assert.AreEqual(outcome == "crash" ? Guid.Empty : instance, manager.InstanceId);
        Assert.AreEqual(outcome == "crash" ? null : identity, manager.CaptureRunningProcessIdentity());
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task LateHealthConfirmationCannotUndoAnAdmittedStop(bool ready, bool restart)
    {
        await using MihomoProcessManager manager = new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), CreateLongRunningProcess);
        MihomoProcessOptions options = TestOptions();
        await manager.StartAsync(options);
        long original = manager.Generation;
        if (ready) { Assert.IsTrue(manager.TryMarkReady(original)); }
        List<bool> accepted = [];
        manager.StateChanged += (_, state) =>
        {
            if (state is CoreState.Stopping or CoreState.Restarting)
            {
                accepted.Add(manager.TryMarkReady(original));
            }
        };
        if (restart) { await manager.RestartAsync(options); } else { await manager.StopAsync(); }

        Assert.IsNotEmpty(accepted);
        Assert.IsTrue(accepted.All(result => !result), string.Join(", ", accepted));
        Assert.IsFalse(manager.TryMarkReady(original));
        Assert.AreEqual(restart ? CoreState.Starting : CoreState.Stopped, manager.State);
        if (restart) { Assert.IsTrue(manager.TryMarkReady(manager.Generation)); }
    }

    [TestMethod]
    [DataRow(false, "directory")]
    [DataRow(true, "directory")]
    [DataRow(false, "factory")]
    [DataRow(true, "factory")]
    [DataRow(false, "missing")]
    [DataRow(true, "missing")]
    public async Task FailedLaunchPreparationHasNoLiveIdentityAndCanRetry(bool restart, string boundary)
    {
        await using TestFixtureDirectory fixture = new();
        string file = Path.Combine(fixture.Root, "occupied");
        await File.WriteAllTextAsync(file, string.Empty);
        bool injectFailure = false;
        await using MihomoProcessManager manager = new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3),
            info => injectFailure && boundary == "factory" ? throw new InvalidOperationException("factory")
                : injectFailure && boundary == "missing" ? new Process { StartInfo = info } : CreateLongRunningProcess(info));
        MihomoProcessOptions options = TestOptions();
        if (restart) { await manager.StartAsync(options); }
        long generation = manager.Generation;
        injectFailure = true;
        MihomoProcessOptions broken = new(Path.Combine(fixture.Root, "missing.exe"), "test.yaml",
            boundary == "directory" ? file : fixture.Root, AppContext.BaseDirectory);
        Task Launch() => restart ? manager.RestartAsync(broken) : manager.StartAsync(broken);
        if (boundary == "directory") { await Assert.ThrowsAsync<IOException>(Launch); }
        else if (boundary == "factory") { await Assert.ThrowsExactlyAsync<InvalidOperationException>(Launch); }
        else { await Assert.ThrowsExactlyAsync<System.ComponentModel.Win32Exception>(Launch); }
        Assert.AreEqual(CoreState.Failed, manager.State);
        Assert.AreEqual(Guid.Empty, manager.InstanceId);
        Assert.IsNull(manager.CaptureRunningProcessIdentity());
        Assert.AreEqual(generation, manager.Generation);
        injectFailure = false;
        await manager.StartAsync(options);
        Assert.IsTrue(manager.TryMarkReady(generation + 1));
    }

    [TestMethod]
    public async Task ReadinessFromAStateSubscriberRemainsOrderedForOtherSubscribers()
    {
        await using MihomoProcessManager manager = new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), CreateLongRunningProcess);
        List<CoreState> seen = [];
        manager.StateChanged += (_, state) =>
        {
            if (state == CoreState.Starting && manager.InstanceId != Guid.Empty) { manager.TryMarkReady(manager.Generation); }
        };
        manager.StateChanged += (_, state) => seen.Add(state);
        await manager.StartAsync(TestOptions());
        Assert.AreEqual(CoreState.Running, manager.State);
        Assert.AreEqual(manager.State, seen[^1], string.Join(", ", seen));
    }

    [TestMethod]
    public async Task ACoreCrashPreservesBufferedOutputOnBothPipes()
    {
        using ManualResetEventSlim release = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource stdout = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource stderr = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Process? child = null;
        await using MihomoProcessManager manager = new(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), info =>
        {
            child = CreateLongRunningProcess(info);
            info.RedirectStandardInput = true;
            info.Arguments = "-NoLogo -NoProfile -NonInteractive -Command \"[Console]::WriteLine('ready'); " +
                "$null = [Console]::ReadLine(); [Console]::WriteLine('last-out'); [Console]::Error.WriteLine('last-err'); exit 23\"";
            return child;
        });
        manager.StateChanged += (_, state) => { if (state == CoreState.Failed) { failed.TrySetResult(); } };
        manager.LogLineReceived += (line, error) =>
        {
            if (!error && line == "ready")
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            }
            if (!error && line == "last-out") { stdout.TrySetResult(); }
            if (error && line == "last-err") { stderr.TrySetResult(); }
        };
        Task start = Task.Run(() => manager.StartAsync(TestOptions()));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await child!.StandardInput.WriteLineAsync("exit");
            await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { release.Set(); }
        await start.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(stdout.Task, stderr.Task).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.AreEqual(CoreState.Failed, manager.State);
    }

    [TestMethod]
    public async Task AllDisposalsAwaitCleanupAndOperationsAfterClosureAreRejected()
    {
        using ManualResetEventSlim release = new();
        TaskCompletionSource stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int launches = 0;
        MihomoProcessManager manager = new(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), info =>
            ++launches == 1 ? CreateLongRunningProcess(info) : CreateExitProcess(info, 0));
        await manager.StartAsync(TestOptions());
        manager.StateChanged += (_, state) =>
        {
            if (state == CoreState.Stopping)
            {
                stopping.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        };
        Task first = Task.Run(async () => await manager.DisposeAsync());
        try
        {
            await stopping.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task second = manager.DisposeAsync().AsTask();
            Task start = manager.StartAsync(TestOptions());
            Assert.IsFalse(second.IsCompleted);
            release.Set();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
            await manager.DisposeAsync();
            Assert.AreEqual(Guid.Empty, manager.InstanceId);
        }
        finally
        {
            release.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [TestMethod]
    public async Task CrashingCoreReleasesItsJobBeforeAnyNewLifecycleCommand()
    {
        TaskCompletionSource<int> pid = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Process? parent = null;
        await using MihomoProcessManager manager = new(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), info =>
        {
            parent = CreateLongRunningProcess(info);
            info.RedirectStandardInput = true;
            info.Arguments = "-NoLogo -NoProfile -NonInteractive -Command \"$null = [Console]::ReadLine(); " +
                "$p = Start-Process -WindowStyle Hidden -FilePath ping.exe -ArgumentList '-n','15','127.0.0.1' -PassThru; " +
                "[Console]::WriteLine($p.Id); $null = [Console]::ReadLine(); exit 23\"";
            return parent;
        });
        manager.LogLineReceived += (line, _) => { if (int.TryParse(line, out int id)) { pid.TrySetResult(id); } };
        manager.StateChanged += (_, state) => { if (state == CoreState.Failed) { failed.TrySetResult(); } };
        await manager.StartAsync(TestOptions());
        await parent!.StandardInput.WriteLineAsync("spawn");
        using Process descendant = Process.GetProcessById(await pid.Task.WaitAsync(TimeSpan.FromSeconds(6)));
        Assert.IsFalse(descendant.HasExited);
        try
        {
            await parent.StandardInput.WriteLineAsync("exit");
            await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await descendant.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.AreEqual(Guid.Empty, manager.InstanceId);
        }
        finally
        {
            if (!descendant.HasExited) { descendant.Kill(); await descendant.WaitForExitAsync(); }
        }
    }

    [TestMethod]
    public async Task DisposalRejectsCommandsAlreadyWaitingBehindValidation()
    {
        using ManualResetEventSlim release = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        MihomoProcessOptions options = TestOptions();
        await using MihomoProcessManager manager = new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(3), null, info =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) { throw new TimeoutException("Test failed to release validation."); }
            return CreateExitProcess(info, 0);
        });
        Task<bool> validation = Task.Run(() => manager.ValidateAsync(options));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task[] queued = [manager.StartAsync(options), manager.RestartAsync(options), manager.StopAsync(), manager.ValidateAsync(options)];
            Task shutdown = manager.DisposeAsync().AsTask();
            foreach (Task operation in queued)
            {
                await Assert.ThrowsAsync<ObjectDisposedException>(() => operation.WaitAsync(TimeSpan.FromSeconds(3)));
            }
            Assert.IsFalse(shutdown.IsCompleted);
            release.Set();
            Assert.IsTrue(await validation);
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0L, manager.Generation);
            Assert.AreEqual(CoreState.Stopped, manager.State);
        }
        finally { release.Set(); }
    }

    [TestMethod]
    public async Task FailingStateObserverCannotInterruptTheOwnedStop()
    {
        await using MihomoProcessManager manager = new(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), CreateLongRunningProcess);
        await manager.StartAsync(TestOptions());
        manager.StateChanged += FailDuringStop;
        List<CoreState> seen = [];
        manager.StateChanged += (_, state) => seen.Add(state);
        try
        {
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsNull(manager.CaptureRunningProcessIdentity());
            CollectionAssert.AreEqual(new[] { CoreState.Stopping, CoreState.Stopped }, seen);
        }
        finally { manager.StateChanged -= FailDuringStop; }

        static void FailDuringStop(object? sender, CoreState state)
        {
            if (state == CoreState.Stopping) { throw new InvalidOperationException("Test state observer"); }
        }
    }

    [TestMethod]
    public async Task FailingLogObserverCannotInterruptEitherPipeOrCleanup()
    {
        await using MihomoProcessManager manager = new(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), info =>
        {
            Process process = CreateExitProcess(info, 0);
            info.Arguments = "/d /c echo first-out& echo second-out& echo first-err 1>&2& echo second-err 1>&2";
            return process;
        });
        TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.StateChanged += (_, state) => { if (state == CoreState.Failed) { exited.TrySetResult(); } };
        manager.LogLineReceived += (_, _) => throw new InvalidOperationException("Test log observer");
        ConcurrentQueue<(string, bool)> lines = new();
        manager.LogLineReceived += (line, error) => lines.Enqueue((line.Trim(), error));
        await manager.StartAsync(TestOptions());
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        CollectionAssert.AreEquivalent(new[] { ("first-out", false), ("second-out", false), ("first-err", true), ("second-err", true) }, lines.ToArray());
        Assert.AreEqual(CoreState.Stopped, manager.State);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DetectingExitDuringAnIdentityCheckAllowsSubscribersToReadTheManager(bool probeReadiness)
    {
        Process? child = null;
        await using MihomoProcessManager manager = new(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3),
            info => child = CreateLongRunningProcess(info));
        await manager.StartAsync(TestOptions());
        // Force the documented Process.HasExited delivery path instead of racing the registered Windows wait.
        child!.EnableRaisingEvents = false;
        using Process independent = Process.GetProcessById(child.Id);
        TaskCompletionSource<bool> observed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.StateChanged += (_, state) =>
        {
            if (state != CoreState.Failed) { return; }
            Task<Guid> read = Task.Factory.StartNew(() => manager.InstanceId, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            observed.TrySetResult(read.Wait(TimeSpan.FromSeconds(2)) && read.Result == Guid.Empty);
        };
        independent.Kill();
        await independent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        if (probeReadiness) { Assert.IsFalse(manager.TryMarkReady(manager.Generation)); }
        else { Assert.IsNull(manager.CaptureRunningProcessIdentity()); }
        Assert.IsTrue(await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            "A state subscriber could not query the manager from another thread before returning.");
    }

    [TestMethod]
    public async Task RejectedValidationReportsTheBoundedMihomoErrorMessage()
    {
        await using MihomoProcessManager manager = new(
            TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), null,
            info =>
            {
                info.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                info.ArgumentList.Clear();
                info.Arguments = "/d /c echo time=2026-01-01T00:00:00Z level=error msg=\"yaml: line 1: did not find expected ',' or ']'\"& echo configuration file test.yaml test failed& exit /b 1";
                return new Process { StartInfo = info };
            });

        MihomoValidationResult result = await manager.ValidateWithDetailsAsync(TestOptions());

        Assert.IsFalse(result.IsValid);
        Assert.IsNotNull(result.Details);
        StringAssert.Contains(result.Details, "yaml: line 1: did not find expected ',' or ']'", StringComparison.Ordinal);
        Assert.IsFalse(result.Details.Contains("configuration file", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task SuccessfulValidationHasNoFailureDetails()
    {
        await using MihomoProcessManager manager = new(
            TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), null,
            info =>
            {
                info.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                info.ArgumentList.Clear();
                info.Arguments = "/d /c echo time=2026-01-01T00:00:00Z level=info msg=\"Initial configuration complete\"& echo configuration file test.yaml test is successful& exit /b 0";
                return new Process { StartInfo = info };
            });

        MihomoValidationResult result = await manager.ValidateWithDetailsAsync(TestOptions());

        Assert.IsTrue(result.IsValid);
        Assert.IsNull(result.Details);
    }

    [TestMethod]
    public void ValidationDetailsKeepOnlyABoundedTailOfMessages()
    {
        MihomoValidationOutput output = new();
        for (int index = 0; index < 20; index++)
        {
            output.Add($"time=2026-01-01T00:00:00Z level=error msg=\"error-{index}\"");
        }

        string? details = output.Describe();

        Assert.IsNotNull(details);
        StringAssert.Contains(details, "error-19", StringComparison.Ordinal);
        Assert.IsFalse(details.Contains("error-0", StringComparison.Ordinal));
        Assert.IsLessThanOrEqualTo(6, details.Split('；').Length);
    }

    private static MihomoProcessOptions TestOptions() => new("test-core", "test.yaml", Path.GetTempPath(), AppContext.BaseDirectory);

    private static Process CreateExitProcess(ProcessStartInfo info, int exitCode)
    {
        info.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        info.ArgumentList.Clear();
        info.Arguments = $"/d /c exit /b {exitCode}";
        return new Process { StartInfo = info };
    }

    private static Process CreateLongRunningProcess(ProcessStartInfo startInfo)
    {
        startInfo.FileName = Path.Combine(
            Environment.SystemDirectory,
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        startInfo.ArgumentList.Clear();
        startInfo.Arguments = "-NoLogo -NoProfile -NonInteractive -Command \"while ($true) { Start-Sleep -Seconds 1 }\"";
        return new Process { StartInfo = startInfo, EnableRaisingEvents = true };
    }
}
