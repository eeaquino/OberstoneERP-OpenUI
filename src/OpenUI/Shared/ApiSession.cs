using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Authorization;

namespace OpenUI.Shared;

// The credential isn't a claim, a component parameter or part of persisted render state.
public sealed class ApiUser(ClaimsPrincipal principal, string credential, DateTime expiresUtc) : ClaimsPrincipal(principal)
{
    public static ApiUser Local(string key, IEnumerable<string> permissions) => new(
        new ClaimsPrincipal(new ClaimsIdentity(permissions.Select(p => new Claim("permission", p)), "Local")), key, DateTime.MaxValue);

    internal bool IsCurrent => Identity?.IsAuthenticated == true && DateTime.UtcNow < expiresUtc && !string.IsNullOrWhiteSpace(credential);

    internal void Authorize(HttpRequestMessage request)
    {
        if (!IsCurrent)
            throw new HttpRequestException("Sign in again.", null, System.Net.HttpStatusCode.Unauthorized);
        if (Identity?.AuthenticationType == "Local") request.Headers.Add("X-Api-Key", credential);
        else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
    }
}

public sealed class ApiSession(HttpClient http, AuthenticationStateProvider state) : IDisposable
{
    (string? Tenant, string? Company, string? User)? initial;
    bool invalidated;
    readonly object gate = new();
    async Task<ApiUser> UserAsync()
    {
        // Resolve fresh on every access, including after circuit reconnects; no cached authentication decision.
#pragma warning disable BL0013
        var current = await state.GetAuthenticationStateAsync();
#pragma warning restore BL0013
        lock (gate)
        {
            if (!invalidated && current.User is ApiUser { IsCurrent: true } user)
            {
                var scope = (user.FindFirstValue("tenant_id"), user.FindFirstValue("company_id"), user.FindFirstValue("user_id"));
                initial ??= scope;
                if (initial.Value == scope) return user;
            }
            invalidated = true;
            throw new HttpRequestException("Session changed.", null, System.Net.HttpStatusCode.Unauthorized);
        }
    }

    public async Task<string> CompanyAsync() => (await UserAsync()).FindFirstValue("company_id") ?? "Local development company";

    public async Task<bool> AllowsAsync(string permission) =>
        (await UserAsync()).FindAll("permission").Any(c => c.Value == permission || c.Value == "*");

    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
    {
        // Resolve network-path references as HttpClient would, before adding either credential.
        if (http.BaseAddress is not { Scheme: "https" } origin || request.RequestUri is null ||
            !Uri.TryCreate(origin, request.RequestUri, out var target) || target.Scheme != origin.Scheme ||
            target.IdnHost != origin.IdnHost || target.Port != origin.Port || target.UserInfo.Length != 0 ||
            request.Headers.Host != null)
            throw new HttpRequestException("Unexpected API origin.", null, System.Net.HttpStatusCode.Forbidden);
        request.RequestUri = target;
        (await UserAsync()).Authorize(request);
        return await http.SendAsync(request);
    }

    public static string? Error(Exception e) => e switch
    {
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden } => "You don’t have permission for this operation.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized } => "Session expired or changed. Sign in again and reload.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } => "The requested record was not found.",
        HttpRequestException or TaskCanceledException => "The API could not complete this request. Please retry.",
        JsonException => "The API returned an unreadable response.",
        _ => null
    };
    public void Dispose() => http.Dispose();
}
