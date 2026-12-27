using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Client
{
    public class SyncServerResponseBase
    {
        public string Message { get; set; }
        public bool Success { get; set; }

        public string ServerNodeId { get; set; }
        public string ClientNodeId { get; set; }

        /// <summary>
        /// True when the server refused the caller: not logged in, blocked, or not allowed on this node. Trying again does not
        /// help until the login changes; the changes of the device stay in its delta store.
        /// </summary>
        public bool AccessDenied { get; set; }

        /// <summary>
        /// True when the app is older than the server allows. Its changes stay on the device until it is updated.
        /// </summary>
        public bool UpdateRequired { get; set; }

        /// <summary>
        /// True when the device must start from a snapshot, because it was away for too long or the changes it needs are gone.
        /// </summary>
        public bool SnapshotRequired { get; set; }

    }
    public class SyncServerRequestBase
    {
        public string Message { get; set; }
        public bool Success { get; set; }



    }
    public class PushOperationResponse: SyncServerResponseBase
    {
     


        public List<string> ProcessedDeltasIds { get; set; } = new List<string>();

        /// <summary>
        /// The deltas that the server did not accept, and why. They are not sent again and no other device gets them, while
        /// this device still has the change: tell the user, or undo it.
        /// </summary>
        public List<RefusedDelta> RefusedDeltas { get; set; } = new List<RefusedDelta>();

        /// <summary>
        /// Gets or sets the deltas of which something waits for a decision on the server. The device gets the server's version of
        /// those rows with its next pull, and the decision when it is made.
        /// </summary>
        public List<RefusedDelta> HeldDeltas { get; set; } = new List<RefusedDelta>();
    
    }
    public class RefusedDelta
    {
        public string DeltaId { get; set; }
        public string Reason { get; set; }
    }
    public class HandShakeOperationResponse : SyncServerResponseBase
    {

        public HandShakeOperationResponse()
        {
        
        }
    
    }
    public class FetchOperationResponse : SyncServerResponseBase
    {
     
        public FetchOperationResponse()
        {
            Deltas = new List<Delta>(); 
        }
        public List<Delta> Deltas { get; set; }
    }
}
