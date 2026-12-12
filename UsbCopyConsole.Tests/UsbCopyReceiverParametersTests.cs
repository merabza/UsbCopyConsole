using System;
using System.Globalization;
using System.IO;
using System.Linq;
using AppCliTools.LibDataInput;
using Microsoft.Extensions.Logging;
using ParametersManagement.LibApiClientParameters;
using UsbCopyConsole.Models;
using UsbCopyConsole.Receiver;

namespace UsbCopyConsole.Tests;

//Receiver parameters: validation of the project settings, choice of the destination folder and the existing-file list
[Collection(ConsoleCaptureCollection.Name)]
public sealed class UsbCopyReceiverParametersTests : IDisposable
{
    private const string ProjectName = "Photos";
    private const string FolderMask = "yyyyMMddHHmmss";

    private readonly RecordingLogger _logger = new();
    private readonly StringWriter _consoleOutput = new(CultureInfo.InvariantCulture);
    private readonly TextWriter _originalConsoleOutput;

    private readonly string _rootDir =
        Path.Combine(Path.GetTempPath(), "UsbCopyConsoleTests", Guid.NewGuid().ToString("N"));

    public UsbCopyReceiverParametersTests()
    {
        Directory.CreateDirectory(_rootDir);
        _originalConsoleOutput = Console.Out;
        Console.SetOut(_consoleOutput);
    }

    private string LocalPath => Path.Combine(_rootDir, "local");

    public void Dispose()
    {
        Inputer.AnswerYesToAll = false;
        Console.SetOut(_originalConsoleOutput);
        _consoleOutput.Dispose();
        try
        {
            Directory.Delete(_rootDir, true);
        }
        catch (IOException)
        {
            //The temporary folder may still be in use; the operating system cleans it up
        }
    }

    private UsbCopyConsoleParameters CreateParameters(string? localPath = null, string? apiClientName = "client",
        string? server = "http://service:5000/", string? remoteProjectName = null)
    {
        return new UsbCopyConsoleParameters
        {
            Projects =
            {
                [ProjectName] = new UsbCopyConsoleProjectModel
                {
                    LocalPath = localPath ?? LocalPath,
                    ApiClientName = apiClientName,
                    RemoteProjectName = remoteProjectName
                }
            },
            ApiClients = { ["client"] = new ApiClientSettings { Server = server, ApiKey = "key" } }
        };
    }

    private void AssertReported(string error)
    {
        Assert.True(_logger.Contains(LogLevel.Error, error));
        Assert.Contains("[ERROR] " + error, _consoleOutput.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CheckBeforeSave_ReturnsTrue()
    {
        // Arrange
        var parameters = new UsbCopyReceiverParameters("http://service", null, "Project", _rootDir);

        // Act & Assert
        Assert.True(parameters.CheckBeforeSave());
    }

    [Fact]
    public void Create_WithoutLocalPath_ReportsAndReturnsNull()
    {
        // Act
        UsbCopyReceiverParameters? result =
            UsbCopyReceiverParameters.Create(_logger, CreateParameters(" "), ProjectName);

        // Assert
        Assert.Null(result);
        AssertReported("LocalPath does not specified for Project Photos");
    }

    [Fact]
    public void Create_WithoutApiClientName_ReportsAndReturnsNull()
    {
        // Act
        UsbCopyReceiverParameters? result =
            UsbCopyReceiverParameters.Create(_logger, CreateParameters(apiClientName: " "), ProjectName);

        // Assert
        Assert.Null(result);
        AssertReported("ApiClientName does not specified for Project Photos");
    }

    [Fact]
    public void Create_UnknownApiClient_ReportsAndReturnsNull()
    {
        // Act
        UsbCopyReceiverParameters? result =
            UsbCopyReceiverParameters.Create(_logger, CreateParameters(apiClientName: "missing"), ProjectName);

        // Assert
        Assert.Null(result);
        AssertReported("Api Client missing not found");
    }

    [Fact]
    public void Create_ApiClientWithoutServer_ReportsAndReturnsNull()
    {
        // Act
        UsbCopyReceiverParameters? result =
            UsbCopyReceiverParameters.Create(_logger, CreateParameters(server: " "), ProjectName);

        // Assert
        Assert.Null(result);
        AssertReported("Server does not specified for Api Client client");
    }

    [Fact]
    public void Create_LocalPathThatCannotBeCreated_ReportsAndReturnsNull()
    {
        // Arrange: the local path leads through an existing file
        string blockingFile = Path.Combine(_rootDir, "file.txt");
        File.WriteAllText(blockingFile, "not a folder");
        string localPath = Path.Combine(blockingFile, "sub");

        // Act
        UsbCopyReceiverParameters? result =
            UsbCopyReceiverParameters.Create(_logger, CreateParameters(localPath), ProjectName);

        // Assert
        Assert.Null(result);
        AssertReported($"local path {localPath} can not be created");
    }

    [Fact]
    public void Create_WithoutEarlierFolders_CreatesTimestampedDestination()
    {
        // Arrange
        DateTime before = DateTime.Now.AddSeconds(-1);

        // Act
        UsbCopyReceiverParameters? result =
            UsbCopyReceiverParameters.Create(_logger, CreateParameters(), ProjectName);

        // Assert: the remote project defaults to the local one, the server address loses its trailing slash
        Assert.NotNull(result);
        Assert.Equal("http://service:5000", result.ServerAddress);
        Assert.Equal("key", result.ApiKey);
        Assert.Equal(ProjectName, result.RemoteProjectName);
        Assert.True(Directory.Exists(result.DestinationFolder));
        Assert.Equal(LocalPath, Path.GetDirectoryName(result.DestinationFolder));
        DateTime folderTime = DateTime.ParseExact(Path.GetFileName(result.DestinationFolder), FolderMask,
            CultureInfo.InvariantCulture);
        Assert.InRange(folderTime, before, DateTime.Now);
        Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public void Create_RemoteProjectNameSet_UsesIt()
    {
        // Act
        UsbCopyReceiverParameters? result = UsbCopyReceiverParameters.Create(_logger,
            CreateParameters(remoteProjectName: "PhotosOnService"), ProjectName);

        // Assert
        Assert.NotNull(result);
        Assert.Equal("PhotosOnService", result.RemoteProjectName);
    }

    [Fact]
    public void Create_EarlierTimestampedFolders_ContinuesWithLatestWhenConfirmed()
    {
        // Arrange: two earlier runs and a folder that is not a run at all
        Directory.CreateDirectory(Path.Combine(LocalPath, "20240101120000"));
        Directory.CreateDirectory(Path.Combine(LocalPath, "20250101120000"));
        Directory.CreateDirectory(Path.Combine(LocalPath, "notadate"));
        Inputer.AnswerYesToAll = true;

        // Act
        UsbCopyReceiverParameters? result =
            UsbCopyReceiverParameters.Create(_logger, CreateParameters(), ProjectName);

        // Assert: the question offers the latest run with "no" as the default answer
        Assert.NotNull(result);
        Assert.Equal(Path.Combine(LocalPath, "20250101120000"), result.DestinationFolder);
        Assert.Contains("Continue with existing folder 20250101120000 (y/n)[n]", _consoleOutput.ToString(),
            StringComparison.Ordinal);
        Assert.Equal(3, Directory.GetDirectories(LocalPath).Length);
        Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public void ScanExistingFiles_SkipsStagingFolderAndTempFiles()
    {
        // Arrange
        Directory.CreateDirectory(Path.Combine(_rootDir, "sub"));
        Directory.CreateDirectory(Path.Combine(_rootDir, UsbCopyReceiverParameters.StagingFolderName));
        Directory.CreateDirectory(Path.Combine(_rootDir, UsbCopyReceiverParameters.StagingFolderName + "-old"));
        File.WriteAllText(Path.Combine(_rootDir, "a.txt"), "a");
        File.WriteAllText(Path.Combine(_rootDir, "sub", "b.txt"), "b");
        File.WriteAllText(Path.Combine(_rootDir, UsbCopyReceiverParameters.StagingFolderName, "job.json"), "{}");
        File.WriteAllText(Path.Combine(_rootDir, UsbCopyReceiverParameters.StagingFolderName + "-old", "e.txt"), "e");
        File.WriteAllText(Path.Combine(_rootDir, "c.bin" + UsbCopyReceiverParameters.TempFileExtension), "c");
        File.WriteAllText(
            Path.Combine(_rootDir, "sub", "d.BIN" + UsbCopyReceiverParameters.TempFileExtension.ToUpperInvariant()),
            "d");

        // Act
        string[] files = UsbCopyReceiverParameters.ScanExistingFiles(_rootDir);

        // Assert: relative paths with '/', a folder that only starts like the staging folder is kept
        Assert.Equal([".usbcopy-old/e.txt", "a.txt", "sub/b.txt"], files.Order(StringComparer.Ordinal));
    }
}
