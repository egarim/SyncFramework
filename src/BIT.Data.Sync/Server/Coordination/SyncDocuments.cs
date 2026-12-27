using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Server
{
    /// <summary>
    /// Something the server remembers about a node besides its deltas: a row, a conflict, a device.
    /// </summary>
    public sealed class SyncDocument
    {
        /// <summary>Up to 16 characters.</summary>
        public string Kind { get; set; }

        /// <summary>Up to 128 characters, unique inside its kind.</summary>
        public string Key { get; set; }

        /// <summary>Up to 64 characters, to list documents by; empty when there is nothing to list by.</summary>
        public string Status { get; set; } = "";

        /// <summary>The content, or null to delete the document.</summary>
        public string Json { get; set; }
    }

    /// <summary>
    /// Keeps the documents of one node. BIT.Data.Sync.EfCore has one for relational databases.
    /// </summary>
    public interface ISyncDocumentStore
    {
        /// <summary>The content of a document, or null when there is none.</summary>
        Task<string> ReadAsync(string kind, string key, CancellationToken cancellationToken);

        /// <summary>The documents of a kind, the last written first; with a status only those.</summary>
        Task<IReadOnlyList<SyncDocument>> ListAsync(string kind, string status, int limit, CancellationToken cancellationToken);

        /// <summary>Writes, replaces or deletes the documents, all of them or none.</summary>
        Task WriteAsync(IReadOnlyCollection<SyncDocument> documents, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Keeps the documents in memory, for tests and for nodes whose deltas are in memory too.
    /// </summary>
    public sealed class MemorySyncDocumentStore : ISyncDocumentStore
    {
        private readonly Dictionary<(string Kind, string Key), (string Status, string Json, long Order)> documents = new Dictionary<(string, string), (string, string, long)>();
        private long order;

        public Task<string> ReadAsync(string kind, string key, CancellationToken cancellationToken)
        {
            lock (documents)
                return Task.FromResult(documents.TryGetValue((kind, key), out var document) ? document.Json : null);
        }

        public Task<IReadOnlyList<SyncDocument>> ListAsync(string kind, string status, int limit, CancellationToken cancellationToken)
        {
            lock (documents)
                return Task.FromResult<IReadOnlyList<SyncDocument>>(documents
                    .Where(d => d.Key.Kind == kind && (status == null || d.Value.Status == status))
                    .OrderByDescending(d => d.Value.Order).Take(limit)
                    .Select(d => new SyncDocument { Kind = kind, Key = d.Key.Key, Status = d.Value.Status, Json = d.Value.Json }).ToList());
        }

        public Task WriteAsync(IReadOnlyCollection<SyncDocument> changes, CancellationToken cancellationToken)
        {
            lock (documents)
            {
                foreach (var change in changes)
                {
                    if (change.Json == null)
                        documents.Remove((change.Kind, change.Key));
                    else
                        documents[(change.Kind, change.Key)] = (change.Status ?? "", change.Json, ++order);
                }
            }
            return Task.CompletedTask;
        }
    }

    internal static class SyncJson
    {
        public static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new RowChangeConverter(), new JsonStringEnumConverter() }
        };

        public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);

        public static T Read<T>(string json) => json == null ? default : JsonSerializer.Deserialize<T>(json, Options);

        /// <summary>A key for any number of parts, short enough for every database and the same whatever their letter case rules are.</summary>
        public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        private sealed class RowChangeConverter : JsonConverter<RowChange>
        {
            public override RowChange Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                using var document = JsonDocument.ParseValue(ref reader);
                return RowChangeSerializer.Deserialize(Encoding.UTF8.GetBytes(document.RootElement.GetRawText()));
            }

            public override void Write(Utf8JsonWriter writer, RowChange value, JsonSerializerOptions options)
                => writer.WriteRawValue(RowChangeSerializer.Serialize(value));
        }
    }
}
