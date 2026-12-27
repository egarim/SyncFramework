using System;
using System.Collections.Generic;
using System.Linq;

namespace BIT.Data.Sync.Server
{
    [Flags]
    public enum TableOperations
    {
        Insert = 1,
        Update = 2,
        Delete = 4,
        All = Insert | Update | Delete
    }

    /// <summary>
    /// Which tables each device may write. What no rule allows is refused, and so is a delta whose content cannot be checked,
    /// which includes every delta in format 1.
    /// </summary>
    /// <example>
    /// <code>
    /// var rules = new TableWriteRules();
    /// rules.ForGroup("Phones").Allow("Orders", TableOperations.Insert | TableOperations.Update).Allow("StockMovements", TableOperations.Insert);
    /// rules.ForDevice("Office").AllowEverything();
    /// node.Guards.Add(rules);
    /// </code>
    /// </example>
    /// <remarks>Set the rules before the server starts. They are only as good as the device login: without it a device can claim any identity, and has no groups.</remarks>
    public sealed class TableWriteRules : IDeltaGuard
    {
        private readonly Permissions everyone = new Permissions();
        private readonly Dictionary<string, Permissions> groups = new Dictionary<string, Permissions>(StringComparer.Ordinal);
        private readonly Dictionary<string, Permissions> devices = new Dictionary<string, Permissions>(StringComparer.Ordinal);

        public Permissions ForEveryone() => everyone;
        public Permissions ForGroup(string group) => Get(groups, group);
        public Permissions ForDevice(string identity) => Get(devices, identity);

        public string Check(IDelta delta, SyncDevice device)
        {
            DeltaPayload payload;
            try
            {
                if (!DeltaPayload.TryRead(delta, out payload))
                    return "This node checks which tables a device writes, so it accepts only row changes (delta format 2).";
            }
            catch (Exception)
            {
                return "The delta could not be read.";
            }

            var allowed = new List<Permissions> { everyone };
            if (devices.TryGetValue(device.Identity ?? "", out var own))
                allowed.Add(own);
            foreach (var group in device.Groups)
                if (groups.TryGetValue(group, out var permissions))
                    allowed.Add(permissions);

            // The whole delta or nothing: its changes belong together.
            var refused = payload.Changes.FirstOrDefault(change => !allowed.Any(p => p.Allows(change)));
            return refused == null ? null : $"This device may not {refused.Operation.ToString().ToLowerInvariant()} rows of '{refused.Table}'.";
        }

        private static Permissions Get(Dictionary<string, Permissions> from, string key)
        {
            if (string.IsNullOrEmpty(key))
                throw new ArgumentException("A name cannot be null or empty.", nameof(key));
            if (!from.TryGetValue(key, out var permissions))
                from[key] = permissions = new Permissions();
            return permissions;
        }

        public sealed class Permissions
        {
            private readonly Dictionary<string, TableOperations> tables = new Dictionary<string, TableOperations>(StringComparer.OrdinalIgnoreCase);
            private bool everything;

            /// <summary>
            /// Allows operations on a table: "Orders" in any schema, or "sales.Orders" in that schema only.
            /// </summary>
            public Permissions Allow(string table, TableOperations operations = TableOperations.All)
            {
                if (string.IsNullOrEmpty(table))
                    throw new ArgumentException("A table name cannot be null or empty.", nameof(table));
                tables.TryGetValue(table, out var before);
                tables[table] = before | operations;
                return this;
            }

            public Permissions AllowEverything()
            {
                everything = true;
                return this;
            }

            internal bool Allows(RowChange change)
            {
                if (everything)
                    return true;
                TableOperations needed;
                switch (change.Operation)
                {
                    case RowChangeOperation.Insert: needed = TableOperations.Insert; break;
                    case RowChangeOperation.Update: needed = TableOperations.Update; break;
                    case RowChangeOperation.Delete: needed = TableOperations.Delete; break;
                    default: return false;
                }
                // A rule for "sales.Orders" does not cover a change that names no schema: it could be another table.
                tables.TryGetValue(change.Table, out var allowed);
                if (tables.TryGetValue(change.Table.Substring(change.Table.IndexOf('.') + 1), out var anySchema))
                    allowed |= anySchema;
                return (allowed & needed) == needed;
            }
        }
    }
}
