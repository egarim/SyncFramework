using BIT.Data.Sync.Client;
using BIT.Data.Sync.EfCore.SQLite;
using BIT.Data.Sync.Imp;
using BIT.Data.Sync.Server;
using BIT.EfCore.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.EfCore.Sqlite
{
    /// <summary>
    /// Keeps a SQLite database with the result of every delta of a node, and publishes copies of it for devices to start from.
    /// Each run applies only the deltas since the last one.
    /// </summary>
    public sealed class SqliteSnapshotBuilder : ISyncSnapshotBuilder
    {
        private const string Identity = "(snapshot)";
        private readonly SyncServerNode node;
        private readonly string workFolder;
        private readonly Func<DbContextOptions, IServiceProvider, SyncFrameworkDbContext> newContext;
        private readonly string schemaVersion;
        private readonly SyncSigner signer;
        private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);

        /// <param name="node">The server node, with its Snapshots set</param>
        /// <param name="workFolder">A folder for the database that the builder keeps between runs, one for each node</param>
        /// <param name="newContext">Creates the data context of the app with these options and services: (options, services) => new AppDbContext(options, services)</param>
        /// <param name="schemaVersion">The version of the app's schema, as in AddRowChangeDeltas</param>
        /// <param name="signer">Signs the snapshots, or null</param>
        public SqliteSnapshotBuilder(SyncServerNode node, string workFolder, Func<DbContextOptions, IServiceProvider, SyncFrameworkDbContext> newContext, string schemaVersion = null, SyncSigner signer = null)
        {
            this.node = node ?? throw new ArgumentNullException(nameof(node));
            if (node.Snapshots == null)
                throw new ArgumentException("Set the Snapshots of the node first, for example to a FileSyncSnapshotStore.", nameof(node));
            this.workFolder = workFolder ?? throw new ArgumentNullException(nameof(workFolder));
            this.newContext = newContext ?? throw new ArgumentNullException(nameof(newContext));
            this.schemaVersion = schemaVersion;
            this.signer = signer;
        }

        private string DataPath => Path.Combine(workFolder, "work.db");
        private string PositionPath => Path.Combine(workFolder, "work-position.db");

        /// <summary>
        /// Applies the new deltas and publishes a snapshot. Without new deltas it returns the snapshot that is there.
        /// </summary>
        /// <param name="rebuild">Throws the database of the builder away and starts again from the first delta, or from the last snapshot when the first deltas are gone</param>
        /// <param name="cancellationToken">A cancellation token</param>
        /// <exception cref="InvalidOperationException">A delta cannot be applied to SQLite; the message says why. The last snapshot stays.</exception>
        public async Task<SyncSnapshotInfo> BuildAsync(bool rebuild = false, CancellationToken cancellationToken = default)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                Directory.CreateDirectory(workFolder);
                var latest = await node.Snapshots.GetLatestAsync(cancellationToken).ConfigureAwait(false);
                if (rebuild)
                {
                    SqliteFiles.Delete(DataPath);
                    SqliteFiles.Delete(PositionPath);
                }
                bool purged = node.Coordinator != null && !string.IsNullOrEmpty(await node.Coordinator.GetPurgedIndexAsync(cancellationToken).ConfigureAwait(false));
                if (!File.Exists(DataPath) && latest != null && (purged || !rebuild))
                    await ContinueFromAsync(latest, cancellationToken).ConfigureAwait(false);

                using var services = NewServices();
                string index;
                using (var context = NewContext(services))
                {
                    await context.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
                    index = await context.DeltaStore.GetLastProcessedDeltaAsync(Identity, cancellationToken).ConfigureAwait(false);
                    var deltas = (await node.DeltaStore.GetDeltasAsync(index, cancellationToken).ConfigureAwait(false)).ToList();
                    if (deltas.Count == 0 && latest != null && latest.Index == index && latest.SchemaVersion == schemaVersion && !rebuild)
                        return latest;
                    foreach (var part in deltas.Chunk(500))
                    {
                        try
                        {
                            await context.DeltaProcessor.ProcessDeltasAsync(part, cancellationToken).ConfigureAwait(false);
                        }
                        catch (DeltaProcessingException ex)
                        {
                            throw new InvalidOperationException($"The snapshot stops before delta {ex.Delta.Index}, which cannot be applied to SQLite: {ex.InnerException?.Message ?? ex.Message} Deltas in SQL need the commands of SQLite: register SqliteDeltaGenerator on every device, or use row changes.", ex);
                        }
                        index = part[part.Length - 1].Index;
                        await context.DeltaStore.SetLastProcessedDeltaAsync(index, Identity, cancellationToken).ConfigureAwait(false);
                    }
                }
                return await PublishAsync(index, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task ContinueFromAsync(SyncSnapshotInfo latest, CancellationToken cancellationToken)
        {
            await using (var source = await node.Snapshots.OpenAsync(latest.Id, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("The first deltas are gone and so is the last snapshot, so there is nothing to build from."))
            await using (var target = File.Create(DataPath))
                await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            using var services = NewServices();
            using var context = NewContext(services);
            await context.DeltaStore.SetLastProcessedDeltaAsync(latest.Index, Identity, cancellationToken).ConfigureAwait(false);
        }

        private async Task<SyncSnapshotInfo> PublishAsync(string index, CancellationToken cancellationToken)
        {
            string copy = Path.Combine(workFolder, "publish.db");
            SqliteFiles.Delete(copy);
            SqliteFiles.Execute(DataPath, "VACUUM INTO $copy", ("$copy", copy));
            using (var connection = SqliteFiles.Open(copy))
            {
                // A device starts with an empty outbox, and needs only one line instead of every delta that was applied.
                if (SqliteFiles.HasTable(connection, "BitSyncOutbox"))
                    SqliteFiles.Execute(connection, "DELETE FROM BitSyncOutbox");
                SqliteFiles.Execute(connection, "CREATE TABLE IF NOT EXISTS BitSyncAppliedDeltas (DeltaId TEXT NOT NULL PRIMARY KEY, DeltaIndex TEXT NULL)");
                SqliteFiles.Execute(connection, "DELETE FROM BitSyncAppliedDeltas");
                SqliteFiles.Execute(connection, "INSERT INTO BitSyncAppliedDeltas (DeltaId, DeltaIndex) VALUES ('(snapshot)', $index)", ("$index", index));
                SqliteFiles.Execute(connection, "VACUUM");
                SqliteFiles.Execute(connection, "PRAGMA journal_mode = DELETE");
                SqliteFiles.Check(connection, "The snapshot");
            }
            var info = new SyncSnapshotInfo
            {
                Id = Guid.NewGuid().ToString("N"),
                NodeId = node.NodeId,
                Index = index,
                SchemaVersion = schemaVersion,
                CreatedUtc = DateTime.UtcNow,
                Size = new FileInfo(copy).Length,
                Sha256 = await SyncSnapshotInfo.ComputeSha256Async(copy, cancellationToken).ConfigureAwait(false)
            };
            info.Signature = signer?.Sign(info.GetSignedContent());
            await node.Snapshots.PublishAsync(info, copy, cancellationToken).ConfigureAwait(false);
            return info;
        }

        private ServiceProvider NewServices()
        {
            var services = new ServiceCollection();
            // It only reads deltas, so it has nobody to talk to.
            services.AddEfSynchronization(o => o.UseSqlite(SqliteFiles.ConnectionString(PositionPath)), new NoClient(), Identity, new SqliteDeltaGenerator());
            services.AddEntityFrameworkSqlite();
            services.AddSingleton(typeof(ISequencePrefixStrategy), new YearSequencePrefixStrategy());
            services.AddSingleton(typeof(ISequenceService), typeof(EfSequenceService));
            services.AddRowChangeDeltas(schemaVersion);
            return services.BuildServiceProvider();
        }

        private SyncFrameworkDbContext NewContext(IServiceProvider services)
        {
            var context = newContext(new DbContextOptionsBuilder().UseSqlite(SqliteFiles.ConnectionString(DataPath)).Options, services);
            context.EnableDeltaTracking = false;
            // The delta store is set when the context is configured, which happens on first use.
            _ = context.Model;
            return context;
        }

        private sealed class NoClient : ISyncFrameworkClient
        {
            public Task<FetchOperationResponse> FetchAsync(string startIndex, string identity, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<PushOperationResponse> PushAsync(IEnumerable<IDelta> Deltas, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<FetchOperationResponse> HandShake(CancellationToken cancellationToken) => throw new NotSupportedException();
        }
    }

    internal static class SqliteFiles
    {
        // Without the pool, so files are free when a connection closes.
        public static string ConnectionString(string path) => new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();

        public static SqliteConnection Open(string path)
        {
            var connection = new SqliteConnection(ConnectionString(path));
            connection.Open();
            return connection;
        }

        public static void Delete(string path)
        {
            foreach (var file in new[] { path, path + "-journal", path + "-wal", path + "-shm" })
                File.Delete(file);
        }

        public static void Execute(string path, string sql, params (string Name, object Value)[] parameters)
        {
            using var connection = Open(path);
            Execute(connection, sql, parameters);
        }

        public static object Execute(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters)
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            return command.ExecuteScalar();
        }

        public static bool HasTable(SqliteConnection connection, string name)
            => Convert.ToInt64(Execute(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name", ("$name", name))) > 0;

        public static void Check(SqliteConnection connection, string what)
        {
            if (Execute(connection, "PRAGMA integrity_check") as string != "ok")
                throw new InvalidOperationException($"{what} is damaged.");
            if (Execute(connection, "PRAGMA foreign_key_check") != null)
                throw new InvalidOperationException($"{what} has rows that point to rows that do not exist.");
        }
    }
}
