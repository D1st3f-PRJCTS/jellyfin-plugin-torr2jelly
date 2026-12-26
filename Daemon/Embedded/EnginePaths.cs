using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Torr2Jelly.Configuration;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>
/// Where the embedded engine keeps its files, and the two secrets the plugin owns (API token, WireGuard configuration).
/// <code>
/// {DataPath}/torr2jelly/engine/        0700
///   bin/{version}/t2j-stream_{os}_{arch} downloaded release assets
///   api-token                          0600, random, read by the engine (--api-token-file)
///   wg.conf                            0600, the WireGuard configuration (write-only through the API)
///   logs/engine.log                    the engine's own log (rotated by the engine), tailed into Jellyfin's log
///   stream-base.json                   history of .strm base URLs (see StreamBaseHistory)
///   data/                              default data folder: database, config.json, engine.json
///   cache/                             default torrent cache
/// </code>
/// </summary>
public sealed class EnginePaths
{
    public EnginePaths(string jellyfinDataPath)
    {
        Root = Path.Combine(jellyfinDataPath, "torr2jelly", "engine");
    }

    public string Root { get; }

    public string BinDirectory => Path.Combine(Root, "bin");

    public string TokenFile => Path.Combine(Root, "api-token");

    public string WireGuardFile => Path.Combine(Root, "wg.conf");

    public string LogFile => Path.Combine(Root, "logs", "engine.log");

    public string StreamBaseFile => Path.Combine(Root, "stream-base.json");

    public string DataDirectory(EngineConfiguration engine) =>
        string.IsNullOrWhiteSpace(engine.DataDirectory) ? Path.Combine(Root, "data") : engine.DataDirectory.Trim();

    public string CacheDirectory(EngineConfiguration engine) =>
        string.IsNullOrWhiteSpace(engine.CacheDirectory) ? Path.Combine(Root, "cache") : engine.CacheDirectory.Trim();

    public string ConfigFile(EngineConfiguration engine) => Path.Combine(DataDirectory(engine), "config.json");

    public string StateFile(EngineConfiguration engine) => Path.Combine(DataDirectory(engine), "engine.json");

    /// <summary>
    /// Creates the engine root, readable by Jellyfin's account only: the data folder holds tracker passkeys, the root
    /// the WireGuard key and the API token. Unix: 0700. Windows: a protected ACL (no inheritance) for the current
    /// account, SYSTEM and Administrators. An existing root that others may read is refused, not used silently.
    /// </summary>
    public void EnsureRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsPrivateFolder.Ensure(Root);
            return;
        }

        CreatePrivateDirectory(Root);
        var mode = File.GetUnixFileMode(Root);
        const UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                    UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        if ((mode & others) != 0)
        {
            try
            {
                File.SetUnixFileMode(Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new UnauthorizedAccessException(
                    $"The engine folder '{Root}' can be read by other accounts and belongs to another one; make it private to Jellyfin's account (chmod 700) or remove it.", ex);
            }
        }
    }

    /// <summary>
    /// Creates a folder inside the engine root (Windows: it inherits the root's protected ACL), or, on Unix, any
    /// folder as 0700. An existing folder is left as it is.
    /// </summary>
    internal static void CreatePrivateDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// Windows: why a data folder of the admin's choosing (outside the engine root, which the plugin protects) may be
    /// opened by other accounts; null when it is private, when it lies inside the root, or elsewhere than Windows. The
    /// data folder holds the engine database with the trackers' passkeys.
    /// </summary>
    public string? DataFolderWarning(EngineConfiguration engine)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(engine.DataDirectory))
        {
            return null;
        }

        var dir = DataDirectory(engine);
        try
        {
            if (!Directory.Exists(dir) || EngineManager.IsInside(dir, Root))
            {
                return null;
            }

            var problem = WindowsPrivateFolder.Check(new DirectoryInfo(dir).GetAccessControl(), WindowsPrivateFolder.AllowedSids());
            return problem == null
                ? null
                : $"The engine data folder '{dir}' {problem}. It holds the trackers' passkeys: restrict it to Jellyfin's account, SYSTEM and Administrators.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The API token, created on first use (32 random bytes, hex). An existing token file is never replaced: a running
    /// engine read it at its start, and a new token would lock the plugin out of it. One that cannot be read is an
    /// error for the admin to look at.
    /// </summary>
    public string GetOrCreateToken()
    {
        EnsureRoot();
        if (File.Exists(TokenFile))
        {
            string existing;
            try
            {
                existing = File.ReadAllText(TokenFile).Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"The engine's API token '{TokenFile}' cannot be read ({ex.Message}). Fix its permissions, or stop the engine and delete the file.", ex);
            }

            if (existing.Length < 32)
            {
                throw new IOException($"The engine's API token '{TokenFile}' is damaged. Stop the engine and delete the file; a new one is made on the next start.");
            }

            return existing;
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        WritePrivateFile(TokenFile, token + "\n");
        return token;
    }

    /// <summary>The token if it exists, without creating one.</summary>
    public string? TryReadToken()
    {
        try
        {
            if (!File.Exists(TokenFile))
            {
                return null;
            }

            var token = File.ReadAllText(TokenFile).Trim();
            return token.Length >= 32 ? token : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool HasWireGuardConfig => File.Exists(WireGuardFile);

    /// <summary>Writes a file atomically, readable by the owner only on Unix.</summary>
    internal static void WritePrivateFile(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            CreatePrivateDirectory(dir);
        }

        var tmp = path + ".tmp";
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(tmp, options))
        {
            var bytes = new UTF8Encoding(false).GetBytes(content);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(true);
        }

        if (!OperatingSystem.IsWindows())
        {
            // UnixCreateMode only applies to a new file; a leftover .tmp keeps its old mode.
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(tmp, path, overwrite: true);
    }
}
