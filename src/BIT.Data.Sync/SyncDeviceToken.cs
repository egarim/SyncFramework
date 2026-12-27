using System;
using System.Security.Cryptography;
using System.Text;

namespace BIT.Data.Sync
{
    /// <summary>
    /// The secret of one device. The device keeps the token, in the secure storage of its system; the server keeps only its hash.
    /// </summary>
    public static class SyncDeviceToken
    {
        /// <summary>The scheme of the Authorization header: <c>Authorization: SyncDevice {token}</c>. Use it over HTTPS only.</summary>
        public const string Scheme = "SyncDevice";

        /// <summary>A new random token of 256 bits. Show it once, when the device is set up.</summary>
        public static string Create() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        /// <summary>The hash to store on the server. A random token needs no salt or slow hash.</summary>
        public static string Hash(string token)
        {
            if (string.IsNullOrEmpty(token))
                throw new ArgumentException("A token cannot be null or empty.", nameof(token));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        }
    }
}
