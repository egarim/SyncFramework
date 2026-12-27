using System;

namespace BIT.Data.Sync.EventArgs
{
    public enum DeltaProblemReason
    {
        /// <summary>An update or delete matched no row, for example because the row was deleted here.</summary>
        RowNotFound,
        /// <summary>The database refused a command, for example because of a repeated key.</summary>
        Error
    }

    public enum DeltaProblemAction
    {
        /// <summary>Keep nothing of this delta and stop with a <see cref="DeltaProcessingException"/>.</summary>
        Stop,
        /// <summary>
        /// Go on. After <see cref="DeltaProblemReason.RowNotFound"/> the rest of the delta is applied. After
        /// <see cref="DeltaProblemReason.Error"/> nothing of the delta is kept and it is not tried again, so the handler
        /// must keep what it needs to repair the data.
        /// </summary>
        Continue
    }

    /// <summary>
    /// Something in a delta could not be applied as it was written. Set <see cref="Action"/> to decide what happens next.
    /// </summary>
    public class DeltaProblemEventArgs : BaseDeltaEventArgs
    {
        public DeltaProblemEventArgs(IDelta delta, DeltaProblemReason reason, string command, Exception exception, DeltaProblemAction action) : base(delta)
        {
            Reason = reason;
            Command = command;
            Exception = exception;
            Action = action;
        }

        public DeltaProblemReason Reason { get; }

        /// <summary>The text of the command, without its values; null when the problem is not in one command.</summary>
        public string Command { get; }

        /// <summary>The error, or null for <see cref="DeltaProblemReason.RowNotFound"/>.</summary>
        public Exception Exception { get; }

        /// <summary>By default, continue after <see cref="DeltaProblemReason.RowNotFound"/> and stop after <see cref="DeltaProblemReason.Error"/>.</summary>
        public DeltaProblemAction Action { get; set; }
    }
}
