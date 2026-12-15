using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FSM3.Core;

public sealed record DevicePrompt(string Url, string UserCode, int ExpiresSeconds);
public sealed record ExternalProfile(string Id, string Name);
public sealed class MicrosoftLogin(PlayerSession session, string refresh)
{
    public PlayerSession Session { get; } = session;
    public string Refresh { get; } = refresh;
}

/// <summary>OAuth public-client device authorization. No Microsoft password or client secret is collected.</summary>
public sealed class Accounts : IDisposable
{
    private const string Consumer = "https://login.microsoftonline.com/consumers/oauth2/v2.0/";
    private const string Minecraft = "https://api.minecraftservices.com/";
    private const string Scopes = "XboxLive.signin offline_access";
    private readonly HttpClient http;
    private readonly bool ownsClient;

    public Accounts(HttpClient? client = null)
    {
        ownsClient = client == null;
        http = client ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(35), MaxResponseContentBufferSize = 4 * 1024 * 1024
        };
    }

    public void Dispose() { if (ownsClient) http.Dispose(); }

    private async Task<JsonNode> SendAsync(string url, CancellationToken ct, HttpContent? body = null,
        string? bearer = null, bool oauth = false)
    {
        var uri = Paths.Https(url);
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, uri) { Content = body };
        request.Headers.UserAgent.ParseAdd(Network.UserAgent);
        request.Headers.Accept.Add(new("application/json"));
        if (bearer != null)
        {
            if (uri.Host != "api.minecraftservices.com") throw new InvalidOperationException("微软账号请求地址不正确。");
            request.Headers.Authorization = new("Bearer", bearer);
        }
        using var response = await http.SendAsync(request, ct);
        string text = await response.Content.ReadAsStringAsync(ct);
        JsonNode? result = null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try { result = Data.Parse(text); }
            catch (JsonException) when (!response.IsSuccessStatusCode) { /* Return a status, never the raw body. */ }
        }
        if (response.IsSuccessStatusCode) return result ?? new JsonObject();
        if (oauth && result.Str("error") is "authorization_pending" or "slow_down") return result!;
        throw new InvalidOperationException(result.Str("error") switch
        {
            "authorization_declined" or "access_denied" => "已拒绝授权，登录取消。",
            "expired_token" or "code_expired" => "登录代码已过期，请重新获取。",
            "invalid_grant" or "interaction_required" => "微软授权已过期，请重新添加该账号。",
            "invalid_client" or "unauthorized_client" => "微软暂未允许此版本的设备登录，请检查启动器更新或联系作者。",
            _ => result.Str("XErr") switch
            {
                "2148916233" => "此微软账号需要先创建 Xbox 档案。",
                "2148916235" => "此地区不支持 Xbox Live。",
                "2148916236" or "2148916237" => "请先在 Xbox 完成账号年龄验证。",
                "2148916238" => "请先完成 Microsoft 家庭组的 Xbox 权限设置。",
                _ when url == Minecraft + "authentication/login_with_xbox" && response.StatusCode == HttpStatusCode.Forbidden =>
                    "Minecraft 拒绝了此应用的登录请求，请联系作者确认 Minecraft API 许可。",
                _ when url == Minecraft + "minecraft/profile" && response.StatusCode == HttpStatusCode.NotFound =>
                    "账号未创建 Java 版角色。请先在官网创建角色。",
                _ when uri.Host == "api.minecraftservices.com" && response.StatusCode == HttpStatusCode.Unauthorized =>
                    "Minecraft 登录已过期，请重新登录。",
                _ => $"{uri.Host} 登录请求失败（HTTP {(int)response.StatusCode}）。"
            }
        });
    }

    public async Task<MicrosoftLogin> SignInAsync(string clientId, IProgress<DevicePrompt> prompt, CancellationToken ct)
    {
        clientId = LauncherSettings.NormalizeClientId(clientId);
        var code = await SendAsync(Consumer + "devicecode", ct,
            new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = clientId, ["scope"] = Scopes }), oauth: true);
        var verification = Paths.Https(code.Need("verification_uri"));
        if (!verification.IsDefaultPort ||
            verification.Host is not ("microsoft.com" or "www.microsoft.com" or "login.microsoftonline.com" or "aka.ms"))
            throw new InvalidDataException("设备授权网址不属于微软。");
        int expires = Math.Clamp(code.Num("expires_in", 900), 1, 1800);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(expires);
        prompt.Report(new(verification.AbsoluteUri, code.Need("user_code"), expires));
        int interval = Math.Clamp(code.Num("interval", 5), 1, 60);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct);
            var token = await SendAsync(Consumer + "token", ct, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["client_id"] = clientId,
                ["device_code"] = code.Need("device_code")
            }), oauth: true);
            if (token.Str("error") == "authorization_pending") continue;
            if (token.Str("error") == "slow_down") { interval += 5; continue; }
            return await CompleteAsync(clientId, token, "", ct);
        }
        throw new TimeoutException("设备授权已过期，请重新登录。");
    }

    public async Task<MicrosoftLogin> RefreshAsync(string clientId, string refresh, CancellationToken ct)
    {
        clientId = LauncherSettings.NormalizeClientId(clientId);
        var token = await SendAsync(Consumer + "token", ct, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId, ["scope"] = Scopes, ["grant_type"] = "refresh_token", ["refresh_token"] = refresh
        }), oauth: true);
        return await CompleteAsync(clientId, token, refresh, ct);
    }

    private static JsonContent Body(object value) =>
        JsonContent.Create(value, options: new JsonSerializerOptions { PropertyNamingPolicy = null });

    private async Task<MicrosoftLogin> CompleteAsync(string clientId, JsonNode token, string oldRefresh, CancellationToken ct)
    {
        var xbox = await SendAsync("https://user.auth.xboxlive.com/user/authenticate", ct, Body(new
        {
            Properties = new { AuthMethod = "RPS", SiteName = "user.auth.xboxlive.com", RpsTicket = "d=" + token.Need("access_token") },
            RelyingParty = "http://auth.xboxlive.com", TokenType = "JWT"
        }));
        var xsts = await SendAsync("https://xsts.auth.xboxlive.com/xsts/authorize", ct, Body(new
        {
            Properties = new { SandboxId = "RETAIL", UserTokens = new[] { xbox.Need("Token") } },
            RelyingParty = "rp://api.minecraftservices.com/", TokenType = "JWT"
        }));
        var user = xsts["DisplayClaims"]?["xui"].Items().FirstOrDefault();
        var mc = await SendAsync(Minecraft + "authentication/login_with_xbox", ct, Body(new
        {
            identityToken = "XBL3.0 x=" + user.Need("uhs") + ";" + xsts.Need("Token")
        }));
        var access = mc.Need("access_token");
        var entitlements = await SendAsync(Minecraft + "entitlements/mcstore", ct, bearer: access);
        if (!entitlements["items"].Items().Any()) throw new InvalidOperationException("此账号没有可用的 Minecraft Java 版许可。");
        var profile = await SendAsync(Minecraft + "minecraft/profile", ct, bearer: access);
        return new(new PlayerSession
        {
            Kind = LoginKind.Microsoft, Name = profile.Need("name"), Uuid = Guid.Parse(profile.Need("id")).ToString("N"),
            AccessToken = access, ClientId = clientId, Xuid = user.Str("xid", "0"),
            SkinUrl = profile["skins"].Items().FirstOrDefault(s => s.Str("state") == "ACTIVE").Str("url")
        }, token.Str("refresh_token", oldRefresh));
    }

    public async Task UploadSkinAsync(PlayerSession session, byte[] skin, bool slim, CancellationToken ct)
    {
        if (session.Kind != LoginKind.Microsoft) throw new InvalidOperationException("需要微软正版登录。");
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(skin);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        content.Add(new StringContent(slim ? "slim" : "classic"), "variant");
        content.Add(file, "file", "skin.png");
        await SendAsync(Minecraft + "minecraft/profile/skins", ct, content, session.AccessToken);
    }

    public async Task<PlayerSession> ExternalAsync(string server, string username, string password, GameFolder folder,
        Network network, Func<IReadOnlyList<ExternalProfile>, Task<ExternalProfile>> select, CancellationToken ct)
    {
        var uri = Paths.Https(server.Trim());
        if (uri.Query.Length != 0 || uri.Fragment.Length != 0 || username.Trim().Length == 0 || password.Length == 0)
            throw new InvalidDataException("请输入完整的 Yggdrasil API 根地址、账号和密码。");
        string root = uri.AbsoluteUri.TrimEnd('/') + "/";
        var client = Guid.NewGuid().ToString("N");
        var result = await SendAsync(root + "authserver/authenticate", ct, Body(new
        {
            agent = new { name = "Minecraft", version = 1 }, username = username.Trim(), password, clientToken = client
        }));
        var profile = result["selectedProfile"];
        if (profile == null)
        {
            var all = result["availableProfiles"].Items().Select(p => new ExternalProfile(p.Need("id"), p.Need("name"))).ToList();
            if (all.Count == 0) throw new InvalidDataException("该账号没有可用角色。");
            var choice = all.Count == 1 ? all[0] : await select(all);
            result = await SendAsync(root + "authserver/refresh", ct, Body(new
            {
                accessToken = result.Need("accessToken"), clientToken = result.Str("clientToken", client),
                selectedProfile = new { id = choice.Id, name = choice.Name }
            }));
            profile = result["selectedProfile"];
        }
        const string site = "https://authlib-injector.yushi.moe/artifact/latest.json";
        var lib = await network.JsonAsync(site, ct);
        var agentUrl = Paths.Https(lib.Need("download_url"));
        if (agentUrl.Host != "authlib-injector.yushi.moe") throw new InvalidDataException("未知的外置登录组件地址。");
        string dest = Paths.Under(folder.Cache, $"authlib/authlib-injector-{Paths.Name(lib.Need("version"))}.jar");
        await network.FetchAsync(new(agentUrl.AbsoluteUri, dest, lib["checksums"].Need("sha256")), ct);
        return new()
        {
            Kind = LoginKind.External, Name = profile.Need("name"), Uuid = Guid.Parse(profile.Need("id")).ToString("N"),
            AccessToken = result.Need("accessToken"), Agent = dest, Authority = root
        };
    }
}
