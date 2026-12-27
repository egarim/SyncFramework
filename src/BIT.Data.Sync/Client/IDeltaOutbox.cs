using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Client
{
    /// <summary>
    /// A client database that saves each change and its delta together, and moves the delta to its delta store afterwards.
    /// </summary>
    public interface IDeltaOutbox
    {
        /// <summary>
        /// Moves the deltas that are still waiting to their delta stores. A push does this first, so call it only to read the
        /// delta store directly after a transaction of the application. Does nothing while a transaction is open.
        /// </summary>
        Task FlushDeltasAsync(CancellationToken cancellationToken = default);
    }
}
