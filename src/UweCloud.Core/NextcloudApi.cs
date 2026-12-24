using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace UweCloud.Core;

public sealed class NextcloudException : Exception
{
    public HttpStatusCode? Status { get; }
    public NextcloudException(string message, HttpStatusCode? status = null) : base(message) => Status = status;
}

public static class ShareTypes
{
    public const int User = 0, Group = 1, PublicLink = 3;
}

public sealed record Share(string Id, int ShareType, string ShareWith, string DisplayName, int Permissions,
    string? Expiration, string? Url, bool HasPassword);

public sealed record Sharee(string Label, int ShareType, string ShareWith);

public sealed record LoginFlow(string LoginUrl, string PollEndpoint, string Token);

public sealed record LoginResult(string Server, string LoginName, string AppPassword);

/// <summary>Schnittstellen der Nextcloud: Browser-Anmeldung, Freigaben, Papierkorb.</summary>
public sealed class NextcloudApi : IDisposable
{
    readonly HttpClient _http;
    readonly string _server;
    string? _userId;

    public static string NormalizeServer(string url)
    {
        url = url.Trim().TrimEnd('/');
        if (url.Length > 0 && !url.Contains("://")) url = "https://" + url;
        return url;
    }

    /// <summary>Fehlermeldung, wenn die Adresse unbrauchbar ist, sonst null.</summary>
    public static string? ValidateServer(string url)
    {
        if (!Uri.TryCreate(NormalizeServer(url), UriKind.Absolute, out var uri)) return "Die Server-Adresse ist ungültig.";
        if (uri.Scheme == Uri.UriSchemeHttps) return null;
        if (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) return null;
        return "Die Server-Adresse muss mit https:// beginnen.";
    }

    static HttpClient NewClient(HttpMessageHandler? handler)
    {
        var http = handler == null ? new HttpClient() : new HttpClient(handler);
        http.Timeout = TimeSpan.FromSeconds(60);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("UweCloud");
        http.DefaultRequestHeaders.Add("OCS-APIRequest", "true");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return http;
    }

    public NextcloudApi(string server, string loginName, string appPassword, HttpMessageHandler? handler = null)
    {
        _server = NormalizeServer(server);
        _http = NewClient(handler);
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(loginName + ":" + appPassword));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", basic);
    }

    public void Dispose() => _http.Dispose();

    // ----- Browser-Anmeldung (Login Flow v2) -----

    public static async Task<LoginFlow> StartLoginAsync(string server, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        server = NormalizeServer(server);
        using var http = NewClient(handler);
        using var resp = await http.PostAsync(server + "/index.php/login/v2", null, ct);
        if (!resp.IsSuccessStatusCode)
            throw new NextcloudException($"Der Server hat die Anmeldung abgelehnt ({(int)resp.StatusCode}). Stimmt die Adresse?", resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        var poll = root.GetProperty("poll");
        return new LoginFlow(root.GetProperty("login").GetString()!, poll.GetProperty("endpoint").GetString()!,
            poll.GetProperty("token").GetString()!);
    }

    /// <summary>Fragt einmal nach. null bedeutet: im Browser noch nicht bestätigt.</summary>
    public static async Task<LoginResult?> PollLoginAsync(LoginFlow flow, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        using var http = NewClient(handler);
        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = flow.Token });
        using var resp = await http.PostAsync(flow.PollEndpoint, content, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode)
            throw new NextcloudException($"Die Anmeldung ist fehlgeschlagen ({(int)resp.StatusCode}).", resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var r = doc.RootElement;
        return new LoginResult(r.GetProperty("server").GetString()!.TrimEnd('/'), r.GetProperty("loginName").GetString()!,
            r.GetProperty("appPassword").GetString()!);
    }

    // ----- OCS-Hilfen -----

    static string Str(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString() ?? "",
        JsonValueKind.Number => e.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => "",
    };

    static string Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) ? Str(v) : "";

    static int Int(JsonElement obj, string name) => int.TryParse(Str(obj, name), out var i) ? i : 0;

    async Task<JsonElement> OcsAsync(HttpMethod method, string pathAndQuery, HttpContent? content, CancellationToken ct)
    {
        var sep = pathAndQuery.Contains('?') ? "&" : "?";
        using var req = new HttpRequestMessage(method, _server + pathAndQuery + sep + "format=json") { Content = content };
        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        JsonElement data = default;
        string? message = null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("ocs", out var ocs))
            {
                if (ocs.TryGetProperty("meta", out var meta)) message = Str(meta, "message");
                if (ocs.TryGetProperty("data", out var d)) data = d.Clone();
            }
        }
        catch (JsonException) { /* keine JSON-Antwort */ }

        if (resp.IsSuccessStatusCode) return data;
        var msg = resp.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Die Anmeldung ist nicht mehr gültig. Bitte in den Einstellungen neu anmelden.",
            HttpStatusCode.NotFound when string.IsNullOrEmpty(message) => "Auf dem Server nicht gefunden.",
            _ => string.IsNullOrEmpty(message) ? $"Der Server meldet Fehler {(int)resp.StatusCode}." : message!,
        };
        throw new NextcloudException(msg, resp.StatusCode);
    }

    public async Task<string> GetUserIdAsync(CancellationToken ct = default)
    {
        if (_userId != null) return _userId;
        var data = await OcsAsync(HttpMethod.Get, "/ocs/v2.php/cloud/user", null, ct);
        var id = Str(data, "id");
        if (id == "") throw new NextcloudException("Der Server hat keine Benutzerkennung geliefert.");
        return _userId = id;
    }

    // ----- Freigaben -----

    const string SharesApi = "/ocs/v2.php/apps/files_sharing/api/v1";

    static Share ParseShare(JsonElement e) => new(
        Str(e, "id"), Int(e, "share_type"), Str(e, "share_with"),
        Str(e, "share_with_displayname"), Int(e, "permissions"),
        Str(e, "expiration") is { Length: > 0 } exp ? exp : null,
        Str(e, "url") is { Length: > 0 } url ? url : null,
        // Bei Link-Freigaben steht das (gehashte) Passwort in share_with.
        Int(e, "share_type") == ShareTypes.PublicLink && (Str(e, "share_with") != "" || Str(e, "password") != ""));

    /// <summary>Freigaben eines Ordners. Leere Liste, wenn es den Ordner auf dem Server noch nicht gibt.</summary>
    public async Task<List<Share>> ListSharesAsync(string cloudPath, CancellationToken ct = default)
    {
        JsonElement data;
        try
        {
            data = await OcsAsync(HttpMethod.Get, $"{SharesApi}/shares?path={Uri.EscapeDataString(cloudPath)}&reshares=false", null, ct);
        }
        catch (NextcloudException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            throw new NextcloudException("Der Ordner ist auf dem Server noch nicht vorhanden. Warte, bis der Nextcloud-Client ihn hochgeladen hat.", ex.Status);
        }
        var list = new List<Share>();
        if (data.ValueKind == JsonValueKind.Array)
            foreach (var e in data.EnumerateArray()) list.Add(ParseShare(e));
        return list;
    }

    /// <summary>Legt eine Freigabe nur mit Leserecht an.</summary>
    public async Task<Share> CreateShareAsync(string cloudPath, int shareType, string? shareWith = null,
        string? password = null, DateTime? expireDate = null, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string>
        {
            ["path"] = cloudPath,
            ["shareType"] = shareType.ToString(),
            ["permissions"] = "1",
        };
        if (!string.IsNullOrEmpty(shareWith)) form["shareWith"] = shareWith;
        if (!string.IsNullOrEmpty(password)) form["password"] = password;
        if (expireDate != null) form["expireDate"] = expireDate.Value.ToString("yyyy-MM-dd");
        using var content = new FormUrlEncodedContent(form);
        return ParseShare(await OcsAsync(HttpMethod.Post, $"{SharesApi}/shares", content, ct));
    }

    public async Task DeleteShareAsync(string shareId, CancellationToken ct = default) =>
        await OcsAsync(HttpMethod.Delete, $"{SharesApi}/shares/{Uri.EscapeDataString(shareId)}", null, ct);

    public async Task<List<Sharee>> SearchShareesAsync(string search, CancellationToken ct = default)
    {
        var data = await OcsAsync(HttpMethod.Get,
            $"{SharesApi}/sharees?search={Uri.EscapeDataString(search)}&itemType=folder&perPage=25&lookup=false", null, ct);
        var list = new List<Sharee>();
        void Add(JsonElement parent)
        {
            foreach (var kind in new[] { "users", "groups" })
            {
                if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(kind, out var arr) ||
                    arr.ValueKind != JsonValueKind.Array) continue;
                foreach (var e in arr.EnumerateArray())
                {
                    if (!e.TryGetProperty("value", out var v)) continue;
                    var with = Str(v, "shareWith");
                    var type = Int(v, "shareType");
                    if (with == "" || list.Any(s => s.ShareType == type && s.ShareWith == with)) continue;
                    var label = Str(e, "label");
                    list.Add(new Sharee(label == "" ? with : label, type, with));
                }
            }
        }
        if (data.ValueKind == JsonValueKind.Object)
        {
            if (data.TryGetProperty("exact", out var exact)) Add(exact);
            Add(data);
        }
        return list;
    }

    // ----- WebDAV: Verschlüsselungsstatus und Papierkorb -----

    static readonly XNamespace Dav = "DAV:";
    static readonly XNamespace Nc = "http://nextcloud.org/ns";

    static string EscapePath(string path) =>
        string.Join("/", path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

    async Task<(HttpStatusCode Status, XDocument? Doc, string Body)> PropfindAsync(string url, string depth, string props, CancellationToken ct)
    {
        var body = $"<?xml version=\"1.0\"?><d:propfind xmlns:d=\"DAV:\" xmlns:nc=\"http://nextcloud.org/ns\"><d:prop>{props}</d:prop></d:propfind>";
        using var req = new HttpRequestMessage(new HttpMethod("PROPFIND"), url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/xml"),
        };
        req.Headers.Add("Depth", depth);
        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) return (resp.StatusCode, null, text);
        return (resp.StatusCode, XDocument.Parse(text), text);
    }

    /// <summary>true/false laut Server; null, wenn es den Ordner dort nicht gibt.</summary>
    public async Task<bool?> IsEncryptedAsync(string cloudPath, CancellationToken ct = default)
    {
        var uid = await GetUserIdAsync(ct);
        var path = cloudPath.Trim('/');
        var cut = path.LastIndexOf('/');
        var parent = cut < 0 ? "" : path[..cut];
        var filesRoot = $"{_server}/remote.php/dav/files/{Uri.EscapeDataString(uid)}";

        // Erst den Elternordner auflisten: Der Eintrag des Ordners nennt dort seinen Verschlüsselungsstatus.
        var parentUrl = parent == "" ? filesRoot + "/" : $"{filesRoot}/{EscapePath(parent)}/";
        var (status, doc, _) = await PropfindAsync(parentUrl, "1", "<d:resourcetype/><nc:is-encrypted/>", ct);
        if (status == HttpStatusCode.NotFound) return null;
        if (doc == null) throw new NextcloudException($"Der Server meldet Fehler {(int)status}.", status);

        var wanted = "/" + path;
        XElement? entry = doc.Descendants(Dav + "response").FirstOrDefault(r =>
            Uri.UnescapeDataString(r.Element(Dav + "href")?.Value ?? "").TrimEnd('/').EndsWith(wanted, StringComparison.Ordinal));
        if (entry == null) return null;
        var value = entry.Descendants(Nc + "is-encrypted").Select(e => e.Value.Trim()).FirstOrDefault(v => v != "");
        if (value != null) return value == "1";

        // Die Auflistung nennt den Status nicht: direkt fragen. Die Ende-zu-Ende-App sperrt verschlüsselte
        // Ordner für andere WebDAV-Programme mit 403 und nennt die Verschlüsselung als Grund.
        var (directStatus, directDoc, directBody) = await PropfindAsync($"{filesRoot}/{EscapePath(path)}", "0", "<nc:is-encrypted/>", ct);
        if (directStatus == HttpStatusCode.Forbidden && directBody.Contains("encrypt", StringComparison.OrdinalIgnoreCase)) return true;
        if (directDoc == null) throw new NextcloudException($"Der Server meldet Fehler {(int)directStatus}.", directStatus);
        return directDoc.Descendants(Nc + "is-encrypted").FirstOrDefault()?.Value.Trim() == "1";
    }

    async Task<HttpStatusCode> DavAsync(string method, string cloudPath, CancellationToken ct)
    {
        var uid = await GetUserIdAsync(ct);
        using var req = new HttpRequestMessage(new HttpMethod(method),
            $"{_server}/remote.php/dav/files/{Uri.EscapeDataString(uid)}/{EscapePath(cloudPath)}");
        using var resp = await _http.SendAsync(req, ct);
        return resp.StatusCode;
    }

    /// <summary>Legt einen Ordner auf dem Server an. Gibt es ihn schon, passiert nichts.</summary>
    public async Task CreateFolderAsync(string cloudPath, CancellationToken ct = default)
    {
        var status = await DavAsync("MKCOL", cloudPath, ct);
        // 405: Der Ordner existiert bereits.
        if (status is HttpStatusCode.Created or HttpStatusCode.MethodNotAllowed) return;
        throw new NextcloudException($"Der Ordner „{cloudPath}“ ließ sich auf dem Server nicht anlegen (Fehler {(int)status}).", status);
    }

    /// <summary>Löscht einen Ordner auf dem Server samt seinen Freigaben. Rückgabe: false, wenn es ihn dort nicht gab.</summary>
    public async Task<bool> DeleteFolderAsync(string cloudPath, CancellationToken ct = default)
    {
        if (cloudPath.Trim('/') == "") throw new ArgumentException("Der Hauptordner wird nicht gelöscht.", nameof(cloudPath));
        var status = await DavAsync("DELETE", cloudPath, ct);
        if (status == HttpStatusCode.NotFound) return false;
        if ((int)status is >= 200 and < 300) return true;
        throw new NextcloudException($"Der Ordner „{cloudPath}“ ließ sich auf dem Server nicht löschen (Fehler {(int)status}).", status);
    }

    /// <summary>
    /// Löscht Einträge im Server-Papierkorb, die ursprünglich an <paramref name="cloudPath"/> oder darunter lagen.
    /// Rückgabe: Anzahl gelöschter Einträge.
    /// </summary>
    public async Task<int> PurgeTrashAsync(string cloudPath, CancellationToken ct = default)
    {
        var uid = await GetUserIdAsync(ct);
        var url = $"{_server}/remote.php/dav/trashbin/{Uri.EscapeDataString(uid)}/trash";
        var (status, doc, _) = await PropfindAsync(url, "1", "<nc:trashbin-original-location/>", ct);
        if (doc == null) throw new NextcloudException($"Der Papierkorb ließ sich nicht lesen (Fehler {(int)status}).", status);
        var wanted = cloudPath.Trim('/');
        int deleted = 0;
        foreach (var response in doc.Descendants(Dav + "response"))
        {
            var location = response.Descendants(Nc + "trashbin-original-location").FirstOrDefault()?.Value.Trim('/');
            var href = response.Element(Dav + "href")?.Value;
            if (string.IsNullOrEmpty(location) || string.IsNullOrEmpty(href)) continue;
            if (location != wanted && !location.StartsWith(wanted + "/", StringComparison.Ordinal)) continue;
            using var resp = await _http.DeleteAsync(new Uri(new Uri(_server + "/"), href), ct);
            if (resp.IsSuccessStatusCode) deleted++;
        }
        return deleted;
    }
}
