using ClashTray.Contracts;

namespace ClashTray.App;

internal readonly record struct TrafficSample(double UploadBytesPerSecond, double DownloadBytesPerSecond);

internal sealed class TrafficSampleBuffer
{
    public const int Capacity = 60;
    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(1);
    private readonly TimeProvider _timeProvider;
    private readonly Queue<TrafficSample> _samples = new();
    private long? _lastTimestamp;
    private string? _controllerIdentity;

    public TrafficSampleBuffer(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public int Count => _samples.Count;

    public IReadOnlyList<TrafficSample> Samples => _samples.ToArray();

    public bool Observe(string controllerIdentity, CoreStatus core)
    {
        bool changed = !string.Equals(_controllerIdentity, controllerIdentity, StringComparison.Ordinal);
        if (changed)
        {
            _controllerIdentity = controllerIdentity;
            Reset();
        }
        if (core.TrafficAvailable)
        {
            return TryAdd(core.UploadBytesPerSecond, core.DownloadBytesPerSecond) || changed;
        }
        if (Count == 0)
        {
            return changed;
        }
        Reset();
        return true;
    }

    public bool TryAdd(double uploadBytesPerSecond, double downloadBytesPerSecond)
    {
        long timestamp = _timeProvider.GetTimestamp();
        if (_lastTimestamp is long previous
            && _timeProvider.GetElapsedTime(previous, timestamp) < SampleInterval)
        {
            return false;
        }

        _lastTimestamp = timestamp;
        _samples.Enqueue(new TrafficSample(uploadBytesPerSecond, downloadBytesPerSecond));
        while (_samples.Count > Capacity)
        {
            _samples.Dequeue();
        }

        return true;
    }

    public void Reset()
    {
        _samples.Clear();
        _lastTimestamp = null;
    }
}
