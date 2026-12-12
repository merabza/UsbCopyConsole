using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using UsbCopyServiceShared.Contracts;

namespace UsbCopyConsole.Tests;

//In-process UsbCopy service for receiver tests: SignalR hub and package download endpoint on a free local port.
//It plays a scripted job: packages are offered one by one and every positive acknowledgement offers the next one
public sealed class FakeUsbCopyServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private int _abortedAcks;
    private int _abortedResumes;
    private int _abortedStarts;
    private int _answeredAcks;
    private int _currentPackage;

    public FakeUsbCopyServer()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(this);
        builder.Services.AddSignalR();
        _app = builder.Build();
        _app.MapHub<FakeUsbCopyHub>("/usbcopy/hub");
        _app.MapGet("/usbcopy/download/{jobId}/{packageId}", Download);
    }

    public string Address { get; private set; } = string.Empty;

    public string JobId { get; set; } = "0123456789abcdef0123456789abcdef";

    public List<PackageManifest> Packages { get; } = [];

    //Bytes served per package id; a package without content answers 404
    public ConcurrentDictionary<string, byte[]> Contents { get; } = new(StringComparer.Ordinal);

    //Number of download requests per package id that send headers and then stall
    public ConcurrentDictionary<string, int> StalledRequests { get; } = new(StringComparer.Ordinal);

    //"start:...", "resume:...", "ack:...", "download:..." in arrival order
    public ConcurrentQueue<string> Events { get; } = new();

    //Messages sent to the caller of StartJob before the first package is offered
    public List<(string Method, string? Payload)> MessagesOnStart { get; } = [];

    public string? StartJobError { get; set; }

    public bool ThrowOnResume { get; set; }

    //Answers of successive ResumeJob calls; the last one repeats, Attached when empty
    public Queue<EResumeJobStatus> ResumeAnswers { get; } = new();

    //Summary sent when every package is acknowledged; null sends nothing and keeps the job waiting
    public string? SummaryJson { get; set; } =
        JsonSerializer.Serialize(new JobSummary { FilesTotal = 3, PackagesTotal = 1, ElapsedSeconds = 1.5 });

    //Drops the connection when the first acknowledgement arrives (the acknowledgement is lost)
    public bool AbortOnFirstAck { get; set; }

    //Drops the connection inside the first StartJob call, so that its answer is lost
    public bool AbortOnFirstStart { get; set; }

    //Drops the connection inside the first ResumeJob call, so that its answer is lost
    public bool AbortOnFirstResume { get; set; }

    //Answers the first acknowledgement, then drops the connection instead of offering the next package
    public bool AbortAfterFirstAck { get; set; }

    //Drops the connection shortly after StartJob, while the receiver waits for messages
    public bool AbortAfterStart { get; set; }

    //Sends the completion only to a connection that resumed the job
    public bool CompleteOnlyAfterResume { get; set; }

    //Called with the package id of every acknowledgement, before the next package is offered
    public Action<string>? OnAckReceived { get; set; }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    public async Task StartAsync()
    {
        await _app.StartAsync();
        Address = _app.Urls.First();
    }

    public PackageManifest AddPackage(EPackageType packageType, byte[] content, string? relativePath = null,
        long? fileSize = null, int? partIndex = null, int? partsTotal = null, long? partOffset = null)
    {
        var manifest = new PackageManifest
        {
            PackageId = Guid.NewGuid().ToString("N"),
            JobId = JobId,
            PackageIndex = Packages.Count,
            PackageType = packageType,
            TransferSize = content.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(content)),
            RelativePath = relativePath,
            FileSize = fileSize,
            PartIndex = partIndex,
            PartsTotal = partsTotal,
            PartOffset = partOffset
        };
        Packages.Add(manifest);
        Contents[manifest.PackageId] = content;
        return manifest;
    }

    public static byte[] CreateZip(params (string Path, byte[] Content)[] entries)
    {
        // ReSharper disable once using
        using var zipStream = new MemoryStream();
        using (var zipArchive = new ZipArchive(zipStream, ZipArchiveMode.Create, true))
        {
            foreach ((string path, byte[] content) in entries)
            {
                // ReSharper disable once using
                using Stream entryStream = zipArchive.CreateEntry(path).Open();
                entryStream.Write(content);
            }
        }

        return zipStream.ToArray();
    }

    internal async Task<string> OnStartJob(HubCallerContext context, string projectName, string[] existingFiles,
        IClientProxy caller)
    {
        Events.Enqueue($"start:{projectName}:{string.Join(",", existingFiles.Order(StringComparer.Ordinal))}");
        if (AbortOnFirstStart && Interlocked.Increment(ref _abortedStarts) == 1)
        {
            context.Abort();
            return string.Empty;
        }

        if (StartJobError is not null)
        {
            throw new HubException(StartJobError);
        }

        _currentPackage = 0;
        foreach ((string method, string? payload) in MessagesOnStart)
        {
            await caller.SendAsync(method, payload, context.ConnectionAborted);
        }

        await OfferCurrent(caller, false, context.ConnectionAborted);
        if (AbortAfterStart)
        {
            _ = Task.Delay(300, CancellationToken.None).ContinueWith(_ => context.Abort(), TaskScheduler.Default);
        }

        return JobId;
    }

    internal async Task<string> OnResumeJob(HubCallerContext context, string jobId, IClientProxy caller)
    {
        Events.Enqueue("resume:" + jobId);
        if (AbortOnFirstResume && Interlocked.Increment(ref _abortedResumes) == 1)
        {
            context.Abort();
            return string.Empty;
        }

        if (ThrowOnResume)
        {
            throw new HubException("ResumeJob is not supported");
        }

        EResumeJobStatus status = ResumeAnswers.Count switch
        {
            0 => EResumeJobStatus.Attached,
            1 => ResumeAnswers.Peek(),
            _ => ResumeAnswers.Dequeue()
        };
        if (status == EResumeJobStatus.Attached)
        {
            await OfferCurrent(caller, true, context.ConnectionAborted);
        }

        return JsonSerializer.Serialize(new ResumeJobResult { Status = status, ErrorMessage = "answer " + status });
    }

    internal async Task OnAck(HubCallerContext context, IClientProxy caller, string packageId, bool ok,
        string? errorMessage)
    {
        Events.Enqueue($"ack:{packageId}:{ok}:{errorMessage}");
        if (AbortOnFirstAck && Interlocked.Increment(ref _abortedAcks) == 1)
        {
            context.Abort();
            return;
        }

        OnAckReceived?.Invoke(packageId);
        if (!ok)
        {
            await caller.SendAsync(UsbCopyHubEvents.ReceiveJobFailed, "rejected: " + errorMessage, context.ConnectionAborted);
            return;
        }

        if (_currentPackage < Packages.Count &&
            string.Equals(Packages[_currentPackage].PackageId, packageId, StringComparison.Ordinal))
        {
            _currentPackage++;
        }

        if (AbortAfterFirstAck && Interlocked.Increment(ref _answeredAcks) == 1)
        {
            _ = Task.Delay(300, CancellationToken.None).ContinueWith(_ => context.Abort(), TaskScheduler.Default);
            return;
        }

        await OfferCurrent(caller, true, context.ConnectionAborted);
    }

    private async Task OfferCurrent(IClientProxy caller, bool resumedOrContinued, CancellationToken cancellationToken)
    {
        if (_currentPackage < Packages.Count)
        {
            PackageManifest manifest = Packages[_currentPackage];
            manifest.PackagesTotal = Packages.Count;
            await caller.SendAsync(UsbCopyHubEvents.ReceivePackageReady, JsonSerializer.Serialize(manifest), cancellationToken);
            return;
        }

        if (SummaryJson is not null && (resumedOrContinued || !CompleteOnlyAfterResume))
        {
            await caller.SendAsync(UsbCopyHubEvents.ReceiveJobCompleted, SummaryJson, cancellationToken);
        }
    }

    private async Task Download(HttpContext httpContext, string packageId)
    {
        Events.Enqueue($"download:{packageId}:{httpContext.Request.Query["apikey"]}");
        if (!Contents.TryGetValue(packageId, out byte[]? content))
        {
            httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        httpContext.Response.ContentType = "application/octet-stream";
        httpContext.Response.ContentLength = content.Length;
        if (StalledRequests.TryGetValue(packageId, out int stalls) && stalls > 0)
        {
            StalledRequests[packageId] = stalls - 1;
            await httpContext.Response.StartAsync(httpContext.RequestAborted);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), httpContext.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                //The receiver gave up on the stalled download
            }

            return;
        }

        await httpContext.Response.Body.WriteAsync(content, httpContext.RequestAborted);
    }
}
