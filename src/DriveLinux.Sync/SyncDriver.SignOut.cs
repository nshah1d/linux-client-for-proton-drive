namespace DriveLinux.Sync;

/// <summary>
/// Signing out: an admitted operation in the service's own scope that ends the account's session on Proton through the
/// delegate the service gives. The driver holds no session; the session's end is what turns every root to signed out,
/// through the same state a session Proton ended reports.
/// </summary>
public sealed partial class SyncDriver
{
    /// <summary>The result a completed sign-out records.</summary>
    internal const string SignedOutResult = "Signed out of Proton Drive. All folders stay signed out until you sign in again with the same account";

    /// <summary>
    /// Admits a sign-out and ends the session. A repeated key answers the operation as it stands and ends nothing again.
    /// A session that could not be ended settles the operation failed and changes nothing, since the session still runs.
    /// </summary>
    /// <exception cref="AdmissionRefusedException">The key belongs to another request.</exception>
    public async Task<OperationRecord> AdmitSignOutAsync(Func<CancellationToken, Task> endSession, string idempotencyKey, string payload, string? caller, CancellationToken cancellationToken)
    {
        await _admissions.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var admission = _journal.Operations.Admit("sign_out", ServiceScope, idempotencyKey, payload, caller, expectedGeneration: null, Time.GetUtcNow());
            if (!admission.IsNew)
            {
                return admission.Operation;
            }

            Step?.Invoke("sign_out:admitted");
            try
            {
                await endSession(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The answer's text is recorded in the journal, so it names the outcome and never the exception's own text.
                return Settle(admission.Operation.OperationId, OperationState.Failed, "failed: Proton Drive didn't confirm sign-out. You're still signed in. Try signing out again");
            }

            Step?.Invoke("sign_out:ended");
            return Settle(admission.Operation.OperationId, OperationState.Completed, SignedOutResult);
        }
        finally
        {
            _admissions.Release();
        }
    }
}
