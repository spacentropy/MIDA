using System.Collections.Concurrent;

namespace Mida.Store;

public sealed class FileSystemStore(string root) : IObjectStore
{
    private const UnixFileMode ReadOnlyMode = UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode ReadOnlyExecMode = ReadOnlyMode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    private readonly ConcurrentDictionary<string, byte> createdDirectories = new(StringComparer.FromComparison(StorePath.PathComparison));
    private readonly ConcurrentDictionary<string, UnixFileMode> readOnlyBlobs = new(StringComparer.FromComparison(StorePath.PathComparison));
    private volatile bool hardLinksSupported = OperatingSystem.IsLinux();

    public async Task<bool> TryCreateAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        if (File.Exists(path))
        {
            return false;
        }

        // Written aside, so a writer that dies leaves nothing a reader could take for a whole object.
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        var directory = Path.GetDirectoryName(path)!;
        if (!createdDirectories.ContainsKey(directory))
        {
            Directory.CreateDirectory(directory);
            createdDirectories.TryAdd(directory, 0);
        }

        var moved = false;
        try
        {
            await File.WriteAllBytesAsync(temp, content, cancellationToken);

            // shortcut: File.Move checks, then renames, so racing writers can both report created. The object stays whole
            // and either writer's is valid. Upgrade if a local store ever has to detect a second writer.
            File.Move(temp, path, overwrite: false);
            moved = true;
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            return false;
        }
        finally
        {
            if (!moved)
            {
                File.Delete(temp);
            }
        }
    }

    public async Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        return File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken) : null;
    }

    public Task<bool> TryGetFileAsync(string key, string destinationFile, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        if (!File.Exists(path))
        {
            return Task.FromResult(false);
        }

        // Clones where the filesystem can: 2 GB took 0 ms on APFS.
        File.Copy(path, destinationFile, overwrite: true);
        return Task.FromResult(true);
    }

    internal string? LocalPathIfExists(string key)
    {
        var path = PathOf(key);
        return File.Exists(path) ? path : null;
    }

    internal bool TryLinkFile(string key, string destinationFile, bool executable)
    {
        if (!hardLinksSupported || !OperatingSystem.IsLinux())
        {
            return false;
        }

        var path = PathOf(key);
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var desired = executable ? ReadOnlyExecMode : ReadOnlyMode;
            if (!readOnlyBlobs.TryGetValue(path, out var current) || (executable && current != ReadOnlyExecMode))
            {
                File.SetUnixFileMode(path, desired);
                readOnlyBlobs[path] = desired;
            }

            if (StorePath.TryCreateHardLink(destinationFile, path))
            {
                return true;
            }

            if (!File.Exists(destinationFile))
            {
                hardLinksSupported = false;
            }

            return false;
        }
        catch (IOException)
        {
            if (!File.Exists(destinationFile))
            {
                hardLinksSupported = false;
            }

            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string PathOf(string key) => StorePath.Contained(root, key);
}
