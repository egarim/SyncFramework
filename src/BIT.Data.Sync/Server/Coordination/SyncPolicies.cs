using System;
using System.Collections.Generic;
using System.Linq;

namespace BIT.Data.Sync.Server
{
    /// <summary>What to do when two devices changed the same thing without knowing of each other.</summary>
    public enum ConflictRule
    {
        /// <summary>A person or the agent decides. Until then every device keeps the value the server had.</summary>
        Ask,
        /// <summary>The value the server already had wins.</summary>
        KeepCurrent,
        /// <summary>The value that arrives wins: the last one in the order of the server, whatever the clocks say.</summary>
        TakeIncoming,
        /// <summary>A change by a device or group in <see cref="TablePolicy.PreferDevices"/> wins over the others; otherwise ask.</summary>
        PreferDevices
    }

    public enum ChangeAction
    {
        Accept,
        /// <summary>Keep the change apart until somebody decides.</summary>
        Hold,
        /// <summary>Do not take the change, and undo it on the device that made it.</summary>
        Refuse
    }

    public enum AgentMode
    {
        /// <summary>The agent does not look at the conflict.</summary>
        Off,
        /// <summary>The agent proposes and a person approves.</summary>
        Propose,
        /// <summary>The agent decides on its own.</summary>
        Decide
    }

    public enum SignatureMode
    {
        Off,
        /// <summary>Accept deltas without a valid signature, but report them.</summary>
        Warn,
        Required
    }

    /// <summary>
    /// Settings for one table. What is null comes from the shared policy, or from the settings of the whole policy.
    /// </summary>
    public class TablePolicy
    {
        public ConflictRule? Conflicts { get; set; }

        /// <summary>A rule for single columns, which goes before <see cref="Conflicts"/>.</summary>
        public Dictionary<string, ConflictRule> Fields { get; set; }

        /// <summary>The identities or groups that win under <see cref="ConflictRule.PreferDevices"/>.</summary>
        public List<string> PreferDevices { get; set; }

        /// <summary>False to treat two changes of the same row as a conflict even when they touch different columns. True by default.</summary>
        public bool? MergeDifferentFields { get; set; }

        /// <summary>What to do with changes by a device that was away for too long.</summary>
        public ChangeAction? LateChanges { get; set; }

        /// <summary>A row is closed when a column has one of these values, for example Status = Invoiced.</summary>
        public Dictionary<string, List<string>> ClosedWhen { get; set; }

        /// <summary>A row is closed when nobody changed it for this many days.</summary>
        public double? ClosedAfterDays { get; set; }

        /// <summary>What to do with a change to a closed row. Hold by default.</summary>
        public ChangeAction? ClosedChanges { get; set; }

        public AgentMode? Agent { get; set; }
    }

    /// <summary>
    /// How a node treats devices and changes. Every setting that is null comes from the shared policy, and then from the defaults.
    /// </summary>
    public class SyncPolicy
    {
        /// <summary>Days without contact until a device is late. 7 by default.</summary>
        public double? LateAfterDays { get; set; }

        /// <summary>Days without contact until a device must start again from a snapshot. 30 by default.</summary>
        public double? ExpiredAfterDays { get; set; }

        /// <summary>Days until a delta that no device needs any more can be removed. Never by default.</summary>
        public double? PurgeAfterDays { get; set; }

        /// <summary>What to do with changes by a device that was away for too long. Accept by default: new rows and fields nobody else changed are taken, the rest waits for a person.</summary>
        public ChangeAction? LateChanges { get; set; }

        /// <summary>The rule for tables without their own. Ask by default.</summary>
        public ConflictRule? Conflicts { get; set; }

        public ChangeAction? ClosedChanges { get; set; }

        /// <summary>The oldest version of the app's schema that may sync, such as "3" or "2.1". Any by default.</summary>
        public string OldestSchemaVersion { get; set; }

        /// <summary>Minutes that a device's clock may differ before it is reported. 5 by default.</summary>
        public double? MaxClockDifferenceMinutes { get; set; }

        public AgentMode? Agent { get; set; }
        public SignatureMode? Signatures { get; set; }
        public Dictionary<string, TablePolicy> Tables { get; set; }
    }

    /// <summary>
    /// The policies of a server: one shared by every node, and special ones that list only what is different.
    /// </summary>
    public class SyncPolicySettings
    {
        public SyncPolicy Shared { get; set; } = new SyncPolicy();

        /// <summary>Special policies by name, such as "Field sales".</summary>
        public Dictionary<string, SyncPolicy> Special { get; set; } = new Dictionary<string, SyncPolicy>();

        /// <summary>The name of the special policy of a node, by node id. A node that is not here uses the shared policy.</summary>
        public Dictionary<string, string> Nodes { get; set; } = new Dictionary<string, string>();
    }

    /// <summary>One setting as it applies to a node, and where it comes from: "default", "shared" or the name of a special policy.</summary>
    public sealed class PolicyValue
    {
        public string Setting { get; set; }
        public string Value { get; set; }
        public string Source { get; set; }
    }

    /// <summary>
    /// Holds the policies of a server. They can be replaced while it runs.
    /// </summary>
    public sealed class SyncPolicies
    {
        private volatile Snapshot current;

        public SyncPolicies(SyncPolicySettings settings = null)
        {
            current = new Snapshot(Validated(settings ?? new SyncPolicySettings()), 1);
        }

        public SyncPolicySettings Settings => current.Settings;

        /// <summary>Goes up with every change, and is recorded with every decision.</summary>
        public int Version => current.Version;

        /// <summary>Replaces the policies. Decisions already made do not change.</summary>
        /// <exception cref="ArgumentException">The settings contradict each other; the old ones stay.</exception>
        public void Update(SyncPolicySettings settings)
        {
            current = new Snapshot(Validated(settings), current.Version + 1);
            Changed?.Invoke(this, System.EventArgs.Empty);
        }

        /// <summary>The policies were replaced, for example from the console.</summary>
        public event System.EventHandler Changed;

        /// <summary>
        /// Reads the policies from a JSON file, and writes them back when they change. Without the file the defaults apply.
        /// </summary>
        public static SyncPolicies FromFile(string path)
        {
            var policies = new SyncPolicies(System.IO.File.Exists(path) ? Parse(System.IO.File.ReadAllText(path)) : null);
            policies.Changed += (_, _) =>
            {
                System.IO.File.WriteAllText(path + ".new", policies.ToJson());
                System.IO.File.Move(path + ".new", path, true);
            };
            return policies;
        }

        public string ToJson() => System.Text.Json.JsonSerializer.Serialize(Settings, new System.Text.Json.JsonSerializerOptions(SyncJson.Options) { WriteIndented = true });

        public static SyncPolicySettings Parse(string json) => SyncJson.Read<SyncPolicySettings>(json);

        /// <summary>Changes what the agent may do with a table, in the policy that the node uses.</summary>
        public void SetAgentMode(string nodeId, string table, AgentMode mode)
        {
            // A copy: the settings that apply now must not change halfway.
            var settings = Parse(ToJson());
            var policy = settings.Nodes.TryGetValue(nodeId, out var name) ? settings.Special[name] : settings.Shared;
            policy.Tables ??= new Dictionary<string, TablePolicy>();
            string key = policy.Tables.Keys.FirstOrDefault(k => string.Equals(k, table, StringComparison.OrdinalIgnoreCase)) ?? table;
            if (!policy.Tables.TryGetValue(key, out var found) || found == null)
                policy.Tables[key] = found = new TablePolicy();
            found.Agent = mode;
            Update(settings);
        }

        /// <summary>The policy of a node, with every setting filled in.</summary>
        public EffectivePolicy For(string nodeId) => new EffectivePolicy(current.Settings, current.Version, nodeId);

        private static SyncPolicySettings Validated(SyncPolicySettings settings)
        {
            if (settings == null)
                throw new ArgumentNullException(nameof(settings));
            settings.Shared ??= new SyncPolicy();
            settings.Special ??= new Dictionary<string, SyncPolicy>();
            settings.Nodes ??= new Dictionary<string, string>();
            foreach (var node in settings.Nodes.Where(n => !settings.Special.ContainsKey(n.Value ?? "")))
                throw new ArgumentException($"The node '{node.Key}' uses the policy '{node.Value}', which does not exist.");
            Check(new EffectivePolicy(settings, 0, null), "shared");
            foreach (var name in settings.Special.Keys)
                Check(new EffectivePolicy(settings, 0, null, name), name);
            return settings;
        }

        private static void Check(EffectivePolicy policy, string name)
        {
            if (policy.LateAfter <= TimeSpan.Zero)
                throw new ArgumentException($"Policy '{name}': LateAfterDays must be more than zero.");
            if (policy.ExpiredAfter <= policy.LateAfter)
                throw new ArgumentException($"Policy '{name}': ExpiredAfterDays ({policy.ExpiredAfter.TotalDays}) must be more than LateAfterDays ({policy.LateAfter.TotalDays}).");
            foreach (var table in policy.TableNames)
            {
                var settings = policy.Table(table);
                if ((settings.Conflicts == ConflictRule.PreferDevices || settings.Fields.Values.Contains(ConflictRule.PreferDevices)) && settings.PreferDevices.Count == 0)
                    throw new ArgumentException($"Policy '{name}': the table '{table}' prefers devices but does not say which.");
                if (settings.ClosedChanges == ChangeAction.Accept && (settings.ClosedWhen.Count > 0 || settings.ClosedAfter != null))
                    throw new ArgumentException($"Policy '{name}': the table '{table}' says when a row is closed but accepts every change.");
            }
        }

        private sealed class Snapshot
        {
            public Snapshot(SyncPolicySettings settings, int version)
            {
                Settings = settings;
                Version = version;
            }

            public SyncPolicySettings Settings { get; }
            public int Version { get; }
        }
    }

    /// <summary>
    /// The settings that apply to one node: those of its special policy, then the shared ones, then the defaults.
    /// </summary>
    public sealed class EffectivePolicy
    {
        private readonly SyncPolicy special;
        private readonly SyncPolicy shared;

        internal EffectivePolicy(SyncPolicySettings settings, int version, string nodeId, string name = null)
        {
            Name = name ?? (nodeId != null && settings.Nodes.TryGetValue(nodeId, out var assigned) ? assigned : null);
            special = Name != null ? settings.Special[Name] ?? new SyncPolicy() : new SyncPolicy();
            shared = settings.Shared;
            Version = version;
        }

        /// <summary>The name of the special policy, or null for the shared one.</summary>
        public string Name { get; }
        public int Version { get; }

        public TimeSpan LateAfter => TimeSpan.FromDays(special.LateAfterDays ?? shared.LateAfterDays ?? 7);
        public TimeSpan ExpiredAfter => TimeSpan.FromDays(special.ExpiredAfterDays ?? shared.ExpiredAfterDays ?? 30);

        /// <summary>Null to keep every delta.</summary>
        public TimeSpan? PurgeAfter => (special.PurgeAfterDays ?? shared.PurgeAfterDays) is double days ? TimeSpan.FromDays(days) : (TimeSpan?)null;
        public string OldestSchemaVersion => special.OldestSchemaVersion ?? shared.OldestSchemaVersion;
        public TimeSpan MaxClockDifference => TimeSpan.FromMinutes(special.MaxClockDifferenceMinutes ?? shared.MaxClockDifferenceMinutes ?? 5);
        public SignatureMode Signatures => special.Signatures ?? shared.Signatures ?? SignatureMode.Off;

        /// <summary>The tables that any of the policies names.</summary>
        public IEnumerable<string> TableNames => (special.Tables?.Keys ?? Enumerable.Empty<string>()).Concat(shared.Tables?.Keys ?? Enumerable.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t);

        /// <summary>The settings of a table: "Orders" covers the table in any schema.</summary>
        public EffectiveTablePolicy Table(string table) => new EffectiveTablePolicy(special, shared, Find(special, table), Find(shared, table));

        /// <summary>Every setting with its source, for people.</summary>
        public IReadOnlyList<PolicyValue> Explain()
        {
            var result = new List<PolicyValue>();
            void Add(string setting, object ofSpecial, object ofShared, object fallback)
                => result.Add(new PolicyValue
                {
                    Setting = setting,
                    Value = Describe(ofSpecial ?? ofShared ?? fallback),
                    Source = ofSpecial != null ? Name : ofShared != null ? "shared" : "default"
                });
            Add("Late after (days)", special.LateAfterDays, shared.LateAfterDays, 7);
            Add("Expired after (days)", special.ExpiredAfterDays, shared.ExpiredAfterDays, 30);
            Add("Remove deltas after (days)", special.PurgeAfterDays, shared.PurgeAfterDays, "never");
            Add("Late changes", special.LateChanges, shared.LateChanges, ChangeAction.Accept);
            Add("Conflicts", special.Conflicts, shared.Conflicts, ConflictRule.Ask);
            Add("Changes to closed rows", special.ClosedChanges, shared.ClosedChanges, ChangeAction.Hold);
            Add("Oldest app version", special.OldestSchemaVersion, shared.OldestSchemaVersion, "any");
            Add("Clock difference (minutes)", special.MaxClockDifferenceMinutes, shared.MaxClockDifferenceMinutes, 5);
            Add("Agent", special.Agent, shared.Agent, AgentMode.Off);
            Add("Signatures", special.Signatures, shared.Signatures, SignatureMode.Off);
            foreach (var table in TableNames)
            {
                TablePolicy a = Find(special, table), b = Find(shared, table);
                void AddTable(string setting, object ofSpecial, object ofShared)
                {
                    if (ofSpecial != null || ofShared != null)
                        Add($"{table}: {setting}", ofSpecial, ofShared, null);
                }
                AddTable("conflicts", a?.Conflicts, b?.Conflicts);
                AddTable("conflicts by field", a?.Fields, b?.Fields);
                AddTable("preferred devices", a?.PreferDevices, b?.PreferDevices);
                AddTable("merge different fields", a?.MergeDifferentFields, b?.MergeDifferentFields);
                AddTable("late changes", a?.LateChanges, b?.LateChanges);
                AddTable("closed when", a?.ClosedWhen, b?.ClosedWhen);
                AddTable("closed after (days)", a?.ClosedAfterDays, b?.ClosedAfterDays);
                AddTable("changes to closed rows", a?.ClosedChanges, b?.ClosedChanges);
                AddTable("agent", a?.Agent, b?.Agent);
            }
            return result;
        }

        private static string Describe(object value)
        {
            switch (value)
            {
                case Dictionary<string, ConflictRule> fields: return string.Join(", ", fields.Select(f => $"{f.Key}: {f.Value}"));
                case Dictionary<string, List<string>> values: return string.Join(", ", values.Select(v => $"{v.Key} = {string.Join(" or ", v.Value)}"));
                case List<string> list: return string.Join(", ", list);
                default: return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        private static TablePolicy Find(SyncPolicy policy, string table)
        {
            if (policy.Tables == null)
                return null;
            string bare = table.Substring(table.IndexOf('.') + 1);
            foreach (var name in new[] { table, bare })
                foreach (var pair in policy.Tables)
                    if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                        return pair.Value;
            return null;
        }
    }

    /// <summary>The settings that apply to one table of a node.</summary>
    public sealed class EffectiveTablePolicy
    {
        internal EffectiveTablePolicy(SyncPolicy special, SyncPolicy shared, TablePolicy specialTable, TablePolicy sharedTable)
        {
            // For each setting: the table in the special policy, the special policy, the table in the shared policy, the shared policy.
            var a = specialTable ?? new TablePolicy();
            var b = sharedTable ?? new TablePolicy();
            Conflicts = a.Conflicts ?? special.Conflicts ?? b.Conflicts ?? shared.Conflicts ?? ConflictRule.Ask;
            Fields = new Dictionary<string, ConflictRule>(a.Fields ?? b.Fields ?? new Dictionary<string, ConflictRule>(), StringComparer.OrdinalIgnoreCase);
            PreferDevices = a.PreferDevices ?? b.PreferDevices ?? new List<string>();
            MergeDifferentFields = a.MergeDifferentFields ?? b.MergeDifferentFields ?? true;
            LateChanges = a.LateChanges ?? special.LateChanges ?? b.LateChanges ?? shared.LateChanges ?? ChangeAction.Accept;
            ClosedWhen = a.ClosedWhen ?? b.ClosedWhen ?? new Dictionary<string, List<string>>();
            ClosedAfter = (a.ClosedAfterDays ?? b.ClosedAfterDays) is double days ? TimeSpan.FromDays(days) : (TimeSpan?)null;
            ClosedChanges = a.ClosedChanges ?? special.ClosedChanges ?? b.ClosedChanges ?? shared.ClosedChanges ?? ChangeAction.Hold;
            Agent = a.Agent ?? special.Agent ?? b.Agent ?? shared.Agent ?? AgentMode.Off;
        }

        public ConflictRule Conflicts { get; }
        public IReadOnlyDictionary<string, ConflictRule> Fields { get; }
        public IReadOnlyList<string> PreferDevices { get; }
        public bool MergeDifferentFields { get; }
        public ChangeAction LateChanges { get; }
        public IReadOnlyDictionary<string, List<string>> ClosedWhen { get; }
        public TimeSpan? ClosedAfter { get; }
        public ChangeAction ClosedChanges { get; }
        public AgentMode Agent { get; }
    }
}
