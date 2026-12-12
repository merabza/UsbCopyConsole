using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using UsbCopyConsole.Receiver;
using UsbCopyServiceShared.Contracts;

namespace UsbCopyConsole.Tests;

//Receiver against an in-process fake service: restores packages, resumes jobs, retries failures and cleans up
[Collection(ConsoleCaptureCollection.Name)]
public sealed class PackageReceiverTests : IAsyncLifetime, IAsyncDisposable
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(60);

    private readonly string _destinationDir =
        Path.Combine(Path.GetTempPath(), "UsbCopyConsoleTests", Guid.NewGuid().ToString("N"));

    private readonly RecordingLogger _logger = new();
    private readonly FakeUsbCopyServer _server = new();
    private bool _disposed;

    //Console output of the last run, also when the receiver threw
    private string _lastOutput = string.Empty;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_destinationDir);
        await _server.StartAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _server.DisposeAsync();
        foreach (string folder in new[] { _destinationDir, PackageReceiver.GetZipStagingDir(_destinationDir) })
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, true);
                }
            }
            catch (IOException)
            {
                //The temporary folder may still be in use; the operating system cleans it up
            }
        }
    }

    private static byte[] Bytes(int length, int seed)
    {
        byte[] content = new byte[length];
        for (int i = 0; i < length; i++)
        {
            content[i] = (byte)((i * 7 + seed) % 251);
        }

        return content;
    }

    private string Destination(string relativePath)
    {
        return Path.Combine(_destinationDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
    }

    private string BindingPath => Path.Combine(_destinationDir, UsbCopyReceiverParameters.StagingFolderName, "job.json");

    //Without a keyboard the receiver sees redirected input, as under the test runner, and starts no Esc watcher
    private PackageReceiver CreateReceiver(string? apiKey = null, string? serverAddress = null,
        FakeKeyboard? keyboard = null, int[]? retryDelaysSeconds = null)
    {
        var parameters =
            new UsbCopyReceiverParameters(serverAddress ?? _server.Address, apiKey, "Project", _destinationDir);
        return new PackageReceiver(_logger, parameters, new SimpleHttpClientFactory())
        {
            RetryDelaysSeconds = retryDelaysSeconds ?? [0],
            DownloadIdleTimeoutSeconds = 1,
            IsInputRedirected = () => keyboard is null,
            IsKeyAvailable = () => keyboard is not null && keyboard.IsKeyAvailable(),
            ReadKey = () => keyboard?.ReadKey() ?? throw new InvalidOperationException("No keyboard")
        };
    }

    private void SaveBinding()
    {
        ClientJobStore.Save(_logger, _destinationDir,
            new ClientJobBinding
            {
                JobId = _server.JobId,
                ServerAddress = _server.Address,
                RemoteProjectName = "Project",
                CreatedAtUtc = DateTime.UtcNow
            });
    }

    //Runs the receiver with console output captured
    private async Task<(bool Result, string Output)> Run(PackageReceiver receiver,
        CancellationToken cancellationToken = default)
    {
        TextWriter original = Console.Out;
        // ReSharper disable once using
        await using var writer = new StringWriter(CultureInfo.InvariantCulture);
        Console.SetOut(writer);
        try
        {
            bool result = await receiver.RunAsync(cancellationToken).WaitAsync(TestTimeout, CancellationToken.None);
            return (result, writer.ToString());
        }
        finally
        {
            Console.SetOut(original);
            _lastOutput = writer.ToString();
        }
    }

    private int CountEvents(string prefix)
    {
        return _server.Events.Count(serverEvent => serverEvent.StartsWith(prefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_FullJob_RestoresAllPackageTypesAndCleansUp()
    {
        // Arrange
        await File.WriteAllTextAsync(Destination("keep.txt"), "already here");
        byte[] first = Bytes(100, 1);
        byte[] second = Bytes(50, 2);
        byte[] video = Bytes(300, 3);
        byte[] big = Bytes(300, 4);
        _server.AddPackage(EPackageType.Archive,
            FakeUsbCopyServer.CreateZip(("docs/a.txt", first), ("docs/b.txt", second)));
        _server.AddPackage(EPackageType.WholeFile, video, "media/video.bin", video.Length);
        _server.AddPackage(EPackageType.FilePart, big[..200], "big.bin", big.Length, 0, 2, 0);
        _server.AddPackage(EPackageType.FilePart, big[200..], "big.bin", big.Length, 1, 2, 200);
        bool bindingSavedDuringJob = false;
        int zipsLeftAtAcks = 0;
        _server.OnAckReceived = _ =>
        {
            bindingSavedDuringJob |= File.Exists(BindingPath);
            string zipStagingDir = PackageReceiver.GetZipStagingDir(_destinationDir);
            zipsLeftAtAcks += Directory.Exists(zipStagingDir) ? Directory.GetFiles(zipStagingDir).Length : 0;
        };

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Equal(first, await File.ReadAllBytesAsync(Destination("docs/a.txt")));
        Assert.Equal(second, await File.ReadAllBytesAsync(Destination("docs/b.txt")));
        Assert.Equal(video, await File.ReadAllBytesAsync(Destination("media/video.bin")));
        Assert.Equal(big, await File.ReadAllBytesAsync(Destination("big.bin")));
        Assert.Contains("start:Project:keep.txt", _server.Events);
        Assert.Equal(4, _server.Events.Count(serverEvent => serverEvent.EndsWith(":True:", StringComparison.Ordinal)));
        Assert.Equal(4, CountEvents("download:"));
        Assert.True(bindingSavedDuringJob);
        Assert.Equal(0, zipsLeftAtAcks);
        Assert.DoesNotContain("Press Esc", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_destinationDir, UsbCopyReceiverParameters.StagingFolderName)));
        Assert.Empty(Directory.EnumerateFiles(_destinationDir, "*" + UsbCopyReceiverParameters.TempFileExtension,
            SearchOption.AllDirectories));
        Assert.False(Directory.Exists(PackageReceiver.GetZipStagingDir(_destinationDir)));
        Assert.Contains($"Job {_server.JobId} started on service side", output, StringComparison.Ordinal);
        Assert.Contains("Receiving package 1/4 (Archive, ", output, StringComparison.Ordinal);
        Assert.Contains("Receiving package 4/4 (FilePart, 100 bytes)", output, StringComparison.Ordinal);
        Assert.Contains("Job completed:", output, StringComparison.Ordinal);
        Assert.Contains("  Files: 3 (skipped existing: 0)", output, StringComparison.Ordinal);
        Assert.Contains("  Bytes: 0 original, 0 transferred", output, StringComparison.Ordinal);
        Assert.Contains("  Packages: 1", output, StringComparison.Ordinal);
        Assert.Contains("  Elapsed: 1.5 seconds", output, StringComparison.Ordinal);
    }

    [Fact]
    public void GetZipStagingDir_IsStablePerDestinationAndOutsideIt()
    {
        // Act
        string first = PackageReceiver.GetZipStagingDir(_destinationDir);
        string again = PackageReceiver.GetZipStagingDir(_destinationDir.ToUpperInvariant());
        string other = PackageReceiver.GetZipStagingDir(_destinationDir + "-other");

        // Assert
        Assert.Equal(first, again);
        Assert.NotEqual(first, other);
        Assert.StartsWith(Path.Combine(Path.GetTempPath(), "UsbCopyConsole"), first, StringComparison.Ordinal);
        Assert.Equal(16, Path.GetFileName(first).Length);
    }

    [Fact]
    public async Task RunAsync_WithApiKey_SendsTheKeyWithDownloads()
    {
        // Arrange
        PackageManifest manifest = _server.AddPackage(EPackageType.WholeFile, Bytes(10, 1), "a.bin", 10);

        // Act
        (bool result, _) = await Run(CreateReceiver("key with&space"));

        // Assert
        Assert.True(result);
        Assert.Contains($"download:{manifest.PackageId}:key with&space", _server.Events);
    }

    [Fact]
    public async Task RunAsync_StartJobRejected_ReturnsFalseWithoutBinding()
    {
        // Arrange
        _server.StartJobError = "Project is not found";

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert
        Assert.False(result);
        Assert.Contains("StartJob failed on service side", output, StringComparison.Ordinal);
        Assert.False(File.Exists(BindingPath));
    }

    [Fact]
    public async Task RunAsync_JobFailedOnService_ReturnsFalseAndKeepsBinding()
    {
        // Arrange
        _server.MessagesOnStart.Add((UsbCopyHubEvents.ReceiveJobFailed, "disk full"));
        _server.SummaryJson = null;

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert
        Assert.False(result);
        Assert.Contains("Job failed on service side: disk full", output, StringComparison.Ordinal);
        Assert.True(File.Exists(BindingPath));
    }

    [Fact]
    public async Task RunAsync_SavedBinding_ResumesWithoutStartingNewJob()
    {
        // Arrange
        SaveBinding();
        _server.AddPackage(EPackageType.WholeFile, Bytes(10, 1), "a.bin", 10);

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Contains("resume:" + _server.JobId, _server.Events);
        Assert.Equal(0, CountEvents("start:"));
        Assert.Contains($"Resuming job {_server.JobId} on service side", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ResumeNotFound_StartsNewJob()
    {
        // Arrange
        SaveBinding();
        _server.ResumeAnswers.Enqueue(EResumeJobStatus.NotFound);

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Equal(1, CountEvents("resume:"));
        Assert.Equal(1, CountEvents("start:"));
        Assert.Contains("Previous job is no longer available on service side", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ResumeBusy_RetriesUntilAttached()
    {
        // Arrange
        SaveBinding();
        _server.ResumeAnswers.Enqueue(EResumeJobStatus.Busy);
        _server.ResumeAnswers.Enqueue(EResumeJobStatus.Attached);

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Equal(2, CountEvents("resume:"));
        Assert.Contains("Service is still holding the previous connection (answer Busy), will retry...", output,
            StringComparison.Ordinal);
        Assert.Contains("Connection to service lost. Retrying in 0s", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ResumeFailed_ReturnsFalse()
    {
        // Arrange
        SaveBinding();
        _server.ResumeAnswers.Enqueue(EResumeJobStatus.Failed);

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert
        Assert.False(result);
        Assert.Contains("Job resume failed on service side: answer Failed", output, StringComparison.Ordinal);
        Assert.Equal(0, CountEvents("start:"));
    }

    [Fact]
    public async Task RunAsync_ResumeRejectedByHub_StartsNewJob()
    {
        // Arrange
        SaveBinding();
        _server.ThrowOnResume = true;

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Equal(1, CountEvents("start:"));
        Assert.True(_logger.Contains(LogLevel.Warning, "ResumeJob rejected by service, falling back to a new job"));
    }

    [Fact]
    public async Task RunAsync_CorruptContent_RejectsPackageAfterThreeCycles()
    {
        // Arrange
        PackageManifest manifest = _server.AddPackage(EPackageType.WholeFile, Bytes(50, 1), "a.bin", 50);
        _server.Contents[manifest.PackageId] = Bytes(50, 2);

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert: three attempts in each of three connection cycles, then the package is rejected
        Assert.False(result);
        Assert.Equal(9, CountEvents("download:"));
        Assert.Equal(2, CountEvents("resume:"));
        Assert.Contains($"ack:{manifest.PackageId}:False:Downloaded content hash does not match manifest",
            _server.Events);
        Assert.Contains("receive failed (cycle 1/3)", output, StringComparison.Ordinal);
        Assert.Contains("receive failed (cycle 2/3)", output, StringComparison.Ordinal);
        Assert.Contains($"Package {manifest.PackageId} receive failed: Downloaded content hash does not match manifest",
            output, StringComparison.Ordinal);
        Assert.False(File.Exists(Destination("a.bin")));
    }

    [Fact]
    public async Task RunAsync_ShorterContent_IsReportedAsSizeMismatch()
    {
        // Arrange
        PackageManifest manifest = _server.AddPackage(EPackageType.WholeFile, Bytes(50, 1), "a.bin", 50);
        _server.Contents[manifest.PackageId] = Bytes(30, 1);

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.False(result);
        Assert.Contains($"ack:{manifest.PackageId}:False:Downloaded size 30 does not match expected 50",
            _server.Events);
    }

    [Fact]
    public async Task RunAsync_MissingContent_IsReportedWithStatusCode()
    {
        // Arrange
        PackageManifest manifest = _server.AddPackage(EPackageType.WholeFile, Bytes(50, 1), "a.bin", 50);
        _server.Contents.TryRemove(manifest.PackageId, out _);

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.False(result);
        Assert.Contains($"ack:{manifest.PackageId}:False:Download failed with status code 404", _server.Events);
    }

    [Fact]
    public async Task RunAsync_StalledDownload_IsRetriedAndSucceeds()
    {
        // Arrange
        byte[] content = Bytes(50, 1);
        PackageManifest manifest = _server.AddPackage(EPackageType.WholeFile, content, "a.bin", 50);
        _server.StalledRequests[manifest.PackageId] = 1;

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Equal(2, CountEvents("download:"));
        Assert.Equal(content, await File.ReadAllBytesAsync(Destination("a.bin")));
        Assert.Contains(_logger.Entries, entry =>
            entry.Message.Contains($"Package {manifest.PackageId} attempt 1 failed", StringComparison.Ordinal) &&
            entry.Exception?.Message == "Download stalled for more than 1 seconds");
    }

    [Fact]
    public async Task RunAsync_InvalidManifest_IsRejected()
    {
        // Arrange
        _server.MessagesOnStart.Add((UsbCopyHubEvents.ReceivePackageReady, "null"));
        _server.SummaryJson = null;

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.False(result);
        Assert.Contains("ack::False:Invalid package manifest", _server.Events);
    }

    [Fact]
    public async Task RunAsync_WholeFileAlreadyPresent_SkipsDownload()
    {
        // Arrange
        byte[] content = Bytes(50, 1);
        await File.WriteAllBytesAsync(Destination("a.bin"), content);
        _server.AddPackage(EPackageType.WholeFile, content, "a.bin", 50);

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Equal(0, CountEvents("download:"));
        Assert.Contains("File a.bin is already present, download skipped", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_WholeFileAlreadyInTemp_IsUsedWithoutDownload()
    {
        // Arrange
        byte[] content = Bytes(50, 1);
        await File.WriteAllBytesAsync(Destination("a.bin" + UsbCopyReceiverParameters.TempFileExtension), content);
        _server.AddPackage(EPackageType.WholeFile, content, "a.bin", 50);

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Equal(0, CountEvents("download:"));
        Assert.Equal(content, await File.ReadAllBytesAsync(Destination("a.bin")));
        Assert.Contains("File a.bin was already downloaded, download skipped", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_WholeFileWithDifferentContent_IsDownloadedAgain()
    {
        // Arrange: same size, different bytes at the target and in the temp file
        byte[] content = Bytes(50, 1);
        await File.WriteAllBytesAsync(Destination("a.bin"), Bytes(50, 2));
        await File.WriteAllBytesAsync(Destination("a.bin" + UsbCopyReceiverParameters.TempFileExtension),
            Bytes(50, 3));
        _server.AddPackage(EPackageType.WholeFile, content, "a.bin", 50);

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert: the downloaded file replaces the target in the first attempt
        Assert.True(result);
        Assert.Equal(1, CountEvents("download:"));
        Assert.Equal(content, await File.ReadAllBytesAsync(Destination("a.bin")));
        Assert.DoesNotContain(_logger.Entries, entry => entry.Message.Contains("attempt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_FilePartsAlreadyInTemp_AreNotDownloaded()
    {
        // Arrange
        byte[] big = Bytes(300, 4);
        await File.WriteAllBytesAsync(Destination("big.bin" + UsbCopyReceiverParameters.TempFileExtension), big);
        _server.AddPackage(EPackageType.FilePart, big[..200], "big.bin", big.Length, 0, 2, 0);
        _server.AddPackage(EPackageType.FilePart, big[200..], "big.bin", big.Length, 1, 2, 200);

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Equal(0, CountEvents("download:"));
        Assert.Equal(big, await File.ReadAllBytesAsync(Destination("big.bin")));
        Assert.Contains("Part 1/2 of big.bin is already present, download skipped", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_FilePartsWithWrongTempContent_AreDownloaded()
    {
        // Arrange
        byte[] big = Bytes(300, 4);
        await File.WriteAllBytesAsync(Destination("big.bin" + UsbCopyReceiverParameters.TempFileExtension),
            Bytes(300, 5));
        _server.AddPackage(EPackageType.FilePart, big[..200], "big.bin", big.Length, 0, 2, 0);
        _server.AddPackage(EPackageType.FilePart, big[200..], "big.bin", big.Length, 1, 2, 200);

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Equal(2, CountEvents("download:"));
        Assert.Equal(big, await File.ReadAllBytesAsync(Destination("big.bin")));
    }

    [Fact]
    public async Task RunAsync_FirstPart_IsWrittenIntoFullSizeTempFile()
    {
        // Arrange
        byte[] big = Bytes(300, 4);
        _server.AddPackage(EPackageType.FilePart, big[..200], "big.bin", big.Length, 0, 2, 0);
        long tempLengthAtAck = -1;
        bool targetExistsAtAck = true;
        _server.OnAckReceived = _ =>
        {
            string tempPath = Destination("big.bin" + UsbCopyReceiverParameters.TempFileExtension);
            tempLengthAtAck = File.Exists(tempPath) ? new FileInfo(tempPath).Length : -1;
            targetExistsAtAck = File.Exists(Destination("big.bin"));
        };

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert: the file is kept as a temp file until its last part arrives
        Assert.True(result);
        Assert.Equal(300, tempLengthAtAck);
        Assert.False(targetExistsAtAck);
    }

    [Fact]
    public async Task RunAsync_LastPartAlreadyFinalized_IsSkipped()
    {
        // Arrange
        byte[] big = Bytes(300, 4);
        await File.WriteAllBytesAsync(Destination("big.bin"), big);
        _server.AddPackage(EPackageType.FilePart, big[200..], "big.bin", big.Length, 1, 2, 200);

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Equal(0, CountEvents("download:"));
        Assert.Contains("Part 2/2 of big.bin is already finalized, download skipped", output,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_PartWithLostPreviousParts_IsRejectedWithoutRetries()
    {
        // Arrange
        byte[] big = Bytes(300, 4);
        PackageManifest manifest =
            _server.AddPackage(EPackageType.FilePart, big[200..], "big.bin", big.Length, 1, 2, 200);

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.False(result);
        Assert.Equal(0, CountEvents("download:"));
        Assert.Equal(0, CountEvents("resume:"));
        Assert.Contains(
            $"ack:{manifest.PackageId}:False:Previous parts of big.bin are lost locally, the file must be resent in a new job",
            _server.Events);
    }

    [Fact]
    public async Task RunAsync_FilePartWithoutFileSize_IsRejected()
    {
        // Arrange
        PackageManifest manifest = _server.AddPackage(EPackageType.FilePart, Bytes(10, 1), "big.bin", null, 0, 2, 0);

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.False(result);
        Assert.Contains(
            $"ack:{manifest.PackageId}:False:Invalid FilePart manifest for package {manifest.PackageId}",
            _server.Events);
    }

    [Theory]
    [InlineData("../outside-{0}.txt")]
    [InlineData("../{0}-sibling/evil.txt")]
    public async Task RunAsync_PathOutsideDestination_IsRejected(string relativePathFormat)
    {
        // Arrange: the paths outside the destination are unique, so files left by other runs cannot interfere.
        // The second one leads into a sibling folder whose name starts with the destination's name
        string relativePath = string.Format(CultureInfo.InvariantCulture, relativePathFormat,
            Path.GetFileName(_destinationDir));
        PackageManifest manifest = _server.AddPackage(EPackageType.WholeFile, Bytes(10, 1), relativePath, 10);

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.False(result);
        Assert.Contains($"ack:{manifest.PackageId}:False:Invalid relative path {relativePath}", _server.Events);
        Assert.False(File.Exists(Path.GetFullPath(Path.Combine(_destinationDir, relativePath))));
    }

    [Fact]
    public async Task RunAsync_MissingRelativePath_IsRejected()
    {
        // Arrange
        PackageManifest manifest = _server.AddPackage(EPackageType.WholeFile, Bytes(10, 1));

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.False(result);
        Assert.Contains(
            $"ack:{manifest.PackageId}:False:RelativePath is missing in manifest for package {manifest.PackageId}",
            _server.Events);
    }

    [Fact]
    public async Task RunAsync_UnknownPackageType_IsRejected()
    {
        // Arrange
        PackageManifest manifest = _server.AddPackage((EPackageType)99, Bytes(10, 1), "a.bin", 10);

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.False(result);
        Assert.Contains($"ack:{manifest.PackageId}:False:Unknown package type 99", _server.Events);
    }

    [Fact]
    public async Task RunAsync_ConnectionDropsOnAck_ReconnectsAndContinues()
    {
        // Arrange
        byte[] content = Bytes(50, 1);
        _server.AddPackage(EPackageType.WholeFile, content, "a.bin", 50);
        _server.AbortOnFirstAck = true;

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert: the package is offered again after the reconnect and recognized as already present
        Assert.True(result);
        Assert.Equal(1, CountEvents("download:"));
        Assert.Equal(2, CountEvents("ack:"));
        Assert.Equal(1, CountEvents("resume:"));
        Assert.True(_logger.Contains(LogLevel.Warning, "Cannot send ack for package"));
        Assert.Contains("File a.bin is already present, download skipped", output, StringComparison.Ordinal);
        Assert.Equal(content, await File.ReadAllBytesAsync(Destination("a.bin")));
    }

    [Fact]
    public async Task RunAsync_ConnectionClosedWhileWaiting_ReconnectsAndCompletes()
    {
        // Arrange
        _server.AbortAfterStart = true;
        _server.CompleteOnlyAfterResume = true;

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Equal(1, CountEvents("resume:"));
        Assert.Contains("Connection to service lost. Retrying in 0s", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ServiceUnreachable_KeepsRetryingUntilStopped()
    {
        // Arrange: nothing listens on port 1 of the local machine
        PackageReceiver receiver = CreateReceiver(serverAddress: "http://127.0.0.1:1");
        //A refused local connection takes about two seconds on Windows
        // ReSharper disable once using
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));

        // Act & Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(receiver, cts.Token));
        Assert.True(_logger.Contains(LogLevel.Warning, "Cannot connect to service"));
        Assert.Contains("Cannot connect to service: ", _lastOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_CanceledWhileWaiting_ThrowsOperationCanceled()
    {
        // Arrange: the service never sends anything after the job start
        _server.SummaryJson = null;
        // ReSharper disable once using
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        // Act & Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(CreateReceiver(), cts.Token));
        Assert.True(File.Exists(BindingPath));
    }

    [Fact]
    public async Task RunAsync_CompletionWithoutSummary_ReportsPlainCompletion()
    {
        // Arrange
        _server.SummaryJson = "null";

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Contains("Job completed", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Job completed:", output, StringComparison.Ordinal);
        Assert.False(File.Exists(BindingPath));
    }

    [Fact]
    public async Task RunAsync_CompletionWithNullPayload_ReportsPlainCompletion()
    {
        // Arrange
        _server.SummaryJson = null;
        _server.MessagesOnStart.Add((UsbCopyHubEvents.ReceiveJobCompleted, null));

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Contains("Job completed", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Job completed:", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_RepeatedRetriesWithoutProgress_WaitLonger()
    {
        // Arrange
        SaveBinding();
        _server.ResumeAnswers.Enqueue(EResumeJobStatus.Busy);
        _server.ResumeAnswers.Enqueue(EResumeJobStatus.Busy);
        _server.ResumeAnswers.Enqueue(EResumeJobStatus.Attached);
        long start = Stopwatch.GetTimestamp();

        // Act
        (bool result, string output) = await Run(CreateReceiver(retryDelaysSeconds: [0, 1]));

        // Assert: the second retry without progress waits the next, longer delay
        Assert.True(result);
        Assert.Equal(3, CountEvents("resume:"));
        Assert.Contains("Retrying in 0s", output, StringComparison.Ordinal);
        Assert.Contains("Retrying in 1s", output, StringComparison.Ordinal);
        Assert.True(Stopwatch.GetElapsedTime(start) >= TimeSpan.FromMilliseconds(900));
    }

    [Fact]
    public async Task RunAsync_RetryAfterProgress_StartsDelaysOver()
    {
        // Arrange: a retry without progress, then a connection drop right after an acknowledged package
        SaveBinding();
        _server.ResumeAnswers.Enqueue(EResumeJobStatus.Busy);
        _server.ResumeAnswers.Enqueue(EResumeJobStatus.Attached);
        byte[] first = Bytes(20, 1);
        byte[] second = Bytes(30, 2);
        _server.AddPackage(EPackageType.WholeFile, first, "a.bin", first.Length);
        _server.AddPackage(EPackageType.WholeFile, second, "b.bin", second.Length);
        _server.AbortAfterFirstAck = true;

        // Act
        (bool result, string output) = await Run(CreateReceiver(retryDelaysSeconds: [0, 1]));

        // Assert: progress starts the delays over, so the second retry also waits the shortest delay
        Assert.True(result);
        Assert.Equal(3, CountEvents("resume:"));
        Assert.Contains("Retrying in 0s", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Retrying in 1s", output, StringComparison.Ordinal);
        Assert.Equal(first, await File.ReadAllBytesAsync(Destination("a.bin")));
        Assert.Equal(second, await File.ReadAllBytesAsync(Destination("b.bin")));
    }

    [Fact]
    public async Task RunAsync_ConnectionDropsDuringResume_RetriesAndResumes()
    {
        // Arrange
        SaveBinding();
        byte[] content = Bytes(20, 1);
        _server.AddPackage(EPackageType.WholeFile, content, "a.bin", content.Length);
        _server.AbortOnFirstResume = true;

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert: the lost answer counts as a transport failure, not as a stop by the user
        Assert.True(result);
        Assert.Equal(2, CountEvents("resume:"));
        Assert.Equal(0, CountEvents("start:"));
        Assert.True(_logger.Contains(LogLevel.Warning, "ResumeJob transport failure"));
        Assert.Contains("Connection to service lost. Retrying in 0s", output, StringComparison.Ordinal);
        Assert.Equal(content, await File.ReadAllBytesAsync(Destination("a.bin")));
    }

    [Fact]
    public async Task RunAsync_ConnectionDropsDuringStart_RetriesAndStarts()
    {
        // Arrange
        byte[] content = Bytes(20, 1);
        _server.AddPackage(EPackageType.WholeFile, content, "a.bin", content.Length);
        _server.AbortOnFirstStart = true;

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Equal(2, CountEvents("start:"));
        Assert.True(_logger.Contains(LogLevel.Warning, "StartJob transport failure"));
        Assert.Equal(content, await File.ReadAllBytesAsync(Destination("a.bin")));
    }

    [Fact]
    public async Task RunAsync_ResumeNotFoundAndStartRejected_RemovesStaleBinding()
    {
        // Arrange
        SaveBinding();
        _server.ResumeAnswers.Enqueue(EResumeJobStatus.NotFound);
        _server.StartJobError = "Project is not found";

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert: the binding of the vanished job is gone even though no new job could start
        Assert.False(result);
        Assert.Contains("Previous job is no longer available on service side", output, StringComparison.Ordinal);
        Assert.False(File.Exists(BindingPath));
    }

    [Fact]
    public async Task RunAsync_ArchiveOverExistingFiles_ReplacesThem()
    {
        // Arrange
        Directory.CreateDirectory(Destination("docs"));
        await File.WriteAllTextAsync(Destination("docs/a.txt"), "older version");
        byte[] content = Bytes(40, 1);
        _server.AddPackage(EPackageType.Archive, FakeUsbCopyServer.CreateZip(("docs/a.txt", content)));

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Equal(content, await File.ReadAllBytesAsync(Destination("docs/a.txt")));
    }

    [Fact]
    public async Task RunAsync_WholeFileInTemp_ReplacesOlderTarget()
    {
        // Arrange: the target holds an older version, the temp file the new one
        byte[] content = Bytes(50, 1);
        await File.WriteAllBytesAsync(Destination("a.bin"), Bytes(10, 2));
        await File.WriteAllBytesAsync(Destination("a.bin" + UsbCopyReceiverParameters.TempFileExtension), content);
        _server.AddPackage(EPackageType.WholeFile, content, "a.bin", 50);

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Equal(0, CountEvents("download:"));
        Assert.Equal(content, await File.ReadAllBytesAsync(Destination("a.bin")));
    }

    [Fact]
    public async Task RunAsync_LastPartInTemp_ReplacesOlderTarget()
    {
        // Arrange: both parts are already in the temp file, the target still holds an older version
        byte[] big = Bytes(300, 4);
        await File.WriteAllBytesAsync(Destination("big.bin"), Bytes(100, 5));
        await File.WriteAllBytesAsync(Destination("big.bin" + UsbCopyReceiverParameters.TempFileExtension), big);
        _server.AddPackage(EPackageType.FilePart, big[..200], "big.bin", big.Length, 0, 2, 0);
        _server.AddPackage(EPackageType.FilePart, big[200..], "big.bin", big.Length, 1, 2, 200);

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.Equal(0, CountEvents("download:"));
        Assert.Equal(big, await File.ReadAllBytesAsync(Destination("big.bin")));
    }

    [Fact]
    public async Task RunAsync_SinglePartFile_ReplacesOlderTarget()
    {
        // Arrange: a file sent as its only part, the target holds an older, shorter version
        byte[] content = Bytes(120, 6);
        await File.WriteAllBytesAsync(Destination("one.bin"), Bytes(10, 7));
        _server.AddPackage(EPackageType.FilePart, content, "one.bin", content.Length, 0, 1, 0);

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert: the part is downloaded and finalized in the first attempt
        Assert.True(result);
        Assert.Equal(1, CountEvents("download:"));
        Assert.Equal(content, await File.ReadAllBytesAsync(Destination("one.bin")));
        Assert.False(File.Exists(Destination("one.bin" + UsbCopyReceiverParameters.TempFileExtension)));
        Assert.DoesNotContain(_logger.Entries, entry => entry.Message.Contains("attempt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_LastPartWithDifferentFinalFile_IsRejectedAsLost()
    {
        // Arrange: a finished file of the right size but with other content, and no temp file
        byte[] big = Bytes(300, 4);
        await File.WriteAllBytesAsync(Destination("big.bin"), Bytes(300, 5));
        PackageManifest manifest =
            _server.AddPackage(EPackageType.FilePart, big[200..], "big.bin", big.Length, 1, 2, 200);

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert
        Assert.False(result);
        Assert.DoesNotContain("is already finalized", output, StringComparison.Ordinal);
        Assert.Contains(
            $"ack:{manifest.PackageId}:False:Previous parts of big.bin are lost locally, the file must be resent in a new job",
            _server.Events);
    }

    [Fact]
    public async Task RunAsync_ManifestWithoutHash_DoesNotTrustExistingFile()
    {
        // Arrange
        byte[] content = Bytes(50, 1);
        await File.WriteAllBytesAsync(Destination("a.bin"), content);
        PackageManifest manifest = _server.AddPackage(EPackageType.WholeFile, content, "a.bin", 50);
        manifest.Sha256 = string.Empty;

        // Act
        (bool result, string output) = await Run(CreateReceiver());

        // Assert: without a hash nothing can be verified, so the package is finally rejected
        Assert.False(result);
        Assert.DoesNotContain("already present", output, StringComparison.Ordinal);
        Assert.Contains($"ack:{manifest.PackageId}:False:Downloaded content hash does not match manifest",
            _server.Events);
    }

    [Fact]
    public async Task RunAsync_CorruptArchive_IsRejectedAndStagingRemoved()
    {
        // Arrange: the zip of every attempt fails its hash check and stays in the zip staging folder
        byte[] zip = FakeUsbCopyServer.CreateZip(("a.txt", Bytes(40, 1)));
        PackageManifest manifest = _server.AddPackage(EPackageType.Archive, zip);
        _server.Contents[manifest.PackageId] = Bytes(zip.Length, 9);

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.False(result);
        Assert.False(Directory.Exists(PackageReceiver.GetZipStagingDir(_destinationDir)));
        Assert.False(_logger.Contains(LogLevel.Warning, "Cannot cleanup staging zip files"));
    }

    [Fact]
    public async Task RunAsync_Completed_RemovesStaleTempArtifacts()
    {
        // Arrange: leftovers of an older run in the staging folder and a temp file that no package resumes
        string stagingFolder = Path.Combine(_destinationDir, UsbCopyReceiverParameters.StagingFolderName);
        Directory.CreateDirectory(stagingFolder);
        await File.WriteAllTextAsync(Path.Combine(stagingFolder, "old.txt"), "old");
        string staleTempFile = Destination("sub/old.bin" + UsbCopyReceiverParameters.TempFileExtension);
        Directory.CreateDirectory(Destination("sub"));
        await File.WriteAllTextAsync(staleTempFile, "old");
        _server.AddPackage(EPackageType.WholeFile, Bytes(10, 1), "a.bin", 10);

        // Act
        (bool result, _) = await Run(CreateReceiver());

        // Assert
        Assert.True(result);
        Assert.False(Directory.Exists(stagingFolder));
        Assert.False(File.Exists(staleTempFile));
    }

    [Fact]
    public async Task RunAsync_EscPressed_StopsAndKeepsProgress()
    {
        // Arrange: Esc is pressed once the first package is acknowledged, while the job waits for more
        var keyboard = new FakeKeyboard();
        byte[] content = Bytes(40, 1);
        _server.AddPackage(EPackageType.Archive, FakeUsbCopyServer.CreateZip(("a.txt", content)));
        _server.SummaryJson = null;
        _server.OnAckReceived = _ => keyboard.Press(ConsoleKey.Escape);

        // Act
        (bool result, string output) = await Run(CreateReceiver(keyboard: keyboard));

        // Assert: the binding and the restored files stay for the next run, the zip staging folder goes
        Assert.False(result);
        Assert.Contains("Press Esc to stop receiving. Progress is saved and can be resumed later.", output,
            StringComparison.Ordinal);
        Assert.Contains(Environment.NewLine + Environment.NewLine + "Stopping...", output, StringComparison.Ordinal);
        Assert.Contains("Stopped by user. Run the command again to continue from the same point.", output,
            StringComparison.Ordinal);
        Assert.True(File.Exists(BindingPath));
        Assert.Equal(content, await File.ReadAllBytesAsync(Destination("a.txt")));
        Assert.False(Directory.Exists(PackageReceiver.GetZipStagingDir(_destinationDir)));
    }

    [Fact]
    public async Task RunAsync_OtherKeyPressed_IsIgnored()
    {
        // Arrange: another key waits from the start; the acknowledgement is answered only after it was read
        var keyboard = new FakeKeyboard();
        keyboard.Press(ConsoleKey.A);
        _server.AddPackage(EPackageType.WholeFile, Bytes(10, 1), "a.bin", 10);
        _server.OnAckReceived = _ => SpinWait.SpinUntil(() => keyboard.IsEmpty, TimeSpan.FromSeconds(10));

        // Act
        (bool result, string output) = await Run(CreateReceiver(keyboard: keyboard));

        // Assert: the watcher polls the keyboard at intervals and ends together with the receiver
        Assert.True(result);
        Assert.True(keyboard.IsEmpty);
        Assert.DoesNotContain("Stopping...", output, StringComparison.Ordinal);
        Assert.InRange(keyboard.AvailabilityChecks, 1, 199);
    }

    [Fact]
    public async Task RunAsync_KeyboardUnavailable_ContinuesWithoutWatcher()
    {
        // Arrange: reading the keyboard fails; the acknowledgement gives a retrying watcher time to show itself
        var keyboard = new FakeKeyboard { ThrowOnCheck = true };
        _server.AddPackage(EPackageType.WholeFile, Bytes(10, 1), "a.bin", 10);
        _server.OnAckReceived = _ =>
            SpinWait.SpinUntil(() => keyboard.AvailabilityChecks > 1, TimeSpan.FromMilliseconds(500));

        // Act
        (bool result, _) = await Run(CreateReceiver(keyboard: keyboard));

        // Assert: the watcher gave up after the first failure and the job still completed
        Assert.True(result);
        Assert.Equal(1, keyboard.AvailabilityChecks);
    }
}
