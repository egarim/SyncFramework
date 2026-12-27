using BIT.Data.Sync.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using System.Collections.Generic;
using System.Linq;

namespace BIT.EfCore.Sync
{
    /// <summary>
    /// Reads how the tables of a model point to each other, for <see cref="SyncCoordinatorOptions.References"/>.
    /// </summary>
    public static class SyncReferences
    {
        public static IReadOnlyList<TableReference> FromModel(IModel model)
            => model.GetRelationalModel().Tables.SelectMany(t => t.ForeignKeyConstraints)
                .Where(f => f.PrincipalTable.PrimaryKey != null && new HashSet<string>(f.PrincipalTable.PrimaryKey.Columns.Select(c => c.Name)).SetEquals(f.PrincipalColumns.Select(c => c.Name)))
                .Select(f => new TableReference(Name(f.Table), f.Columns.Select(c => c.Name).ToList(), Name(f.PrincipalTable), f.PrincipalColumns.Select(c => c.Name).ToList(),
                    f.OnDeleteAction == ReferentialAction.Cascade ? ReferenceDelete.Cascade : f.OnDeleteAction == ReferentialAction.SetNull ? ReferenceDelete.SetNull : ReferenceDelete.Restrict))
                .ToList();

        private static string Name(ITable table) => string.IsNullOrEmpty(table.Schema) ? table.Name : table.Schema + "." + table.Name;
    }
}
