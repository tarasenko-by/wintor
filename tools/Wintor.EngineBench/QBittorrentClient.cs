using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Wintor.EngineBench;

/// <summary>
/// Another qBittorrent next to the user's own: <c>--profile</c> gives it its own settings, and its "already running"
/// check goes by the profile folder, so nothing is handed to the user's instance. Controlled only through its WebUI on
/// 127.0.0.1 with a password made for the run.
/// </summary>
internal sealed class QBittorrentClient(QBittorrentProfile profile, ProcessStartInfo command) : IBenchClient
{
    private Process? _process;
    private HttpClient? _http;

    public string Name => "qbittorrent";

    public Process Process => _process ?? throw new InvalidOperationException("Not started.");

    public string Description { get; private set; } = "";

    public async Task StartAsync(ClientSetup setup)
    {
        if (!profile.LegalNoticeAccepted)
        {
            throw new UsageException(
                "qBittorrent's legal notice has not been answered in the benchmark profile. That is the user's decision: "
                + "run 'qbt-setup' with the user present.");
        }

        profile.ForgetSession();
        await LaunchAsync(setup);
        await CheckPreferencesAsync(setup);
        using JsonDocument build = await GetJsonAsync("app/buildInfo");
        string version = await GetTextAsync("app/version");
        using JsonDocument preferences = await GetJsonAsync("app/preferences");
        JsonElement p = preferences.RootElement;
        Description = $"qBittorrent {version}, libtorrent {build.RootElement.GetProperty("libtorrent").GetString()}; "
            + $"connections {p.GetProperty("max_connec")}, per torrent {p.GetProperty("max_connec_per_torrent")}";
    }

    /// <summary>Opens the profile for the first time and leaves the notice to the user. True once it was answered.</summary>
    public async Task<bool> SetUpAsync(ClientSetup setup)
    {
        await LaunchAsync(setup, TimeSpan.FromMinutes(10));
        await StopAsync();
        return profile.LegalNoticeAccepted;
    }

    public async Task AddTorrentAsync(string torrentPath, string saveDirectory)
    {
        var file = new ByteArrayContent(await File.ReadAllBytesAsync(torrentPath));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/x-bittorrent");
        using var form = new MultipartFormDataContent
        {
            { file, "torrents", Path.GetFileName(torrentPath) },
            { new StringContent(saveDirectory), "savepath" },
            { new StringContent("false"), "autoTMM" },
            { new StringContent("false"), "stopped" },
        };
        using HttpResponseMessage response = await Http.PostAsync("torrents/add", form);
        await EnsureAsync(response, "torrents/add");
    }

    public async Task<ClientState> GetStateAsync()
    {
        using JsonDocument json = await GetJsonAsync("torrents/info");
        long received = 0, done = 0, total = 0, down = 0, up = 0, uploaded = 0;
        int peers = 0, seeds = 0, complete = 0, torrents = 0;
        string? error = null;
        foreach (JsonElement t in json.RootElement.EnumerateArray())
        {
            string state = t.GetProperty("state").GetString()!;
            long size = t.GetProperty("size").GetInt64();
            torrents++;
            received += t.GetProperty("downloaded_session").GetInt64();
            done += t.GetProperty("completed").GetInt64();
            total += size;
            down += t.GetProperty("dlspeed").GetInt64();
            up += t.GetProperty("upspeed").GetInt64();
            uploaded += t.GetProperty("uploaded_session").GetInt64();
            peers += t.GetProperty("connections_count").GetInt32();
            seeds += t.GetProperty("num_seeds").GetInt32();
            if (state is "error" or "missingFiles")
            {
                error = state;
            }

            // uploading, stalledUP, forcedUP, queuedUP, stoppedUP; but not checkingUP.
            if (size > 0 && t.GetProperty("progress").GetDouble() >= 1 && state != "checkingUP"
                && (state == "uploading" || state.EndsWith("UP", StringComparison.Ordinal)))
            {
                complete++;
            }
        }

        return new ClientState(received, done, total, down, up, uploaded, peers, seeds, complete, torrents, error);
    }

    public async Task StopAsync()
    {
        if (_process is not null)
        {
            if (!_process.HasExited)
            {
                try
                {
                    using HttpResponseMessage response = await Http.PostAsync("app/shutdown", null);
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException)
                {
                    // It is going down, or never answered; the wait below decides.
                }

                await ChildProcess.EndAsync(_process, TimeSpan.FromSeconds(60));
            }

            _process.Dispose();
            _process = null;
        }

        _http?.Dispose();
        _http = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private HttpClient Http => _http ?? throw new InvalidOperationException("Not started.");

    private int _webPort;

    private async Task LaunchAsync(ClientSetup setup, TimeSpan? patience = null)
    {
        _webPort = Units.FreePort();
        string password = profile.Configure(setup, _webPort, Path.Combine(setup.DataDirectory, "unused"));

        var info = new ProcessStartInfo(command.FileName) { WorkingDirectory = profile.Root };
        foreach (string argument in command.ArgumentList)
        {
            info.ArgumentList.Add(argument);
        }

        info.ArgumentList.Add("--profile=" + profile.Root);
        info.ArgumentList.Add("--configuration=" + QBittorrentProfile.Configuration);
        info.ArgumentList.Add("--no-splash");
        // Every option can also come from a QBT_ variable, the answer to the legal notice included.
        foreach (string name in info.Environment.Keys.Where(k => k.StartsWith("QBT_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            info.Environment.Remove(name);
        }

        _process = ChildProcess.Start(info);
        _http = new HttpClient(new SocketsHttpHandler { UseProxy = false, CookieContainer = new CookieContainer() })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{_webPort}/api/v2/"),
            Timeout = TimeSpan.FromSeconds(30),
        };

        DateTime deadline = DateTime.UtcNow + (patience ?? TimeSpan.FromSeconds(60));
        while (true)
        {
            if (_process.HasExited)
            {
                throw new InvalidOperationException($"qBittorrent ended with code {_process.ExitCode} before its WebUI answered.");
            }

            try
            {
                using var form = new FormUrlEncodedContent([new("username", QBittorrentProfile.UserName), new("password", password)]);
                using HttpResponseMessage response = await _http.PostAsync("auth/login", form);
                await EnsureAsync(response, "auth/login");
                return;
            }
            catch (HttpRequestException e) when (e.StatusCode is null && DateTime.UtcNow < deadline)
            {
                await Task.Delay(200);
            }
        }
    }

    /// <summary>A misspelled key in the settings file is silently ignored, so ask the client what it understood.</summary>
    private async Task CheckPreferencesAsync(ClientSetup setup)
    {
        using JsonDocument json = await GetJsonAsync("app/preferences");
        var wrong = new List<string>();
        foreach ((string key, string expected) in QBittorrentProfile.ExpectedPreferences(setup, _webPort))
        {
            string actual = json.RootElement.TryGetProperty(key, out JsonElement value)
                ? value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()
                : "missing";
            if (actual != expected)
            {
                wrong.Add($"{key} is {actual}, expected {expected}");
            }
        }

        if (wrong.Count > 0)
        {
            throw new InvalidOperationException("qBittorrent did not take the settings: " + string.Join("; ", wrong));
        }
    }

    private async Task<string> GetTextAsync(string path)
    {
        using HttpResponseMessage response = await Http.GetAsync(path);
        await EnsureAsync(response, path);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<JsonDocument> GetJsonAsync(string path) => JsonDocument.Parse(await GetTextAsync(path));

    private static async Task EnsureAsync(HttpResponseMessage response, string path)
    {
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync();
            throw new HttpRequestException(
                string.Create(CultureInfo.InvariantCulture, $"{path}: {(int)response.StatusCode} {body}"), null, response.StatusCode);
        }
    }
}
