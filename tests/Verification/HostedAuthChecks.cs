using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Buffers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

internal static class HostedAuthChecks
{
    internal static async Task RunAsync()
    {
        const string issuer = "https://issuer.invalid/", audience = "inventory";
        var key = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
        var tenant = Guid.NewGuid();
        var company = Guid.NewGuid();
        var alice = Guid.NewGuid();
        string Token(Guid user, int seconds = 120, bool create = false) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer, Audience = audience,
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
            NotBefore = DateTime.UtcNow.AddMinutes(-5), Expires = DateTime.UtcNow.AddSeconds(seconds),
            Claims = new Dictionary<string, object> {
                ["tenant_id"] = tenant.ToString(), ["company_id"] = company.ToString(), ["user_id"] = user.ToString(),
                ["permission"] = create ? "Inventory.Items.Create" : "Inventory.Items.Read", ["jti"] = Guid.NewGuid().ToString()
            }
        });
        var probe = new Probe();
        await using var app = Site.Build([], b =>
        {
            b.WebHost.UseUrls("https://127.0.0.1:0");
            b.Logging.SetMinimumLevel(LogLevel.Warning);
            b.Configuration["Api:Origin"] = "https://inventory.invalid/";
            b.Configuration["Authentication:Authority"] = issuer;
            b.Configuration["Authentication:Audience"] = audience;
            b.Services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, jwt =>
                jwt.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
                    new() { Issuer = issuer, SigningKeys = { key } }));
            b.Services.AddHttpClient("parts").ConfigurePrimaryHttpMessageHandler(() => probe);
        }, new() { EnvironmentName = "Production", ApplicationName = typeof(Site).Assembly.GetName().Name,
            ContentRootPath = Path.GetFullPath("../../../../../src/OpenUI", AppContext.BaseDirectory) });
        await app.StartAsync();
        using var browser = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert?.Subject == "CN=localhost" })
            { BaseAddress = new(app.Urls.Single()) };
        var first = Token(alice, create: true);
        var refresh = Token(alice);
        var other = Token(Guid.NewGuid());
        foreach (var token in new[] { first, refresh, other })
        {
            browser.DefaultRequestHeaders.Authorization = new("Bearer", token);
            var html = await browser.GetStringAsync("/parts");
            if (!html.Contains("No parts found") || html.Contains(token) || probe.Last != token || html.Contains("/parts/new") != (token == first))
                throw new Exception("Hosted SSR did not use only this user's validated token and permissions");
            var families = await browser.GetStringAsync("/product-families");
            if (families.Contains(token) || families.Contains("/product-families/new") || families.Contains("No families found") != (token != first))
                throw new Exception("Family SSR must require Read and must not accept part creation grants");
        }
        foreach (var token in new[] { Token(alice, -1), Token(Guid.Empty) })
        {
            browser.DefaultRequestHeaders.Authorization = new("Bearer", token);
            using var result = await browser.GetAsync("/parts");
            if (result.StatusCode != HttpStatusCode.Unauthorized || probe.Last != other)
                throw new Exception("Expired or invalid identity reached hosted page");
        }
        browser.DefaultRequestHeaders.Authorization = new("Bearer", first);
        var editor = await browser.GetStringAsync("/parts/new");
        var marker = System.Text.RegularExpressions.Regex.Match(editor, @"<!--Blazor:(\{.*?\})-->").Groups[1].Value;
        if (!marker.Contains("descriptor") || editor.Contains(first)) throw new Exception("Missing secure editor marker");
        var protocol = app.Services.GetServices<IHubProtocol>().Single(p => p.Name == "blazorpack");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var origin = browser.BaseAddress.AbsoluteUri;
        probe.InteractiveMetadata = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var original = await Connect(first);
        var id = (string?)await Invoke(original, "StartCircuit", typeof(string), origin, origin + "parts/new", $"[{marker}]", "");
        if (string.IsNullOrEmpty(id)) throw new Exception("Editor circuit did not start");
        if (await probe.InteractiveMetadata.Task.WaitAsync(timeout.Token) != first)
            throw new Exception("Interactive editor did not load as its socket identity");
        // Exercise live handoff too: disabling disconnected retention alone cannot stop it.
        using var changed = await Connect(other);
        if (await Invoke(changed, "ConnectCircuit", typeof(bool), id) is not false)
            throw new Exception("Changed user could attach to prior editor");
        original.Abort();
        changed.Abort();
        await app.StopAsync();

        async Task<ClientWebSocket> Connect(string token)
        {
            var ws = new ClientWebSocket();
            ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => cert?.Subject == "CN=localhost";
            ws.Options.SetRequestHeader("Authorization", "Bearer " + token);
            await ws.ConnectAsync(new UriBuilder(origin) { Scheme = "wss", Path = "_blazor" }.Uri, timeout.Token);
            await ws.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"blazorpack\",\"version\":1}\u001e"), WebSocketMessageType.Text, true, timeout.Token);
            var buffer = new byte[1024];
            var result = await ws.ReceiveAsync(buffer, timeout.Token);
            if (!Encoding.UTF8.GetString(buffer, 0, result.Count).StartsWith("{}")) throw new Exception("Hub handshake failed");
            return ws;
        }

        async Task<object?> Invoke(ClientWebSocket ws, string method, Type returns, params object?[] args)
        {
            await ws.SendAsync(protocol.GetMessageBytes(new InvocationMessage("1", method, args)), WebSocketMessageType.Binary, true, timeout.Token);
            var buffer = new byte[65536];
            while (true)
            {
                int count = 0;
                while (true)
                {
                    var read = await ws.ReceiveAsync(buffer.AsMemory(count), timeout.Token);
                    if (read.MessageType != WebSocketMessageType.Binary) throw new Exception("Unexpected hub close");
                    count += read.Count;
                    if (read.EndOfMessage) break;
                    if (count == buffer.Length) throw new Exception("Oversized test frame");
                }
                var input = new ReadOnlySequence<byte>(buffer, 0, count);
                while (protocol.TryParseMessage(ref input, new Binder(returns), out var message))
                    if (message is CompletionMessage completion)
                        return completion.Error == null ? completion.Result : throw new Exception(completion.Error);
            }
        }
        Console.WriteLine("PASS: signed hosted SSR, refreshed grants, expiry, invalid scope, authenticated editor and blocked cross-user reconnect");
    }

    sealed class Binder(Type result) : IInvocationBinder
    {
        public Type GetReturnType(string invocationId) => result;
        public Type GetStreamItemType(string streamId) => throw new NotSupportedException();
        public IReadOnlyList<Type> GetParameterTypes(string methodName) => [];
    }

    sealed class Probe : HttpMessageHandler
    {
        public string? Last;
        public TaskCompletionSource<string?>? InteractiveMetadata;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Last = request.Headers.Authorization is { Scheme: "Bearer" } bearer ? bearer.Parameter : null;
            var metadata = request.RequestUri!.AbsolutePath.EndsWith("/metadata");
            if (metadata) InteractiveMetadata?.TrySetResult(Last);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = metadata
                ? JsonContent.Create(new OpenUI.Inventory.Metadata([], [], [], [], []))
                : JsonContent.Create(new { items = Array.Empty<object>(), page = 1, pageSize = 25, hasMore = false }) });
        }
    }
}
