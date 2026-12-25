using System.Threading.Tasks;
using Mezon.Net.Abstractions;
using Mezon.Net.Core;

namespace Mezon.Net.Queue
{
    internal sealed class ProtobufApiRequest : ApiRequest
    {
        private readonly byte[] _body;

        public ProtobufApiRequest(IRestClient restClient, string method, string endpoint, byte[] body, RequestOptions options)
            : base(restClient, method, endpoint, options)
        {
            _body = body;
        }

        public override Task<HttpResponse> SendAsync()
            => RestClient.SendAsync(
                Method,
                Endpoint,
                _body,
                Options.CancelToken,
                Options.HeaderOnly,
                Options.HasRequestHeaders ? Options.RequestHeaders : null);
    }
}
