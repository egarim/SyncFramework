
using BIT.Data.Sync.Server;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using BIT.Data.Sync.Client;
using System.Text.RegularExpressions;
using System.Text.Json;


namespace BIT.Data.Sync.AspNetCore.Controllers
{
    
    public abstract class SyncControllerBase : ControllerBase
    {


        protected readonly ILogger<SyncControllerBase> _logger;
        protected readonly ISyncFrameworkServer _SyncServer;
        protected string GetHeader(string HeaderName)
        {
            Microsoft.Extensions.Primitives.StringValues stringValues = HttpContext.Request.Headers[HeaderName];
            return stringValues;
        }


        public SyncControllerBase(ILogger<SyncControllerBase> logger, ISyncFrameworkServer SyncServer)
        {
            _logger = logger;
            _SyncServer = SyncServer;
        }
        /// <summary>
        /// Asks the server's <see cref="ISyncAccessPolicy"/>, when it has one, and sets the status code of a refusal.
        /// Without a policy every caller is allowed and the result has no device.
        /// </summary>
        /// <param name="operation">What the caller asks for</param>
        /// <param name="nodeId">The server node</param>
        /// <param name="identity">The identity in the request, or null when it does not name one</param>
        protected virtual async Task<SyncAccessResult> AuthorizeAsync(SyncOperation operation, string nodeId, string identity)
        {
            var policy = HttpContext.RequestServices.GetService<ISyncAccessPolicy>();
            if (policy == null)
                return SyncAccessResult.Allow(null);
            var result = await policy.AuthorizeAsync(new SyncAccessRequest(operation, nodeId, identity, await GetCallerAsync()), HttpContext.RequestAborted);
            if (result.Status != SyncAccessStatus.Allowed)
            {
                Response.StatusCode = result.Status == SyncAccessStatus.NotAuthenticated ? 401 : 403;
                _logger.LogWarning("{Operation} on node {NodeId} refused: {Reason}", operation, nodeId, result.Reason);
            }
            return result;
        }

        // A device token is checked here and not through the application's default login, which it must not replace.
        private async Task<ClaimsPrincipal> GetCallerAsync()
        {
            var schemes = HttpContext.RequestServices.GetService<IAuthenticationSchemeProvider>();
            if (schemes == null || await schemes.GetSchemeAsync(SyncDeviceToken.Scheme) == null)
                return HttpContext.User;
            var result = await HttpContext.AuthenticateAsync(SyncDeviceToken.Scheme);
            if (result.Succeeded)
                return result.Principal;
            // With a token that is not valid the caller is nobody, even when it also has another login.
            return result.None ? HttpContext.User : new ClaimsPrincipal();
        }

        [HttpPost(nameof(Push))]
        public virtual async Task<string> Push()
        {
            PushOperationResponse pushOperationResponse = new PushOperationResponse();
            try
            {
               
                string NodeId = GetHeader("NodeId");
                // Before reading the body, so a caller that is not logged in cannot make the server parse anything.
                var access = await AuthorizeAsync(SyncOperation.Push, NodeId, null);
                if (access.Status != SyncAccessStatus.Allowed)
                    return CreatePushResponse(Refused(pushOperationResponse, access));
                var stream = new StreamReader(this.Request.Body);
                var body = await stream.ReadToEndAsync();


                using (var ms = new MemoryStream(Encoding.Unicode.GetBytes(body)))
                {

                    DataContractJsonSerializer deserialized = new DataContractJsonSerializer(typeof(List<Delta>));
                    List<Delta> Deltas = (List<Delta>)deserialized.ReadObject(ms);
                    pushOperationResponse.ClientNodeId = Deltas.FirstOrDefault()?.Identity;
                    // Every delta, not only the first: one push must not bring the changes of another device.
                    foreach (var identity in Deltas.Select(d => d.Identity ?? "").Distinct())
                    {
                        access = await AuthorizeAsync(SyncOperation.Push, NodeId, identity);
                        if (access.Status != SyncAccessStatus.Allowed)
                            return CreatePushResponse(Refused(pushOperationResponse, access));
                    }
                    pushOperationResponse = await _SyncServer.PushAsync(NodeId, Deltas, access.Device, new CancellationToken(), GetClientInfo());
                    if (pushOperationResponse.AccessDenied)
                        Response.StatusCode = 403;
                    _logger.LogInformation(pushOperationResponse.Message);
                    foreach (var refused in pushOperationResponse.RefusedDeltas)
                        _logger.LogWarning("Delta {DeltaId} refused: {Reason}", refused.DeltaId, refused.Reason);
                    foreach (var held in pushOperationResponse.HeldDeltas)
                        _logger.LogWarning("Delta {DeltaId} waits for a decision: {Reason}", held.DeltaId, held.Reason);
                    Debug.WriteLine(pushOperationResponse.Message);
                }
            }
            catch (NodeNotFoundException argEx)
            {
                _logger.LogError(argEx, "An argument null exception occurred.");
                pushOperationResponse.Success = false;
                pushOperationResponse.Message = argEx.Message;
            }
            catch (ArgumentNullException argEx)
            {
                _logger.LogError(argEx, "An argument null exception occurred.");
                pushOperationResponse.Success = false;
                pushOperationResponse.Message = argEx.Message;
            }
            catch (InvalidOperationException invOpEx)
            {
                _logger.LogError(invOpEx, "An invalid operation exception occurred.");
                pushOperationResponse.Success = false;
                pushOperationResponse.Message = invOpEx.Message;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An unknown exception occurred.");
                pushOperationResponse.Success = false;
                pushOperationResponse.Message = ex.Message;
            }
            return CreatePushResponse(pushOperationResponse);
          



        }
        /// <summary>
        /// Reads what the device tells about itself.
        /// </summary>
        protected virtual SyncClientInfo GetClientInfo()
        {
            var info = new SyncClientInfo { SchemaVersion = GetHeader(SyncFrameworkHttpClient.SchemaVersionHeader) };
            if (DateTime.TryParse(GetHeader(SyncFrameworkHttpClient.SentHeader), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var sent))
                info.SentUtc = sent;
            return info;
        }

        private static T Refused<T>(T response, SyncAccessResult access) where T : SyncServerResponseBase
        {
            response.Success = false;
            response.AccessDenied = true;
            response.Message = access.Reason;
            return response;
        }

        private static string CreatePushResponse(PushOperationResponse pushOperationResponse)
        {
            DataContractJsonSerializer js = new DataContractJsonSerializer(typeof(PushOperationResponse));
            MemoryStream msObj = new MemoryStream();
            js.WriteObject(msObj, pushOperationResponse);
            msObj.Position = 0;
            StreamReader sr = new StreamReader(msObj);
            return sr.ReadToEnd();
        }

        [HttpGet("Fetch")]
        public virtual async Task<string> Fetch(string startIndex, string identity)
        {
            FetchOperationResponse fetchOperationResponse = new FetchOperationResponse();
            try
            {
                fetchOperationResponse.ClientNodeId = identity;
                string NodeId = GetHeader("NodeId");
                fetchOperationResponse.ServerNodeId=NodeId;

                var access = string.IsNullOrEmpty(identity)
                    ? await AuthorizeAsync(SyncOperation.Restore, NodeId, null)
                    : await AuthorizeAsync(SyncOperation.Fetch, NodeId, identity);
                if (access.Status != SyncAccessStatus.Allowed)
                    return CreateFetchResponse(Refused(fetchOperationResponse, access));

                var Message = $"Fetch from node:{NodeId}{Environment.NewLine}Start delta index:{startIndex}{Environment.NewLine}Client identity:{identity}";
                _logger.LogInformation(Message);
                Debug.WriteLine(Message);
                fetchOperationResponse = await _SyncServer.FetchAsync(NodeId, startIndex, identity, HttpContext.RequestAborted, GetClientInfo());
                if (fetchOperationResponse.AccessDenied)
                    Response.StatusCode = 403;
               
            }
            catch (NodeNotFoundException argEx)
            {
                SetException(fetchOperationResponse, argEx, "An argument null exception occurred.");
            }
            catch (ArgumentNullException argEx)
            {
                SetException(fetchOperationResponse, argEx, "An argument null exception occurred.");
            }
            catch (InvalidOperationException argEx)
            {
            
                SetException(fetchOperationResponse, argEx, "An invalid operation exception occurred.");
            }
            catch (Exception ex)
            {
                SetException(fetchOperationResponse, ex, "An unknown exception occurred.");
            }
            string fetchResponse = CreateFetchResponse(fetchOperationResponse);
            return fetchResponse;



        }

        /// <summary>
        /// Describes the newest snapshot of the node.
        /// </summary>
        [HttpGet("Snapshot")]
        public virtual async Task<IActionResult> Snapshot(string identity)
        {
            string nodeId = GetHeader("NodeId");
            var access = await AuthorizeAsync(SyncOperation.Fetch, nodeId, identity);
            if (access.Status != SyncAccessStatus.Allowed)
                return StatusCode(Response.StatusCode, Refused(new SnapshotOperationResponse(), access));
            var response = await _SyncServer.GetSnapshotAsync(nodeId, identity, HttpContext.RequestAborted);
            // Written here, because the names must not depend on the JSON settings of the application.
            return new ContentResult { StatusCode = response.AccessDenied ? 403 : 200, ContentType = "application/json", Content = JsonSerializer.Serialize(response) };
        }

        /// <summary>
        /// Sends the file of a snapshot, also a part of it.
        /// </summary>
        [HttpGet("SnapshotFile")]
        public virtual async Task<IActionResult> SnapshotFile(string identity, string id)
        {
            string nodeId = GetHeader("NodeId");
            var access = await AuthorizeAsync(SyncOperation.Fetch, nodeId, identity);
            if (access.Status != SyncAccessStatus.Allowed)
                return StatusCode(Response.StatusCode, access.Reason);
            var offered = await _SyncServer.GetSnapshotAsync(nodeId, identity, HttpContext.RequestAborted);
            if (offered.AccessDenied)
                return StatusCode(403, offered.Message);
            var file = await _SyncServer.OpenSnapshotAsync(nodeId, id, HttpContext.RequestAborted);
            return file == null ? NotFound() : File(file, "application/octet-stream", enableRangeProcessing: true);
        }

        [HttpGet("HandShake")]
        public virtual async Task<string> HandShake()
        {

            

            var data=this._SyncServer.HandShake();
            FetchOperationResponse fetchOperationResponse = new FetchOperationResponse();
            try
            {
                fetchOperationResponse.Success = true;


            }
            catch (Exception ex)
            {
                SetException(fetchOperationResponse, ex, "An unknown error occurred during handshake.");
            }
            string fetchResponse = CreateFetchResponse(fetchOperationResponse);
            return fetchResponse;



        }

        protected virtual void SetException(FetchOperationResponse fetchOperationResponse, Exception argEx, string anargumentnullexceptionoccurred)
        {
            fetchOperationResponse.Success = false;
            fetchOperationResponse.Message = argEx.Message;
            _logger.LogError(argEx, anargumentnullexceptionoccurred);
        }

        protected virtual string CreateFetchResponse(FetchOperationResponse fetchOperationResponse)
        {
            DataContractJsonSerializer js = new DataContractJsonSerializer(typeof(FetchOperationResponse));
            MemoryStream msObj = new MemoryStream();
            js.WriteObject(msObj, fetchOperationResponse);
            msObj.Position = 0;
            StreamReader sr = new StreamReader(msObj);
            string fetchResponse = sr.ReadToEnd();
            return fetchResponse;
        }

        //[HttpPost("RegisterNode")]
        //public virtual async Task<bool> RegisterNode()
        //{
        //    var stream = new StreamReader(this.Request.Body);
        //    var body = await stream.ReadToEndAsync();

        //    RegisterNodeRequest Request = null;


        //    using (var ms = new MemoryStream(Encoding.Unicode.GetBytes(body)))
        //    {
        //        DataContractJsonSerializer deserialized = new DataContractJsonSerializer(typeof(RegisterNodeRequest));
        //        Request = (RegisterNodeRequest)deserialized.ReadObject(ms);

        //    }
        //    return _SyncServer.RegisterNodeAsync(Request);
        //}

        [HttpPost("RegisterNode")]
        public virtual async Task<IActionResult> RegisterNode()
        {
            var access = await AuthorizeAsync(SyncOperation.RegisterNode, null, null);
            if (access.Status != SyncAccessStatus.Allowed)
                return StatusCode(Response.StatusCode, access.Reason);
            using var stream = new StreamReader(this.Request.Body);
            var body = await stream.ReadToEndAsync();

            RegisterNodeRequest request = null;

            try
            {
                request = JsonSerializer.Deserialize<RegisterNodeRequest>(body);
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, "Failed to deserialize RegisterNodeRequest.");
                return BadRequest("Invalid request format.");
            }

            if (request == null)
            {
                return BadRequest("Request cannot be null.");
            }

            bool result = _SyncServer.CreateNodeAsync(request);

            if (result)
            {
                return Ok();
            }
            else
            {
                return StatusCode(500, "Failed to register node.");
            }
        }



    }
}
