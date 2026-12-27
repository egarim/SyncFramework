using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;

namespace BIT.Data.Sync.EfCore
{
    /// <summary>
    /// The table of the data database where a delta waits, written in the same transaction as the change it describes, until
    /// it is moved to its delta store.
    /// </summary>
    internal sealed class DeltaOutboxTable
    {
        public const string Name = "BitSyncOutbox";
        private const string Columns = "DeltaId, Ordinal, Route, Identity, DateTicks, Epoch, Operation";

        private readonly Func<string, string> quote;
        private readonly string createSql;

        private DeltaOutboxTable(Func<string, string> quote, string createPrefix, string text, string bigint, string real, string blob, bool createEndsTransaction)
        {
            this.quote = quote;
            CreateEndsTransaction = createEndsTransaction;
            createSql = $"{createPrefix} {quote(Name)} ({quote("DeltaId")} {text} NOT NULL PRIMARY KEY, {quote("Ordinal")} {bigint} NOT NULL, {quote("Route")} {text} NOT NULL, " +
                $"{quote("Identity")} {text} NOT NULL, {quote("DateTicks")} {bigint} NOT NULL, {quote("Epoch")} {real} NOT NULL, {quote("Operation")} {blob} NOT NULL)";
        }

        /// <summary>True when creating a table commits the current transaction, as MySQL does.</summary>
        public bool CreateEndsTransaction { get; }

        /// <summary>The table for a database engine alias (see IUpdaterAliasService), or null for an unknown engine.</summary>
        public static DeltaOutboxTable For(string engine)
        {
            switch (engine)
            {
                case "Sqlite":
                    return new DeltaOutboxTable(n => $"\"{n}\"", "CREATE TABLE IF NOT EXISTS", "TEXT", "INTEGER", "REAL", "BLOB", false);
                case "Postgres":
                    return new DeltaOutboxTable(n => $"\"{n}\"", "CREATE TABLE IF NOT EXISTS", "varchar(128)", "bigint", "double precision", "bytea", false);
                case "SqlServer":
                    return new DeltaOutboxTable(n => $"[{n}]", $"IF OBJECT_ID(N'[{Name}]') IS NULL CREATE TABLE", "nvarchar(128)", "bigint", "float", "varbinary(max)", false);
                case "MySqlOfficial":
                case "MySqlPomelo":
                    return new DeltaOutboxTable(n => $"`{n}`", "CREATE TABLE IF NOT EXISTS", "varchar(128)", "bigint", "double", "longblob", true);
                default:
                    return null;
            }
        }

        public void Create(DbConnection connection, DbTransaction transaction)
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

        public void Add(DbConnection connection, DbTransaction transaction, string route, IDelta delta)
        {
            // The next ordinal is read by the same statement; two transactions can get the same one only when neither saw the other's change.
            Execute(connection, transaction,
                $"INSERT INTO {quote(Name)} ({ColumnList}) SELECT @id, COALESCE(MAX({quote("Ordinal")}), 0) + 1, @route, @identity, @ticks, @epoch, @operation FROM {quote(Name)}",
                ("@id", delta.DeltaId), ("@route", route ?? ""), ("@identity", delta.Identity ?? ""), ("@ticks", delta.Date.Ticks), ("@epoch", delta.Epoch), ("@operation", delta.Operation));
        }

        public List<(string Route, Delta Delta)> Read(DbConnection connection, string identity)
        {
            var result = new List<(string, Delta)>();
            using var command = Command(connection, null,
                $"SELECT {ColumnList} FROM {quote(Name)} WHERE {quote("Identity")} = @identity ORDER BY {quote("Ordinal")}, {quote("Epoch")}", ("@identity", identity ?? ""));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                result.Add((reader.GetString(2), new Delta(reader.GetString(3), (byte[])reader.GetValue(6))
                {
                    DeltaId = reader.GetString(0),
                    Index = "-1",
                    Date = new DateTime(reader.GetInt64(4), DateTimeKind.Utc),
                    Epoch = reader.GetDouble(5)
                }));
            }
            return result;
        }

        public void Remove(DbConnection connection, string deltaId)
            => Execute(connection, null, $"DELETE FROM {quote(Name)} WHERE {quote("DeltaId")} = @id", ("@id", deltaId));

        private string ColumnList => string.Join(", ", Array.ConvertAll(Columns.Split(new[] { ", " }, StringSplitOptions.None), c => quote(c)));

        private static void Execute(DbConnection connection, DbTransaction transaction, string sql, params (string Name, object Value)[] parameters)
        {
            using var command = Command(connection, transaction, sql, parameters);
            command.ExecuteNonQuery();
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
