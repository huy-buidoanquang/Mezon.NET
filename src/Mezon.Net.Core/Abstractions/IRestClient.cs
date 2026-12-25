using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Mezon.Net.Abstractions
{
    public delegate IRestClient RestClientProvider(string baseUrl);

    /// <summary>
    ///     Represents a generic REST-based client.
    /// </summary>
    public interface IRestClient : IDisposable
    {
        /// <summary>
        ///     Sets the HTTP header of this client for all requests.
        /// </summary>
        /// <param name="key">The field name of the header.</param>
        /// <param name="value">The value of the header.</param>
        void SetHeader(string key, string value);
        /// <summary>
        ///     Sets the cancellation token for this client.
        /// </summary>
        /// <param name="cancelToken">The cancellation token.</param>
        void SetCancelToken(CancellationToken cancelToken);

        /// <summary>
        ///     Sends a REST request.
        /// </summary>
        /// <param name="method">The method used to send this request (i.e. HTTP verb such as <c>GET</c>, <c>POST</c>).</param>
        /// <param name="endpoint">The endpoint to send this request to.</param>
        /// <param name="cancelToken">The cancellation token used to cancel the task.</param>
        /// <param name="headerOnly">Indicates whether to send the header only.</param>
        /// <param name="requestHeaders">Additional headers to be sent with the request.</param>
        /// <returns>A task that resolves to the HTTP response.</returns>
        Task<HttpResponse> SendAsync(string method, string endpoint, CancellationToken cancelToken, bool headerOnly = false, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null);
        Task<HttpResponse> SendAsync(string method, string endpoint, string json, CancellationToken cancelToken, bool headerOnly = false, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null);
        Task<HttpResponse> SendAsync(string method, string endpoint, IReadOnlyDictionary<string, object> multipartParams, CancellationToken cancelToken, bool headerOnly = false, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null);

        /// <summary>
        ///     Sends a protobuf body (<c>application/proto</c>). Messages that do not fit in one socket frame need it.
        /// </summary>
        /// <exception cref="NotSupportedException">This client does not implement protobuf bodies.</exception>
        Task<HttpResponse> SendAsync(string method, string endpoint, byte[] protobuf, CancellationToken cancelToken, bool headerOnly = false, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
            => throw new NotSupportedException($"{GetType().Name} does not implement protobuf request bodies.");
    }
}
