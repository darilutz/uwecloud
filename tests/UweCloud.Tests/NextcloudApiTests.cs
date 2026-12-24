using System.Net;
using System.Text;
using UweCloud.Core;
using Xunit;

namespace UweCloud.Tests;

/// <summary>Antwortet wie eine Nextcloud und merkt sich die Anfragen.</summary>
sealed class FakeServer : HttpMessageHandler
{
    public List<(HttpMethod Method, string Url, string Body, string? Auth)> Requests { get; } = new();
    public Func<HttpRequestMessage, string, (HttpStatusCode, string)> Respond { get; set; } = (_, _) => (HttpStatusCode.OK, "{}");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
        Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, body, request.Headers.Authorization?.ToString()));
        var (status, text) = Respond(request, body);
        return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    }
}

public class NextcloudApiTests
{
    const string Server = "https://cloud.example.org";

    static string Ocs(string data, int code = 200, string message = "OK") =>
        $"{{\"ocs\":{{\"meta\":{{\"status\":\"ok\",\"statuscode\":{code},\"message\":\"{message}\"}},\"data\":{data}}}}}";

    [Fact]
    public async Task LoginFlow_StartAndPoll()
    {
        var fake = new FakeServer
        {
            Respond = (req, _) => req.RequestUri!.AbsolutePath switch
            {
                "/index.php/login/v2" => (HttpStatusCode.OK,
                    "{\"poll\":{\"token\":\"tok123\",\"endpoint\":\"https://cloud.example.org/login/v2/poll\"},\"login\":\"https://cloud.example.org/login/v2/flow/abc\"}"),
                _ => (HttpStatusCode.NotFound, "[]"),
            },
        };
        var flow = await NextcloudApi.StartLoginAsync("cloud.example.org/", fake);
        Assert.Equal("https://cloud.example.org/login/v2/flow/abc", flow.LoginUrl);
        Assert.Equal("tok123", flow.Token);
        Assert.Equal(HttpMethod.Post, fake.Requests[0].Method);

        Assert.Null(await NextcloudApi.PollLoginAsync(flow, fake));
        Assert.Contains("token=tok123", fake.Requests[1].Body);

        fake.Respond = (_, _) => (HttpStatusCode.OK,
            "{\"server\":\"https://cloud.example.org/\",\"loginName\":\"anna\",\"appPassword\":\"geheim\"}");
        var result = await NextcloudApi.PollLoginAsync(flow, fake);
        Assert.Equal(new LoginResult(Server, "anna", "geheim"), result);
    }

    [Fact]
    public async Task ListShares_ParsesUserGroupAndLink_WithNumericOrStringIds()
    {
        var fake = new FakeServer
        {
            Respond = (_, _) => (HttpStatusCode.OK, Ocs("""
                [
                  {"id":"12","share_type":0,"share_with":"bob","share_with_displayname":"Bob B.","permissions":1,"expiration":null},
                  {"id":13,"share_type":1,"share_with":"familie","share_with_displayname":"Familie","permissions":1,"expiration":"2027-01-01 00:00:00"},
                  {"id":14,"share_type":3,"share_with":"3|$argon2hash","permissions":1,"url":"https://cloud.example.org/s/AbCd","expiration":null},
                  {"id":15,"share_type":3,"share_with":null,"permissions":1,"url":"https://cloud.example.org/s/Offen"}
                ]
                """)),
        };
        using var api = new NextcloudApi(Server, "anna", "pw", fake);
        var shares = await api.ListSharesAsync("/Fotos 2026");

        Assert.Equal(4, shares.Count);
        Assert.Equal(new Share("12", 0, "bob", "Bob B.", 1, null, null, false), shares[0]);
        Assert.Equal("13", shares[1].Id);
        Assert.Equal("2027-01-01 00:00:00", shares[1].Expiration);
        Assert.True(shares[2].HasPassword);
        Assert.Equal("https://cloud.example.org/s/AbCd", shares[2].Url);
        Assert.False(shares[3].HasPassword);

        var req = fake.Requests.Single();
        Assert.Contains("path=%2FFotos%202026", req.Url);
        Assert.Contains("format=json", req.Url);
        Assert.StartsWith("Basic ", req.Auth);
    }

    [Fact]
    public async Task CreateShare_IsAlwaysReadOnly_AndSendsPasswordAndDate()
    {
        var fake = new FakeServer
        {
            Respond = (_, _) => (HttpStatusCode.OK, Ocs("{\"id\":20,\"share_type\":3,\"share_with\":\"x\",\"permissions\":1,\"url\":\"https://cloud.example.org/s/Neu\"}")),
        };
        using var api = new NextcloudApi(Server, "anna", "pw", fake);
        var share = await api.CreateShareAsync("/Fotos", ShareTypes.PublicLink, null, "sicher&geheim", new DateTime(2027, 3, 9));

        Assert.Equal("20", share.Id);
        var body = fake.Requests.Single().Body;
        Assert.Contains("permissions=1", body);
        Assert.Contains("shareType=3", body);
        Assert.Contains("password=sicher%26geheim", body);
        Assert.Contains("expireDate=2027-03-09", body);
        Assert.Contains("path=%2FFotos", body);
    }

    [Fact]
    public async Task ServerError_SurfacesServerMessage()
    {
        var fake = new FakeServer
        {
            Respond = (_, _) => (HttpStatusCode.Forbidden, Ocs("[]", 403, "Passwort zu schwach")),
        };
        using var api = new NextcloudApi(Server, "anna", "pw", fake);
        var ex = await Assert.ThrowsAsync<NextcloudException>(() => api.CreateShareAsync("/Fotos", ShareTypes.PublicLink, null, "1"));
        Assert.Equal("Passwort zu schwach", ex.Message);
    }

    [Fact]
    public async Task ListShares_ForMissingFolder_ExplainsUploadPending()
    {
        var fake = new FakeServer { Respond = (_, _) => (HttpStatusCode.NotFound, Ocs("[]", 404, "Wrong path, file/folder does not exist")) };
        using var api = new NextcloudApi(Server, "anna", "pw", fake);
        var ex = await Assert.ThrowsAsync<NextcloudException>(() => api.ListSharesAsync("/Neu"));
        Assert.Contains("noch nicht vorhanden", ex.Message);
    }

    [Fact]
    public async Task SearchSharees_MergesExactAndFuzzy_WithoutDuplicates()
    {
        var fake = new FakeServer
        {
            Respond = (_, _) => (HttpStatusCode.OK, Ocs("""
                {"exact":{"users":[{"label":"Bob B.","value":{"shareType":0,"shareWith":"bob"}}],"groups":[]},
                 "users":[{"label":"Bob B.","value":{"shareType":0,"shareWith":"bob"}},{"label":"Bobby","value":{"shareType":0,"shareWith":"bobby"}}],
                 "groups":[{"label":"Bobs Freunde","value":{"shareType":1,"shareWith":"bobsfreunde"}}]}
                """)),
        };
        using var api = new NextcloudApi(Server, "anna", "pw", fake);
        var result = await api.SearchShareesAsync("bob");
        Assert.Equal(new[] { "bob", "bobby", "bobsfreunde" }, result.Select(s => s.ShareWith));
        Assert.Equal(ShareTypes.Group, result[2].ShareType);
    }

    const string RootListing = """
        <?xml version="1.0"?><d:multistatus xmlns:d="DAV:" xmlns:nc="http://nextcloud.org/ns">
        <d:response><d:href>/remote.php/dav/files/anna/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
        <d:response><d:href>/remote.php/dav/files/anna/E2EE/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype>ENC</d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
        <d:response><d:href>/remote.php/dav/files/anna/Fotos%20Familie/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype><nc:is-encrypted>0</nc:is-encrypted></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
        </d:multistatus>
        """;

    static FakeServer DavServer(string encProp, Func<HttpRequestMessage, (HttpStatusCode, string)?>? direct = null) => new()
    {
        Respond = (req, _) =>
        {
            if (req.Method.Method != "PROPFIND") return (HttpStatusCode.OK, Ocs("{\"id\":\"anna\"}"));
            if (req.RequestUri!.AbsolutePath == "/remote.php/dav/files/anna/")
                return (HttpStatusCode.MultiStatus, RootListing.Trim().Replace("ENC", encProp));
            return direct?.Invoke(req) ?? (HttpStatusCode.NotFound, "");
        },
    };

    [Fact]
    public async Task IsEncrypted_ReadsStatusFromParentListing()
    {
        var fake = DavServer("<nc:is-encrypted>1</nc:is-encrypted>");
        using var api = new NextcloudApi(Server, "anna@example.org", "pw", fake);
        Assert.True(await api.IsEncryptedAsync("/E2EE"));
        Assert.False(await api.IsEncryptedAsync("/Fotos Familie"));
        Assert.Null(await api.IsEncryptedAsync("/GibtEsNicht"));
        // Der verschlüsselte Ordner selbst wird nie direkt abgefragt.
        Assert.DoesNotContain(fake.Requests, r => r.Url.EndsWith("/E2EE"));
    }

    [Fact]
    public async Task IsEncrypted_Treats403WithEncryptionReasonAsEncrypted()
    {
        // Die Auflistung nennt den Status nicht, der direkte Zugriff wird von der E2EE-App gesperrt.
        var fake = DavServer("", _ => (HttpStatusCode.Forbidden,
            "<d:error xmlns:d=\"DAV:\" xmlns:s=\"http://sabredav.org/ns\"><s:message>Client \"UweCloud\" is not end to end encryption compatible</s:message></d:error>"));
        using var api = new NextcloudApi(Server, "anna", "pw", fake);
        Assert.True(await api.IsEncryptedAsync("/E2EE"));
    }

    [Fact]
    public async Task IsEncrypted_Other403_IsReportedAsError()
    {
        var fake = DavServer("", _ => (HttpStatusCode.Forbidden, "<d:error xmlns:d=\"DAV:\"/>"));
        using var api = new NextcloudApi(Server, "anna", "pw", fake);
        var ex = await Assert.ThrowsAsync<NextcloudException>(() => api.IsEncryptedAsync("/E2EE"));
        Assert.Equal(HttpStatusCode.Forbidden, ex.Status);
    }

    [Fact]
    public async Task PurgeTrash_DeletesOnlyMatchingOriginalLocations()
    {
        var fake = new FakeServer
        {
            Respond = (req, _) => req.Method.Method switch
            {
                "PROPFIND" => (HttpStatusCode.MultiStatus, """
                    <?xml version="1.0"?><d:multistatus xmlns:d="DAV:" xmlns:nc="http://nextcloud.org/ns">
                    <d:response><d:href>/remote.php/dav/trashbin/anna/trash/</d:href><d:propstat><d:prop/></d:propstat></d:response>
                    <d:response><d:href>/remote.php/dav/trashbin/anna/trash/Fotos.d1</d:href><d:propstat><d:prop><nc:trashbin-original-location>Fotos</nc:trashbin-original-location></d:prop></d:propstat></d:response>
                    <d:response><d:href>/remote.php/dav/trashbin/anna/trash/a.jpg.d2</d:href><d:propstat><d:prop><nc:trashbin-original-location>Fotos/2026/a.jpg</nc:trashbin-original-location></d:prop></d:propstat></d:response>
                    <d:response><d:href>/remote.php/dav/trashbin/anna/trash/x.d3</d:href><d:propstat><d:prop><nc:trashbin-original-location>Fotos alt/x</nc:trashbin-original-location></d:prop></d:propstat></d:response>
                    </d:multistatus>
                    """.Trim()),
                "DELETE" => (HttpStatusCode.NoContent, ""),
                _ => (HttpStatusCode.OK, Ocs("{\"id\":\"anna\"}")),
            },
        };
        using var api = new NextcloudApi(Server, "anna", "pw", fake);
        Assert.Equal(2, await api.PurgeTrashAsync("/Fotos"));
        var deletes = fake.Requests.Where(r => r.Method == HttpMethod.Delete).Select(r => r.Url).ToList();
        Assert.Equal(new[]
        {
            "https://cloud.example.org/remote.php/dav/trashbin/anna/trash/Fotos.d1",
            "https://cloud.example.org/remote.php/dav/trashbin/anna/trash/a.jpg.d2",
        }, deletes);
    }

    [Fact]
    public async Task CreateAndDeleteFolder_UseWebDav_AndTolerateExistingOrMissing()
    {
        var fake = new FakeServer
        {
            Respond = (req, _) => req.Method.Method switch
            {
                "MKCOL" => (HttpStatusCode.MethodNotAllowed, ""),
                "DELETE" => (HttpStatusCode.NotFound, ""),
                _ => (HttpStatusCode.OK, Ocs("{\"id\":\"anna\"}")),
            },
        };
        using var api = new NextcloudApi(Server, "anna", "pw", fake);
        await api.CreateFolderAsync("/Fotos Familie");
        Assert.False(await api.DeleteFolderAsync("/Fotos Familie"));
        Assert.Equal("https://cloud.example.org/remote.php/dav/files/anna/Fotos%20Familie", fake.Requests.Last().Url);
        await Assert.ThrowsAsync<ArgumentException>(() => api.DeleteFolderAsync("/"));

        fake.Respond = (req, _) => req.Method.Method == "MKCOL" ? (HttpStatusCode.Forbidden, "") : (HttpStatusCode.OK, Ocs("{\"id\":\"anna\"}"));
        await Assert.ThrowsAsync<NextcloudException>(() => api.CreateFolderAsync("/Fotos"));
    }

    [Theory]
    [InlineData("https://cloud.example.org", true)]
    [InlineData("cloud.example.org", true)]
    [InlineData("http://cloud.example.org", false)]
    [InlineData("http://localhost:8080", true)]
    [InlineData("", false)]
    public void ServerValidation(string url, bool ok) => Assert.Equal(ok, NextcloudApi.ValidateServer(url) == null);
}
