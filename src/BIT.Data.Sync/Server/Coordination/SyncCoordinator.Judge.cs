using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Server
{
    public sealed partial class SyncCoordinator
    {
        private sealed class Judged
        {
            public List<RowChange> Accepted { get; } = new List<RowChange>();
            public List<SyncConflictItem> Waiting { get; } = new List<SyncConflictItem>();

            /// <summary>What a rule decided at once.</summary>
            public List<SyncConflictItem> Settled { get; } = new List<SyncConflictItem>();
            public ConflictDecision Decision { get; set; }
            public bool Refused { get; set; }
            public bool Late { get; set; }

            /// <summary>True when the accepted changes are not those the device sent.</summary>
            public bool Changed { get; set; }
            public Repair Repair { get; set; }
        }

        /// <summary>The verdict on one change. What is null did not happen.</summary>
        private sealed class Verdict
        {
            public RowChange Accepted { get; set; }

            /// <summary>Rows that come back with the accepted one.</summary>
            public List<RowChange> Also { get; } = new List<RowChange>();
            public List<SyncConflictItem> Waiting { get; } = new List<SyncConflictItem>();
            public List<(SyncConflictItem Item, bool TakesIncoming, string Rule)> Settled { get; } = new List<(SyncConflictItem, bool, string)>();
            public bool Refused { get; set; }
            public bool Refresh { get; set; }

            /// <summary>True when the change is a repetition that the other devices must not get.</summary>
            public bool Dropped { get; set; }
        }

        private sealed class JudgeContext
        {
            public string Identity;
            public SyncDevice Device;
            public string LastSeen;
            public bool Late;
            public string Refusal;
            public EffectivePolicy Policy;
            public PushWork Work;
            public List<RepairRow> Unseen = new List<RepairRow>();
            public HashSet<string> DeletedHere = new HashSet<string>();
            public HashSet<string> KeptParents = new HashSet<string>();

            /// <summary>True when a waiting change is looked at again: no rules, no closed rows, only whether it fits now.</summary>
            public bool Again;
        }

        private async Task<Judged> JudgeAsync(IDelta delta, DeltaPayload payload, SyncDevice device, SyncDeviceStatus status, string refusal, EffectivePolicy policy, PushWork work, CancellationToken cancellationToken)
        {
            bool extended = status.ExtendedUntilUtc > Now;
            var context = new JudgeContext
            {
                Identity = delta.Identity,
                Device = device,
                LastSeen = payload.LastSeenIndex,
                Refusal = refusal,
                Policy = policy,
                Work = work,
                // By the time it was made as well: an app that pulls before it pushes is not away any more.
                Late = !extended && (status.State == DeviceState.Late || status.State == DeviceState.Expired || Now - CreatedUtc(delta) > policy.LateAfter),
                Unseen = payload.LastSeenIndex == null ? new List<RepairRow>() : (await work.GetUnseenRepairsAsync(delta.Identity, payload.LastSeenIndex, cancellationToken).ConfigureAwait(false)).ToList()
            };
            var result = new Judged { Late = context.Late, Repair = new Repair { Id = Guid.NewGuid().ToString("N"), Device = delta.Identity, DeltaId = delta.DeltaId, Index = Pending } };
            var changes = payload.Changes;
            var verdicts = new Verdict[changes.Count];
            context.DeletedHere.UnionWith(changes.Where(c => c.Operation == RowChangeOperation.Delete).Select(c => RowValues.RowId(c.Table, c.Keys)));

            // Deletes first and from the last one, which is the row that the others point to: when it stays, its rows stay with it.
            for (int i = changes.Count - 1; i >= 0; i--)
                if (changes[i].Operation == RowChangeOperation.Delete)
                    verdicts[i] = await JudgeDeleteAsync(changes[i], context, cancellationToken).ConfigureAwait(false);
            for (int i = 0; i < changes.Count; i++)
            {
                var change = changes[i];
                var verdict = verdicts[i] ?? await JudgeWriteAsync(change, context, cancellationToken).ConfigureAwait(false);
                if (verdict.Accepted != null)
                {
                    foreach (var accepted in verdict.Also.Prepend(verdict.Accepted))
                    {
                        result.Accepted.Add(accepted);
                        await work.Rows.ApplyAsync(accepted, Pending, delta.Identity, Now, cancellationToken).ConfigureAwait(false);
                    }
                    // The device that wants them back does not have them any more either.
                    result.Repair.Rows.AddRange(verdict.Also.Select(a => new RepairRow(a)));
                }
                result.Changed |= verdict.Dropped || !ReferenceEquals(verdict.Accepted, change);
                result.Waiting.AddRange(verdict.Waiting);
                result.Refused |= verdict.Refused;
                foreach (var (item, takesIncoming, rule) in verdict.Settled)
                {
                    result.Decision ??= new ConflictDecision(takesIncoming ? ConflictSide.Incoming : ConflictSide.Current, DecisionKind.Rule, rule) { Fields = new List<Dictionary<string, ConflictSide>>() };
                    item.Result = Snapshot(await work.Rows.GetAsync(RowValues.RowId(change.Table, change.Keys), cancellationToken).ConfigureAwait(false));
                    // Each item keeps its own side: a delta can have fields under different rules.
                    var side = takesIncoming ? ConflictSide.Incoming : ConflictSide.Current;
                    result.Decision.Fields.Add(side == result.Decision.Side ? null : item.Fields.ToDictionary(f => f, _ => side));
                    result.Settled.Add(item);
                }
                bool taken = verdict.Accepted != null || verdict.Dropped;
                if (verdict.Refresh || verdict.Waiting.Count > 0 || verdict.Settled.Count > 0)
                {
                    var touched = new Dictionary<string, RowChange>();
                    // A refused delete also took other rows with it on the device.
                    await TouchAsync(change, !taken && change.Operation == RowChangeOperation.Delete, touched, work.Rows, cancellationToken).ConfigureAwait(false);
                    var repaired = touched.Values.Select(r => new RepairRow(r)).ToList();
                    repaired[0].KeyTaken = verdict.Waiting.Any(w => w.Type == ConflictType.DuplicateKey);
                    result.Repair.Rows.AddRange(repaired);
                    // The next changes of the same delta can belong to this row.
                    context.Unseen.AddRange(repaired);
                }
            }
            // A delta of which a part was taken is not a refused one.
            result.Refused &= result.Accepted.Count == 0 && result.Waiting.Count == 0;
            return result;
        }

        private static RowChange Snapshot(RowState row) => row?.Exists != true ? null : Known(row);

        private static RowChange Known(RowState row) => row == null ? null : new RowChange
        {
            Table = row.Row.Table, Operation = RowChangeOperation.Insert, Keys = row.Row.Keys.ToList(), Columns = row.Row.Columns.Select(c => new RowColumn(c.Name, c.Value)).ToList()
        };

        private static SyncConflictItem Item(ConflictType type, RowChange change, RowState row, string reason, IEnumerable<string> fields = null)
            => new SyncConflictItem { Type = type, Change = change, Current = Known(row), CurrentExists = row?.Exists == true, Reason = reason, Fields = fields?.ToList() ?? new List<string>() };

        private static string Name(RowChange change) => $"{change.Table} {string.Join("/", change.Keys.Select(k => Convert.ToString(k.Value, CultureInfo.InvariantCulture)))}";

        // The checks that do not depend on what others did: refused by the server, closed, late, or the application's own.
        private bool Stops(RowChange change, RowState row, EffectiveTablePolicy table, JudgeContext context, Verdict verdict)
        {
            void Apply(ChangeAction action, ConflictType type, string reason)
            {
                var item = Item(type, change, row, reason);
                if (action == ChangeAction.Refuse)
                {
                    verdict.Refused = true;
                    verdict.Settled.Add((item, false, "policy"));
                }
                else
                    verdict.Waiting.Add(item);
            }
            if (context.Again)
                return false;
            if (context.Refusal != null)
            {
                Apply(ChangeAction.Refuse, ConflictType.Application, context.Refusal);
                return true;
            }
            if (row?.Exists == true && !context.Device.IsAdministrator)
            {
                string closed = null;
                foreach (var pair in table.ClosedWhen)
                {
                    var column = row.Column(pair.Key);
                    if (column != null && pair.Value.Contains(Convert.ToString(column.Value, CultureInfo.InvariantCulture), StringComparer.OrdinalIgnoreCase))
                        closed = $"{Name(change)} is closed: {column.Name} is {column.Value}.";
                }
                if (closed == null && table.ClosedAfter is TimeSpan after && Now - row.ChangedUtc > after)
                    closed = $"{Name(change)} is closed: nobody changed it for {after.TotalDays:0} days.";
                if (closed != null)
                {
                    Apply(table.ClosedChanges, ConflictType.ClosedRecord, closed);
                    return true;
                }
            }
            if (context.Late && table.LateChanges != ChangeAction.Accept)
            {
                Apply(table.LateChanges, ConflictType.LateChange, $"{context.Identity} was away for too long when this change arrived.");
                return true;
            }
            if (options.Check != null)
            {
                var check = new SyncChangeCheck { Device = context.Device, Change = change, Current = Snapshot(row), Late = context.Late };
                options.Check(check);
                if (check.Action != ChangeAction.Accept)
                {
                    Apply(check.Action, ConflictType.Application, check.Reason ?? "The application asked for it.");
                    return true;
                }
            }
            return false;
        }

        private async Task<Verdict> JudgeWriteAsync(RowChange change, JudgeContext context, CancellationToken cancellationToken)
        {
            var verdict = new Verdict();
            string id = RowValues.RowId(change.Table, change.Keys);
            var rows = context.Work.Rows;
            var row = await rows.GetAsync(id, cancellationToken).ConfigureAwait(false);
            var table = context.Policy.Table(change.Table);
            if (Stops(change, row, table, context, verdict))
                return verdict;
            bool IsHeld(string rowId) => context.Unseen.Any(r => r.KeyTaken && RowValues.RowId(r.Table, r.Keys) == rowId);
            bool inserts = change.Operation != RowChangeOperation.Update;

            // The rows it points to must exist, and must be the ones that the device meant.
            var missing = new List<(TableReference Reference, string Reason)>();
            foreach (var reference in references.From(change.Table))
            {
                RowColumn Sent(string name) => change.Columns.Concat(change.Keys).FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
                if (!reference.Columns.Any(c => change.Columns.Any(s => string.Equals(s.Name, c, StringComparison.OrdinalIgnoreCase))) && !inserts)
                    continue;
                string principalId = reference.PrincipalIdOf(name => Sent(name) ?? row?.Column(name));
                if (principalId == null || principalId == id)
                    continue;
                var principal = await rows.GetAsync(principalId, cancellationToken).ConfigureAwait(false);
                if (IsHeld(principalId))
                    missing.Add((reference, $"{Name(change)} belongs to a row of {reference.PrincipalTable} that waits for a decision."));
                else if (principal == null ? !node.UnknownHistory : !principal.Exists)
                    missing.Add((reference, principal == null ? $"{Name(change)} belongs to a row of {reference.PrincipalTable} that the server does not have." : $"{Name(change)} belongs to a row of {reference.PrincipalTable} that was deleted by {principal.Writer}."));
            }

            if (inserts)
            {
                if (missing.Count > 0)
                    verdict.Waiting.Add(Item(ConflictType.MissingRelated, change, row, missing[0].Reason));
                else if (row?.Exists == true)
                {
                    if (change.Columns.All(c => row.Column(c.Name) is RowColumn current && RowValues.Same(current.Value, c.Value)))
                        verdict.Dropped = true;
                    else
                        verdict.Waiting.Add(Item(ConflictType.DuplicateKey, change, row, $"{row.Writer} already made a different {Name(change)}."));
                }
                else
                    verdict.Accepted = change;
                return verdict;
            }

            if (IsHeld(id) || (row == null && !node.UnknownHistory))
            {
                verdict.Waiting.Add(Item(ConflictType.MissingRow, change, row, $"The server does not have the {Name(change)} that this changes."));
                return verdict;
            }
            if (row != null && !row.Exists)
            {
                var item = Item(ConflictType.EditedAfterDelete, change, row, $"{Name(change)} was deleted by {row.Writer} before this change arrived.");
                var side = context.Again ? null : await RuleAsync(table, null, row.Writer, context, cancellationToken).ConfigureAwait(false);
                if (side == ConflictSide.Incoming && !row.Partial && missing.Count == 0 && await ParentsExistAsync(row, change, rows, cancellationToken).ConfigureAwait(false))
                {
                    verdict.Also.AddRange(await DeletedWithAsync(id, row, rows, cancellationToken).ConfigureAwait(false));
                    verdict.Accepted = Restored(row, change.Columns);
                    verdict.Settled.Add((item, true, table.Conflicts.ToString()));
                }
                else if (side == ConflictSide.Current)
                    verdict.Settled.Add((item, false, table.Conflicts.ToString()));
                else
                    verdict.Waiting.Add(item);
                return verdict;
            }

            var accepted = new List<string>();
            var waiting = new List<string>();
            var settled = new Dictionary<(bool Incoming, string Rule), List<string>>();
            string by = null;
            bool rowChanged = row != null && !table.MergeDifferentFields && row.Marks.Values.Any(m => ChangedByOthers(m, context));
            foreach (var column in change.Columns)
            {
                var current = row?.Column(column.Name);
                var mark = row?.Mark(column.Name);
                if (missing.Any(m => m.Reference.Columns.Contains(column.Name, StringComparer.OrdinalIgnoreCase)))
                    continue;
                bool conflict = false;
                if (current != null && !RowValues.Same(current.Value, column.Value))
                {
                    var original = change.Originals.FirstOrDefault(o => string.Equals(o.Name, column.Name, StringComparison.OrdinalIgnoreCase));
                    conflict = rowChanged || (original != null ? !RowValues.Same(original.Value, current.Value) : ChangedByOthers(mark, context));
                }
                if (!conflict)
                {
                    accepted.Add(column.Name);
                    continue;
                }
                by = mark?.ChangedBy ?? row.Writer;
                var side = context.Again ? null : await RuleAsync(table, column.Name, by, context, cancellationToken).ConfigureAwait(false);
                if (side == null)
                {
                    waiting.Add(column.Name);
                    continue;
                }
                bool incoming = side == ConflictSide.Incoming;
                if (incoming)
                    accepted.Add(column.Name);
                var key = (incoming, (table.Fields.TryGetValue(column.Name, out var rule) ? rule : table.Conflicts).ToString());
                if (!settled.TryGetValue(key, out var fields))
                    settled[key] = fields = new List<string>();
                fields.Add(column.Name);
            }
            verdict.Refresh = MayBeOverwritten(id, row, context);
            foreach (var (_, reason) in missing.Take(1))
            {
                var names = missing.SelectMany(m => m.Reference.Columns).ToList();
                verdict.Waiting.Add(Item(ConflictType.MissingRelated, Part(change, names), row, reason, names));
            }
            if (waiting.Count > 0)
                verdict.Waiting.Add(Item(ConflictType.SameField, Part(change, waiting), row, $"{by} also changed {string.Join(", ", waiting)} of {Name(change)}.", waiting));
            foreach (var pair in settled)
                verdict.Settled.Add((Item(ConflictType.SameField, Part(change, pair.Value), row, $"{by} also changed {string.Join(", ", pair.Value)} of {Name(change)}.", pair.Value), pair.Key.Incoming, pair.Key.Rule));
            verdict.Accepted = accepted.Count == change.Columns.Count ? change : accepted.Count > 0 ? Part(change, accepted) : null;
            return verdict;
        }

        private async Task<Verdict> JudgeDeleteAsync(RowChange change, JudgeContext context, CancellationToken cancellationToken)
        {
            var verdict = new Verdict();
            string id = RowValues.RowId(change.Table, change.Keys);
            var rows = context.Work.Rows;
            var row = await rows.GetAsync(id, cancellationToken).ConfigureAwait(false);
            var table = context.Policy.Table(change.Table);
            if (row == null ? !node.UnknownHistory : !row.Exists)
            {
                // Somebody else deleted it as well.
                verdict.Dropped = true;
                return verdict;
            }
            bool Keep()
            {
                context.KeptParents.Add(id);
                return true;
            }
            if (Stops(change, row, table, context, verdict) && Keep())
                return verdict;
            if (row == null)
            {
                verdict.Accepted = change;
                return verdict;
            }
            foreach (var reference in references.From(change.Table))
            {
                if (reference.PrincipalIdOf(row.Column) is string principal && context.KeptParents.Contains(principal) && Keep())
                {
                    verdict.Waiting.Add(Item(ConflictType.DeletedAfterEdit, change, row, $"{Name(change)} stays as long as the row of {reference.PrincipalTable} that it belongs to."));
                    return verdict;
                }
            }
            foreach (var reference in references.To(change.Table))
            {
                foreach (var (dependentId, dependent) in await rows.GetDependentsAsync(reference, id, cancellationToken).ConfigureAwait(false))
                {
                    if (context.DeletedHere.Contains(dependentId) || (reference.OnDelete != ReferenceDelete.Restrict && !dependent.Marks.Values.Any(m => ChangedByOthers(m, context))))
                        continue;
                    var used = Item(ConflictType.DeletedWhileUsed, change, row, $"{Name(change)} is used by {Name(dependent.Row)} of {dependent.Writer}.");
                    if (!context.Again && await RuleAsync(table, null, dependent.Writer, context, cancellationToken).ConfigureAwait(false) == ConflictSide.Current)
                        verdict.Settled.Add((used, false, table.Conflicts.ToString()));
                    else
                        verdict.Waiting.Add(used);
                    Keep();
                    return verdict;
                }
            }
            var changedBy = row.Marks.FirstOrDefault(m => ChangedByOthers(m.Value, context));
            if (changedBy.Value != null)
            {
                var item = Item(ConflictType.DeletedAfterEdit, change, row, $"{changedBy.Value.ChangedBy} changed {Name(change)} before this delete arrived.");
                var side = context.Again ? null : await RuleAsync(table, null, changedBy.Value.ChangedBy, context, cancellationToken).ConfigureAwait(false);
                if (side == ConflictSide.Incoming)
                    verdict.Settled.Add((item, true, table.Conflicts.ToString()));
                else
                {
                    if (side == ConflictSide.Current)
                        verdict.Settled.Add((item, false, table.Conflicts.ToString()));
                    else
                        verdict.Waiting.Add(item);
                    Keep();
                    return verdict;
                }
            }
            verdict.Refresh = MayBeOverwritten(id, row, context);
            verdict.Accepted = change;
            return verdict;
        }

        // The device got this row from the server after it made the change, or still will, and that undoes its own change.
        private static bool MayBeOverwritten(string id, RowState row, JudgeContext context)
            => (row != null && context.LastSeen != null && row.Marks.Values.Any(m => m.Writer != context.Identity && IsAfter(m.Index, context.LastSeen)))
                || context.Unseen.Any(r => RowValues.RowId(r.Table, r.Keys) == id);

        private static bool ChangedByOthers(FieldMark mark, JudgeContext context)
            => mark != null && context.LastSeen != null && mark.ChangedBy != context.Identity && IsAfter(mark.ChangedIndex, context.LastSeen);

        private static RowChange Part(RowChange change, ICollection<string> names)
        {
            List<RowColumn> Only(List<RowColumn> columns) => columns.Where(c => names.Contains(c.Name, StringComparer.OrdinalIgnoreCase)).ToList();
            return new RowChange { Table = change.Table, Operation = change.Operation, Keys = change.Keys, Columns = Only(change.Columns), Originals = Only(change.Originals) };
        }

        private static RowChange Restored(RowState row, IEnumerable<RowColumn> changes)
        {
            var result = Known(row);
            foreach (var change in changes)
            {
                result.Columns.RemoveAll(c => string.Equals(c.Name, change.Name, StringComparison.OrdinalIgnoreCase));
                result.Columns.Add(change);
            }
            return result;
        }

        // The lines that were deleted together with their order.
        private async Task<List<RowChange>> DeletedWithAsync(string id, RowState row, RowSet rows, CancellationToken cancellationToken)
        {
            var result = new List<RowChange>();
            foreach (var reference in references.To(row.Row.Table))
            {
                foreach (var (dependentId, dependent) in await rows.GetDependentsAsync(reference, id, cancellationToken, row.Index).ConfigureAwait(false))
                {
                    if (dependent.Partial || dependentId == id)
                        continue;
                    result.Add(Known(dependent));
                    result.AddRange(await DeletedWithAsync(dependentId, dependent, rows, cancellationToken).ConfigureAwait(false));
                }
            }
            return result;
        }

        private async Task<bool> ParentsExistAsync(RowState row, RowChange change, RowSet rows, CancellationToken cancellationToken)
        {
            foreach (var reference in references.From(row.Row.Table))
            {
                string id = reference.PrincipalIdOf(name => change.Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) ?? row.Column(name));
                if (id != null && (await rows.GetAsync(id, cancellationToken).ConfigureAwait(false))?.Exists != true)
                    return false;
            }
            return true;
        }

        // The side that the rule of the table or field picks, or null to ask.
        private async Task<ConflictSide?> RuleAsync(EffectiveTablePolicy table, string field, string currentWriter, JudgeContext context, CancellationToken cancellationToken)
        {
            var rule = field != null && table.Fields.TryGetValue(field, out var ofField) ? ofField : table.Conflicts;
            ConflictSide? side = null;
            switch (rule)
            {
                case ConflictRule.KeepCurrent:
                    side = ConflictSide.Current;
                    break;
                case ConflictRule.TakeIncoming:
                    side = ConflictSide.Incoming;
                    break;
                case ConflictRule.PreferDevices:
                    bool Preferred(string identity, IEnumerable<string> groups) => table.PreferDevices.Contains(identity) || (groups != null && groups.Any(table.PreferDevices.Contains));
                    bool incoming = Preferred(context.Identity, context.Device.Groups);
                    bool current = Preferred(currentWriter, (await ReadDeviceAsync(currentWriter, cancellationToken).ConfigureAwait(false))?.Groups);
                    side = incoming == current ? (ConflictSide?)null : incoming ? ConflictSide.Incoming : ConflictSide.Current;
                    break;
            }
            // Old work must not replace newer data without anybody noticing.
            return context.Late && side == ConflictSide.Incoming ? null : side;
        }
    }
}
