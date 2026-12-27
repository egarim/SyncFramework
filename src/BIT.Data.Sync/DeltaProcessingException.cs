using System;

namespace BIT.Data.Sync
{
    /// <summary>
    /// A delta could not be applied. Nothing of that delta was kept; the deltas before it were applied.
    /// </summary>
    public class DeltaProcessingException : Exception
    {
        public DeltaProcessingException(IDelta delta, string message, Exception innerException = null)
            : base($"Delta {delta?.DeltaId} (index {delta?.Index}, from {delta?.Identity}) was not applied: {message}", innerException)
        {
            Delta = delta;
        }

        /// <summary>The delta that failed.</summary>
        public IDelta Delta { get; }
    }
}
