using BIT.Data.Sync.Client;
using BIT.Data.Sync.Server;
using BIT.EfCore.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.EfCore.Sqlite
{
    public sealed class SyncInitializeResult
    {
        /// <summary>True when the device has the current data.</summary>
        public bool Success { get; internal set; }

        /// <summary>The snapshot that the device started from; null when it only pulled.</summary>
        public SyncSnapshotInfo Snapshot { get; internal set; }

        /// <summary>What happened, or what went wrong.</summary>
        public string Message { get; internal set; }

        /// <summary>The copy of the database from before; null when it was empty or everything worked.</summary>
        public string BackupPath { get; internal set; }
        public bool UpdateRequired { get; internal set; }
        public bool AccessDenied { get; internal set; }
    }

    public static class SqliteInitializeExtensions
    {
        /// <summary>
        /// Brings a device up to date: with a pull when it can catch up, and otherwise from a snapshot of the server. That is how a new
        /// device starts, and one that was away for too long. Changes that the server does not have yet are sent first.
        /// It can be called again after an interruption at any point. Do not change data while it runs.
        /// </summary>
        /// <param name="context">The data context of the app, on a SQLite file</param>
        /// <param name="serverPublicKey">Takes only snapshots signed with this key; null to rely on the connection and the checksum</param>
        /// <param name="cancellationToken">A cancellation token</param>
        public static async Task<SyncInitializeResult> InitializeAsync(this SyncFrameworkDbContext context, string serverPublicKey = null, CancellationToken cancellationToken = default)
        {
            // The delta store is set when the context is configured, which happens on first use.
            _ = context.Model;
            if (!(context.Database.GetDbConnection() is SqliteConnection data) || string.IsNullOrEmpty(data.DataSource) || data.DataSource == ":memory:")
                throw new InvalidOperationException("Only a SQLite database in a file can start from a snapshot. Use PullAsync for others.");
            await context.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);

            var store = context.DeltaStore;
            string position = await store.GetLastProcessedDeltaAsync(context.Identity, cancellationToken).ConfigureAwait(false);
            bool isNew = position == await store.SequenceService.GetFirstIndexValue().ConfigureAwait(false);

            // First what only this device has.
            var pushed = await context.PushAsync(cancellationToken).ConfigureAwait(false);
            if (!pushed.Success)
                return new SyncInitializeResult { Message = $"The changes of this device could not be sent, so nothing was replaced. {pushed.Message}", UpdateRequired = pushed.UpdateRequired, AccessDenied = pushed.AccessDenied };

            if (!isNew)
            {
                var pulled = await context.PullAsync(cancellationToken).ConfigureAwait(false);
                if (!pulled.SnapshotRequired)
                    return Pulled(pulled, null);
            }

            var client = context.SyncFrameworkClient as ISyncSnapshotClient;
            var offer = client == null ? null : await client.GetSnapshotAsync(context.Identity, cancellationToken).ConfigureAwait(false);
            if (offer != null && !offer.Success)
                return new SyncInitializeResult { Message = offer.Message, AccessDenied = offer.AccessDenied };
            var info = offer?.Snapshot;
            string version = context.DeltaOptions.SchemaVersion;
            if (info == null || info.SchemaVersion != version)
            {
                // From zero, as long as the server still has every change.
                var pulled = await context.PullAsync(cancellationToken).ConfigureAwait(false);
                if (pulled.SnapshotRequired && info != null)
                    return new SyncInitializeResult { Message = $"The snapshot is for version {info.SchemaVersion ?? "none"} of the app, and this is version {version ?? "none"}.", UpdateRequired = SchemaVersions.IsOlder(version, info.SchemaVersion) };
                return Pulled(pulled, null);
            }

            string path = Path.GetFullPath(data.DataSource);
            string download = await DownloadAsync(client, context.Identity, info, path, serverPublicKey, cancellationToken).ConfigureAwait(false);

            // Something saved in the meantime would be lost.
            await context.FlushDeltasAsync(cancellationToken).ConfigureAwait(false);
            string lastPushed = await store.GetLastPushedDeltaAsync(context.Identity, cancellationToken).ConfigureAwait(false);
            if ((await store.GetDeltasByIdentityAsync(lastPushed, context.Identity, cancellationToken).ConfigureAwait(false)).Any())
                return new SyncInitializeResult { Message = "The app changed data in the meantime, so nothing was replaced. Try again." };

            string backup = path + ".before-snapshot";
            context.ChangeTracker.Clear();
            await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                SqliteFiles.Delete(backup);
                using (var target = SqliteFiles.Open(backup))
                    data.BackupDatabase(target);
                // Replaces the content in one transaction, so the app closing here leaves the old or the new database. The new one
                // says itself from which index on it continues.
                using (var source = SqliteFiles.Open(download))
                    source.BackupDatabase(data);
            }
            finally
            {
                await context.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
            await store.SetLastProcessedDeltaAsync(info.Index, context.Identity, cancellationToken).ConfigureAwait(false);
            SqliteFiles.Delete(download);

            var rest = await context.PullAsync(cancellationToken).ConfigureAwait(false);
            var result = Pulled(rest, info);
            if (rest.Success)
                SqliteFiles.Delete(backup);
            else
                result.BackupPath = backup;
            return result;
        }

        private static SyncInitializeResult Pulled(FetchOperationResponse response, SyncSnapshotInfo snapshot)
            => new SyncInitializeResult { Success = response.Success, Message = response.Message, Snapshot = snapshot, UpdateRequired = response.UpdateRequired, AccessDenied = response.AccessDenied };

        private static async Task<string> DownloadAsync(ISyncSnapshotClient client, string identity, SyncSnapshotInfo info, string path, string serverPublicKey, CancellationToken cancellationToken)
        {
            if (serverPublicKey != null && (info.Signature == null || !SyncSigner.Verify(info.GetSignedContent(), info.Signature, serverPublicKey)))
                throw new InvalidOperationException("The snapshot is not signed by the server, so it was not used.");
            string file = $"{path}.snapshot-{(Guid.TryParseExact(info.Id, "N", out _) ? info.Id : throw new InvalidOperationException("The snapshot has no valid id."))}";
            // What is left of an older snapshot is of no use.
            foreach (var old in Directory.GetFiles(Path.GetDirectoryName(path), Path.GetFileName(path) + ".snapshot-*"))
                if (old != file)
                    File.Delete(old);
            for (int attempt = 0; ; attempt++)
            {
                // Goes on where the last download stopped.
                await using (var target = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 81920, true))
                {
                    if (target.Length > info.Size)
                        target.SetLength(0);
                    target.Position = target.Length;
                    if (target.Length < info.Size)
                        await client.DownloadSnapshotAsync(identity, info.Id, target.Length, target, cancellationToken).ConfigureAwait(false);
                }
                if (new FileInfo(file).Length == info.Size && await SyncSnapshotInfo.ComputeSha256Async(file, cancellationToken).ConfigureAwait(false) == info.Sha256)
                {
                    using var connection = SqliteFiles.Open(file);
                    SqliteFiles.Check(connection, "The downloaded snapshot");
                    return file;
                }
                File.Delete(file);
                if (attempt == 1)
                    throw new InvalidOperationException("The downloaded snapshot does not match its checksum.");
            }
        }
    }
}
