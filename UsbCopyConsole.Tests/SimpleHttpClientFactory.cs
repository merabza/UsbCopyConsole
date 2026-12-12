using System.Net.Http;

namespace UsbCopyConsole.Tests;

//HTTP client factory for tests: a plain client per request, as the receiver disposes every client it gets
internal sealed class SimpleHttpClientFactory : IHttpClientFactory
{
    public HttpClient CreateClient(string name)
    {
        return new HttpClient();
    }
}
