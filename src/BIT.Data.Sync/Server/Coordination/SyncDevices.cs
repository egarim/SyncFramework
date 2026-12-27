using System;
using System.Globalization;
using System.Linq;

namespace BIT.Data.Sync.Server
{
    public enum DeviceState
    {
        Active,
        /// <summary>No contact for a while; its changes are treated as late.</summary>
        Late,
        /// <summary>Away for too long: it must start again from a snapshot, after it sent its own changes.</summary>
        Expired,
        /// <summary>Lost, stolen or retired. It can neither push nor fetch.</summary>
        Blocked
    }

    /// <summary>What a node knows about a device.</summary>
    public sealed class SyncDeviceStatus
    {
        public string Identity { get; set; }
        public DeviceState State { get; set; }
        public DateTime FirstSeenUtc { get; set; }
        public DateTime? LastPushUtc { get; set; }
        public DateTime? LastFetchUtc { get; set; }

        /// <summary>The device has everything up to this index.</summary>
        public string ReceivedIndex { get; set; }

        /// <summary>The changes of others that the device does not have yet. Filled in when devices are listed.</summary>
        public int Behind { get; set; }
        public string SchemaVersion { get; set; }

        /// <summary>How far the device's clock is ahead of the server's, or behind when negative.</summary>
        public double? ClockDifferenceSeconds { get; set; }

        /// <summary>True when the difference is more than the policy allows.</summary>
        public bool ClockIsWrong { get; set; }
        public bool Blocked { get; set; }
        public string BlockedReason { get; set; }

        /// <summary>Until then the device counts as active.</summary>
        public DateTime? ExtendedUntilUtc { get; set; }

        /// <summary>The groups of its login, as of its last push.</summary>
        public System.Collections.Generic.List<string> Groups { get; set; }

        /// <summary>True when the device must start again from a snapshot.</summary>
        public bool NeedsSnapshot { get; set; }

        /// <summary>The index of the last snapshot that the device asked for.</summary>
        public string SnapshotIndex { get; set; }

        public DateTime LastContactUtc => new[] { FirstSeenUtc, LastPushUtc ?? DateTime.MinValue, LastFetchUtc ?? DateTime.MinValue }.Max();

        internal DeviceState StateAt(DateTime utc, EffectivePolicy policy)
        {
            if (Blocked)
                return DeviceState.Blocked;
            if (ExtendedUntilUtc > utc)
                return DeviceState.Active;
            var away = utc - LastContactUtc;
            return away > policy.ExpiredAfter ? DeviceState.Expired : away > policy.LateAfter ? DeviceState.Late : DeviceState.Active;
        }
    }

    /// <summary>What a device tells about itself with each request. Without a device login it is only a claim.</summary>
    public sealed class SyncClientInfo
    {
        /// <summary>The version of the app's database schema.</summary>
        public string SchemaVersion { get; set; }

        /// <summary>The device's clock when it sent the request.</summary>
        public DateTime? SentUtc { get; set; }
    }

    public static class SchemaVersions
    {
        /// <summary>Compares "9" with "10" and "2.1" with "2.10" by their numbers, and other text letter by letter. No version is the oldest.</summary>
        public static bool IsOlder(string version, string than)
        {
            if (string.IsNullOrEmpty(than))
                return false;
            if (string.IsNullOrEmpty(version))
                return true;
            string[] a = version.Split('.'), b = than.Split('.');
            for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
            {
                string x = i < a.Length ? a[i] : "0", y = i < b.Length ? b[i] : "0";
                int order = long.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out long m) && long.TryParse(y, NumberStyles.None, CultureInfo.InvariantCulture, out long n)
                    ? m.CompareTo(n) : string.CompareOrdinal(x, y);
                if (order != 0)
                    return order < 0;
            }
            return false;
        }
    }
}
