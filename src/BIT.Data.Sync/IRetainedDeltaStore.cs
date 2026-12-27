using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync
{
    /// <summary>
    /// A delta store that can remove its oldest deltas and keep counting where it was.
    /// </summary>
    public interface IRetainedDeltaStore
    {
        /// <summary>Removes every delta up to an index, which is included.</summary>
        Task PurgeUpToAsync(string index, CancellationToken cancellationToken);
    }
}
