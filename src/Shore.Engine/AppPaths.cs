namespace Shore.Engine;

/// <summary>
/// File-system locations used by the app. See docs/09-data-storage.md §1.
/// </summary>
public sealed class AppPaths
{
    public AppPaths(string dataDirectory, string defaultDownloadDirectory)
    {
        DataDirectory = Path.GetFullPath(dataDirectory);
        DefaultDownloadDirectory = Path.GetFullPath(defaultDownloadDirectory);
    }

    /// <summary><c>%LOCALAPPDATA%\Shore</c></summary>
    public string DataDirectory { get; }

    /// <summary><c>%USERPROFILE%\Downloads\Shore</c> unless the user or IT changes it.</summary>
    public string DefaultDownloadDirectory { get; }

    public string IdentityFile => Path.Combine(DataDirectory, "identity.pfx.dpapi");

    /// <summary>The key others seal group keys for (docs/24-group-e2e.md §4.1), protected like the identity.</summary>
    public string EncryptionKeyFile => Path.Combine(DataDirectory, "encryption.key.dpapi");

    public string DatabaseFile => Path.Combine(DataDirectory, "shore.db");

    public string SettingsFile => Path.Combine(DataDirectory, "settings.json");

    /// <summary>A restored backup waiting for the next start (encrypted like the identity).</summary>
    public string PendingRestoreFile => Path.Combine(DataDirectory, "restore.pending");

    /// <summary>Last profile read from the company directory (AD), for when it cannot be reached.</summary>
    public string DirectoryCacheFile => Path.Combine(DataDirectory, "directory.json");

    /// <summary>The user's picture from the company directory.</summary>
    public string AvatarFile => Path.Combine(DataDirectory, "avatar.img");

    public string LogsDirectory => Path.Combine(DataDirectory, "logs");

    public string SnapshotsDirectory => Path.Combine(DataDirectory, "snapshots");

    /// <summary>Small copies of pictures offered to us, shown before they are downloaded (docs/19-transfers-preview.md §7).</summary>
    public string PreviewsDirectory => Path.Combine(DataDirectory, "previews");

    /// <summary>Pictures copied as pictures (not files) and sent, saved as PNG to be offered (desktop).</summary>
    public string ClipboardDirectory => Path.Combine(DataDirectory, "clipboard");

    /// <summary>Voice messages sent and received, one Ogg Opus file each (docs/15-chat.md §3).</summary>
    public string ChatVoiceDirectory => Path.Combine(DataDirectory, "chat", "voice");

    /// <summary>On a group server: files it keeps for groups, a folder for each group and in it one for each offer.</summary>
    public string GroupFilesDirectory => Path.Combine(DataDirectory, "group-files");

    public static AppPaths ForCurrentUser()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new AppPaths(
            Path.Combine(localAppData, "Shore"),
            Path.Combine(userProfile, "Downloads", "Shore"));
    }

    public void EnsureCreated()
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(DataDirectory);
        }
        else
        {
            // Owner only: outside Windows the device key is protected by these permissions alone.
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(DataDirectory, ownerOnly);
            File.SetUnixFileMode(DataDirectory, ownerOnly);
        }

        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(SnapshotsDirectory);
    }
}
