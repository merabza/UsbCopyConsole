using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;

namespace UsbCopyConsole.Tests;

//Hub of the fake service: the hub methods the receiver calls, handled by the scripted FakeUsbCopyServer
public sealed class FakeUsbCopyHub : Hub
{
    private readonly FakeUsbCopyServer _server;

    // ReSharper disable once ConvertToPrimaryConstructor
    public FakeUsbCopyHub(FakeUsbCopyServer server)
    {
        _server = server;
    }

    public Task<string> StartJob(string projectName, string[]? existingFiles)
    {
        return _server.OnStartJob(Context, projectName, existingFiles ?? [], Clients.Caller);
    }

    public Task<string> ResumeJob(string jobId)
    {
        return _server.OnResumeJob(Context, jobId, Clients.Caller);
    }

    public Task AckPackage(string jobId, string packageId, bool ok, string? errorMessage)
    {
        return _server.OnAck(Context, Clients.Caller, packageId, ok, errorMessage);
    }
}
