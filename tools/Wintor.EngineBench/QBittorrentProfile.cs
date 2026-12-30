using System.Security.Cryptography;

namespace Wintor.EngineBench;

/// <summary>
/// The profile folder of the measured qBittorrent, apart from the user's own. The folder is kept between runs because
/// the answer to qBittorrent's legal notice is stored in it: the user gives it once (<c>qbt-setup</c>), this tool only
/// reads whether it was given. Layout and keys: qBittorrent 5.3.2, profile_p.cpp, preferences.cpp, sessionimpl.cpp.
/// </summary>
internal sealed class QBittorrentProfile
{
    public const string Configuration = "enginebench";
    public const string UserName = "bench";
    private const string Marker = ".wintor-enginebench";

    public QBittorrentProfile(string root)
    {
        Root = Path.GetFullPath(root);
        foreach (Environment.SpecialFolder folder in new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData })
        {
            string own = Path.Combine(Environment.GetFolderPath(folder), "qBittorrent");
            if ((Root + "\\").StartsWith(own, StringComparison.OrdinalIgnoreCase))
            {
                throw new UsageException("That is where your own qBittorrent keeps its profile. Choose another folder.");
            }
        }

        if (Directory.Exists(Root) && Directory.EnumerateFileSystemEntries(Root).Any() && !File.Exists(Path.Combine(Root, Marker)))
        {
            throw new UsageException($"{Root} is not empty and was not made by this tool.");
        }

        Directory.CreateDirectory(ConfigDirectory);
        File.WriteAllText(Path.Combine(Root, Marker), "Made by Wintor.EngineBench; safe to delete.");
    }

    public string Root { get; }

    private string Base => Path.Combine(Root, "qBittorrent_" + Configuration);

    private string ConfigDirectory => Path.Combine(Base, "config");

    private string SettingsPath => Path.Combine(ConfigDirectory, "qBittorrent.ini");

    /// <summary>Whether the user has answered the legal notice in this profile. There is deliberately no setter.</summary>
    public bool LegalNoticeAccepted =>
        File.Exists(SettingsPath) && IniFile.Load(SettingsPath).Get("LegalNotice", "Accepted") == "true";

    /// <summary>Forgets torrents, resume data, known peers and DHT nodes; settings stay.</summary>
    public void ForgetSession()
    {
        foreach (string folder in new[] { "data", "cache" })
        {
            string path = Path.Combine(Base, folder);
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }

        // Categories, tags, statistics and watched folders: small files next to the settings.
        foreach (string file in Directory.EnumerateFiles(ConfigDirectory))
        {
            if (!Path.GetFileName(file).Equals("qBittorrent.ini", StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(file);
            }
        }
    }

    /// <summary>Writes the settings for one run and returns the WebUI password made for it.</summary>
    public string Configure(ClientSetup setup, int webPort, string downloads)
    {
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        IniFile ini = File.Exists(SettingsPath) ? IniFile.Load(SettingsPath) : new IniFile();

        // Without it a new profile counts as one of an old version and is "migrated".
        if (ini.Get("Meta", "MigrationVersion") is null)
        {
            ini.Set("Meta", "MigrationVersion", "12");
        }

        ini.Set("WebUI", "Enabled", "true");
        ini.Set("WebUI", "Address", "127.0.0.1");
        ini.Set("WebUI", "Port", webPort.ToString());
        ini.Set("WebUI", "UseUPnP", "false");
        ini.Set("WebUI", "LocalHostAuth", "true");
        ini.Set("WebUI", "Username", UserName);
        ini.Set("WebUI", "Password_PBKDF2", $"\"@ByteArray({HashPassword(password)})\"");

        ini.Set("Preferences", @"General\Locale", "en");
        ini.Set("Preferences", @"General\ExitConfirm", "false");
        ini.Set("Preferences", @"General\NoSplashScreen", "true");
        ini.Set("Preferences", @"Advanced\updateCheck", "false");
        ini.Set("Preferences", @"Connection\ResolvePeerCountries", "false");
        ini.Set("GUI", "StartUpWindowState", "Minimized");

        ini.Set("BitTorrent", @"Session\Port", setup.ListenPort.ToString());
        ini.Set("BitTorrent", @"Session\DefaultSavePath", downloads.Replace('\\', '/'));
        ini.Set("BitTorrent", @"Session\QueueingSystemEnabled", "false");
        ini.Set("BitTorrent", @"Session\GlobalUPSpeedLimit", (setup.UploadLimit / 1024).ToString());
        // How often it looks at its own progress; 1.5 s by default, too coarse for "time to 100 %".
        ini.Set("BitTorrent", @"Session\RefreshInterval", "500");

        // The rest stays at qBittorrent's defaults on the internet. A local run is TCP and plain text for both clients
        // (MonoTorrent has no uTP) and cannot leave the computer.
        bool local = setup.LoopbackOnly;
        ini.Set("BitTorrent", @"Session\InterfaceAddress", local ? "127.0.0.1" : "");
        ini.Set("BitTorrent", @"Session\BTProtocol", local ? "TCP" : "Both");
        ini.Set("BitTorrent", @"Session\Encryption", local ? "2" : "0");
        foreach (string key in new[] { "DHTEnabled", "PeXEnabled", "LSDEnabled" })
        {
            ini.Set("BitTorrent", @"Session\" + key, local ? "false" : "true");
        }

        ini.Set("Network", "PortForwardingEnabled", local ? "false" : "true");
        ini.Save(SettingsPath);
        return password;
    }

    /// <summary>What <c>app/preferences</c> has to say if the keys above were understood.</summary>
    public static IReadOnlyDictionary<string, string> ExpectedPreferences(ClientSetup setup, int webPort) => new Dictionary<string, string>
    {
        ["web_ui_address"] = "127.0.0.1",
        ["web_ui_port"] = webPort.ToString(),
        ["web_ui_upnp"] = "false",
        ["listen_port"] = setup.ListenPort.ToString(),
        ["upnp"] = setup.LoopbackOnly ? "false" : "true",
        ["dht"] = setup.LoopbackOnly ? "false" : "true",
        ["pex"] = setup.LoopbackOnly ? "false" : "true",
        ["lsd"] = setup.LoopbackOnly ? "false" : "true",
        ["encryption"] = setup.LoopbackOnly ? "2" : "0",
        ["bittorrent_protocol"] = setup.LoopbackOnly ? "1" : "0",
        ["current_interface_address"] = setup.LoopbackOnly ? "127.0.0.1" : "",
        ["queueing_enabled"] = "false",
        ["up_limit"] = (setup.UploadLimit / 1024 * 1024).ToString(),
        ["refresh_interval"] = "500",
    };

    /// <summary>base/utils/password.cpp: PBKDF2, SHA-512, 100 000 rounds, 16 byte salt, 64 byte key.</summary>
    private static string HashPassword(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100_000, HashAlgorithmName.SHA512, 64);
        return $"{Convert.ToBase64String(salt)}:{Convert.ToBase64String(key)}";
    }

    public static bool PasswordMatches(string stored, string password)
    {
        string[] parts = stored.Trim('"').Replace("@ByteArray(", "").TrimEnd(')').Split(':');
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(parts[0]), 100_000, HashAlgorithmName.SHA512, 64);
        return CryptographicOperations.FixedTimeEquals(key, Convert.FromBase64String(parts[1]));
    }
}

/// <summary>The part of Qt's INI format needed here; lines it does not know are kept.</summary>
internal sealed class IniFile
{
    private readonly List<(string Section, List<string> Lines)> _sections = [];

    public static IniFile Load(string path)
    {
        var ini = new IniFile();
        foreach (string line in File.ReadAllLines(path))
        {
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                ini._sections.Add((line[1..^1], []));
            }
            else if (line.Length > 0 && ini._sections.Count > 0)
            {
                ini._sections[^1].Lines.Add(line);
            }
        }

        return ini;
    }

    public string? Get(string section, string key) =>
        _sections.Where(s => s.Section == section).SelectMany(s => s.Lines)
            .FirstOrDefault(l => l.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..];

    public void Set(string section, string key, string value)
    {
        int index = _sections.FindIndex(s => s.Section == section);
        if (index < 0)
        {
            _sections.Add((section, []));
            index = _sections.Count - 1;
        }

        List<string> lines = _sections[index].Lines;
        int line = lines.FindIndex(l => l.StartsWith(key + "=", StringComparison.Ordinal));
        if (line < 0)
        {
            lines.Add($"{key}={value}");
        }
        else
        {
            lines[line] = $"{key}={value}";
        }
    }

    public void Save(string path) =>
        File.WriteAllLines(path, _sections.SelectMany(s => s.Lines.Prepend($"[{s.Section}]").Append("")));
}
