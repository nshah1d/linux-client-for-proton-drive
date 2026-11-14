using System.Collections.Concurrent;
using Proton.Drive.Sdk.Sync.Shared.Diagnostics.TemporaryFiles;
using Proton.Drive.Shared.Features;
using Proton.Drive.Shared.Reporting;
using Proton.Drive.Shared.Telemetry;
using Proton.Drive.Shared.Threading;

namespace DriveLinux.Sync;

/// <summary>Every engine feature flag off, which leaves each of the engine's "...Disabled" switches in its default state.</summary>
internal sealed class DefaultFeatureFlags : IFeatureFlagProvider
{
    public Task<bool> IsEnabledAsync(Feature feature, CancellationToken cancellationToken) => Task.FromResult(false);
}

/// <summary>Collects every error and warning the engine counts or reports, so status can show them.</summary>
public sealed class EngineDiagnostics : IErrorCounter, IErrorReporting, IExcelTemporaryFileDetectionCounter
{
    public ConcurrentQueue<string> Errors { get; } = new();

    public bool IsEnabled { get; set; } = true;

    public void Add(ErrorScope scope, Exception exception) => Errors.Enqueue($"{scope}: {exception.GetType().Name}: {exception.Message}");

    public void CaptureException(Exception ex, params ErrorTag[] tags) => Errors.Enqueue($"captured: {ex.GetType().Name}: {ex.Message}");

    public void CaptureException(Exception ex) => Errors.Enqueue($"captured: {ex.GetType().Name}: {ex.Message}");

    public void CaptureError(string message) => Errors.Enqueue($"error: {message}");

    public void CaptureWarning(string message) => Errors.Enqueue($"warning: {message}");

    public void Increment()
    {
    }
}

/// <summary>A scheduler whose timers never fire, so every synchronisation pass is started by the driver.</summary>
internal sealed class DriverScheduler : IScheduler
{
    private readonly ThreadPoolScheduler _origin = new();

    public Task<T> Schedule<T>(Func<Task<T>> function) => _origin.Schedule(function);

    public ISchedulerTimer CreateTimer() => new InertTimer();

    private sealed class InertTimer : ISchedulerTimer
    {
        public event EventHandler? Tick
        {
            add { }
            remove { }
        }

        public TimeSpan Interval { get; set; }

        public bool IsEnabled { get; set; }

        public void Start() => IsEnabled = true;

        public void Stop() => IsEnabled = false;

        public void Dispose()
        {
        }
    }
}
