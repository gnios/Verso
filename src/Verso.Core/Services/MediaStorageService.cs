namespace Verso.Core.Services;

public class MediaStorageService
{
    private const int DiskFull = unchecked((int)0x80070070);
    private const int HandleDiskFull = unchecked((int)0x80070027);
    private const int UnixNoSpace = 28;

    private readonly string _basePath;
    private readonly Func<string, Stream> _createDestination;

    public MediaStorageService(string? basePath = null)
        : this(basePath, path => new FileStream(path, FileMode.CreateNew, FileAccess.Write))
    {
    }

    internal MediaStorageService(string? basePath, Func<string, Stream> createDestination)
    {
        _basePath = basePath ?? VersoPaths.MediaDirectory;
        _createDestination = createDestination;
    }

    public async Task<string> CopyToStorageAsync(string sourcePath, Guid transcriptionId)
    {
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("Arquivo de mídia não encontrado.", sourcePath);
        }

        var destinationDirectory = Path.Combine(_basePath, transcriptionId.ToString("N"));
        var fileName = Path.GetFileName(sourcePath);
        var destinationPath = Path.Combine(destinationDirectory, fileName);
        var partialPath = Path.Combine(destinationDirectory, $".{Guid.NewGuid():N}.partial");

        try
        {
            Directory.CreateDirectory(destinationDirectory);
            await using (var sourceStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            await using (var destinationStream = _createDestination(partialPath))
            {
                await sourceStream.CopyToAsync(destinationStream);
            }

            File.Move(partialPath, destinationPath, overwrite: true);
            return destinationPath;
        }
        catch (Exception error)
        {
            try
            {
                File.Delete(partialPath);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                // Preserve the import error if the filesystem also refuses cleanup.
            }

            if (error is IOException && error.HResult is DiskFull or HandleDiskFull or UnixNoSpace)
            {
                throw new IOException(
                    "Espaço insuficiente para importar a mídia. Libere espaço no disco e tente novamente.",
                    error);
            }

            throw;
        }
    }

    public void DeleteMedia(Guid transcriptionId)
    {
        var directory = Path.Combine(_basePath, transcriptionId.ToString("N"));
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
