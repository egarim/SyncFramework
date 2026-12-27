using BIT.Data.Sync.Client;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Server
{
    /// <summary>Knows the public keys of the devices.</summary>
    public interface ISyncKeyStore
    {
        /// <summary>The public key as <see cref="SyncSigner.PublicKey"/> gives it, or null when it is not known or was revoked.</summary>
        Task<string> GetPublicKeyAsync(string identity, string keyId, CancellationToken cancellationToken);
    }

    public sealed class InMemorySyncKeyStore : ISyncKeyStore
    {
        private readonly ConcurrentDictionary<(string, string), string> keys = new ConcurrentDictionary<(string, string), string>();

        public void Add(string identity, string publicKey) => keys[(identity, SyncSigner.KeyIdOf(publicKey))] = publicKey;

        public void Revoke(string identity, string publicKey) => keys.TryRemove((identity, SyncSigner.KeyIdOf(publicKey)), out _);

        public Task<string> GetPublicKeyAsync(string identity, string keyId, CancellationToken cancellationToken)
            => Task.FromResult(keyId != null && keys.TryGetValue((identity, keyId), out var key) ? key : null);
    }

    /// <summary>
    /// Signs with ECDSA P-256, to prove which device made a change after it left the device.
    /// </summary>
    public sealed class SyncSigner : IDisposable
    {
        private readonly ECDsa key;

        /// <param name="key">A P-256 key with its private part. Keep it in the secure storage of the device.</param>
        public SyncSigner(ECDsa key)
        {
            this.key = key ?? throw new ArgumentNullException(nameof(key));
            PublicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
            KeyId = KeyIdOf(PublicKey);
        }

        /// <summary>Give this to the server when the device is registered.</summary>
        public string PublicKey { get; }
        public string KeyId { get; }

        public static string KeyIdOf(string publicKey) => Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(publicKey))).Substring(0, 16);

        /// <summary>A signed copy of the delta. Everything but its index and date is covered; deltas with SQL text stay as they are.</summary>
        public Delta Sign(IDelta delta)
        {
            var result = new Delta(delta);
            if (!DeltaPayload.TryRead(delta, out var payload))
                return result;
            payload.KeyId = KeyId;
            payload.Signature = Sign(ContentOf(delta, payload));
            result.Operation = SerializationHelper.CompressCore(payload.Serialize());
            return result;
        }

        public string Sign(byte[] content) => Convert.ToBase64String(key.SignData(content, HashAlgorithmName.SHA256));

        public static bool Verify(byte[] content, string signature, string publicKey)
        {
            try
            {
                using var key = ECDsa.Create();
                key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
                return key.VerifyData(content, Convert.FromBase64String(signature), HashAlgorithmName.SHA256);
            }
            catch (Exception ex) when (ex is FormatException || ex is CryptographicException)
            {
                return false;
            }
        }

        internal static byte[] ContentOf(IDelta delta, DeltaPayload payload)
        {
            string signature = payload.Signature;
            payload.Signature = null;
            try
            {
                return Encoding.UTF8.GetBytes($"{delta.DeltaId}\n{delta.Identity}\n{delta.Epoch.ToString("R", CultureInfo.InvariantCulture)}\n").Concat(payload.Serialize()).ToArray();
            }
            finally
            {
                payload.Signature = signature;
            }
        }

        public void Dispose() => key.Dispose();
    }

    /// <summary>Signs the deltas of a device while they are pushed.</summary>
    public sealed class SigningSyncClient : ISyncFrameworkClient, ISyncSnapshotClient
    {
        private readonly ISyncFrameworkClient inner;
        private readonly SyncSigner signer;

        public SigningSyncClient(ISyncFrameworkClient inner, SyncSigner signer)
        {
            this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
            this.signer = signer ?? throw new ArgumentNullException(nameof(signer));
        }

        /// <summary>The client that does the work.</summary>
        public ISyncFrameworkClient Inner => inner;

        public Task<PushOperationResponse> PushAsync(IEnumerable<IDelta> Deltas, CancellationToken cancellationToken)
            => inner.PushAsync(Deltas.Select(d => (IDelta)signer.Sign(d)).ToList(), cancellationToken);

        public Task<FetchOperationResponse> FetchAsync(string startIndex, string identity, CancellationToken cancellationToken)
            => inner.FetchAsync(startIndex, identity, cancellationToken);

        public Task<FetchOperationResponse> HandShake(CancellationToken cancellationToken) => inner.HandShake(cancellationToken);

        public Task<SnapshotOperationResponse> GetSnapshotAsync(string identity, CancellationToken cancellationToken)
            => (inner as ISyncSnapshotClient)?.GetSnapshotAsync(identity, cancellationToken) ?? Task.FromResult(new SnapshotOperationResponse { Success = true });

        public Task DownloadSnapshotAsync(string identity, string snapshotId, long from, System.IO.Stream destination, CancellationToken cancellationToken)
            => ((ISyncSnapshotClient)inner).DownloadSnapshotAsync(identity, snapshotId, from, destination, cancellationToken);
    }
}
