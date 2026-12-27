using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Server
{
    public sealed partial class SyncCoordinator
    {
        /// <summary>True when the node has snapshots, so a device that was away for too long starts from one.</summary>
        public bool OffersSnapshots { get; set; }

        // Hashed, because some databases do not tell upper from lower case.
        private static string DeviceKey(string identity) => SyncJson.Hash(identity);

        private static SyncDocument DeviceDocument(SyncDeviceStatus status, SyncDevice device)
        {
            if (device?.Identity == status.Identity)
                status.Groups = device.Groups?.ToList();
            return new SyncDocument { Kind = DeviceKind, Key = DeviceKey(status.Identity), Json = SyncJson.Write(status) };
        }

        private async Task<SyncDeviceStatus> ReadDeviceAsync(string identity, CancellationToken cancellationToken)
        {
            var status = SyncJson.Read<SyncDeviceStatus>(await documents.ReadAsync(DeviceKind, DeviceKey(identity), cancellationToken).ConfigureAwait(false));
            if (status != null)
                status.State = status.StateAt(Now, Policy);
            return status;
        }

        // Every contact: the clock, the version, and a device that comes back.
        private void NoteContact(SyncDeviceStatus status, SyncClientInfo info, PushWork work, bool push)
        {
            var now = Now;
            var policy = Policy;
            if (status.State == DeviceState.Expired && OffersSnapshots)
                status.NeedsSnapshot = true;
            if (status.State == DeviceState.Late || status.State == DeviceState.Expired)
                work.Note("device", status.Identity, $"Is back after {(now - status.LastContactUtc).TotalDays:0} days.");
            if (push)
                status.LastPushUtc = now;
            else
                status.LastFetchUtc = now;
            status.State = status.StateAt(now, policy);
            if (info?.SchemaVersion != null)
                status.SchemaVersion = info.SchemaVersion;
            if (info?.SentUtc is DateTime sent)
            {
                var difference = sent - now;
                bool wrong = difference.Duration() > policy.MaxClockDifference;
                if (wrong && !status.ClockIsWrong)
                    work.Note("clock", status.Identity, $"Its clock is {difference.Duration().TotalMinutes:0} minutes {(difference > TimeSpan.Zero ? "ahead" : "behind")}.");
                status.ClockDifferenceSeconds = Math.Round(difference.TotalSeconds);
                status.ClockIsWrong = wrong;
            }
        }

        /// <summary>Every device that ever pushed or fetched, with its state now and how many deltas it does not have yet.</summary>
        public async Task<IReadOnlyList<SyncDeviceStatus>> GetDevicesAsync(CancellationToken cancellationToken = default)
        {
            var policy = Policy;
            var result = (await documents.ListAsync(DeviceKind, null, int.MaxValue, cancellationToken).ConfigureAwait(false)).Select(d => SyncJson.Read<SyncDeviceStatus>(d.Json)).ToList();
            foreach (var status in result)
                status.State = status.StateAt(Now, policy);
            // Read once, from the device that is furthest behind.
            string first = result.Where(d => d.State != DeviceState.Blocked).Select(d => d.ReceivedIndex ?? "").DefaultIfEmpty(Pending).Min(StringComparer.Ordinal);
            var deltas = first == Pending ? new List<(string Index, string Identity)>() : (await store.GetDeltasAsync(first, cancellationToken).ConfigureAwait(false)).Select(d => (d.Index, d.Identity)).ToList();
            foreach (var status in result)
                status.Behind = deltas.Count(d => d.Identity != status.Identity && IsAfter(d.Index, status.ReceivedIndex));
            return result.OrderBy(d => d.Identity, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Stops a lost, stolen or retired device. Changes that it still has stay on it until it is unblocked.</summary>
        public Task BlockDeviceAsync(string identity, string reason, string by, CancellationToken cancellationToken = default)
            => ChangeDeviceAsync(identity, $"Blocked by {by}{(string.IsNullOrEmpty(reason) ? "" : ": " + reason)}.", d => { d.Blocked = true; d.BlockedReason = reason; }, cancellationToken);

        public Task UnblockDeviceAsync(string identity, string by, CancellationToken cancellationToken = default)
            => ChangeDeviceAsync(identity, $"Unblocked by {by}.", d => { d.Blocked = false; d.BlockedReason = null; }, cancellationToken);

        /// <summary>Treats the device as active until a date, for example for a planned trip.</summary>
        public Task ExtendDeviceAsync(string identity, DateTime untilUtc, string by, CancellationToken cancellationToken = default)
            => ChangeDeviceAsync(identity, $"Counts as active until {untilUtc:yyyy-MM-dd}, by {by}.", d => { d.ExtendedUntilUtc = untilUtc; d.NeedsSnapshot = false; }, cancellationToken);

        /// <summary>The device has the data of a snapshot up to an index.</summary>
        public Task SnapshotReceivedAsync(string identity, string index, CancellationToken cancellationToken = default)
            => ChangeDeviceAsync(identity, "Started from a snapshot.", d => { d.NeedsSnapshot = false; d.ReceivedIndex = index; d.LastFetchUtc = Now; }, cancellationToken);

        private async Task ChangeDeviceAsync(string identity, string text, Action<SyncDeviceStatus> change, CancellationToken cancellationToken)
        {
            var work = new PushWork(this);
            await EnterAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var status = await work.GetDeviceAsync(identity, cancellationToken).ConfigureAwait(false);
                change(status);
                work.Note("device", identity, text);
                await documents.WriteAsync(work.Documents.Append(DeviceDocument(status, null)).ToList(), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
            foreach (var action in work.Raise)
                action();
        }

        private SyncDocument EventDocument(SyncEvent item) => new SyncDocument { Kind = EventKind, Key = Guid.NewGuid().ToString("N"), Json = SyncJson.Write(item) };

        /// <summary>What happened on the node, the newest first.</summary>
        public async Task<IReadOnlyList<SyncEvent>> GetEventsAsync(int limit = 100, CancellationToken cancellationToken = default)
            => (await documents.ListAsync(EventKind, null, limit, cancellationToken).ConfigureAwait(false)).Select(d => SyncJson.Read<SyncEvent>(d.Json)).ToList();

        /// <summary>Adds a line to the history.</summary>
        public async Task RecordEventAsync(string type, string device, string text, CancellationToken cancellationToken = default)
        {
            var item = new SyncEvent { Utc = Now, Type = type, Device = device, Text = text };
            await documents.WriteAsync(new[] { EventDocument(item) }, cancellationToken).ConfigureAwait(false);
            EventRecorded?.Invoke(this, item);
        }

        private async Task<string> CheckSignatureAsync(IDelta delta, DeltaPayload payload, EffectivePolicy policy, PushWork work, CancellationToken cancellationToken)
        {
            if (policy.Signatures == SignatureMode.Off)
                return null;
            string problem = null;
            if (payload.Signature == null)
                problem = "The delta is not signed.";
            else if (!((options.Keys == null ? null : await options.Keys.GetPublicKeyAsync(delta.Identity, payload.KeyId, cancellationToken).ConfigureAwait(false)) is string key))
                problem = "The delta is signed with a key that is not known or was revoked.";
            else if (!SyncSigner.Verify(SyncSigner.ContentOf(delta, payload), payload.Signature, key))
                problem = "The signature does not match the delta.";
            if (problem == null)
                return null;
            work.Note("signature", delta.Identity, problem);
            return policy.Signatures == SignatureMode.Required ? problem : null;
        }
    }
}
