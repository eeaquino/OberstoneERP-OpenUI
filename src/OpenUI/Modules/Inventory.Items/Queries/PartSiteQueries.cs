using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using OpenUI.Shared;

namespace OpenUI.Inventory;

public sealed class PartSiteQueries(ApiSession api)
{
    internal static string Root(Guid part) => $"/api/v1/inventory/parts/{part}/sites";

    async Task<HttpResponseMessage> ReadAsync(string path, string grant = PartSiteDraft.Read, Guid? hydrate = null)
    {
        if (!await api.AllowsAsync(PartSiteDraft.Read) || !await api.AllowsAsync(grant))
            throw new HttpRequestException(null, null, HttpStatusCode.Forbidden);
        using var request = new HttpRequestMessage(hydrate.HasValue ? HttpMethod.Post : HttpMethod.Get, path);
        if (hydrate.HasValue) request.Content = JsonContent.Create(new { ids = new[] { hydrate.Value } });
        return await api.SendAsync(request);
    }

    static async Task<T> BodyAsync<T>(HttpResponseMessage response) =>
        await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<T>() ?? throw new JsonException();

    static void Validate(PartSite row, Guid part)
    {
        if (row.PartId != part || row.Kind != "Site" || row.Id == Guid.Empty || row.Version <= 0 ||
            row.Stored?.ReferenceId is not Guid site || site == Guid.Empty || row.Effective == null || row.Sources == null ||
            row.Validation?.Issues == null || row.Validation.Issues.Any(i => i == null) || row.Evidence == null || row.Evidence.Any(i => i == null))
            throw new JsonException();
    }

    public async Task<Results<PartSite>> ListAsync(Guid part, int page, bool inactive)
    {
        using var response = await ReadAsync(PartQueries.SearchUrl(Root(part), null, page, inactive));
        var result = await BodyAsync<Results<PartSite>>(response);
        PartQueries.ValidateRows(result.Items, row => row.Id);
        if (result.Page != Math.Max(1, page) || result.Items.Length > 25) throw new JsonException();
        foreach (var row in result.Items) Validate(row, part);
        return result;
    }

    public async Task<HashSet<Guid>> AssignedAsync(Guid part, Guid? except)
    {
        HashSet<Guid> reserved = [];
        for (int page = 1; ; page++)
        {
            var result = await ListAsync(part, page, true);
            foreach (var row in result.Items)
                if (row.Id != except && !reserved.Add(row.Stored.ReferenceId!.Value)) throw new JsonException();
            if (!result.HasMore) return reserved;
            if (result.Items.Length == 0) throw new JsonException();
        }
    }

    public async Task<PartSite> DetailAsync(Guid part, Guid id)
    {
        using var response = await ReadAsync($"{Root(part)}/{id}");
        return await TaggedAsync(response, part, id);
    }

    internal static async Task<PartSite> TaggedAsync(HttpResponseMessage response, Guid part, Guid? expected)
    {
        var row = await BodyAsync<PartSite>(response);
        Validate(row, part);
        if (expected.HasValue && expected != row.Id || response.Headers.ETag?.ToString() != $"\"{row.Version}\"") throw new JsonException();
        return row;
    }

    static (string Path, string Grant) Catalog(SiteLookup kind) => kind switch {
        SiteLookup.Site => ("/api/v1/sites", "scope.sites.read"),
        SiteLookup.Warehouse => ("/api/v1/warehouses", "inventory.warehouses.read"),
        _ => ("/api/v1/bins", "inventory.bins.read")
    };

    public async Task<SiteChoice?> HydrateAsync(SiteLookup kind, Guid id)
    {
        if (id == Guid.Empty) return null; // Retain the saved ID as unavailable, never send it to hydration.
        var (path, grant) = Catalog(kind);
        using var response = await ReadAsync(path + "/hydrate", grant, id);
        var rows = await BodyAsync<SiteChoice[]>(response);
        PartQueries.ValidateRows(rows, x => x.Id);
        if (rows.Any(x => x.Id != id)) throw new JsonException();
        return rows.SingleOrDefault();
    }

    public async Task<Results<SiteChoice>> OptionsAsync(SiteLookup kind, Guid? parent, string? search, int page)
    {
        var (path, grant) = Catalog(kind);
        var url = RevisionQueries.PageUrl(path + "/options", page, search?.Trim());
        if (kind != SiteLookup.Site)
        {
            if (parent.GetValueOrDefault() == Guid.Empty) throw new ArgumentException("Select a parent first.", nameof(parent));
            url = QueryHelpers.AddQueryString(url, kind == SiteLookup.Warehouse ? "siteId" : "warehouseId", parent.GetValueOrDefault().ToString());
        }
        using var response = await ReadAsync(url, grant);
        var result = await BodyAsync<Results<SiteChoice>>(response);
        PartQueries.ValidateRows(result.Items, x => x.Id);
        if (result.Page != Math.Max(1, page) || result.Items.Length > 25) throw new JsonException();
        return result with { Items = result.Items.Where(x => x.Available(kind, parent)).ToArray() };
    }
}
