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

    /// <summary>Creates the engine root (owner-only on Unix: the data folder holds tracker passkeys).</summary>
    public void EnsureRoot()
    {
        CreatePrivateDirectory(Root);
    }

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

    /// <summary>The API token, created on first use. 32 random bytes, hex.</summary>
    public string GetOrCreateToken()
    {
        try
        {
            if (File.Exists(TokenFile))
            {
                var existing = File.ReadAllText(TokenFile).Trim();
                if (existing.Length >= 32)
                {
                    return existing;
                }
            }
        }
        catch (IOException)
        {
            // unreadable: make a new one below
        }

        EnsureRoot();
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
