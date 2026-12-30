using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MonoTorrent.BEncoding;

namespace Wintor.EngineBench;

/// <summary>
/// A stand-in started exactly like qBittorrent, to test profile, launch, API calls and shutdown without it. It reads the
/// settings file as qBittorrent would and is as strict: wrong password, missing cookie or GET instead of POST fail.
/// It downloads nothing; torrents "arrive" by the clock, so its numbers mean nothing.
/// </summary>
internal static class FakeQBittorrent
{
    private const long Speed = 20 << 20;

    public static async Task<int> RunAsync(string[] arguments)
    {
        string profile = Value("--profile=");
        string configuration = Value("--configuration=");
        string settings = Path.Combine(profile, "qBittorrent_" + configuration, "config", "qBittorrent.ini");
        IniFile ini = IniFile.Load(settings);
        if (Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(k => k.StartsWith("QBT_", StringComparison.Ordinal)))
        {
            return 3;
        }

        if (ini.Get("LegalNotice", "Accepted") != "true")
        {
            // Plays the user as well: "clicks" after a moment, in the stand-in's own throwaway profile.
            await Task.Delay(1000);
            ini.Set("LegalNotice", "Accepted", "true");
            ini.Save(settings);
        }

        var quit = new TaskCompletionSource();
        string session = Guid.NewGuid().ToString("N");
        string cookie = "QBT_SID_" + ini.Get("WebUI", "Port");
        var torrents = new List<(string Name, long Size, long Added)>();

        using var server = new TinyHttpServer(int.Parse(ini.Get("WebUI", "Port")!), request =>
        {
            string method = request.Path.Replace("/api/v2/", "");
            bool post = method is "auth/login" or "torrents/add" or "app/shutdown";
            if (post != (request.Method == "POST"))
            {
                return TinyResponse.Text("Method Not Allowed", 405);
            }

            if (method == "auth/login")
            {
                Dictionary<string, string> form = Encoding.UTF8.GetString(request.Body).Split('&').Select(p => p.Split('='))
                    .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
                return form["username"] == ini.Get("WebUI", "Username")
                    && QBittorrentProfile.PasswordMatches(ini.Get("WebUI", "Password_PBKDF2")!, form["password"])
                    ? new TinyResponse(204, [], SetCookie: $"{cookie}={session}; HttpOnly; path=/")
                    : TinyResponse.Text("Unauthorized", 401);
            }

            if (!request.Headers.TryGetValue("Cookie", out string? sent) || !sent.Contains($"{cookie}={session}"))
            {
                return TinyResponse.Text("Forbidden", 403);
            }

            lock (torrents)
            {
                switch (method)
                {
                    case "app/version":
                        return TinyResponse.Text("v5.3.2-fake");
                    case "app/buildInfo":
                        return Json(new { libtorrent = "0.0-fake" });
                    case "app/preferences":
                        return Json(Preferences(ini));
                    case "torrents/add":
                        (string name, long size) = ReadUpload(request);
                        torrents.Add((name, size, Stopwatch.GetTimestamp()));
                        return Json(new { success_count = 1 });
                    case "torrents/info":
                        return Json(torrents.Select(Describe));
                    case "app/shutdown":
                        _ = Task.Delay(100).ContinueWith(_ => quit.TrySetResult(), TaskScheduler.Default);
                        return TinyResponse.Text("");
                    default:
                        return TinyResponse.Text("Not Found", 404);
                }
            }
        });

        await quit.Task;
        return 0;

        string Value(string option) => arguments.Single(a => a.StartsWith(option, StringComparison.Ordinal))[option.Length..];
    }

    private static TinyResponse Json(object value) => new(200, JsonSerializer.SerializeToUtf8Bytes(value), "application/json");

    private static (string Name, long Size) ReadUpload(TinyRequest request)
    {
        // The .torrent is the one part that starts with "d8:announce"; the save folder has to be there too.
        string body = Encoding.Latin1.GetString(request.Body);
        if (!body.Contains("name=savepath") || !body.Contains("name=torrents; filename="))
        {
            throw new IOException("Bad upload.");
        }

        int start = body.IndexOf("d8:announce", StringComparison.Ordinal);
        var torrent = (BEncodedDictionary)BEncodedValue.Decode(new MemoryStream(request.Body, start, request.Body.Length - start));
        var info = (BEncodedDictionary)torrent["info"];
        return (((BEncodedString)info["name"]).Text, ((BEncodedNumber)info["length"]).Number);
    }

    private static object Describe((string Name, long Size, long Added) t)
    {
        long done = Math.Min(t.Size, (long)(Stopwatch.GetElapsedTime(t.Added).TotalSeconds * Speed));
        bool complete = done == t.Size;
        return new
        {
            name = t.Name,
            state = complete ? "stalledUP" : "downloading",
            size = t.Size,
            progress = (double)done / t.Size,
            completed = done,
            downloaded_session = done,
            uploaded_session = 0,
            dlspeed = complete ? 0 : Speed,
            upspeed = 0,
            connections_count = 4,
            num_seeds = 4,
        };
    }

    private static Dictionary<string, object> Preferences(IniFile ini)
    {
        string Bt(string key) => ini.Get("BitTorrent", @"Session\" + key)!;
        return new Dictionary<string, object>
        {
            ["web_ui_address"] = ini.Get("WebUI", "Address")!,
            ["web_ui_port"] = int.Parse(ini.Get("WebUI", "Port")!),
            ["web_ui_upnp"] = ini.Get("WebUI", "UseUPnP") == "true",
            ["listen_port"] = int.Parse(Bt("Port")),
            ["upnp"] = ini.Get("Network", "PortForwardingEnabled") == "true",
            ["dht"] = Bt("DHTEnabled") == "true",
            ["pex"] = Bt("PeXEnabled") == "true",
            ["lsd"] = Bt("LSDEnabled") == "true",
            ["encryption"] = int.Parse(Bt("Encryption")),
            ["bittorrent_protocol"] = Bt("BTProtocol") == "TCP" ? 1 : 0,
            ["current_interface_address"] = Bt("InterfaceAddress"),
            ["queueing_enabled"] = Bt("QueueingSystemEnabled") == "true",
            ["up_limit"] = long.Parse(Bt("GlobalUPSpeedLimit")) * 1024,
            ["refresh_interval"] = int.Parse(Bt("RefreshInterval")),
            ["max_connec"] = 500,
            ["max_connec_per_torrent"] = 100,
        };
    }
}
