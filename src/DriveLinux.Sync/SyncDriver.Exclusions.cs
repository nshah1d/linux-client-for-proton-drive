using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Sync;

/// <summary>
/// Changing a root's exclusion rules: an admitted operation that takes effect between passes, so both sides' filters
/// change together and the next pass reads both sides whole under the new rules.
/// </summary>
/// <remarks>
/// <para>
/// A rule added over objects both sides hold makes both drop them from their listings, and the deletions the engine then
/// asks for at the excluded paths change nothing, so both copies stay. A rule removed brings both copies back at once;
/// each newly included local file with a remote file at its path of the same size, or of a size Proton does not state, as
/// a native document's, is held back for adoption, so the engine downloads onto it and keeps the identical bytes rather
/// than making a name-clash copy, which for a native document's empty placeholder would reach Proton as an empty file.
/// </para>
/// <para>
/// A hold is placed only on a file the engine does not know. A file the engine still knows, because a rule was added and
/// removed again before any pass applied it, would read to the engine as a local deletion if it were held. The engine is
/// asked which files it knows while no pass runs, which is the only time its database may be read.
/// </para>
/// </remarks>
public sealed partial class SyncDriver
{
    /// <summary>A root's exclusion rules as they stand.</summary>
    /// <exception cref="RootRegistrationException">No running root has the identifier.</exception>
    public IReadOnlyList<string> Exclusions(int rootId) =>
        _roots.TryGetValue(rootId, out var runtime)
            ? runtime.Exclusions.Rules.Patterns
            : throw new RootRegistrationException($"No running synced folder has the number {rootId}");

    /// <summary>
    /// Replaces a root's exclusion rules once any pass under way has ended. The rules are checked before anything is
    /// admitted, so a refused rule records nothing.
    /// </summary>
    /// <exception cref="AdmissionRefusedException">The root is unknown, a rule is refused, the key belongs to another request, or the generation is stale.</exception>
    public async Task<OperationRecord> AdmitSetExclusionsAsync(int rootId, IReadOnlyList<string> patterns, string idempotencyKey, string payload, string? caller, long? expectedGeneration, CancellationToken cancellationToken)
    {
        if (!_roots.TryGetValue(rootId, out _))
        {
            throw new AdmissionRefusedException("unknown_root", $"No running synced folder has the number {rootId}");
        }

        ExclusionRules rules;
        try
        {
            rules = ExclusionRules.Parse(patterns);
        }
        catch (ExclusionRuleException exception)
        {
            throw new AdmissionRefusedException("invalid_rule", exception.Message);
        }

        await _admissions.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var admission = _journal.Operations.Admit("set_exclusions", rootId, idempotencyKey, payload, caller, expectedGeneration, Time.GetUtcNow());
            if (!admission.IsNew)
            {
                return admission.Operation;
            }

            Step?.Invoke("set_exclusions:admitted");

            await _passing.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!_roots.TryGetValue(rootId, out var runtime))
                {
                    return Settle(admission.Operation.OperationId, OperationState.Failed, "unknown_root: This synced folder was removed before its exclusion rules could change");
                }

                var held = await ApplyExclusionsAsync(runtime, rules, cancellationToken).ConfigureAwait(false);
                return Settle(
                    admission.Operation.OperationId,
                    OperationState.Completed,
                    $"{rules.Patterns.Count} exclusion rules saved. Sync will check all files on both sides again and compare {held} newly included files");
            }
            finally
            {
                _passing.Release();
            }
        }
        finally
        {
            _admissions.Release();
        }
    }

    /// <summary>
    /// Applies new rules to a root while no pass runs: the newly included files the engine does not know and the remote
    /// also holds at the same size, or at a size it does not state, are held for adoption, the rules and holds are recorded together, both filters switch
    /// to the new rules, and both sides are asked to be read whole. Returns how many files were held.
    /// </summary>
    private async Task<int> ApplyExclusionsAsync(RootRuntime runtime, ExclusionRules rules, CancellationToken cancellationToken)
    {
        var previous = runtime.Exclusions.Rules;
        var held = new List<string>();
        if (!previous.IsEmpty)
        {
            var local = await FileNodesAsync(runtime.Local, NodeInfo<long>.Directory().WithId(runtime.Root.Binding.RootNodeId), cancellationToken).ConfigureAwait(false);
            var included = local.Where(file => previous.IsExcluded(file.Key, isDirectory: false) && !rules.IsExcluded(file.Key, isDirectory: false)).ToArray();
            if (included.Length > 0)
            {
                var remote = await FilesAsync(runtime.Remote.Client, RemoteRootInfo(runtime), cancellationToken).ConfigureAwait(false);
                held.AddRange(included
                    .Where(file => remote.TryGetValue(file.Key, out var size) && (size == file.Value.Size || size < 0))
                    .Where(file => !runtime.Host.KnowsLocalObject(file.Value.Id, LocalCommitReceipts.LocalVolumeId))
                    .Select(file => file.Key));
            }
        }

        _registry.SetExclusions(runtime.Root.Id, rules.Patterns, held);
        Step?.Invoke("set_exclusions:committed");
        foreach (var path in held)
        {
            runtime.Local.Adoption.Hold(path);
        }

        runtime.Exclusions.Rules = rules;
        runtime.LocalEvents.RequestRescan();
        (runtime.Remote.Events as IRemoteWholeRead)?.RequestWholeRead(WholeReadCause.ExclusionRulesChanged);
        return held.Count;
    }
}
