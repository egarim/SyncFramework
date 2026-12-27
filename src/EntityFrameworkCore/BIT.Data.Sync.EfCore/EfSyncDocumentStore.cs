using BIT.Data.Sync.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.EfCore.Sync
{
    /// <summary>
    /// Keeps what a server node remembers about rows, conflicts and devices in the table BitSyncDocuments, next to its deltas.
    /// The table is created on first use, also in a database that exists.
    /// </summary>
    public sealed class EfSyncDocumentStore : ISyncDocumentStore
    {
        private const string TableName = "BitSyncDocuments";
        private static long lastOrder;

        private readonly Func<DeltaDbContext> contextFactory;
        private readonly SemaphoreSlim createGate = new SemaphoreSlim(1, 1);
        private Dialect dialect;

        public EfSyncDocumentStore(Func<DeltaDbContext> contextFactory)
        {
            this.contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
        }

        /// <param name="template">A context whose options are used for new contexts. It is not kept.</param>
        public EfSyncDocumentStore(DeltaDbContext template) : this(DeltaDbContextFactory.FromTemplate(template))
        {
        }

        private sealed class Dialect
        {
            public Func<string, string> Quote;
            public string Create;
            public string CreateIndex;

            public string Table => Quote(TableName);

            public static Dialect For(string provider)
            {
                Dialect New(char open, char close, string text, string json, string bigint)
                {
                    string Quote(string name) => open + name + close;
                    string Column(string name, int length) => $"{Quote(name)} {string.Format(text, length)} NOT NULL";
                    return new Dialect
                    {
                        Quote = Quote,
                        Create = $"CREATE TABLE {Quote(TableName)} ({Column("Kind", 16)}, {Column("DocKey", 128)}, {Column("Status", 64)}, {Quote("Json")} {json} NOT NULL, {Quote("Written")} {bigint} NOT NULL, PRIMARY KEY ({Quote("Kind")}, {Quote("DocKey")}))",
                        CreateIndex = $"CREATE INDEX {Quote("IX_BitSyncDocuments_Status")} ON {Quote(TableName)} ({Quote("Kind")}, {Quote("Status")}, {Quote("Written")})"
                    };
                }
                if (provider.Contains("Sqlite"))
                    return New('"', '"', "TEXT", "TEXT", "INTEGER");
                if (provider.Contains("PostgreSQL"))
                    return New('"', '"', "varchar({0})", "text", "bigint");
                if (provider.Contains("SqlServer"))
                    return New('[', ']', "nvarchar({0})", "nvarchar(max)", "bigint");
                if (provider.Contains("MySql"))
                    return New('`', '`', "varchar({0})", "longtext", "bigint");
                throw new NotSupportedException($"The provider '{provider}' has no document store. Implement ISyncDocumentStore for it, or use MemorySyncDocumentStore for tests.");
            }
        }

        public async Task<string> ReadAsync(string kind, string key, CancellationToken cancellationToken)
        {
            await using var context = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = Command(context.Database.GetDbConnection(), null, $"SELECT {Q("Json")} FROM {dialect.Table} WHERE {Q("Kind")} = @kind AND {Q("DocKey")} = @key", ("@kind", kind), ("@key", key));
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }

        public async Task<IReadOnlyList<SyncDocument>> ListAsync(string kind, string status, int limit, CancellationToken cancellationToken)
        {
            await using var context = await OpenAsync(cancellationToken).ConfigureAwait(false);
            string sql = $"SELECT {Q("DocKey")}, {Q("Status")}, {Q("Json")} FROM {dialect.Table} WHERE {Q("Kind")} = @kind{(status == null ? "" : $" AND {Q("Status")} = @status")} ORDER BY {Q("Written")} DESC";
            var parameters = new List<(string, object)> { ("@kind", kind) };
            if (status != null)
                parameters.Add(("@status", status));
            await using var command = Command(context.Database.GetDbConnection(), null, sql, parameters.ToArray());
            var result = new List<SyncDocument>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (result.Count < limit && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                result.Add(new SyncDocument { Kind = kind, Key = reader.GetString(0), Status = reader.GetString(1), Json = reader.GetString(2) });
            return result;
        }

        public async Task WriteAsync(IReadOnlyCollection<SyncDocument> documents, CancellationToken cancellationToken)
        {
            await using var context = await OpenAsync(cancellationToken).ConfigureAwait(false);
            var connection = context.Database.GetDbConnection();
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            foreach (var document in documents)
            {
                await using (var delete = Command(connection, transaction, $"DELETE FROM {dialect.Table} WHERE {Q("Kind")} = @kind AND {Q("DocKey")} = @key", ("@kind", document.Kind), ("@key", document.Key)))
                    await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                if (document.Json == null)
                    continue;
                await using var insert = Command(connection, transaction,
                    $"INSERT INTO {dialect.Table} ({Q("Kind")}, {Q("DocKey")}, {Q("Status")}, {Q("Json")}, {Q("Written")}) VALUES (@kind, @key, @status, @json, @written)",
                    ("@kind", document.Kind), ("@key", document.Key), ("@status", document.Status ?? ""), ("@json", document.Json), ("@written", NextOrder()));
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        // Rises also when two documents are written in the same tick.
        private static long NextOrder()
        {
            while (true)
            {
                long last = Interlocked.Read(ref lastOrder);
                long next = Math.Max(last + 1, DateTime.UtcNow.Ticks);
                if (Interlocked.CompareExchange(ref lastOrder, next, last) == last)
                    return next;
            }
        }

        private string Q(string name) => dialect.Quote(name);

        private async Task<DeltaDbContext> OpenAsync(CancellationToken cancellationToken)
        {
            var context = contextFactory();
            try
            {
                if (dialect == null)
                    await CreateAsync(context, cancellationToken).ConfigureAwait(false);
                await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                return context;
            }
            catch
            {
                await context.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private async Task CreateAsync(DeltaDbContext context, CancellationToken cancellationToken)
        {
            await createGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (dialect != null)
                    return;
                var created = Dialect.For(context.Database.ProviderName ?? "");
                // The delta tables first: EnsureCreated does nothing in a database that has any table.
                await context.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
                await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var connection = context.Database.GetDbConnection();
                    if (!await ExistsAsync(connection, created, cancellationToken).ConfigureAwait(false))
                    {
                        try
                        {
                            foreach (var sql in new[] { created.Create, created.CreateIndex })
                            {
                                await using var command = Command(connection, null, sql);
                                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                            }
                        }
                        catch (DbException)
                        {
                            // Another process can have created it at the same moment.
                            if (!await ExistsAsync(connection, created, cancellationToken).ConfigureAwait(false))
                                throw;
                        }
                    }
                }
                finally
                {
                    await context.Database.CloseConnectionAsync().ConfigureAwait(false);
                }
                dialect = created;
            }
            finally
            {
                createGate.Release();
            }
        }

        private static async Task<bool> ExistsAsync(DbConnection connection, Dialect dialect, CancellationToken cancellationToken)
        {
            try
            {
                await using var command = Command(connection, null, $"SELECT COUNT(*) FROM {dialect.Table} WHERE 1 = 0");
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (DbException)
            {
                return false;
            }
        }

        private static DbCommand Command(DbConnection connection, DbTransaction transaction, string sql, params (string Name, object Value)[] parameters)
        {
            var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Transaction = transaction;
            foreach (var (name, value) in parameters)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }
            return command;
        }
    }
}
