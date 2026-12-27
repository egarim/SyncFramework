namespace BIT.Data.Sync
{
    /// <summary>
    /// What a client writes into the <see cref="IDelta.Operation"/> of its deltas.
    /// </summary>
    public enum DeltaFormat
    {
        /// <summary>Format 1: SQL commands for each configured database, run as they are by the receiver.</summary>
        Sql = 1,
        /// <summary>
        /// Format 2: a <see cref="DeltaPayload"/> with row changes and no SQL. The receiver builds its own commands, only for
        /// tables and columns of its own model, so any supported database can read it and a sender cannot make it run anything else.
        /// </summary>
        RowChanges = 2
    }
}
