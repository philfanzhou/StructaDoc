namespace StructaDoc.Application.Storage;

public interface IFileStorage
{
    Task<StoredFile> WriteAsync(
        string storageRef,
        Stream content,
        long maxBytes,
        CancellationToken cancellationToken = default);

    /// <exception cref="FileNotFoundException">The requested object is absent.</exception>
    /// <exception cref="DirectoryNotFoundException">A local parent directory is absent.</exception>
    Task<Stream> OpenReadAsync(
        string storageRef,
        CancellationToken cancellationToken = default);

    Task DeleteIfExistsAsync(
        string storageRef,
        CancellationToken cancellationToken = default);
}
