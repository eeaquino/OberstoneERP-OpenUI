using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using OpenUI.Shared;

internal static class IdentityChecks
{
    internal static async Task RunAsync()
    {
        await HostedAuthChecks.RunAsync();
        var tokens = new[] { Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N") };
        var handler = new Probe(tokens);
        var first = new State(User(tokens[0]));
        var second = new State(User(tokens[1]));
        HttpClient Client() => new(handler, false) { BaseAddress = new("https://localhost/") };
        using var a = new ApiSession(Client(), first);
        using var b = new ApiSession(Client(), second);
        using var local = new ApiSession(Client(), new State(ApiUser.Local(tokens[0], [])));
        foreach (var session in new[] { a, local })
            foreach (var uri in new[] { "https://other.invalid/0", "//other.invalid/0", "http://localhost/0", "https://localhost:8443/0", "https://name@localhost/0" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                try { await session.SendAsync(request); }
                catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Forbidden &&
                    request.Headers.Authorization == null && !request.Headers.Contains("X-Api-Key")) { continue; }
                throw new Exception("Request escaped configured API origin");
            }
        await Task.WhenAll(Request(a, 0), Request(b, 1));
        var original = first.Current;
        tokens[0] = Guid.NewGuid().ToString("N");
        first.Current = new ApiUser(original, tokens[0], DateTime.UtcNow.AddMinutes(2));
        await Request(a, 0);
        first.Current = second.Current;
        await Denied(a);
        first.Current = new ApiUser(original, tokens[0], DateTime.UtcNow.AddMinutes(2));
        await Denied(a);
        second.Current = new ClaimsPrincipal();
        await Denied(b);
        using var expired = new ApiSession(Client(), new State(User(tokens[0], expired: true)));
        await Denied(expired);
        using var empty = new ApiSession(Client(), new State(User("")));
        await Denied(empty);
        Console.WriteLine("PASS: concurrent users isolated, changed identity, anonymous, expired and missing bearer blocked");
    }

    static ApiUser User(string token, bool expired = false) => new(
        new ClaimsPrincipal(new ClaimsIdentity(new[] { "tenant_id", "company_id", "user_id" }.Select(k => new Claim(k, Guid.NewGuid().ToString())), "Bearer")),
        token, DateTime.UtcNow.AddMinutes(expired ? -1 : 1));

    static async Task Request(ApiSession session, int index)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://localhost/{index}");
        using var response = await session.SendAsync(request);
    }

    static async Task Denied(ApiSession session)
    {
        using var submit = new HttpRequestMessage(HttpMethod.Post, "/0");
        try { using var response = await session.SendAsync(submit); }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized) { return; }
        throw new Exception("Expected unauthorized");
    }

    sealed class State(ClaimsPrincipal user) : AuthenticationStateProvider
    {
        public ClaimsPrincipal Current = user;
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(Current));
    }

    sealed class Probe(string[] tokens) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Yield();
            if (request.Headers.Authorization?.Parameter != tokens[int.Parse(request.RequestUri!.AbsolutePath[1..])])
                throw new Exception("Wrong credential reached transport");
            return new(HttpStatusCode.OK);
        }
    }
}
