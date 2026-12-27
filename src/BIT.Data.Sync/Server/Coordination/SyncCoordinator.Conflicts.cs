using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Server
{
    public sealed partial class SyncCoordinator
    {
        // Waiting only for a row that may still arrive, so they are looked at again after every push.
        private const string WaitingForRow = "WaitingForRow";

        private static SyncDocument ConflictDocument(SyncConflict conflict) => new SyncDocument
        {
            Kind = ConflictKind,
            Key = conflict.Id,
            Status = conflict.Status == ConflictStatus.Waiting && conflict.Items.All(i => i.Type == ConflictType.MissingRelated || i.Type == ConflictType.MissingRow) ? WaitingForRow : conflict.Status.ToString(),
            Json = SyncJson.Write(conflict)
        };

        private async Task<SyncConflict> ReadConflictAsync(string id, CancellationToken cancellationToken)
            => SyncJson.Read<SyncConflict>(await documents.ReadAsync(ConflictKind, id, cancellationToken).ConfigureAwait(false));

        public Task<SyncConflict> GetConflictAsync(string id, CancellationToken cancellationToken = default) => ReadConflictAsync(id, cancellationToken);

        /// <summary>The conflicts, the last changed first; all of them when the status is null.</summary>
        public async Task<IReadOnlyList<SyncConflict>> GetConflictsAsync(ConflictStatus? status = null, int limit = 200, CancellationToken cancellationToken = default)
        {
            var result = (await documents.ListAsync(ConflictKind, status?.ToString(), limit, cancellationToken).ConfigureAwait(false)).ToList();
            if (status == ConflictStatus.Waiting)
                result.AddRange(await documents.ListAsync(ConflictKind, WaitingForRow, limit, cancellationToken).ConfigureAwait(false));
            var conflicts = result.Select(d => SyncJson.Read<SyncConflict>(d.Json));
            return (status == ConflictStatus.Waiting ? conflicts.OrderByDescending(c => c.CreatedUtc) : conflicts).Take(limit).ToList();
        }

        /// <summary>
        /// Decides a waiting conflict. The result goes to every device as a delta of the server, also to the one that made the change.
        /// </summary>
        /// <exception cref="InvalidOperationException">The conflict is not waiting any more, or the decision cannot be applied; the message says why.</exception>
        public async Task<SyncConflict> ResolveAsync(string id, ConflictDecision decision, CancellationToken cancellationToken = default)
        {
            if (decision == null)
                throw new ArgumentNullException(nameof(decision));
            SyncConflict conflict;
            var raise = new List<Action>();
            await EnterAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                conflict = await ReadConflictAsync(id, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"There is no conflict '{id}'.");
                if (conflict.Status != ConflictStatus.Waiting)
                    throw new InvalidOperationException($"The conflict was already decided by {conflict.Decision?.By}.");
                var rows = new RowSet(documents, references);
                var changes = new List<RowChange>();
                for (int i = 0; i < conflict.Items.Count; i++)
                    await ApplyDecisionAsync(conflict.Items[i], i, decision, rows, changes, cancellationToken).ConfigureAwait(false);
                await SettleAsync(conflict, decision, rows, changes, cancellationToken).ConfigureAwait(false);
                raise.Add(() => ConflictSettled?.Invoke(this, conflict));
                raise.AddRange(await ReleaseAsync(cancellationToken).ConfigureAwait(false));
            }
            finally
            {
                gate.Release();
            }
            foreach (var action in raise)
                action();
            return conflict;
        }

        /// <summary>Keeps what the agent would decide, for a person to approve.</summary>
        public async Task<SyncConflict> ProposeAsync(string id, ConflictDecision proposal, string note, CancellationToken cancellationToken = default)
        {
            await EnterAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var conflict = await ReadConflictAsync(id, cancellationToken).ConfigureAwait(false);
                if (conflict?.Status != ConflictStatus.Waiting)
                    return conflict;
                conflict.Proposal = proposal;
                conflict.AgentUtc = Now;
                conflict.AgentNote = note;
                await documents.WriteAsync(new[] { ConflictDocument(conflict) }, cancellationToken).ConfigureAwait(false);
                return conflict;
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task SettleAsync(SyncConflict conflict, ConflictDecision decision, RowSet rows, List<RowChange> changes, CancellationToken cancellationToken)
        {
            foreach (var item in conflict.Items)
                item.Result = Snapshot(await rows.GetAsync(RowValues.RowId(item.Change.Table, item.Change.Keys), cancellationToken).ConfigureAwait(false));
            decision.DecidedUtc = Now;
            conflict.Decision = decision;
            conflict.Status = ConflictStatus.Resolved;
            var policy = Policy;
            conflict.Policy = policy.Name;
            conflict.PolicyVersion = policy.Version;
            var updates = new List<SyncDocument> { ConflictDocument(conflict) };
            // Rows of the device that took over the key: what the device sends for them belongs to them again.
            var taken = new HashSet<string>(changes.Where(c => c.Operation != RowChangeOperation.Delete).Select(c => RowValues.RowId(c.Table, c.Keys)));
            foreach (var repair in await ReadRepairsAsync(conflict.Device, "", cancellationToken).ConfigureAwait(false))
            {
                var settled = repair.Rows.Where(r => r.KeyTaken && taken.Contains(RowValues.RowId(r.Table, r.Keys))).ToList();
                if (settled.Count == 0)
                    continue;
                settled.ForEach(r => r.KeyTaken = false);
                updates.Add(RepairDocument(repair));
            }
            var deltas = new List<IDelta>();
            if (changes.Count > 0)
                deltas.Add(new Delta(ServerIdentity, SerializationHelper.CompressCore(new DeltaPayload { Changes = changes }.Serialize())) { DeltaId = $"decision-{Guid.NewGuid():N}" });
            await CommitAsync(deltas, updates, new List<Repair>(), cancellationToken).ConfigureAwait(false);
        }

        private async Task ApplyDecisionAsync(SyncConflictItem item, int index, ConflictDecision decision, RowSet rows, List<RowChange> changes, CancellationToken cancellationToken)
        {
            var change = item.Change;
            string id = RowValues.RowId(change.Table, change.Keys);
            var row = await rows.GetAsync(id, cancellationToken).ConfigureAwait(false);
            async Task AddAsync(RowChange next)
            {
                changes.Add(next);
                await rows.ApplyAsync(next, Pending, ServerIdentity, Now, cancellationToken).ConfigureAwait(false);
            }

            if (change.Operation == RowChangeOperation.Delete)
            {
                if (decision.Side != ConflictSide.Incoming || row?.Exists != true)
                    return;
                foreach (var reference in references.To(change.Table).Where(r => r.OnDelete == ReferenceDelete.Restrict))
                {
                    var dependents = await rows.GetDependentsAsync(reference, id, cancellationToken).ConfigureAwait(false);
                    if (dependents.Count > 0)
                        throw new InvalidOperationException($"{Name(change)} cannot be deleted: {dependents.Count} rows of {reference.Table} still use it.");
                }
                await AddAsync(new RowChange { Table = change.Table, Operation = RowChangeOperation.Delete, Keys = change.Keys }).ConfigureAwait(false);
                return;
            }

            bool exists = row?.Exists == true;
            var chosen = change.Columns.Where(c => (exists ? decision.SideOf(index, c.Name) : decision.Side) == ConflictSide.Incoming).ToList();
            if (exists ? chosen.Count == 0 : decision.Side != ConflictSide.Incoming && !change.Columns.Any(c => decision.SideOf(index, c.Name) == ConflictSide.Incoming))
                return;
            var restore = new List<RowChange>();
            await RestoreParentsAsync(change.Table, name => change.Columns.Concat(change.Keys).FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) ?? row?.Column(name), rows, restore, cancellationToken).ConfigureAwait(false);
            foreach (var parent in restore)
                await AddAsync(parent).ConfigureAwait(false);
            if (exists)
                await AddAsync(new RowChange { Table = change.Table, Operation = RowChangeOperation.Update, Keys = change.Keys, Columns = chosen }).ConfigureAwait(false);
            else if (change.Operation != RowChangeOperation.Update)
                await AddAsync(new RowChange { Table = change.Table, Operation = RowChangeOperation.Insert, Keys = change.Keys, Columns = change.Columns }).ConfigureAwait(false);
            else if (row != null && !row.Partial)
            {
                var together = await DeletedWithAsync(id, row, rows, cancellationToken).ConfigureAwait(false);
                await AddAsync(Restored(row, change.Columns)).ConfigureAwait(false);
                foreach (var dependent in together)
                    await AddAsync(dependent).ConfigureAwait(false);
            }
            else
                throw new InvalidOperationException($"The server does not have {Name(change)}, so its change cannot be applied yet. Decide first about the change that creates it.");
        }

        // A deleted customer comes back with the order that needs it.
        private async Task RestoreParentsAsync(string table, Func<string, RowColumn> column, RowSet rows, List<RowChange> restore, CancellationToken cancellationToken)
        {
            foreach (var reference in references.From(table))
            {
                string id = reference.PrincipalIdOf(column);
                if (id == null || restore.Any(r => RowValues.RowId(r.Table, r.Keys) == id))
                    continue;
                var parent = await rows.GetAsync(id, cancellationToken).ConfigureAwait(false);
                if (parent?.Exists == true || (parent == null && node.UnknownHistory))
                    continue;
                if (parent == null || parent.Partial)
                    throw new InvalidOperationException($"The row of {reference.PrincipalTable} that this change needs is not on the server. Decide first about the change that creates it.");
                await RestoreParentsAsync(parent.Row.Table, parent.Column, rows, restore, cancellationToken).ConfigureAwait(false);
                restore.Add(Known(parent));
            }
        }

        // Applies the changes that waited for a row which exists now.
        private async Task<List<Action>> ReleaseAsync(CancellationToken cancellationToken)
        {
            var raise = new List<Action>();
            bool again = true;
            while (again)
            {
                again = false;
                foreach (var document in (await documents.ListAsync(ConflictKind, WaitingForRow, 500, cancellationToken).ConfigureAwait(false)).Reverse())
                {
                    var conflict = SyncJson.Read<SyncConflict>(document.Json);
                    var work = new PushWork(this);
                    var context = new JudgeContext { Identity = conflict.Device, Device = new SyncDevice { Identity = conflict.Device }, Policy = Policy, Work = work, Again = true };
                    // Rows of this device that were not taken still are not the rows it means.
                    context.Unseen.AddRange((await ReadRepairsAsync(conflict.Device, "", cancellationToken).ConfigureAwait(false)).SelectMany(r => r.Rows)
                        .Where(r => r.KeyTaken));
                    var changes = new List<RowChange>();
                    foreach (var item in conflict.Items)
                    {
                        var verdict = await JudgeWriteAsync(item.Change, context, cancellationToken).ConfigureAwait(false);
                        if (verdict.Waiting.Count > 0)
                        {
                            changes = null;
                            break;
                        }
                        if (verdict.Accepted == null)
                            continue;
                        var change = new RowChange { Table = item.Change.Table, Operation = verdict.Accepted.Operation, Keys = verdict.Accepted.Keys, Columns = verdict.Accepted.Columns };
                        changes.Add(change);
                        await work.Rows.ApplyAsync(change, Pending, ServerIdentity, Now, cancellationToken).ConfigureAwait(false);
                    }
                    if (changes == null)
                        continue;
                    await SettleAsync(conflict, new ConflictDecision(ConflictSide.Incoming, DecisionKind.Rule, "row arrived", "The row that the change needed is on the server now."), work.Rows, changes, cancellationToken).ConfigureAwait(false);
                    raise.Add(() => ConflictSettled?.Invoke(this, conflict));
                    again = true;
                }
            }
            return raise;
        }
    }
}
