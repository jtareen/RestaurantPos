using Microsoft.Extensions.Options;

namespace RestaurantPos.Web.Services.Backup;

/// <summary>One artifact sitting in a destination.</summary>
public sealed record BackupEntry(string Name, long SizeBytes, DateTime CreatedAtUtc);

/// <summary>
/// Somewhere artifacts live. The whole point of the interface is that the engine above it never
/// learns whether it is writing to a folder, a USB drive or, later, object storage — only this
/// layer changes when a hosted client needs their backups off the machine.
/// </summary>
public interface IBackupStore
{
    /// <summary>What the owner sees. Never a raw path.</summary>
    string Label { get; }

    /// <summary>False when a removable drive is not plugged in. Not an error.</summary>
    Task<bool> IsAvailableAsync(CancellationToken ct = default);

    Task SaveAsync(string name, string sourceFile, CancellationToken ct = default);

    Task<IReadOnlyList<BackupEntry>> ListAsync(CancellationToken ct = default);

    Task<Stream> OpenAsync(string name, CancellationToken ct = default);

    Task DeleteAsync(string name, CancellationToken ct = default);
}

/// <summary>
/// A folder, whether that is a fixed path or one on a USB drive. The difference between the two
/// is entirely in how the folder is resolved, which is why there is one implementation.
/// </summary>
public sealed class LocalFolderStore : IBackupStore
{
    private readonly BackupDestination _destination;
    private readonly string _extension;

    public LocalFolderStore(BackupDestination destination, string extension)
    {
        _destination = destination;
        _extension = extension;
    }

    public string Label => _destination.Label;

    /// <summary>
    /// Null when a removable drive with this volume label is not connected. Resolved on every
    /// call rather than cached, because the drive letter is free to change between calls.
    /// </summary>
    private string? ResolveFolder()
    {
        if (_destination.Kind == BackupDestinationKind.LocalFolder)
        {
            return string.IsNullOrWhiteSpace(_destination.Path) ? null : _destination.Path;
        }

        var drive = RemovableDrives.ByVolumeLabel(_destination.VolumeLabel);

        if (drive is null) return null;

        var folder = string.IsNullOrWhiteSpace(_destination.Path) ? "RestaurantPos" : _destination.Path;

        return Path.Combine(drive.RootPath, folder);
    }

    public Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        var folder = ResolveFolder();

        if (folder is null) return Task.FromResult(false);

        try
        {
            Directory.CreateDirectory(folder);

            return Task.FromResult(true);
        }
        catch (Exception)
        {
            // A path on a disconnected drive, or one the service account cannot write to. Both
            // read the same from here: not available.
            return Task.FromResult(false);
        }
    }

    /// <summary>
    /// Copied to a temp name and moved into place. Move is atomic within a volume, so a reader —
    /// or the owner watching the folder — never sees a partial artifact wearing a real name.
    /// </summary>
    public async Task SaveAsync(string name, string sourceFile, CancellationToken ct = default)
    {
        var folder = ResolveFolder()
            ?? throw new IOException($"{Label} isn't available.");

        Directory.CreateDirectory(folder);

        var destination = Path.Combine(folder, name);
        var staging = $"{destination}.{Guid.NewGuid():N}.part";

        try
        {
            await using (var input = File.OpenRead(sourceFile))
            await using (var output = File.Create(staging))
            {
                await input.CopyToAsync(output, ct);

                // Reaching the platter matters here more than anywhere else in the app: the
                // machine this protects against is the one that does not come back up.
                await output.FlushAsync(ct);
            }

            File.Move(staging, destination, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(staging)) File.Delete(staging);
            }
            catch (IOException)
            {
                // Leftover .part file. Harmless, and not worth masking the real failure over.
            }

            throw;
        }
    }

    public Task<IReadOnlyList<BackupEntry>> ListAsync(CancellationToken ct = default)
    {
        var folder = ResolveFolder();

        if (folder is null || !Directory.Exists(folder))
        {
            return Task.FromResult<IReadOnlyList<BackupEntry>>([]);
        }

        var entries = new DirectoryInfo(folder)
            .EnumerateFiles($"*{_extension}")
            .Select(file => new BackupEntry(file.Name, file.Length, file.LastWriteTimeUtc))
            .OrderByDescending(entry => entry.CreatedAtUtc)
            .ToList();

        return Task.FromResult<IReadOnlyList<BackupEntry>>(entries);
    }

    public Task<Stream> OpenAsync(string name, CancellationToken ct = default)
    {
        var folder = ResolveFolder()
            ?? throw new IOException($"{Label} isn't available.");

        var path = Path.Combine(folder, BackupNames.EnsureSafe(name));

        return Task.FromResult<Stream>(File.OpenRead(path));
    }

    public Task DeleteAsync(string name, CancellationToken ct = default)
    {
        var folder = ResolveFolder();

        if (folder is null) return Task.CompletedTask;

        var path = Path.Combine(folder, BackupNames.EnsureSafe(name));

        if (File.Exists(path)) File.Delete(path);

        return Task.CompletedTask;
    }
}

/// <summary>Turns a configured destination into something that can be written to.</summary>
public sealed class BackupStoreFactory(IOptions<BackupOptions> options)
{
    private readonly BackupOptions _options = options.Value;

    public IBackupStore Create(BackupDestination destination) =>
        new LocalFolderStore(destination, _options.FileExtension);
}

public sealed record RemovableDrive(string RootPath, string VolumeLabel, long FreeBytes, long TotalBytes)
{
    /// <summary>"BACKUP (E:) — 12.4 GB free"</summary>
    public string Display =>
        $"{(VolumeLabel.Length > 0 ? VolumeLabel : "Removable")} ({RootPath.TrimEnd('\\')}) — " +
        $"{FreeBytes / 1024d / 1024 / 1024:0.0} GB free";
}

/// <summary>
/// USB drives attached to the machine running the app. The admin is sitting at that machine, so
/// this list is genuinely the list of sticks in front of them.
/// </summary>
public static class RemovableDrives
{
    public static IReadOnlyList<RemovableDrive> All()
    {
        var drives = new List<RemovableDrive>();

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Removable || !drive.IsReady) continue;

                drives.Add(new RemovableDrive(
                    drive.RootDirectory.FullName,
                    drive.VolumeLabel ?? "",
                    drive.AvailableFreeSpace,
                    drive.TotalSize));
            }
            catch (Exception)
            {
                // A card reader with no card, or a drive that vanished mid-enumeration.
            }
        }

        return drives;
    }

    public static RemovableDrive? ByVolumeLabel(string? volumeLabel)
    {
        if (string.IsNullOrWhiteSpace(volumeLabel)) return null;

        return All().FirstOrDefault(drive =>
            string.Equals(drive.VolumeLabel, volumeLabel, StringComparison.OrdinalIgnoreCase));
    }
}