using BIT.Data.Sync.EfCore.Data;
using BIT.Data.Sync.EventArgs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.EfCore
{
    public class EfDeltaProcessor : DeltaProcessorBase
    {
        string CurrentDbEngine;

        string connectionString;
        DbContext _dBContext;
        DbProviderFactory factory;
        public EfDeltaProcessor(DbContext dBContext,ISequenceService sequenceService):base(sequenceService)
        {
            _dBContext = dBContext;
        }
        public EfDeltaProcessor(string connectionstring, string DbEngineAlias, string ProviderInvariantName, ISequenceService sequenceService) : base(sequenceService)
        {

            this.CurrentDbEngine = DbEngineAlias;
            this.connectionString = connectionstring;

            try
            {
                factory = DbProviderFactories.GetFactory(ProviderInvariantName);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.Message);
                throw new Exception("There was a problem creating the database connection using DbProviderFactories.GetFactory. Please your make sure the DbProviderFactory for your database is registered https://docs.microsoft.com/en-us/dotnet/api/system.data.common.dbproviderfactories.registerfactory?view=net-5.0", ex);
            }
            //TODO check provider registration later

            //DbProviderFactories.RegisterFactory("Microsoft.Data.SqlClient", SqlClientFactory.Instance);
        }
        protected virtual IDbCommand CreateDbCommand(string CommandDbEngine, IDelta delta, IDbConnection dbConnection, ModificationCommandData modificationCommandData)
        {
            IDbCommand dbCommand = dbConnection.CreateCommand();
          
            var CurrentCommand = modificationCommandData.SqlCommandTexts.FirstOrDefault(c => c.DbEngine == CommandDbEngine);
            if (CurrentCommand == null)
            {
                throw new Exception($"the delta({delta.Index}-{delta.Identity}-{delta.Epoch}) does not contain information for current database  using the updater type:{CommandDbEngine}");
            }
            dbCommand.CommandText = CurrentCommand.Command;
            SetParameters(modificationCommandData, dbCommand);

            return dbCommand;
        }

        protected virtual void SetParameters(ModificationCommandData modificationCommandData, IDbCommand dbCommand)
        {
            foreach (Parameters ModificationCommandParameter in modificationCommandData.parameters)
            {

                IDbDataParameter DbCommandParameter = dbCommand.CreateParameter();

                DbCommandParameter.ParameterName = ModificationCommandParameter.Name;
                if (ModificationCommandParameter.Value == null)
                {

                    DbCommandParameter.Value = DBNull.Value;
                    // SQL Server takes a null without a type for text, which it does not store in a binary column.
                    if (ModificationCommandParameter.CrlType == "System.Byte[]")
                        DbCommandParameter.DbType = DbType.Binary;
                }
                else
                {
                    Debug.WriteLine("Before casting");
                    Debug.WriteLine($"ParameterName:{DbCommandParameter.ParameterName}--Value:{ModificationCommandParameter.Value}--GetType:{ModificationCommandParameter.Value.GetType()}--DbType:{ModificationCommandParameter.DbType}");
                    if ((ModificationCommandParameter.DbType == DbType.Guid) || (ModificationCommandParameter.CrlType == "System.Guid"))
                    {
                        DbCommandParameter.Value = Guid.Parse(ModificationCommandParameter.Value.ToString());
                    }
                    else
                    {
                        DbCommandParameter.Value = FromPayload(ModificationCommandParameter.Value, ModificationCommandParameter.CrlType);
                    }
                    Debug.WriteLine("After casting");
                    Debug.WriteLine($"ParameterName:{DbCommandParameter.ParameterName}--Value:{DbCommandParameter.Value}--GetType:{DbCommandParameter.Value.GetType()}--DbType:{DbCommandParameter.DbType}");

                }

                dbCommand.Parameters.Add(DbCommandParameter);
            }
        }

        /// <summary>
        /// Format 1 is written by DataContractJsonSerializer, which turns some types into others: a date into the text
        /// "/Date(milliseconds+offset)/", binary data into a list of numbers. Turns them back into the type of the parameter.
        /// </summary>
        private static object FromPayload(object value, string clrType)
        {
            var c = System.Globalization.CultureInfo.InvariantCulture;
            switch (clrType)
            {
                case "System.DateTime" when value is string text && text.StartsWith("/Date(", StringComparison.Ordinal):
                    string content = text.Substring(6, text.IndexOf(')') - 6);
                    // The sign of the offset; a sign at the start belongs to the milliseconds.
                    int sign = content.LastIndexOfAny(new[] { '+', '-' });
                    var utc = DateTime.UnixEpoch.AddMilliseconds(long.Parse(sign > 0 ? content.Substring(0, sign) : content, c));
                    if (sign <= 0)
                        return utc;
                    int offset = int.Parse(content.Substring(sign + 1), c);
                    var difference = new TimeSpan(offset / 100, offset % 100, 0);
                    return DateTime.SpecifyKind(content[sign] == '-' ? utc - difference : utc + difference, DateTimeKind.Unspecified);
                case "System.Byte[]" when value is System.Collections.IEnumerable items && !(value is byte[]) && !(value is string):
                    return items.Cast<object>().Select(item => Convert.ToByte(item, c)).ToArray();
                case "System.TimeSpan" when value is string text:
                    return System.Xml.XmlConvert.ToTimeSpan(text);
                case "System.Decimal" when !(value is decimal):
                    return Convert.ToDecimal(value, c);
                case "System.Double" when !(value is double):
                    return Convert.ToDouble(value, c);
                case "System.Single" when !(value is float):
                    return Convert.ToSingle(value, c);
                default:
                    return value;
            }
        }

        protected virtual IDbConnection GetConnection(string ConnectionString)
        {
            //HACK https://docs.microsoft.com/en-us/dotnet/framework/data/adonet/obtaining-a-dbproviderfactory

            // Assume failure.
            DbConnection connection = null;

            // Create the DbProviderFactory and DbConnection.
            if (ConnectionString != null)
            {
                try
                {

                    connection = factory.CreateConnection();
                    connection.ConnectionString = ConnectionString;
                }
                catch (Exception ex)
                {
                    // Set the connection to null if it was created.
                    if (connection != null)
                    {
                        connection = null;
                    }
                    Debug.WriteLine(ex.Message);
                    throw new Exception("There was a problem creating the database connection using DbProviderFactories.GetFactory. Please your make sure the DbProviderFactory for your database is registered https://docs.microsoft.com/en-us/dotnet/api/system.data.common.dbproviderfactories.registerfactory?view=net-5.0", ex);
                }
            }
            // Return the connection.
            return connection;
        }
        private bool appliedTableReady;

        /// <summary>
        /// True (the default) to remember the applied deltas in the table BitSyncAppliedDeltas of the data database, created when
        /// it is missing, so an interrupted pull continues without applying a delta twice. Turn it off when the database user may
        /// not create tables.
        /// </summary>
        public bool TrackAppliedDeltas { get; set; } = true;

        /// <summary>
        /// Applies the deltas in order, each in a transaction of its own: a delta is applied completely or not at all.
        /// Inside a transaction opened by the caller everything belongs to that transaction instead.
        /// </summary>
        /// <exception cref="DeltaProcessingException">A delta could not be applied; the deltas before it were.</exception>
        public override async Task ProcessDeltasAsync(IEnumerable<IDelta> Deltas, CancellationToken cancellationToken)
        {
            if (_dBContext == null)
            {
                using IDbConnection ownConnection = GetConnection(connectionString);
                ownConnection.Open();
                await ProcessDeltasAsync(ownConnection, null, Deltas, cancellationToken).ConfigureAwait(false);
                return;
            }

            var serviceProvider = _dBContext as IInfrastructure<IServiceProvider>;
            var updateSqlGenerator = serviceProvider.GetService<IUpdateSqlGenerator>();
            var updaterAliasService = serviceProvider.GetService<IUpdaterAliasService>() as IUpdaterAliasService;
            this.CurrentDbEngine = updaterAliasService.GetAlias(updateSqlGenerator.GetType().FullName);
            Debug.WriteLine($"CurrentDbEngine:{CurrentDbEngine}");

            await _dBContext.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await ProcessDeltasAsync(_dBContext.Database.GetDbConnection(), _dBContext.Database.CurrentTransaction?.GetDbTransaction(), Deltas, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await _dBContext.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }

        private async Task ProcessDeltasAsync(IDbConnection connection, IDbTransaction callerTransaction, IEnumerable<IDelta> deltas, CancellationToken cancellationToken)
        {
            bool callerOwnsTransaction = callerTransaction != null || System.Transactions.Transaction.Current != null;
            var appliedDeltas = GetAppliedDeltasTable(connection, callerTransaction, callerOwnsTransaction);

            // A database that started from a snapshot has everything up to its index.
            string snapshotIndex = appliedDeltas?.FindSnapshotIndex(connection, callerTransaction);
            foreach (IDelta delta in deltas)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (snapshotIndex != null && delta.Index != null && string.CompareOrdinal(delta.Index, snapshotIndex) <= 0)
                    continue;
                var processingDeltaEventArgs = new ProcessingDeltaEventArgs(delta);

                // Raise the event
                OnProcessingDelta(processingDeltaEventArgs);

                // Check if the event handling should be canceled
                if (processingDeltaEventArgs.CustomHandled)
                {
                    OnProcessedDelta(new ProcessedDeltaEventArgs(delta, true));
                    continue;
                }

                bool track = appliedDeltas != null && !string.IsNullOrEmpty(delta.DeltaId);
                if (track && appliedDeltas.Contains(connection, callerTransaction, delta))
                    continue;

                using (var ownTransaction = callerOwnsTransaction ? null : connection.BeginTransaction())
                {
                    string currentCommand = null;
                    try
                    {
                        var transaction = ownTransaction ?? callerTransaction;
                        if (track)
                            appliedDeltas.Add(connection, transaction, delta);

                        foreach (var command in CreateCommands(connection, delta))
                        {
                            using IDbCommand dbCommand = command;
                            dbCommand.Transaction = transaction;
                            currentCommand = dbCommand.CommandText;
                            Debug.WriteLine($"Command:{currentCommand}--{delta.Identity}");
                            if (await ExecuteAsync(dbCommand, cancellationToken).ConfigureAwait(false) != 0)
                                continue;

                            var notFound = new DeltaProblemEventArgs(delta, DeltaProblemReason.RowNotFound, currentCommand, null, DeltaProblemAction.Continue);
                            OnDeltaProblem(notFound);
                            if (notFound.Action == DeltaProblemAction.Stop)
                                throw new DeltaProcessingException(delta, $"no row matches the command: {currentCommand}");
                        }
                        ownTransaction?.Commit();
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException) && !(ex is DeltaProcessingException))
                    {
                        TryRollback(ownTransaction);
                        var error = new DeltaProblemEventArgs(delta, DeltaProblemReason.Error, currentCommand, ex, DeltaProblemAction.Stop);
                        OnDeltaProblem(error);
                        // The caller's transaction may be unusable now, so only the caller can go on from here.
                        if (error.Action == DeltaProblemAction.Stop || callerOwnsTransaction)
                            throw new DeltaProcessingException(delta, ex.Message, ex);
                        continue;
                    }
                }
                OnProcessedDelta(new ProcessedDeltaEventArgs(delta, false));
            }
        }

        private ModelRowChangeCommands rowChangeCommands;

        // The commands of a delta, created one at a time so each can be disposed after it ran.
        private IEnumerable<IDbCommand> CreateCommands(IDbConnection connection, IDelta delta)
        {
            var data = this.Decompress(delta.Operation);
            if (DeltaPayload.TryRead(data, out var payload))
            {
                if (_dBContext == null)
                    throw new InvalidOperationException("Row changes can only be applied by a processor that was created with a DbContext, because its model says which tables and columns exist.");
                rowChangeCommands ??= new ModelRowChangeCommands(_dBContext);
                foreach (var change in payload.Changes)
                {
                    foreach (var command in rowChangeCommands.CreateAll((DbConnection)connection, change))
                        yield return command;
                }
                yield break;
            }

            if ((_dBContext as BIT.EfCore.Sync.SyncFrameworkDbContext)?.DeltaOptions.AcceptSqlDeltas == false)
                throw new InvalidOperationException("It is in format 1, which carries SQL text, and this database accepts only row changes.");
            var modificationsData = this.DeSerialize<List<ModificationCommandData>>(data);
            if (System.Diagnostics.Debugger.IsAttached)
            {
                WriteModificationsDataToDebugConsole(modificationsData);
            }
            foreach (ModificationCommandData modificationCommandData in modificationsData)
                yield return CreateDbCommand(CurrentDbEngine, delta, connection, modificationCommandData);
        }

        private AppliedDeltasTable GetAppliedDeltasTable(IDbConnection connection, IDbTransaction callerTransaction, bool callerOwnsTransaction)
        {
            var table = TrackAppliedDeltas ? AppliedDeltasTable.For(CurrentDbEngine) : null;
            if (table == null || appliedTableReady)
                return table;
            // Creating the table here would commit the caller's transaction.
            if (callerOwnsTransaction && table.CreateEndsTransaction)
                return null;
            table.Create(connection, callerTransaction);
            // A rollback by the caller removes the table again, so look again next time.
            appliedTableReady = !callerOwnsTransaction;
            return table;
        }

        private static void TryRollback(IDbTransaction transaction)
        {
            try
            {
                transaction?.Rollback();
            }
            catch (Exception ex)
            {
                // The original error matters more; a broken connection rolls back on its own.
                Debug.WriteLine($"Rollback failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Runs a command and returns how many rows it changed, or -1 when that is not known or does not matter (inserts).
        /// EF Core reports the rows of an update or delete in a way of its own per provider: one result row per changed row
        /// (SQLite, SQL Server), a ROW_COUNT() value (MySQL) or the count of the command itself (PostgreSQL).
        /// </summary>
        private static async Task<long> ExecuteAsync(IDbCommand command, CancellationToken cancellationToken)
        {
            string text = command.CommandText.TrimStart();
            bool changesRows = text.StartsWith("UPDATE ", StringComparison.OrdinalIgnoreCase) || text.StartsWith("DELETE ", StringComparison.OrdinalIgnoreCase);
            if (!(command is DbCommand dbCommand))
            {
                int affected = command.ExecuteNonQuery();
                return changesRows ? affected : -1;
            }
            if (!changesRows)
            {
                await dbCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return -1;
            }

            bool returnsCount = text.IndexOf("SELECT ROW_COUNT()", StringComparison.OrdinalIgnoreCase) >= 0;
            bool hasResult = false;
            long rows = 0;
            DbDataReader reader = await dbCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                do
                {
                    if (reader.FieldCount == 0)
                        continue;
                    hasResult = true;
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        rows += returnsCount ? Convert.ToInt64(reader.GetValue(0)) : 1;
                }
                while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));
            }
            return hasResult ? rows : reader.RecordsAffected;
        }

        private static void WriteModificationsDataToDebugConsole(List<ModificationCommandData> ModificationsData)
        {
            foreach (ModificationCommandData modificationCommandData in ModificationsData)
            {
                foreach (EfSqlCommandData sqlCommandText in modificationCommandData.SqlCommandTexts)
                {
                    Debug.WriteLine($"{sqlCommandText.DbEngine}-{sqlCommandText.Command}");
                }
                foreach (Parameters parameters in modificationCommandData.parameters)
                {
                    Debug.WriteLine($"{parameters.Name} : {parameters.Value}");
                }

            }
        }
    }
}