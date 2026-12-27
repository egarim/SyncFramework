using System.Collections.Generic;

namespace BIT.Data.Sync.Server
{
    /// <summary>
    /// Looks into each delta of a push and can refuse it.
    /// </summary>
    public interface IDeltaGuard
    {
        /// <summary>
        /// Returns why <paramref name="delta"/> is refused, in words that the device may read, or null to accept it.
        /// </summary>
        /// <param name="delta">The delta</param>
        /// <param name="device">The device that pushes. Without device login only its identity is known, as the delta claims it.</param>
        string Check(IDelta delta, SyncDevice device);
    }

    /// <summary>
    /// A server node with guards. They run for deltas that arrive through a push, not for SaveDeltasAsync called by the server itself.
    /// </summary>
    public interface IGuardedSyncEndpoint
    {
        IList<IDeltaGuard> Guards { get; }
    }

    /// <summary>
    /// Refuses deltas in format 1, which carry SQL text that every receiver would run.
    /// </summary>
    public sealed class RowChangesOnlyGuard : IDeltaGuard
    {
        public string Check(IDelta delta, SyncDevice device)
        {
            try
            {
                return DeltaPayload.TryRead(delta, out _) ? null : "This node accepts only row changes (delta format 2).";
            }
            catch (System.Exception)
            {
                return "The delta could not be read.";
            }
        }
    }
}
