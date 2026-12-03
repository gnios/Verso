namespace Verso.Tests.Services;

public class MediaStorageServiceTests
{
    [Theory]
    [InlineData(false, false, unchecked((int)0x80070070))]
    [InlineData(true, false, unchecked((int)0x80070070))]
    [InlineData(false, true, unchecked((int)0x80070027))]
    [InlineData(false, false, 28)]
    public async Task CopyToStorageAsync_WhenDiskFills_LeavesNoPartialCopyAndCanRetry(
        bool alreadyImported, bool failOnClose, int diskFullHResult)
    {
        var root = Directory.CreateTempSubdirectory("verso-media-full-");
        try
        {
            var id = Guid.NewGuid();
            var source = Path.Combine(root.FullName, "audio.wav");
            await File.WriteAllTextAsync(source, "novo áudio");
            var media = Path.Combine(root.FullName, "media");
            var destination = Path.Combine(media, id.ToString("N"), "audio.wav");
            if (alreadyImported)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await File.WriteAllTextAsync(destination, "cópia anterior");
            }

            var originalError = new IOException("disk full", diskFullHResult);
            var storage = new Verso.Core.Services.MediaStorageService(
                media, path => new InterruptedFileStream(path, originalError, failOnClose));

            var error = await Assert.ThrowsAsync<IOException>(() => storage.CopyToStorageAsync(source, id));

            Assert.Equal("Espaço insuficiente para importar a mídia. Libere espaço no disco e tente novamente.", error.Message);
            Assert.Same(originalError, error.InnerException);
            Assert.Equal("novo áudio", await File.ReadAllTextAsync(source));
            var files = Directory.GetFiles(media, "*", SearchOption.AllDirectories);
            if (alreadyImported)
            {
                Assert.Equal(destination, Assert.Single(files));
                Assert.Equal("cópia anterior", await File.ReadAllTextAsync(destination));
            }
            else
            {
                Assert.Empty(files);
            }

            var retry = new Verso.Core.Services.MediaStorageService(media);
            Assert.Equal(destination, await retry.CopyToStorageAsync(source, id));
            Assert.Equal("novo áudio", await File.ReadAllTextAsync(destination));
            Assert.Equal(destination, Assert.Single(Directory.GetFiles(media, "*", SearchOption.AllDirectories)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class InterruptedFileStream(string path, IOException error, bool failOnClose)
        : FileStream(path, FileMode.Create, FileAccess.Write)
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteAsync(buffer[..1], cancellationToken);
            if (!failOnClose)
                throw error;
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            if (failOnClose)
                throw error;
        }
    }

    [Fact]
    public async Task CopyToStorageAsync_PreservesFileNameAndExtension()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"transcriba-media-{Guid.NewGuid():N}");
        var sourceDir = Path.Combine(tempRoot, "source");
        Directory.CreateDirectory(sourceDir);

        var sourcePath = Path.Combine(sourceDir, "entrevista.mp3");
        await File.WriteAllTextAsync(sourcePath, "audio-bytes");

        try
        {
            var transcriptionId = Guid.NewGuid();
            var service = new Verso.Core.Services.MediaStorageService(Path.Combine(tempRoot, "media"));

            var copiedPath = await service.CopyToStorageAsync(sourcePath, transcriptionId);

            Assert.Equal(
                Path.Combine(tempRoot, "media", transcriptionId.ToString("N"), "entrevista.mp3"),
                copiedPath);
            Assert.True(File.Exists(copiedPath));
            Assert.Equal("audio-bytes", await File.ReadAllTextAsync(copiedPath));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void DeleteMedia_RemovesTranscriptionFolder()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"transcriba-media-{Guid.NewGuid():N}");
        var transcriptionId = Guid.NewGuid();
        var folder = Path.Combine(tempRoot, transcriptionId.ToString("N"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "file.wav"), "data");

        try
        {
            var service = new Verso.Core.Services.MediaStorageService(tempRoot);
            service.DeleteMedia(transcriptionId);

            Assert.False(Directory.Exists(folder));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void DeleteMedia_DoesNotThrowWhenFolderMissing()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"transcriba-media-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var service = new Verso.Core.Services.MediaStorageService(tempRoot);
            var exception = Record.Exception(() => service.DeleteMedia(Guid.NewGuid()));
            Assert.Null(exception);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
