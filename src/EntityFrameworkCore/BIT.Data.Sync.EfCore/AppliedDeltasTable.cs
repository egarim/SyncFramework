using System;
using System.Data;
using System.Data.Common;

namespace BIT.Data.Sync.EfCore
{
    /// <summary>
    /// The table of the data database that remembers which deltas were applied. A delta and its row here are written in one
    /// transaction, so after an interruption a delta is never applied twice.
    /// </summary>
    internal sealed class AppliedDeltasTable
    {
        public const string Name = "BitSyncAppliedDeltas";

        private readonly string table;
        private readonly string deltaId;
        private readonly string deltaIndex;
        private readonly string createSql;

        private AppliedDeltasTable(Func<string, string> quote, string createFormat, bool createEndsTransaction)
        {
            table = quote(Name);
            deltaId = quote("DeltaId");
            deltaIndex = quote("DeltaIndex");
            createSql = string.Format(createFormat, table, deltaId, deltaIndex);
            CreateEndsTransaction = createEndsTransaction;
        }

        /// <summary>True when creating a table commits the current transaction, as MySQL does.</summary>
        public bool CreateEndsTransaction { get; }

        /// <summary>The table for a database engine alias (see IUpdaterAliasService), or null for an unknown engine.</summary>
        public static AppliedDeltasTable For(string engine)
        {
            switch (engine)
            {
                case "Sqlite":
                    return new AppliedDeltasTable(n => $"\"{n}\"", "CREATE TABLE IF NOT EXISTS {0} ({1} TEXT NOT NULL PRIMARY KEY, {2} TEXT NULL)", false);
                case "Postgres":
                    return new AppliedDeltasTable(n => $"\"{n}\"", "CREATE TABLE IF NOT EXISTS {0} ({1} varchar(128) NOT NULL PRIMARY KEY, {2} varchar(128) NULL)", false);
                case "SqlServer":
                    return new AppliedDeltasTable(n => $"[{n}]", "IF OBJECT_ID(N'{0}') IS NULL CREATE TABLE {0} ({1} nvarchar(128) NOT NULL PRIMARY KEY, {2} nvarchar(128) NULL)", false);
                case "MySqlOfficial":
                case "MySqlPomelo":
                    return new AppliedDeltasTable(n => $"`{n}`", "CREATE TABLE IF NOT EXISTS {0} ({1} varchar(128) NOT NULL PRIMARY KEY, {2} varchar(128) NULL)", true);
                default:
                    return null;
            }
        }

        public void Create(IDbConnection connection, IDbTransaction transaction)
        {
            try
            {
                Execute(connection, transaction, createSql);
            }
            catch (DbException) when (transaction == null)
            {
                // Another client created it at the same moment: PostgreSQL can report that even with IF NOT EXISTS.
                Execute(connection, null, createSql);
            }
        }

        public bool Contains(IDbConnection connection, IDbTransaction transaction, IDelta delta)
        {
            using var command = Command(connection, transaction, $"SELECT COUNT(*) FROM {table} WHERE {deltaId} = @id", ("@id", delta.DeltaId));
            return Convert.ToInt64(command.ExecuteScalar()) > 0;
        }

        /// <summary>The id of the line that says from which index on a snapshot continues.</summary>
        public const string SnapshotId = "(snapshot)";

        public string FindSnapshotIndex(IDbConnection connection, IDbTransaction transaction)
        {
            using var command = Command(connection, transaction, $"SELECT {deltaIndex} FROM {table} WHERE {deltaId} = @id", ("@id", SnapshotId));
            return command.ExecuteScalar() as string;
        }

        public void Add(IDbConnection connection, IDbTransaction transaction, IDelta delta)
        {
            using var command = Command(connection, transaction, $"INSERT INTO {table} ({deltaId}, {deltaIndex}) VALUES (@id, @index)", ("@id", delta.DeltaId), ("@index", delta.Index));
            command.ExecuteNonQuery();
        }

        private static void Execute(IDbConnection connection, IDbTransaction transaction, string sql)
        {
            using var command = Command(connection, transaction, sql);
            command.ExecuteNonQuery();
        }

        private static IDbCommand Command(IDbConnection connection, IDbTransaction transaction, string sql, params (string Name, string Value)[] parameters)
        {
            var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Transaction = transaction;
            foreach (var (name, value) in parameters)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = (object)value ?? DBNull.Value;
                command.Parameters.Add(parameter);
            }
            return command;
        }
    }
}
