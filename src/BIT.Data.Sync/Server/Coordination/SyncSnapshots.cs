using BIT.Data.Sync.Client;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Server
{
    /// <summary>Describes a database that holds the result of every delta up to an index.</summary>
    public sealed class SyncSnapshotInfo
    {
        public string Id { get; set; }
        public string NodeId { get; set; }

        /// <summary>The snapshot includes every delta up to this index.</summary>
        public string Index { get; set; }
        public string SchemaVersion { get; set; }
        public DateTime CreatedUtc { get; set; }
        public long Size { get; set; }

        /// <summary>SHA-256 of the file, in hexadecimal.</summary>
        public string Sha256 { get; set; }

        /// <summary>The signature of the server, when it has a key.</summary>
        public string Signature { get; set; }

        public byte[] GetSignedContent()
            => Encoding.UTF8.GetBytes(string.Join("\n", "snapshot", Id, NodeId, Index, SchemaVersion, CreatedUtc.Ticks.ToString(CultureInfo.InvariantCulture), Size.ToString(CultureInfo.InvariantCulture), Sha256));

        public static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
        {
            using var hash = SHA256.Create();
            await using var file = File.OpenRead(path);
            return Convert.ToHexString(await hash.ComputeHashAsync(file, cancellationToken).ConfigureAwait(false));
        }
    }

    /// <summary>Keeps the published snapshots of one node.</summary>
    public interface ISyncSnapshotStore
    {
        /// <summary>The newest snapshot, or null when there is none.</summary>
        Task<SyncSnapshotInfo> GetLatestAsync(CancellationToken cancellationToken);

        /// <summary>A seekable stream with the file, or null when it is gone.</summary>
        Task<Stream> OpenAsync(string id, CancellationToken cancellationToken);

        /// <summary>Takes over a finished file and makes it the newest snapshot.</summary>
        Task PublishAsync(SyncSnapshotInfo info, string path, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Keeps snapshots in a folder: the newest one, and the one before it for downloads that are still running.
    /// </summary>
    public sealed class FileSyncSnapshotStore : ISyncSnapshotStore
    {
        private readonly string folder;

        public FileSyncSnapshotStore(string folder)
        {
            this.folder = folder ?? throw new ArgumentNullException(nameof(folder));
            Directory.CreateDirectory(folder);
        }

        private string LatestPath => Path.Combine(folder, "latest.json");

        private string PathOf(string id) => Path.Combine(folder, "snapshot-" + id + ".db");

        public async Task<SyncSnapshotInfo> GetLatestAsync(CancellationToken cancellationToken)
            => File.Exists(LatestPath) ? JsonSerializer.Deserialize<SyncSnapshotInfo>(await File.ReadAllTextAsync(LatestPath, cancellationToken).ConfigureAwait(false)) : null;

        public Task<Stream> OpenAsync(string id, CancellationToken cancellationToken)
        {
            // The id comes from the network and becomes part of a path.
            if (!Guid.TryParseExact(id, "N", out _) || !File.Exists(PathOf(id)))
                return Task.FromResult<Stream>(null);
            return Task.FromResult<Stream>(new FileStream(PathOf(id), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, true));
        }

        public async Task PublishAsync(SyncSnapshotInfo info, string path, CancellationToken cancellationToken)
        {
            var before = await GetLatestAsync(cancellationToken).ConfigureAwait(false);
            File.Move(path, PathOf(info.Id), true);
            // Written beside and moved, so nobody reads half of it.
            await File.WriteAllTextAsync(LatestPath + ".new", JsonSerializer.Serialize(info), cancellationToken).ConfigureAwait(false);
            File.Move(LatestPath + ".new", LatestPath, true);
            foreach (var old in Directory.GetFiles(folder, "snapshot-*.db").Where(f => f != PathOf(info.Id) && (before == null || f != PathOf(before.Id))))
            {
                try
                {
                    File.Delete(old);
                }
                catch (IOException)
                {
                    // Still being downloaded; the next one deletes it.
                }
            }
        }
    }

    /// <summary>A server node with snapshots.</summary>
    public interface ISnapshotSyncEndpoint
    {
        /// <summary>Null when the node has no snapshots.</summary>
        ISyncSnapshotStore Snapshots { get; }
    }

    public sealed partial class SyncCoordinator
    {
        internal Func<ISyncSnapshotStore> SnapshotStore { get; set; } = () => null;

        /// <summary>The newest snapshot of the node, or null.</summary>
        public Task<SyncSnapshotInfo> GetLatestSnapshotAsync(CancellationToken cancellationToken = default)
            => SnapshotStore()?.GetLatestAsync(cancellationToken) ?? Task.FromResult<SyncSnapshotInfo>(null);

        // Remembers which snapshot a device got, so the server knows from when on it does not need one any more.
        internal async Task<SnapshotOperationResponse> OfferSnapshotAsync(string identity, SyncSnapshotInfo info, CancellationToken cancellationToken)
        {
            await EnterAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var status = await new PushWork(this).GetDeviceAsync(identity, cancellationToken).ConfigureAwait(false);
                if (status.State == DeviceState.Blocked)
                    return new SnapshotOperationResponse { AccessDenied = true, Message = $"The device '{identity}' is blocked." };
                if (info != null)
                {
                    status.SnapshotIndex = info.Index;
                    await documents.WriteAsync(new[] { DeviceDocument(status, null) }, cancellationToken).ConfigureAwait(false);
                }
                return new SnapshotOperationResponse { Success = true, Snapshot = info };
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>The deltas up to this index were removed; null or empty when all are there.</summary>
        public async Task<string> GetPurgedIndexAsync(CancellationToken cancellationToken = default)
        {
            await EnterAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return node.PurgedIndex;
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// Removes old deltas that no device needs: those that every active and late device has, and that the newest snapshot includes.
        /// Expired and blocked devices do not hold them back; they start from the snapshot when they return.
        /// </summary>
        /// <param name="olderThan">Keeps deltas that are not this old; null for the days of the policy, and without them removes nothing.</param>
        /// <param name="dryRun">True to only see what would be removed.</param>
        /// <param name="archive">Gets the deltas before they are removed. When it fails nothing is removed.</param>
        public async Task<SyncPurgeResult> PurgeAsync(TimeSpan? olderThan, bool dryRun, string by, Func<System.Collections.Generic.IReadOnlyList<IDelta>, CancellationToken, Task> archive = null, CancellationToken cancellationToken = default)
        {
            var result = new SyncPurgeResult { DryRun = dryRun };
            olderThan ??= Policy.PurgeAfter;
            if (olderThan == null)
            {
                result.Reason = "The policy does not say after how many days deltas can go.";
                return result;
            }
            if (!(store is IRetainedDeltaStore retained))
                throw new NotSupportedException($"{store.GetType().Name} cannot remove a part of its deltas.");
            var snapshot = await GetLatestSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot == null)
            {
                result.Reason = "The node has no snapshot, so a new device needs every delta.";
                return result;
            }
            await EnterAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                string limit = snapshot.Index;
                var devices = (await documents.ListAsync(DeviceKind, null, int.MaxValue, cancellationToken).ConfigureAwait(false)).Select(d => SyncJson.Read<SyncDeviceStatus>(d.Json)).ToList();
                foreach (var device in devices)
                {
                    var state = device.StateAt(Now, Policy);
                    if ((state == DeviceState.Active || state == DeviceState.Late) && !device.NeedsSnapshot && IsAfter(limit, device.ReceivedIndex))
                    {
                        limit = device.ReceivedIndex ?? "";
                        result.HeldBackBy = device.Identity;
                    }
                }
                // In order and without gaps: the first one that is too new ends it.
                var candidates = (await store.GetDeltasAsync(node.PurgedIndex ?? "", cancellationToken).ConfigureAwait(false))
                    .TakeWhile(d => !IsAfter(d.Index, limit) && Now - CreatedUtc(d) > olderThan).ToList();
                if (candidates.Count == 0)
                {
                    result.Reason = result.HeldBackBy != null ? $"The device '{result.HeldBackBy}' still needs them." : "No delta is old enough.";
                    return result;
                }
                result.Deltas = candidates.Count;
                result.Bytes = candidates.Sum(d => (long)(d.Operation?.Length ?? 0));
                result.UpToIndex = candidates[candidates.Count - 1].Index;
                if (dryRun)
                    return result;
                if (archive != null)
                    await archive(candidates, cancellationToken).ConfigureAwait(false);
                // First the mark: a device that asks for them afterwards is told, also when the server stops in between.
                node.PurgedIndex = result.UpToIndex;
                var item = new SyncEvent { Utc = Now, Type = "purge", Text = $"{result.Deltas} deltas up to {result.UpToIndex} removed by {by}." };
                var received = devices.ToDictionary(d => d.Identity, d => d.ReceivedIndex);
                var repairs = (await documents.ListAsync(RepairKind, null, int.MaxValue, cancellationToken).ConfigureAwait(false)).Select(d => SyncJson.Read<Repair>(d.Json))
                    .Where(r => !IsAfter(r.Index, result.UpToIndex) && received.TryGetValue(r.Device, out var index) && !IsAfter(r.Index, index))
                    .Select(r => new SyncDocument { Kind = RepairKind, Key = r.Id });
                await documents.WriteAsync(repairs.Append(StateDocument(node)).Append(EventDocument(item)).ToList(), cancellationToken).ConfigureAwait(false);
                await retained.PurgeUpToAsync(result.UpToIndex, CancellationToken.None).ConfigureAwait(false);
                EventRecorded?.Invoke(this, item);
                return result;
            }
            finally
            {
                gate.Release();
            }
        }
    }

    public sealed class SyncPurgeResult
    {
        public bool DryRun { get; set; }
        public int Deltas { get; set; }
        public long Bytes { get; set; }

        /// <summary>The last delta that goes; null when none does.</summary>
        public string UpToIndex { get; set; }

        /// <summary>The device that needs the most deltas, when it is what limits the purge.</summary>
        public string HeldBackBy { get; set; }

        /// <summary>Why nothing goes.</summary>
        public string Reason { get; set; }
    }
}
