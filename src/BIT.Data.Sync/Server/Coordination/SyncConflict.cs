using System;
using System.Collections.Generic;
using System.Linq;

namespace BIT.Data.Sync.Server
{
    public enum ConflictType
    {
        /// <summary>Two devices gave the same field different values.</summary>
        SameField,
        /// <summary>The row was deleted before this change to it arrived.</summary>
        EditedAfterDelete,
        /// <summary>The row was changed after the device last saw it, and the device deleted it.</summary>
        DeletedAfterEdit,
        /// <summary>The device deleted a row that others started to use, for example a customer with a new order.</summary>
        DeletedWhileUsed,
        /// <summary>A new row has the key of a row that exists.</summary>
        DuplicateKey,
        /// <summary>The change needs a row that the server does not have, for example the customer of an order.</summary>
        MissingRelated,
        /// <summary>The changed row itself is not on the server.</summary>
        MissingRow,
        /// <summary>The row is closed, for example an order that was invoiced.</summary>
        ClosedRecord,
        /// <summary>The policy holds every change of devices that were away for too long.</summary>
        LateChange,
        /// <summary>The application asked to hold it.</summary>
        Application
    }

    public enum ConflictStatus
    {
        Waiting,
        Resolved,
        /// <summary>The change was not taken and was undone on its device.</summary>
        Refused
    }

    public enum ConflictSide
    {
        /// <summary>What the server had.</summary>
        Current,
        /// <summary>What the device sent.</summary>
        Incoming
    }

    public enum DecisionKind { Rule, Person, Agent }

    /// <summary>One change that waits, or waited, for a decision.</summary>
    public sealed class SyncConflictItem
    {
        public ConflictType Type { get; set; }

        /// <summary>Why, in words for people.</summary>
        public string Reason { get; set; }

        /// <summary>What the device did, with the values it knew before.</summary>
        public RowChange Change { get; set; }

        /// <summary>The row on the server when the change arrived; null when there was none.</summary>
        public RowChange Current { get; set; }

        /// <summary>False when the row was deleted on the server; <see cref="Current"/> then has its last values.</summary>
        public bool CurrentExists { get; set; }

        /// <summary>The fields in conflict; empty when it is about the whole row.</summary>
        public List<string> Fields { get; set; } = new List<string>();

        /// <summary>The row after the decision, or null when it does not exist.</summary>
        public RowChange Result { get; set; }
    }

    /// <summary>Which side wins, for a whole conflict or field by field.</summary>
    public sealed class ConflictDecision
    {
        public ConflictDecision()
        {
        }

        public ConflictDecision(ConflictSide side, DecisionKind kind, string by, string reason = null)
        {
            Side = side;
            Kind = kind;
            By = by;
            Reason = reason;
        }

        public DecisionKind Kind { get; set; }

        /// <summary>The name of the person, rule or agent.</summary>
        public string By { get; set; }
        public string Reason { get; set; }

        /// <summary>The side for everything that <see cref="Fields"/> does not name.</summary>
        public ConflictSide Side { get; set; }

        /// <summary>For each item of the conflict, the side of single fields. May be shorter than the items.</summary>
        public List<Dictionary<string, ConflictSide>> Fields { get; set; }

        public DateTime DecidedUtc { get; set; }

        internal ConflictSide SideOf(int item, string field)
        {
            if (Fields != null && item < Fields.Count && Fields[item] != null)
                foreach (var pair in Fields[item])
                    if (string.Equals(pair.Key, field, StringComparison.OrdinalIgnoreCase))
                        return pair.Value;
            return Side;
        }
    }

    /// <summary>
    /// The changes of one delta that could not simply be applied, and what was decided.
    /// </summary>
    public sealed class SyncConflict
    {
        /// <summary>The id of the delta.</summary>
        public string Id { get; set; }

        /// <summary>The device that sent it.</summary>
        public string Device { get; set; }
        public ConflictStatus Status { get; set; }
        public DateTime CreatedUtc { get; set; }

        /// <summary>True when the device had been away for too long.</summary>
        public bool Late { get; set; }
        public List<SyncConflictItem> Items { get; set; } = new List<SyncConflictItem>();

        /// <summary>The decision; null while it waits.</summary>
        public ConflictDecision Decision { get; set; }

        /// <summary>The special policy that applied, or null for the shared one.</summary>
        public string Policy { get; set; }
        public int PolicyVersion { get; set; }

        /// <summary>What the agent would decide, waiting for a person to approve it; or null.</summary>
        public ConflictDecision Proposal { get; set; }

        /// <summary>When the agent looked at the conflict, whether or not it had an answer.</summary>
        public DateTime? AgentUtc { get; set; }

        /// <summary>What the agent says about its work, for example why it did not decide, or the tokens it used.</summary>
        public string AgentNote { get; set; }

        public override string ToString() => $"{Items.FirstOrDefault()?.Type} {Items.FirstOrDefault()?.Change} by {Device}";
    }
}
