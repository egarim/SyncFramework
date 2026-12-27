using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Serialization.Json;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace BIT.Data.Sync.Client
{

    public class SyncFrameworkHttpClient : ISyncFrameworkClient, ISyncSnapshotClient
    {
        private const string PushRequestUri = "Push";
        private const string FetchRequestUri = "Fetch?";
        private const string HandShakeRequestUri = "HandShake";

        HttpClient _httpClient;
        string requestUri;
        public string ServerNodeId { get; }
        public SyncFrameworkHttpClient(HttpClient httpClient, string serverNodeId)
        {

            _httpClient = httpClient;
            _httpClient.DefaultRequestHeaders.Add("NodeId", serverNodeId);
            this.ServerNodeId = serverNodeId;
        }
        public SyncFrameworkHttpClient(string BaseAddress, string NodeId) : this(new HttpClient() { BaseAddress = new Uri(BaseAddress) }, NodeId)
        {

        }
        public virtual async Task<PushOperationResponse> PushAsync(IEnumerable<IDelta> Deltas, CancellationToken cancellationToken = default)
        {
            PushOperationResponse pushOperationResponse = null;
            try
            {
                HttpResponseMessage httpResponseMessage = await PushCore(Deltas, cancellationToken).ConfigureAwait(false);
                if (httpResponseMessage.IsSuccessStatusCode)
                {
                    string content = await httpResponseMessage.Content.ReadAsStringAsync();
                    using (var ms = new MemoryStream(Encoding.Unicode.GetBytes(content)))
                    {

                        DataContractJsonSerializer deserialized = new DataContractJsonSerializer(typeof(PushOperationResponse));
                        pushOperationResponse = (PushOperationResponse)deserialized.ReadObject(ms);
                    }


                    //pushOperationResponse= JsonSerializer.Deserialize<PushOperationResponse>(content);

                }
                else
                {
                    string body = await httpResponseMessage.Content.ReadAsStringAsync().ConfigureAwait(false);
                    pushOperationResponse = new PushOperationResponse
                    {
                        Success = false,
                        AccessDenied = IsAccessDenied(httpResponseMessage),
                        Message = $"The server answered {(int)httpResponseMessage.StatusCode} {httpResponseMessage.ReasonPhrase} to the push. {ReadReason(body)}".Trim()
                    };
                }
                return pushOperationResponse;
            }
            catch (Exception ex)
            {

                pushOperationResponse = new PushOperationResponse();
                pushOperationResponse.Success = false;
                pushOperationResponse.Message = $"An error occurred while pushing deltas to the server.{ex.Message}";
                return pushOperationResponse;
            }
           
        }

        private async Task<HttpResponseMessage> PushCore(IEnumerable<IDelta> Deltas, CancellationToken cancellationToken)
        {
            List<Delta> ToSerialize = new List<Delta>();
            foreach (IDelta delta in Deltas)
            {
                ToSerialize.Add(new Delta(delta));
                cancellationToken.ThrowIfCancellationRequested();
            }


            DataContractJsonSerializer js = new DataContractJsonSerializer(typeof(List<Delta>));
            MemoryStream msObj = new MemoryStream();
            js.WriteObject(msObj, ToSerialize);
            msObj.Position = 0;
            StreamReader sr = new StreamReader(msObj);
            string jsonDeltas = sr.ReadToEnd();

            var data = new StringContent(jsonDeltas, Encoding.UTF8, "application/json");
            if (System.Diagnostics.Debugger.IsAttached)
            {
                DebugRequests(PushRequestUri);
            }


            return await SendAsync(new HttpRequestMessage(HttpMethod.Post, PushRequestUri) { Content = data }, cancellationToken).ConfigureAwait(false);
        }

        public virtual async Task<FetchOperationResponse> FetchAsync(string startIndex, string identity, CancellationToken cancellationToken = default)
        {
            try
            {
                using HttpResponseMessage httpResponseMessage = await FetchCore(startIndex, identity, FetchRequestUri, cancellationToken).ConfigureAwait(false);
                string responseString = await httpResponseMessage.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!httpResponseMessage.IsSuccessStatusCode)
                {
                    return new FetchOperationResponse
                    {
                        Success = false,
                        AccessDenied = IsAccessDenied(httpResponseMessage),
                        Message = $"An error occurred while fetching deltas from the server: it answered {(int)httpResponseMessage.StatusCode} {httpResponseMessage.ReasonPhrase}. {ReadReason(responseString)}".Trim()
                    };
                }

                using (var ms = new MemoryStream(Encoding.Unicode.GetBytes(responseString)))
                {


                    DataContractJsonSerializer deserialized = new DataContractJsonSerializer(typeof(FetchOperationResponse));
                    FetchOperationResponse response = (FetchOperationResponse)deserialized.ReadObject(ms);

                    return response;
                }

            }
            catch (Exception ex)
            {

                FetchOperationResponse fetchOperationResponse = new FetchOperationResponse();
                fetchOperationResponse.Success = false;
                fetchOperationResponse.Message = $"An error occurred while fetching deltas from the server: {ex.Message}";
                return fetchOperationResponse;
            }
          


        }

        private static bool IsAccessDenied(HttpResponseMessage response)
            => response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden;

        // A refusal carries a normal response, whose message is worth more than its JSON.
        private static string ReadReason(string body)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty(nameof(SyncServerResponseBase.Message), out var message) && message.ValueKind == JsonValueKind.String)
                    return message.GetString();
            }
            catch (JsonException)
            {
                // Not from a sync server, for example a proxy.
            }
            return body;
        }

        /// <summary>
        /// Logs this device in with the token that the server's administrator created for it. Use it with an HTTPS address only.
        /// </summary>
        public void SetDeviceToken(string token)
            => _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(SyncDeviceToken.Scheme, token);

        private async Task<HttpResponseMessage> FetchCore(string startIndex, string identity, string EndPoint, CancellationToken cancellationToken)
        {
            if (startIndex == null)
                startIndex = "";


            var QueryParams = new Dictionary<string, string>();
            QueryParams.Add(nameof(startIndex), startIndex.ToString());
            QueryParams.Add(nameof(identity), identity);
            cancellationToken.ThrowIfCancellationRequested();
            var query = HttpUtility.ParseQueryString("");
            foreach (KeyValuePair<string, string> CurrentParam in QueryParams)
            {
                query[CurrentParam.Key] = CurrentParam.Value;
            }

            requestUri = $"{EndPoint}{query}";
            if (System.Diagnostics.Debugger.IsAttached)
            {
                DebugRequests(requestUri);
            }


            return await SendAsync(new HttpRequestMessage(HttpMethod.Get, requestUri), cancellationToken).ConfigureAwait(false);
        }


        /// <summary>
        /// Gets or sets the version of the app's schema, which the server compares with its policy.
        /// </summary>
        public string SchemaVersion { get; set; }

        /// <summary>The header with <see cref="SchemaVersion"/>.</summary>
        public const string SchemaVersionHeader = "SyncSchemaVersion";

        /// <summary>The header with the device's clock.</summary>
        public const string SentHeader = "SyncSentUtc";

        /// <summary>
        /// Sends a request with what the server wants to know about the device.
        /// </summary>
        protected internal async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken, HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
        {
            using (request)
            {
                request.Headers.Add(SentHeader, DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                if (SchemaVersion != null)
                    request.Headers.Add(SchemaVersionHeader, SchemaVersion);
                return await _httpClient.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public virtual async Task<SnapshotOperationResponse> GetSnapshotAsync(string identity, CancellationToken cancellationToken)
        {
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, $"Snapshot?identity={Uri.EscapeDataString(identity ?? "")}"), cancellationToken).ConfigureAwait(false);
            // A server of an older version has no snapshots.
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new SnapshotOperationResponse { Success = true, ServerNodeId = ServerNodeId, ClientNodeId = identity };
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return new SnapshotOperationResponse { AccessDenied = IsAccessDenied(response), Message = $"The server answered {(int)response.StatusCode} {response.ReasonPhrase} to the request for a snapshot. {ReadReason(body)}".Trim() };
            return JsonSerializer.Deserialize<SnapshotOperationResponse>(body);
        }

        /// <inheritdoc/>
        public virtual async Task DownloadSnapshotAsync(string identity, string snapshotId, long from, Stream destination, CancellationToken cancellationToken)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"SnapshotFile?identity={Uri.EscapeDataString(identity ?? "")}&id={Uri.EscapeDataString(snapshotId)}");
            if (from > 0)
                request.Headers.Range = new RangeHeaderValue(from, null);
            using var response = await SendAsync(request, cancellationToken, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            // A proxy can ignore the range and send everything.
            if (from > 0 && response.StatusCode != HttpStatusCode.PartialContent)
            {
                var skipped = new byte[81920];
                for (long left = from; left > 0;)
                {
                    int read = await content.ReadAsync(skipped, 0, (int)Math.Min(left, skipped.Length), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                        throw new IOException("The snapshot is shorter than expected.");
                    left -= read;
                }
            }
            await content.CopyToAsync(destination, 81920, cancellationToken).ConfigureAwait(false);
        }

        void DebugRequests(string Uri)
        {
            Debug.WriteLine($"{this._httpClient.BaseAddress}/{Uri}");
        }

        public async Task<FetchOperationResponse> HandShake(CancellationToken cancellationToken)
        {
            try
            {
                string responseString = "";
                responseString = await _httpClient.GetStringAsync(HandShakeRequestUri).ConfigureAwait(false);
                using (var ms = new MemoryStream(Encoding.Unicode.GetBytes(responseString)))
                {



                    DataContractJsonSerializer deserialized = new DataContractJsonSerializer(typeof(FetchOperationResponse));
                    FetchOperationResponse response = (FetchOperationResponse)deserialized.ReadObject(ms);

                    return response;
                }


            }
            catch (Exception ex)
            {

                FetchOperationResponse fetchOperationResponse = new FetchOperationResponse();
                fetchOperationResponse.Success = false;
                fetchOperationResponse.Message = $"An error occurred while fetching deltas from the server: {ex.Message}";
                return fetchOperationResponse;
            }
        }

       
    }
}
