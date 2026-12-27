using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace BIT.Data.Sync
{
    /// <summary>
    /// The content of a delta in format 2 (<see cref="DeltaFormat.RowChanges"/>): the changed rows, and what the device knew
    /// when it changed them.
    /// </summary>
    /// <remarks>
    /// Written as <c>{"format":"bit.delta/2","keyId":...,"signature":...,"body":{"schemaVersion":...,"lastSeenIndex":...,"previousHash":...,"changes":[...]}}</c>,
    /// without the members that have no value. Reading is as strict as for <see cref="RowChangeSerializer"/>.
    /// </remarks>
    public sealed class DeltaPayload
    {
        /// <summary>The value of the "format" member.</summary>
        public const string FormatId = "bit.delta/2";

        private const string Context = "(delta)";
        private static readonly HashSet<string> members = new HashSet<string>(StringComparer.Ordinal) { "format", "keyId", "signature", "body" };
        private static readonly HashSet<string> bodyMembers = new HashSet<string>(StringComparer.Ordinal) { "schemaVersion", "lastSeenIndex", "previousHash", "changes" };

        /// <summary>The changed rows, in the order they were saved.</summary>
        public List<RowChange> Changes { get; set; } = new List<RowChange>();

        /// <summary>The version of the database schema of the app that made the change, or null when the app does not tell it.</summary>
        public string SchemaVersion { get; set; }

        /// <summary>
        /// The last server index the device had received when it made the change. A change with a higher index was unknown to it,
        /// whatever its clock says.
        /// </summary>
        public string LastSeenIndex { get; set; }

        /// <summary>Reserved for signed deltas: the hash of the previous delta of the same device.</summary>
        public string PreviousHash { get; set; }

        /// <summary>Reserved for signed deltas: the key that signed the body.</summary>
        public string KeyId { get; set; }

        /// <summary>Reserved for signed deltas: the signature of the body.</summary>
        public string Signature { get; set; }

        /// <summary>
        /// Reads the payload of <paramref name="delta"/>. Returns false when it is in another format, such as format 1.
        /// </summary>
        /// <exception cref="RowChangeSerializationException">The payload is in format 2 but malformed.</exception>
        public static bool TryRead(IDelta delta, out DeltaPayload payload)
        {
            if (delta == null)
                throw new ArgumentNullException(nameof(delta));
            payload = null;
            if (delta.Operation == null)
                return false;
            return TryRead(SerializationHelper.DecompressCore(delta.Operation), out payload);
        }

        /// <summary>
        /// Reads a decompressed payload. Returns false when it is in another format, such as format 1.
        /// </summary>
        /// <exception cref="RowChangeSerializationException">The payload is in format 2 but malformed.</exception>
        public static bool TryRead(byte[] data, out DeltaPayload payload)
        {
            payload = null;
            // Format 1 is a JSON array; format 2 is a JSON object.
            if (data == null || data.FirstOrDefault(b => b != ' ' && b != '\t' && b != '\r' && b != '\n') != (byte)'{')
                return false;
            using (var document = RowChangeSerializer.Parse(data))
            {
                payload = RowChangeSerializer.Guarded(() => Read(document.RootElement), Context);
                return true;
            }
        }

        /// <summary>Serializes the payload to UTF-8 JSON.</summary>
        /// <exception cref="RowChangeSerializationException">A row change is incomplete or a value type is not allowed.</exception>
        public byte[] Serialize()
        {
            var changes = (Changes ?? new List<RowChange>()).Select(RowChangeSerializer.Encode).ToList();
            return RowChangeSerializer.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("format", FormatId);
                WriteOptional(writer, "keyId", KeyId);
                WriteOptional(writer, "signature", Signature);
                writer.WriteStartObject("body");
                WriteOptional(writer, "schemaVersion", SchemaVersion);
                WriteOptional(writer, "lastSeenIndex", LastSeenIndex);
                WriteOptional(writer, "previousHash", PreviousHash);
                writer.WriteStartArray("changes");
                foreach (var change in changes)
                    RowChangeSerializer.WriteRow(writer, change);
                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WriteEndObject();
            });
        }

        private static DeltaPayload Read(JsonElement root)
        {
            var outer = RowChangeSerializer.ReadMembers(root, members, Context);
            var format = RowChangeSerializer.RequireString(outer, "format", Context);
            if (format != FormatId)
                throw new RowChangeSerializationException($"The delta has format '{format}'; only '{FormatId}' is supported.", rejectedType: format);
            if (!outer.TryGetValue("body", out var bodyElement) || bodyElement.ValueKind != JsonValueKind.Object)
                throw new RowChangeSerializationException("The delta has no body.");
            var body = RowChangeSerializer.ReadMembers(bodyElement, bodyMembers, Context);
            if (!body.TryGetValue("changes", out var changes) || changes.ValueKind != JsonValueKind.Array)
                throw new RowChangeSerializationException("The delta has no 'changes' array.");
            return new DeltaPayload
            {
                KeyId = Optional(outer, "keyId"),
                Signature = Optional(outer, "signature"),
                SchemaVersion = Optional(body, "schemaVersion"),
                LastSeenIndex = Optional(body, "lastSeenIndex"),
                PreviousHash = Optional(body, "previousHash"),
                Changes = changes.EnumerateArray().Select(RowChangeSerializer.ReadRow).ToList()
            };
        }

        private static string Optional(Dictionary<string, JsonElement> from, string member)
            => from.ContainsKey(member) ? RowChangeSerializer.RequireString(from, member, Context) : null;

        private static void WriteOptional(Utf8JsonWriter writer, string member, string value)
        {
            if (value != null)
                writer.WriteString(member, value);
        }
    }
}
