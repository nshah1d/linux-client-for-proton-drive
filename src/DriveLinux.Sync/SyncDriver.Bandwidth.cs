namespace DriveLinux.Sync;

/// <summary>
/// The service's bandwidth limits: read from the registry when the driver starts, and changed by an admitted operation
/// that records both limits in one transaction before the transfers under way take them up.
/// </summary>
/// <remarks>
/// A change applies to every transfer at once, between two pieces of a block, so it needs no pass to end. The limits are
/// the account's, not a root's, and are admitted in the service's own scope.
/// </remarks>
public sealed partial class SyncDriver
{
    /// <summary>Gets the limits every storage transfer is held to; the service gives its process-wide limits.</summary>
    public BandwidthLimits Bandwidth { get; init; } = new(TimeProvider.System);

    /// <summary>The result an applied change records, naming both limits.</summary>
    internal static string BandwidthResult(long upload, long download) =>
        $"Uploads {Describe(upload)} and downloads {Describe(download)}";

    /// <summary>
    /// Replaces both limits. They are checked before anything is admitted, so a refused limit records nothing.
    /// </summary>
    /// <exception cref="AdmissionRefusedException">A limit is refused, or the key belongs to another request.</exception>
    public async Task<OperationRecord> AdmitSetBandwidthAsync(long upload, long download, string idempotencyKey, string payload, string? caller, CancellationToken cancellationToken)
    {
        if ((BandwidthLimits.Refusal(upload) ?? BandwidthLimits.Refusal(download)) is { } refusal)
        {
            throw new AdmissionRefusedException("invalid_limit", refusal);
        }

        await _admissions.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var admission = _journal.Operations.Admit("set_bandwidth", ServiceScope, idempotencyKey, payload, caller, expectedGeneration: null, Time.GetUtcNow());
            if (!admission.IsNew)
            {
                return admission.Operation;
            }

            Step?.Invoke("set_bandwidth:admitted");
            _registry.SetBandwidthLimits(upload, download);
            Step?.Invoke("set_bandwidth:committed");
            ApplyBandwidth();
            return Settle(admission.Operation.OperationId, OperationState.Completed, BandwidthResult(upload, download));
        }
        finally
        {
            _admissions.Release();
        }
    }

    /// <summary>Sets the limits in force to those the registry holds.</summary>
    private void ApplyBandwidth()
    {
        var (upload, download) = _registry.BandwidthLimits();
        Bandwidth.Upload.BytesPerSecond = upload;
        Bandwidth.Download.BytesPerSecond = download;
    }

    private static string Describe(long bytesPerSecond) =>
        bytesPerSecond == 0 ? "are not limited" : $"are limited to {bytesPerSecond} bytes per second";
}
