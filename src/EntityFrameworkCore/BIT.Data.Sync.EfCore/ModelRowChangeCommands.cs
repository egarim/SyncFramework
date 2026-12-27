using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;

namespace BIT.Data.Sync.EfCore
{
    /// <summary>
    /// Builds the commands for row changes from the EF Core model of the receiving database. Tables and columns are looked up in
    /// the model, so a delta can only touch what the app maps; an update or delete must name exactly the primary key, so it
    /// touches one row. Values are bound as parameters with the type mapping of their column.
    /// </summary>
    internal sealed class ModelRowChangeCommands
    {
        private readonly IRelationalModel model;
        private readonly ISqlGenerationHelper sql;

        public ModelRowChangeCommands(DbContext context)
        {
            model = context.Model.GetRelationalModel();
            sql = context.GetService<ISqlGenerationHelper>();
        }

        public DbCommand Create(DbConnection connection, RowChange change)
        {
            var table = FindTable(change.Table);
            string name = sql.DelimitIdentifier(table.Name, table.Schema);
            var command = connection.CreateCommand();
            string Bind(RowColumn column) => AddParameter(command, FindColumn(table, column.Name), column.Value);
            string Quote(RowColumn column) => sql.DelimitIdentifier(FindColumn(table, column.Name).Name);

            switch (change.Operation)
            {
                case RowChangeOperation.Insert:
                    var values = change.Keys.Concat(change.Columns).ToList();
                    if (values.Count == 0)
                        throw new InvalidOperationException($"The insert into '{change.Table}' has no columns.");
                    command.CommandText = $"INSERT INTO {name} ({string.Join(", ", values.Select(Quote))}) VALUES ({string.Join(", ", values.Select(Bind))})";
                    break;
                case RowChangeOperation.Update:
                    RequirePrimaryKey(table, change);
                    if (change.Columns.Count == 0)
                        throw new InvalidOperationException($"The update of '{change.Table}' has no columns.");
                    command.CommandText = $"UPDATE {name} SET {string.Join(", ", change.Columns.Select(c => $"{Quote(c)} = {Bind(c)}"))} WHERE {string.Join(" AND ", change.Keys.Select(k => $"{Quote(k)} = {Bind(k)}"))}";
                    break;
                case RowChangeOperation.Delete:
                    RequirePrimaryKey(table, change);
                    command.CommandText = $"DELETE FROM {name} WHERE {string.Join(" AND ", change.Keys.Select(k => $"{Quote(k)} = {Bind(k)}"))}";
                    break;
                case RowChangeOperation.Upsert:
                    // Only the first half; CreateAll adds the update for a row that was there already.
                    RequirePrimaryKey(table, change);
                    var all = change.Keys.Concat(change.Columns).ToList();
                    command.CommandText = $"INSERT INTO {name} ({string.Join(", ", all.Select(Quote))}) SELECT {string.Join(", ", all.Select(Bind))} WHERE NOT EXISTS (SELECT 1 FROM {name} WHERE {string.Join(" AND ", change.Keys.Select(k => $"{Quote(k)} = {Bind(k)}"))})";
                    break;
                default:
                    throw new InvalidOperationException($"'{change.Operation}' is not a row change operation.");
            }
            return command;
        }

        /// <summary>The commands of a change: one, or two for an upsert.</summary>
        public IEnumerable<DbCommand> CreateAll(DbConnection connection, RowChange change)
        {
            yield return Create(connection, change);
            if (change.Operation == RowChangeOperation.Upsert && change.Columns.Count > 0)
                yield return Create(connection, new RowChange { Table = change.Table, Operation = RowChangeOperation.Update, Keys = change.Keys, Columns = change.Columns });
        }

        // "schema.table" or "table". Databases name their default schema differently (dbo, public, none), so without an exact
        // match the table name decides, when only one table has it.
        private ITable FindTable(string name)
        {
            var exact = model.Tables.FirstOrDefault(t => string.Equals(t.Schema == null ? t.Name : t.Schema + "." + t.Name, name, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
                return exact;
            string bareName = name.Substring(name.IndexOf('.') + 1);
            var candidates = model.Tables.Where(t => string.Equals(t.Name, bareName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (candidates.Count == 1)
                return candidates[0];
            throw new InvalidOperationException(candidates.Count == 0
                ? $"The table '{name}' is not part of the model of this database."
                : $"The table '{name}' is not clear: the model has it in several schemas.");
        }

        private static IColumn FindColumn(ITable table, string name)
            => table.Columns.FirstOrDefault(c => c.Name == name)
                ?? table.Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"The table '{table.Name}' of this database has no column '{name}'.");

        private static void RequirePrimaryKey(ITable table, RowChange change)
        {
            var expected = table.PrimaryKey?.Columns.Select(c => c.Name) ?? throw new InvalidOperationException($"The table '{table.Name}' has no primary key.");
            var actual = change.Keys.Select(k => FindColumn(table, k.Name).Name).ToList();
            if (!new HashSet<string>(expected).SetEquals(actual) || change.Keys.Any(k => k.Value == null))
                throw new InvalidOperationException($"The {change.Operation.ToString().ToLowerInvariant()} of '{change.Table}' does not name its primary key.");
        }

        private string AddParameter(DbCommand command, IColumn column, object value)
        {
            var mapping = column.StoreTypeMapping;
            if (value != null)
            {
                var converter = mapping.Converter;
                try
                {
                    value = Coerce(value, converter?.ProviderClrType ?? mapping.ClrType, mapping.StoreType);
                    // The mapping converts to the provider value itself, so give it the model value.
                    if (converter != null)
                        value = converter.ConvertFromProvider(value);
                }
                catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException || ex is ArgumentException)
                {
                    throw new InvalidOperationException($"The value of '{column.Table.Name}.{column.Name}' does not fit its type {mapping.StoreType}.", ex);
                }
            }
            string name = sql.GenerateParameterName("p" + command.Parameters.Count.ToString(CultureInfo.InvariantCulture));
            command.Parameters.Add(mapping.CreateParameter(command, name, value));
            return name;
        }

        /// <summary>
        /// Converts a neutral value to the type that this database stores; each database has its own way for some types.
        /// </summary>
        private static object Coerce(object value, Type type, string storeType)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            var c = CultureInfo.InvariantCulture;
            if (value is DateTimeOffset offset && type == typeof(DateTime))
                value = offset.UtcDateTime;
            if (value is DateTime dateTime)
            {
                // PostgreSQL refuses a kind that does not match the column.
                if (storeType == "timestamp with time zone")
                    value = dateTime.Kind == DateTimeKind.Local ? dateTime.ToUniversalTime() : DateTime.SpecifyKind(dateTime, DateTimeKind.Utc);
                else if (storeType == "timestamp without time zone")
                    value = DateTime.SpecifyKind(dateTime, DateTimeKind.Unspecified);
                if (type == typeof(DateTimeOffset))
                    return dateTime.Kind == DateTimeKind.Local ? new DateTimeOffset(dateTime) : new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc));
                if (type == typeof(DateOnly))
                    return DateOnly.FromDateTime(dateTime);
            }
            if (type.IsInstanceOfType(value))
                return value;
            if (type == typeof(Guid))
                return value is byte[] bytes ? new Guid(bytes) : Guid.Parse(Convert.ToString(value, c));
            if (type == typeof(byte[]) && value is Guid guid)
                return guid.ToByteArray();
            if (type == typeof(TimeOnly) && value is TimeSpan time)
                return TimeOnly.FromTimeSpan(time);
            if (type == typeof(bool) && value is string text)
                return text == "1" || (text != "0" && bool.Parse(text));
            if (type == typeof(string) && value is Guid id)
                return id.ToString("D");
            if (type.IsEnum)
                return Enum.ToObject(type, value);
            return Convert.ChangeType(value, type, c);
        }
    }
}
