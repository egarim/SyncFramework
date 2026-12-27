using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Server
{
    /// <summary>Who wrote a field last, and who last gave it another value.</summary>
    internal sealed class FieldMark
    {
        public string Index { get; set; }
        public string Writer { get; set; }
        public string ChangedIndex { get; set; }
        public string ChangedBy { get; set; }
    }

    /// <summary>The last known state of a row, as the deltas of the node left it.</summary>
    internal sealed class RowState
    {
        /// <summary>The keys and every known column. Kept after a delete, so the row can be restored.</summary>
        public RowChange Row { get; set; }
        public Dictionary<string, FieldMark> Marks { get; set; } = new Dictionary<string, FieldMark>();
        public bool Exists { get; set; }

        /// <summary>True when the insert of the row was never seen, so some columns are not known.</summary>
        public bool Partial { get; set; }
        public string Index { get; set; }
        public string Writer { get; set; }
        public DateTime ChangedUtc { get; set; }

        public RowColumn Column(string name)
            => Row.Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? Row.Keys.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

        public FieldMark Mark(string name) => Marks.TryGetValue(name.ToLowerInvariant(), out var mark) ? mark : null;
    }

    internal static class RowValues
    {
        /// <summary>The document key of a row: the same for the same row whatever database wrote it.</summary>
        public static string RowId(string table, IEnumerable<RowColumn> keys)
            => SyncJson.Hash(TableName(table) + "\n" + string.Join("\n", keys.OrderBy(k => k.Name.ToLowerInvariant(), StringComparer.Ordinal).Select(k => k.Name.ToLowerInvariant() + "=" + Canonical(k.Value))));

        /// <summary>The table without the default schema, which databases name differently.</summary>
        public static string TableName(string table)
        {
            table = table.ToLowerInvariant();
            return table.StartsWith("dbo.", StringComparison.Ordinal) ? table.Substring(4) : table.StartsWith("public.", StringComparison.Ordinal) ? table.Substring(7) : table;
        }

        public static bool SameTable(string a, string b) => TableName(a) == TableName(b);

        /// <summary>
        /// True when two values mean the same. Databases return some types in another shape or with another precision.
        /// </summary>
        public static bool Same(object a, object b)
        {
            if (a == null || b == null)
                return a == null && b == null;
            if (TryGetTicks(a, out long ticksA) && TryGetTicks(b, out long ticksB))
                return Math.Abs(ticksA - ticksB) < TimeSpan.TicksPerMillisecond;
            if (a is double || a is float || b is double || b is float)
                return a is IConvertible && b is IConvertible && !(a is string) && !(b is string)
                    && (a is float || b is float ? Convert.ToSingle(a) == Convert.ToSingle(b) : Convert.ToDouble(a) == Convert.ToDouble(b));
            return Canonical(a) == Canonical(b);
        }

        private static bool TryGetTicks(object value, out long ticks)
        {
            ticks = value is DateTime date ? date.Ticks : value is DateTimeOffset offset ? offset.UtcTicks : -1;
            return ticks >= 0;
        }

        private static string Canonical(object value)
        {
            var c = CultureInfo.InvariantCulture;
            switch (value)
            {
                case null: return "null";
                case Guid guid: return guid.ToString("D");
                case string text: return Guid.TryParseExact(text, "D", out var id) ? id.ToString("D") : text;
                case bool flag: return flag ? "1" : "0";
                case byte[] bytes: return Convert.ToBase64String(bytes);
                case DateTime date: return date.Ticks.ToString(c);
                case DateTimeOffset offset: return offset.UtcTicks.ToString(c);
                case double number: return number.ToString("R", c);
                case float number: return number.ToString("R", c);
                // Without trailing zeros, which depend on the column.
                case byte _: case short _: case int _: case long _: case decimal _:
                    return (Convert.ToDecimal(value, c) / 1.0000000000000000000000000000m).ToString(c);
                default: return Convert.ToString(value, c);
            }
        }
    }

    /// <summary>
    /// The rows that one operation reads and changes. Changes stay here until their documents are written.
    /// </summary>
    internal sealed class RowSet
    {
        private readonly ISyncDocumentStore documents;
        private readonly TableReferences references;
        private readonly Dictionary<string, RowState> rows = new Dictionary<string, RowState>();
        private readonly HashSet<string> changed = new HashSet<string>();
        // Which rows point to a row. An entry stays when the row points elsewhere later, so its reader looks at the row itself.
        private readonly Dictionary<string, HashSet<string>> uses = new Dictionary<string, HashSet<string>>();

        public RowSet(ISyncDocumentStore documents, TableReferences references)
        {
            this.documents = documents;
            this.references = references;
        }

        public async Task<RowState> GetAsync(string id, CancellationToken cancellationToken)
        {
            if (!rows.TryGetValue(id, out var row))
                rows[id] = row = SyncJson.Read<RowState>(await documents.ReadAsync(SyncCoordinator.RowKind, id, cancellationToken).ConfigureAwait(false));
            return row;
        }

        /// <summary>The rows that point to a row through a reference: those that exist, or those that one delta deleted.</summary>
        public async Task<List<(string Id, RowState Row)>> GetDependentsAsync(TableReference reference, string principalId, CancellationToken cancellationToken, string deletedAt = null)
        {
            var result = new List<(string, RowState)>();
            foreach (var (id, row) in await GetUsersAsync(principalId, cancellationToken).ConfigureAwait(false))
            {
                if ((deletedAt == null ? row.Exists : !row.Exists && row.Index == deletedAt) && RowValues.SameTable(row.Row.Table, reference.Table) && reference.PrincipalIdOf(row.Column) == principalId)
                    result.Add((id, row));
            }
            return result;
        }

        /// <summary>Every row that points to a row, or did.</summary>
        public async Task<List<(string Id, RowState Row)>> GetUsersAsync(string principalId, CancellationToken cancellationToken)
        {
            var ids = new HashSet<string>((await documents.ListAsync(SyncCoordinator.UseKind, principalId, int.MaxValue, cancellationToken).ConfigureAwait(false)).Select(d => d.Json));
            if (uses.TryGetValue(principalId, out var added))
                ids.UnionWith(added);
            var result = new List<(string, RowState)>();
            foreach (var id in ids)
                if (await GetAsync(id, cancellationToken).ConfigureAwait(false) is RowState row)
                    result.Add((id, row));
            return result;
        }

        /// <summary>
        /// Changes the row as a database would: an update or delete of a row that does not exist does nothing.
        /// </summary>
        public async Task ApplyAsync(RowChange change, string index, string writer, DateTime utc, CancellationToken cancellationToken)
        {
            string id = RowValues.RowId(change.Table, change.Keys);
            var row = await GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (change.Operation == RowChangeOperation.Delete)
            {
                if (row == null || !row.Exists)
                    return;
                row.Exists = false;
                foreach (var reference in references.To(change.Table).Where(r => r.OnDelete != ReferenceDelete.Restrict))
                {
                    foreach (var (_, dependent) in await GetDependentsAsync(reference, id, cancellationToken).ConfigureAwait(false))
                    {
                        // What the databases do on their own.
                        var follow = new RowChange { Table = dependent.Row.Table, Keys = dependent.Row.Keys, Operation = RowChangeOperation.Delete };
                        if (reference.OnDelete == ReferenceDelete.SetNull)
                        {
                            follow.Operation = RowChangeOperation.Update;
                            follow.Columns = reference.Columns.Select(c => new RowColumn(c, null)).ToList();
                        }
                        await ApplyAsync(follow, index, writer, utc, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            else
            {
                bool whole = change.Operation != RowChangeOperation.Update;
                if (row == null)
                    row = rows[id] = new RowState { Row = new RowChange { Table = change.Table, Operation = RowChangeOperation.Insert, Keys = change.Keys.ToList() }, Partial = !whole };
                else if (!row.Exists && !whole)
                    return;
                bool existed = row.Exists;
                row.Exists = true;
                if (whole)
                    row.Partial = false;
                foreach (var column in change.Columns)
                {
                    var current = row.Row.Columns.FirstOrDefault(c => string.Equals(c.Name, column.Name, StringComparison.OrdinalIgnoreCase));
                    bool other = current == null || !existed || !RowValues.Same(current.Value, column.Value);
                    if (current == null)
                        row.Row.Columns.Add(new RowColumn(column.Name, column.Value));
                    else
                        current.Value = column.Value;
                    string name = column.Name.ToLowerInvariant();
                    if (!row.Marks.TryGetValue(name, out var mark))
                        row.Marks[name] = mark = new FieldMark();
                    mark.Index = index;
                    mark.Writer = writer;
                    if (other)
                    {
                        mark.ChangedIndex = index;
                        mark.ChangedBy = writer;
                    }
                }
                foreach (var reference in references.From(change.Table))
                {
                    string principal = reference.PrincipalIdOf(row.Column);
                    if (principal == null)
                        continue;
                    if (!uses.TryGetValue(principal, out var dependents))
                        uses[principal] = dependents = new HashSet<string>();
                    dependents.Add(id);
                }
            }
            row.Index = index;
            row.Writer = writer;
            row.ChangedUtc = utc;
            changed.Add(id);
        }

        public IEnumerable<SyncDocument> Changed()
            => changed.Select(id => new SyncDocument { Kind = SyncCoordinator.RowKind, Key = id, Status = rows[id].Exists ? "exists" : "deleted", Json = SyncJson.Write(rows[id]) })
                .Concat(uses.SelectMany(u => u.Value.Select(id => new SyncDocument { Kind = SyncCoordinator.UseKind, Key = SyncJson.Hash(u.Key + id), Status = u.Key, Json = id })));
    }
}
