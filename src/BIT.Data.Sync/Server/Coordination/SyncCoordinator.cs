using BIT.Data.Sync.Client;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Server
{
    /// <summary>A server node that checks changes and knows its devices.</summary>
    public interface ICoordinatedSyncEndpoint
    {
        /// <summary>Null for a node that only stores and forwards deltas.</summary>
        SyncCoordinator Coordinator { get; }
    }

    /// <summary>What the application may look at to hold or refuse a change.</summary>
    public sealed class SyncChangeCheck
    {
        public SyncDevice Device { get; internal set; }
        public RowChange Change { get; internal set; }

        /// <summary>The row on the server with its keys and columns; null when it does not exist.</summary>
        public RowChange Current { get; internal set; }

        /// <summary>True when the device had been away for too long.</summary>
        public bool Late { get; internal set; }

        /// <summary>Set to hold or refuse the change.</summary>
        public ChangeAction Action { get; set; }

        /// <summary>Why, in words for people.</summary>
        public string Reason { get; set; }
    }

    public sealed class SyncCoordinatorOptions
    {
        public SyncPolicies Policies { get; set; } = new SyncPolicies();

        /// <summary>How the tables point to each other. Without them the server cannot see that a related row is missing.</summary>
        public IEnumerable<TableReference> References { get; set; }

        /// <summary>The application's own rules, for example that nobody changes an order of a closed month.</summary>
        public Action<SyncChangeCheck> Check { get; set; }

        /// <summary>
        /// Turns the changes of an older app version into the current schema, or returns null when it cannot.
        /// Without it a version older than the policy allows must update the app first.
        /// </summary>
        public Func<DeltaPayload, DeltaPayload> Convert { get; set; }

        /// <summary>True to store SQL deltas unchecked, while the last old apps are updated. Their changes are not known to the conflict check.</summary>
        public bool AcceptSqlDeltas { get; set; }

        /// <summary>The public keys of the devices, when deltas are signed.</summary>
        public ISyncKeyStore Keys { get; set; }

        public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;
    }

    /// <summary>
    /// Checks every push of a node before it is stored: finds conflicts, applies the policies, and remembers the devices.
    /// After a device pushed and pulled it has the same data as the others, also while a conflict of it waits for a decision.
    /// </summary>
    /// <remarks>
    /// The deltas stay the truth. What the coordinator remembers about rows is built from them and catches up by itself.
    /// One process serves a node at a time: two would check pushes that arrive in the same instant without seeing each other.
    /// </remarks>
    public sealed partial class SyncCoordinator
    {
        /// <summary>The identity of the deltas that the server makes.</summary>
        public const string ServerIdentity = "(server)";

        internal const string RowKind = "row";
        internal const string UseKind = "use";
        private const string ConflictKind = "conflict";
        private const string RepairKind = "repair";
        private const string DeviceKind = "device";
        private const string EventKind = "event";
        private const string NodeKind = "node";

        // Later than every index, for changes whose delta has none yet.
        private const string Pending = "~";

        private readonly IDeltaStore store;
        private readonly ISyncDocumentStore documents;
        private readonly SyncCoordinatorOptions options;
        private readonly TableReferences references;
        private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        private NodeState node;

        public SyncCoordinator(string nodeId, IDeltaStore store, ISyncDocumentStore documents, SyncCoordinatorOptions options = null)
        {
            NodeId = nodeId ?? throw new ArgumentNullException(nameof(nodeId));
            this.store = store ?? throw new ArgumentNullException(nameof(store));
            this.documents = documents ?? throw new ArgumentNullException(nameof(documents));
            this.options = options ?? new SyncCoordinatorOptions();
            references = new TableReferences(this.options.References);
        }

        public string NodeId { get; }
        public SyncPolicies Policies => options.Policies;

        /// <summary>The settings that apply to this node, with their sources.</summary>
        public EffectivePolicy Policy => options.Policies.For(NodeId);

        /// <summary>A change waits for a decision, or was settled by a rule.</summary>
        public event EventHandler<SyncConflict> ConflictFound;

        /// <summary>A waiting conflict was decided.</summary>
        public event EventHandler<SyncConflict> ConflictSettled;

        /// <summary>Something happened that a person may want to know.</summary>
        public event EventHandler<SyncEvent> EventRecorded;

        private DateTime Now => options.UtcNow();

        #region Push

        /// <summary>
        /// Checks and stores the deltas of a push.
        /// </summary>
        /// <param name="guard">Returns why a delta is refused, or null.</param>
        public async Task<PushOperationResponse> PushAsync(IReadOnlyCollection<IDelta> deltas, SyncDevice device, SyncClientInfo info, Func<IDelta, SyncDevice, string> guard, CancellationToken cancellationToken)
        {
            var response = new PushOperationResponse { ServerNodeId = NodeId, ClientNodeId = deltas.FirstOrDefault()?.Identity };
            var raise = new List<Action>();
            await EnterAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var work = new PushWork(this);
                foreach (var delta in deltas)
                {
                    if (string.IsNullOrEmpty(delta.Identity) || delta.Identity == ServerIdentity)
                        return Failed(response, $"'{delta.Identity}' cannot push.");
                    var status = await work.GetDeviceAsync(delta.Identity, cancellationToken).ConfigureAwait(false);
                    if (status.State == DeviceState.Blocked)
                    {
                        response.AccessDenied = true;
                        return Failed(response, $"The device '{delta.Identity}' is blocked{(status.BlockedReason == null ? "" : ": " + status.BlockedReason)}.");
                    }
                    var read = await ReadAsync(delta, work, cancellationToken).ConfigureAwait(false);
                    if (read.Failure != null)
                    {
                        response.UpdateRequired = read.UpdateRequired;
                        return Failed(response, read.Failure);
                    }
                    await PushOneAsync(delta, read, device ?? new SyncDevice { Identity = delta.Identity }, guard, work, response, cancellationToken).ConfigureAwait(false);
                }
                bool offersSnapshots = work.Devices.Any(d => d.State == DeviceState.Expired) && await GetLatestSnapshotAsync(cancellationToken).ConfigureAwait(false) != null;
                foreach (var status in work.Devices)
                    NoteContact(status, info, work, push: true, offersSnapshots);
                foreach (var identity in work.Devices.Select(d => d.Identity))
                    work.Documents.Add(DeviceDocument(work.Device(identity), device));
                await CommitAsync(work.Deltas, work.Documents, work.Repairs, cancellationToken).ConfigureAwait(false);
                raise.AddRange(work.Raise);
                raise.AddRange(await ReleaseAsync(cancellationToken).ConfigureAwait(false));
            }
            finally
            {
                gate.Release();
            }
            foreach (var action in raise)
                action();
            response.Success = true;
            response.Message = $"Push to node:{NodeId}{Environment.NewLine}Deltas Received:{deltas.Count}{Environment.NewLine}Identity:{response.ClientNodeId}";
            if (response.RefusedDeltas.Count > 0)
                response.Message += $"{Environment.NewLine}Deltas Refused:{response.RefusedDeltas.Count}";
            if (response.HeldDeltas.Count > 0)
                response.Message += $"{Environment.NewLine}Deltas Waiting for a decision:{response.HeldDeltas.Count}";
            return response;
        }

        private static PushOperationResponse Failed(PushOperationResponse response, string message)
        {
            // Nothing of the push was stored, so the device keeps all of it and sends it again.
            response.ProcessedDeltasIds.Clear();
            response.RefusedDeltas.Clear();
            response.HeldDeltas.Clear();
            response.Success = false;
            response.Message = message;
            return response;
        }

        private sealed class ReadDelta
        {
            public DeltaPayload Payload;
            public bool Changed;
            public string Failure;
            public bool UpdateRequired;
            public string Refusal;
        }

        private async Task<ReadDelta> ReadAsync(IDelta delta, PushWork work, CancellationToken cancellationToken)
        {
            var result = new ReadDelta();
            try
            {
                if (!DeltaPayload.TryRead(delta, out result.Payload))
                {
                    if (!options.AcceptSqlDeltas)
                        result.Failure = "This node checks changes for conflicts, which it cannot do with deltas that carry SQL text. Update the app and use AddRowChangeDeltas.";
                    return result;
                }
            }
            catch (Exception ex) when (ex is RowChangeSerializationException || ex is System.IO.InvalidDataException)
            {
                result.Refusal = $"The delta cannot be read: {ex.Message}";
                return result;
            }
            var policy = Policy;
            result.Refusal = await CheckSignatureAsync(delta, result.Payload, policy, work, cancellationToken).ConfigureAwait(false);
            var status = work.Device(delta.Identity);
            if (result.Payload.SchemaVersion != null && SchemaVersions.IsOlder(status.SchemaVersion, result.Payload.SchemaVersion))
                status.SchemaVersion = result.Payload.SchemaVersion;
            if (SchemaVersions.IsOlder(result.Payload.SchemaVersion, policy.OldestSchemaVersion))
            {
                var converted = options.Convert?.Invoke(result.Payload);
                if (converted == null)
                {
                    result.UpdateRequired = true;
                    result.Failure = UpdateMessage(result.Payload.SchemaVersion, policy);
                    return result;
                }
                converted.LastSeenIndex = result.Payload.LastSeenIndex;
                result.Payload = converted;
                result.Changed = true;
            }
            return result;
        }

        private static string UpdateMessage(string version, EffectivePolicy policy)
            => $"Update the app: this node needs version {policy.OldestSchemaVersion} or later, and the device has {version ?? "none"}. Its changes stay on the device until then.";

        private async Task PushOneAsync(IDelta delta, ReadDelta read, SyncDevice device, Func<IDelta, SyncDevice, string> guard, PushWork work, PushOperationResponse response, CancellationToken cancellationToken)
        {
            // A push repeated after a lost reply brings deltas that were handled before.
            bool repeated = work.Deltas.Any(d => d.DeltaId == delta.DeltaId) || await store.GetDeltaAsync(delta.DeltaId, cancellationToken).ConfigureAwait(false) != null;
            if (repeated)
            {
                var earlier = await ReadConflictAsync(delta.DeltaId, cancellationToken).ConfigureAwait(false);
                if (earlier?.Status == ConflictStatus.Waiting)
                    response.HeldDeltas.Add(new RefusedDelta { DeltaId = delta.DeltaId, Reason = earlier.Items[0].Reason });
                response.ProcessedDeltasIds.Add(delta.DeltaId);
                return;
            }
            string refusal = read.Refusal ?? guard?.Invoke(delta, device);
            if (read.Payload == null)
            {
                if (refusal != null)
                    response.RefusedDeltas.Add(new RefusedDelta { DeltaId = delta.DeltaId, Reason = refusal });
                else
                {
                    work.Deltas.Add(delta);
                    response.ProcessedDeltasIds.Add(delta.DeltaId);
                }
                return;
            }

            var policy = Policy;
            var status = work.Device(delta.Identity);
            var judged = await JudgeAsync(delta, read.Payload, device, status, refusal, policy, work, cancellationToken).ConfigureAwait(false);
            if (judged.Settled.Count == 0 && judged.Waiting.Count == 0 && !read.Changed && !judged.Changed)
                work.Deltas.Add(delta);
            else
            {
                read.Payload.Changes = judged.Accepted;
                // The device's signature covers what it sent, not what is left of it.
                read.Payload.Signature = read.Payload.KeyId = null;
                // Also with nothing left: its index says from when on the device has the server's version.
                work.Deltas.Add(new Delta(delta) { Operation = SerializationHelper.CompressCore(read.Payload.Serialize()) });
            }
            if (read.Changed)
                judged.Repair.Rows.AddRange(judged.Accepted.Select(a => new RepairRow(a)));
            if (judged.Repair.Rows.Count > 0)
                work.Repairs.Add(judged.Repair);

            SyncConflict NewConflict(string id, List<SyncConflictItem> items, ConflictStatus state, ConflictDecision decision)
            {
                var conflict = new SyncConflict
                {
                    Id = id, Device = delta.Identity, CreatedUtc = Now, Late = judged.Late, Items = items, Status = state, Decision = decision, Policy = policy.Name, PolicyVersion = policy.Version
                };
                work.Documents.Add(ConflictDocument(conflict));
                work.Raise.Add(() => ConflictFound?.Invoke(this, conflict));
                return conflict;
            }
            if (judged.Settled.Count > 0)
            {
                var decision = judged.Decision;
                decision.DecidedUtc = Now;
                NewConflict(SettledId(delta.DeltaId), judged.Settled, judged.Refused ? ConflictStatus.Refused : ConflictStatus.Resolved, decision);
            }
            if (judged.Waiting.Count > 0)
            {
                NewConflict(delta.DeltaId, judged.Waiting, ConflictStatus.Waiting, null);
                response.HeldDeltas.Add(new RefusedDelta { DeltaId = delta.DeltaId, Reason = judged.Waiting[0].Reason });
            }
            if (judged.Late)
                work.Note("late", delta.Identity, $"Changes made on {CreatedUtc(delta):yyyy-MM-dd} arrived after the device was away.");
            if (judged.Refused)
                response.RefusedDeltas.Add(new RefusedDelta { DeltaId = delta.DeltaId, Reason = judged.Settled.FirstOrDefault()?.Reason ?? refusal });
            else
                response.ProcessedDeltasIds.Add(delta.DeltaId);
        }

        private static string SettledId(string deltaId) => deltaId.Length > 120 ? SyncJson.Hash(deltaId + ":rule") : deltaId + ":rule";

        private static DateTime CreatedUtc(IDelta delta) => DateTime.UnixEpoch.AddMilliseconds(Math.Max(0, Math.Min(delta.Epoch, 4102444800000)));

        /// <summary>Everything that one push reads and writes.</summary>
        private sealed class PushWork
        {
            private readonly SyncCoordinator owner;
            private readonly Dictionary<string, SyncDeviceStatus> devices = new Dictionary<string, SyncDeviceStatus>();
            private readonly Dictionary<string, List<Repair>> repairs = new Dictionary<string, List<Repair>>();

            public PushWork(SyncCoordinator owner)
            {
                this.owner = owner;
                Rows = new RowSet(owner.documents, owner.references);
            }

            public RowSet Rows { get; }
            public List<IDelta> Deltas { get; } = new List<IDelta>();
            public List<SyncDocument> Documents { get; } = new List<SyncDocument>();
            public List<Repair> Repairs { get; } = new List<Repair>();
            public List<Action> Raise { get; } = new List<Action>();
            public IEnumerable<SyncDeviceStatus> Devices => devices.Values.ToList();

            public SyncDeviceStatus Device(string identity) => devices[identity];

            public async Task<SyncDeviceStatus> GetDeviceAsync(string identity, CancellationToken cancellationToken)
            {
                if (!devices.TryGetValue(identity, out var status))
                    devices[identity] = status = await owner.ReadDeviceAsync(identity, cancellationToken).ConfigureAwait(false) ?? new SyncDeviceStatus { Identity = identity, FirstSeenUtc = owner.Now };
                return status;
            }

            /// <summary>The rows that the server put right on a device after the device made a change.</summary>
            public async Task<IEnumerable<RepairRow>> GetUnseenRepairsAsync(string identity, string lastSeen, CancellationToken cancellationToken)
            {
                if (!repairs.TryGetValue(identity, out var stored))
                    repairs[identity] = stored = await owner.ReadRepairsAsync(identity, "", cancellationToken).ConfigureAwait(false);
                return stored.Where(r => IsAfter(r.Index, lastSeen)).Concat(Repairs.Where(r => r.Device == identity)).SelectMany(r => r.Rows);
            }

            public void Note(string type, string device, string text)
            {
                var item = new SyncEvent { Utc = owner.Now, Type = type, Device = device, Text = text };
                Documents.Add(owner.EventDocument(item));
                Raise.Add(() => owner.EventRecorded?.Invoke(owner, item));
            }
        }

        #endregion

        #region Fetch

        /// <summary>
        /// The changes that a device does not have yet, with what puts its own refused or late changes right.
        /// </summary>
        public async Task<FetchOperationResponse> FetchAsync(string startIndex, string identity, SyncClientInfo info, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(identity))
                throw new ArgumentNullException(nameof(identity));
            startIndex ??= "";
            var response = new FetchOperationResponse { ServerNodeId = NodeId, ClientNodeId = identity };
            await EnterAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var policy = Policy;
                var work = new PushWork(this);
                var status = await work.GetDeviceAsync(identity, cancellationToken).ConfigureAwait(false);
                string before = status.ReceivedIndex;
                var lastFetch = status.LastFetchUtc;
                if (status.State == DeviceState.Blocked)
                {
                    response.AccessDenied = true;
                    response.Message = $"The device '{identity}' is blocked{(status.BlockedReason == null ? "" : ": " + status.BlockedReason)}.";
                    return response;
                }
                if (info?.SchemaVersion != null && SchemaVersions.IsOlder(info.SchemaVersion, policy.OldestSchemaVersion))
                {
                    response.UpdateRequired = true;
                    response.Message = UpdateMessage(info.SchemaVersion, policy);
                    return response;
                }
                if (!string.IsNullOrEmpty(node.PurgedIndex) && IsAfter(node.PurgedIndex, startIndex))
                    status.NeedsSnapshot = true;
                else if (status.NeedsSnapshot && status.SnapshotIndex != null && !IsAfter(status.SnapshotIndex, startIndex))
                {
                    status.NeedsSnapshot = false;
                    work.Note("snapshot", identity, "Started again from a snapshot.");
                }
                else if (status.State == DeviceState.Expired && await GetLatestSnapshotAsync(cancellationToken).ConfigureAwait(false) != null)
                    status.NeedsSnapshot = true;
                if (status.NeedsSnapshot)
                {
                    response.SnapshotRequired = true;
                    response.Message = "This device must start from a snapshot: call InitializeAsync, which first sends its own changes.";
                    await documents.WriteAsync(new[] { DeviceDocument(status, null) }, cancellationToken).ConfigureAwait(false);
                    return response;
                }

                var deltas = (await store.GetDeltasFromOtherClients(startIndex, identity, cancellationToken).ConfigureAwait(false)).Select(d => new Delta(d)).ToList();
                var repairs = await ReadRepairsAsync(identity, startIndex, cancellationToken).ConfigureAwait(false);
                string last = deltas.Select(d => d.Index).Append(node.Index).Max(StringComparer.Ordinal);
                // A device that changed something while it did not have these deltas cannot replay them: an order can point for a
                // moment to a customer that the device deleted. It gets the rows as they are now, which is where a replay ends.
                // One that starts from a snapshot also needs its own changes that are newer than that.
                bool restarted = status.SnapshotIndex != null && status.SnapshotIndex == startIndex;
                bool diverged = repairs.Count > 0 || ((restarted || deltas.Count > 0) && await store.GetDeltaCountAsync(startIndex, identity, cancellationToken).ConfigureAwait(false) > 0);
                if (diverged)
                {
                    var touched = new Dictionary<string, RowChange>();
                    foreach (var row in repairs.SelectMany(r => r.Rows))
                        await TouchAsync(row.Row, false, touched, work.Rows, cancellationToken).ConfigureAwait(false);
                    if (!node.UnknownHistory)
                    {
                        var own = restarted ? await store.GetDeltasByIdentityAsync(startIndex, identity, cancellationToken).ConfigureAwait(false) : Enumerable.Empty<IDelta>();
                        foreach (var change in own.Concat(deltas).SelectMany(d => TryReadPayload(d, out var payload) ? payload.Changes : new List<RowChange>()))
                            await TouchAsync(change, change.Operation == RowChangeOperation.Delete, touched, work.Rows, cancellationToken).ConfigureAwait(false);
                        deltas.Clear();
                    }
                    deltas.AddRange(await CreateCurrentRowsAsync(touched, identity, last, work.Rows, cancellationToken).ConfigureAwait(false));
                }
                response.Deltas.AddRange(deltas);
                response.Success = true;

                status.ReceivedIndex = startIndex;
                NoteContact(status, info, work, push: false);
                if (before != startIndex || lastFetch == null || Now - lastFetch > TimeSpan.FromMinutes(1) || work.Documents.Count > 0)
                    await documents.WriteAsync(work.Documents.Append(DeviceDocument(status, null)).ToList(), cancellationToken).ConfigureAwait(false);
                foreach (var action in work.Raise)
                    action();
                return response;
            }
            finally
            {
                gate.Release();
            }
        }

        // With a deleted row also those that its database deleted or changed with it.
        private async Task TouchAsync(RowChange change, bool deleted, Dictionary<string, RowChange> touched, RowSet rows, CancellationToken cancellationToken)
        {
            string id = RowValues.RowId(change.Table, change.Keys);
            touched.TryAdd(id, change);
            if (!deleted)
                return;
            foreach (var (dependentId, dependent) in await rows.GetUsersAsync(id, cancellationToken).ConfigureAwait(false))
                if (!touched.ContainsKey(dependentId))
                    await TouchAsync(dependent.Row, true, touched, rows, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Deltas that give rows the version of the server, in an order that no foreign key objects to.</summary>
        private async Task<List<Delta>> CreateCurrentRowsAsync(Dictionary<string, RowChange> touched, string identity, string index, RowSet rows, CancellationToken cancellationToken)
        {
            var ordered = new List<(string Id, RowChange Row, RowState State)>();
            var visited = new HashSet<string>();
            // Every row after those that it points to.
            async Task VisitAsync(string id, RowChange row)
            {
                if (!visited.Add(id))
                    return;
                var state = await rows.GetAsync(id, cancellationToken).ConfigureAwait(false);
                if (state != null)
                {
                    foreach (var reference in references.From(row.Table))
                        if (reference.PrincipalIdOf(state.Column) is string principal && touched.TryGetValue(principal, out var principalRow))
                            await VisitAsync(principal, principalRow).ConfigureAwait(false);
                }
                ordered.Add((id, row, state));
            }
            foreach (var pair in touched.OrderBy(t => references.Depth(t.Value.Table)))
                await VisitAsync(pair.Key, pair.Value).ConfigureAwait(false);

            var writes = new List<RowChange>();
            foreach (var (_, _, state) in ordered.Where(o => o.State?.Exists == true))
            {
                if (!state.Partial)
                    writes.Add(new RowChange { Table = state.Row.Table, Operation = RowChangeOperation.Upsert, Keys = state.Row.Keys, Columns = state.Row.Columns });
                else if (state.Row.Columns.Count > 0)
                    writes.Add(new RowChange { Table = state.Row.Table, Operation = RowChangeOperation.Update, Keys = state.Row.Keys, Columns = state.Row.Columns });
            }

            // Rows go before the writes, so their unique values are free, unless a row that stays may still point to them on the
            // device. Only the tables tell: what the device did there may be something that the server did not take.
            var first = new List<RowChange>();
            var last = new List<RowChange>();
            var later = new HashSet<string>(writes.Select(w => RowValues.TableName(w.Table)));
            foreach (var (_, row, state) in Enumerable.Reverse(ordered).Where(o => o.State?.Exists != true).OrderByDescending(o => references.Depth(o.Row.Table)))
            {
                if (state == null && node.UnknownHistory)
                    continue;
                var delete = new RowChange { Table = row.Table, Operation = RowChangeOperation.Delete, Keys = row.Keys };
                bool used = references.To(row.Table).Any(r => later.Contains(RowValues.TableName(r.Table)));
                if (used)
                    later.Add(RowValues.TableName(row.Table));
                (used ? last : first).Add(delete);
            }

            var changes = first.Concat(writes).Concat(last).ToList();
            return changes.DefaultIfEmpty().Chunk(500).Select(part =>
            {
                var payload = new DeltaPayload { Changes = part.Where(c => c != null).ToList() }.Serialize();
                // The same content gets the same id, so a pull that is repeated after an interruption does not do it twice.
                return new Delta(ServerIdentity, index, SerializationHelper.CompressCore(payload)) { DeltaId = "rows-" + SyncJson.Hash(identity + index + Convert.ToBase64String(payload)) };
            }).ToList();
        }

        #endregion

        #region State

        /// <summary>What the node remembers about itself.</summary>
        private sealed class NodeState
        {
            /// <summary>The rows include every delta up to this index.</summary>
            public string Index { get; set; } = "";

            /// <summary>True when some deltas could not be read as rows, so a row that is not known may exist.</summary>
            public bool UnknownHistory { get; set; }

            /// <summary>The deltas up to this index are gone; who needs them starts from a snapshot.</summary>
            public string PurgedIndex { get; set; }
        }

        /// <summary>Rows of one device that must get the server's version.</summary>
        private sealed class Repair
        {
            public string Id { get; set; }
            public string Device { get; set; }
            public string DeltaId { get; set; }
            public string Index { get; set; }
            public List<RepairRow> Rows { get; set; } = new List<RepairRow>();
        }

        private sealed class RepairRow
        {
            public RepairRow()
            {
            }

            public RepairRow(RowChange change)
            {
                Row = new RowChange { Table = change.Table, Operation = RowChangeOperation.Delete, Keys = change.Keys };
            }

            /// <summary>The table and keys.</summary>
            public RowChange Row { get; set; }

            [System.Text.Json.Serialization.JsonIgnore]
            public string Table => Row.Table;

            [System.Text.Json.Serialization.JsonIgnore]
            public List<RowColumn> Keys => Row.Keys;

            /// <summary>The key of the new row belongs to a row of another device.</summary>
            public bool KeyTaken { get; set; }
        }

        private sealed class Journal
        {
            public List<Delta> Deltas { get; set; }
            public List<Repair> Repairs { get; set; }
        }

        private static bool IsAfter(string index, string other) => string.CompareOrdinal(index ?? "", other ?? "") > 0;

        // Waits for the turn and catches up with deltas that were stored in another way, or before a crash.
        private async Task EnterAsync(CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                node ??= SyncJson.Read<NodeState>(await documents.ReadAsync(NodeKind, "state", cancellationToken).ConfigureAwait(false)) ?? new NodeState();
                var journal = SyncJson.Read<Journal>(await documents.ReadAsync(NodeKind, "journal", cancellationToken).ConfigureAwait(false));
                await FinishAsync(journal, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                node = null;
                gate.Release();
                throw;
            }
        }

        // The journal is written together with the conflicts, so after a crash either nothing of a push happened or the rest follows.
        private async Task CommitAsync(List<IDelta> deltas, IEnumerable<SyncDocument> changes, List<Repair> repairs, CancellationToken cancellationToken)
        {
            var all = changes.ToList();
            Journal journal = null;
            if (deltas.Count > 0)
            {
                journal = new Journal { Deltas = deltas.Select(d => new Delta(d) { Index = null }).ToList(), Repairs = repairs };
                all.Add(new SyncDocument { Kind = NodeKind, Key = "journal", Json = SyncJson.Write(journal) });
            }
            if (all.Count > 0)
                await documents.WriteAsync(all, cancellationToken).ConfigureAwait(false);
            // From here on the push counts, so the caller giving up does not stop it halfway.
            await FinishAsync(journal, CancellationToken.None).ConfigureAwait(false);
        }

        private async Task FinishAsync(Journal journal, CancellationToken cancellationToken)
        {
            if (journal != null)
                await store.SaveDeltasAsync(journal.Deltas, cancellationToken).ConfigureAwait(false);
            var added = (await store.GetDeltasAsync(node.Index, cancellationToken).ConfigureAwait(false)).ToList();
            if (added.Count == 0 && journal == null)
                return;
            foreach (var part in added.Chunk(200))
            {
                var rows = new RowSet(documents, references);
                var next = new NodeState { Index = part[part.Length - 1].Index, UnknownHistory = node.UnknownHistory, PurgedIndex = node.PurgedIndex };
                foreach (var delta in part)
                {
                    if (!TryReadPayload(delta, out var payload))
                    {
                        next.UnknownHistory = true;
                        continue;
                    }
                    var utc = journal != null ? Now : CreatedUtc(delta);
                    foreach (var change in payload.Changes)
                        await rows.ApplyAsync(change, delta.Index, delta.Identity, utc, cancellationToken).ConfigureAwait(false);
                }
                await documents.WriteAsync(rows.Changed().Append(StateDocument(next)).ToList(), cancellationToken).ConfigureAwait(false);
                node = next;
            }
            if (journal != null)
            {
                var last = new List<SyncDocument> { new SyncDocument { Kind = NodeKind, Key = "journal" } };
                foreach (var repair in journal.Repairs)
                {
                    repair.Index = (added.FirstOrDefault(d => d.DeltaId == repair.DeltaId) ?? await store.GetDeltaAsync(repair.DeltaId, cancellationToken).ConfigureAwait(false))?.Index ?? node.Index;
                    last.Add(RepairDocument(repair));
                }
                await documents.WriteAsync(last, cancellationToken).ConfigureAwait(false);
            }
        }

        private static bool TryReadPayload(IDelta delta, out DeltaPayload payload)
        {
            try
            {
                return DeltaPayload.TryRead(delta, out payload);
            }
            catch (Exception ex) when (ex is RowChangeSerializationException || ex is System.IO.InvalidDataException)
            {
                payload = null;
                return false;
            }
        }

        private static SyncDocument StateDocument(NodeState state) => new SyncDocument { Kind = NodeKind, Key = "state", Json = SyncJson.Write(state) };

        private static SyncDocument RepairDocument(Repair repair) => new SyncDocument { Kind = RepairKind, Key = repair.Id, Status = SyncJson.Hash(repair.Device), Json = SyncJson.Write(repair) };

        private async Task<List<Repair>> ReadRepairsAsync(string identity, string after, CancellationToken cancellationToken)
            => (await documents.ListAsync(RepairKind, SyncJson.Hash(identity), int.MaxValue, cancellationToken).ConfigureAwait(false))
                .Select(d => SyncJson.Read<Repair>(d.Json)).Where(r => IsAfter(r.Index, after)).ToList();

        #endregion
    }
}
