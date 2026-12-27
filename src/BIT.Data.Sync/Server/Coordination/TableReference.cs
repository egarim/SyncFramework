using System;
using System.Collections.Generic;
using System.Linq;

namespace BIT.Data.Sync.Server
{
    /// <summary>What the databases do with the rows that point to a deleted row.</summary>
    public enum ReferenceDelete { Restrict, Cascade, SetNull }

    /// <summary>
    /// Columns that hold the key of a row of another table. The server uses them to see that an order's customer is missing.
    /// BIT.Data.Sync.EfCore reads them from a model: SyncReferences.FromModel(context.Model).
    /// </summary>
    public sealed class TableReference
    {
        public TableReference(string table, IEnumerable<string> columns, string principalTable, IEnumerable<string> principalColumns, ReferenceDelete onDelete = ReferenceDelete.Restrict)
        {
            Table = table ?? throw new ArgumentNullException(nameof(table));
            Columns = columns.ToList();
            PrincipalTable = principalTable ?? throw new ArgumentNullException(nameof(principalTable));
            PrincipalColumns = principalColumns.ToList();
            OnDelete = onDelete;
            if (Columns.Count == 0 || Columns.Count != PrincipalColumns.Count)
                throw new ArgumentException($"The reference from '{table}' to '{principalTable}' needs as many columns as the key of '{principalTable}'.");
        }

        public string Table { get; }
        public IReadOnlyList<string> Columns { get; }
        public string PrincipalTable { get; }

        /// <summary>The primary key of the other table.</summary>
        public IReadOnlyList<string> PrincipalColumns { get; }
        public ReferenceDelete OnDelete { get; }

        /// <summary>The row id that the columns point to, or null when one of them is not known or null.</summary>
        internal string PrincipalIdOf(Func<string, RowColumn> column)
        {
            var values = Columns.Select(column).ToList();
            return values.Any(v => v?.Value == null) ? null : RowValues.RowId(PrincipalTable, PrincipalColumns.Select((name, i) => new RowColumn(name, values[i].Value)));
        }
    }

    internal sealed class TableReferences
    {
        private readonly IReadOnlyCollection<TableReference> all;

        public TableReferences(IEnumerable<TableReference> references)
        {
            all = references?.ToList() ?? new List<TableReference>();
        }

        public IEnumerable<TableReference> From(string table) => all.Where(r => RowValues.SameTable(r.Table, table));

        public IEnumerable<TableReference> To(string table) => all.Where(r => RowValues.SameTable(r.PrincipalTable, table));

        /// <summary>How many tables must be written before this one.</summary>
        public int Depth(string table) => Depth(table, new HashSet<string>());

        private int Depth(string table, HashSet<string> path)
        {
            string name = RowValues.TableName(table);
            if (!path.Add(name))
                return 0;
            int depth = From(table).Select(r => 1 + Depth(r.PrincipalTable, path)).DefaultIfEmpty(0).Max();
            path.Remove(name);
            return depth;
        }
    }
}
