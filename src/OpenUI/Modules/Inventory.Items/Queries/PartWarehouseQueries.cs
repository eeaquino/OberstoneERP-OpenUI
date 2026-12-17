using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using OpenUI.Shared;

namespace OpenUI.Inventory;

public sealed class PartWarehouseQueries(ApiSession api)
{
    internal static string Root(Guid part) => $"/api/v1/inventory/parts/{part}/warehouses";

    async Task<HttpResponseMessage> ReadAsync(string path)
    {
        if (!await api.AllowsAsync(PartWarehouseDraft.Read)) throw new HttpRequestException(null, null, HttpStatusCode.Forbidden);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await api.SendAsync(request);
    }

    public async Task<WarehouseStrategies> StrategiesAsync()
    {
        using var response = await ReadAsync("/api/v1/inventory/parts/metadata");
        var result = await BodyAsync<WarehouseStrategies>(response);
        if (result.PickStrategies == null || result.PutawayStrategies == null ||
            result.PickStrategies.Concat(result.PutawayStrategies).Any(string.IsNullOrWhiteSpace)) throw new JsonException();
        return result;
    }

    public async Task<Results<Choice>> SitesAsync(Guid part, int page)
    {
        using var response = await ReadAsync(RevisionQueries.PageUrl(PartSiteQueries.Root(part) + "/options", page, null));
        var result = await BodyAsync<Results<Choice>>(response);
        PartQueries.ValidateRows(result.Items, x => x.Id);
        if (result.Page != Math.Max(1, page) || result.Items.Length > 25) throw new JsonException();
        return result;
    }
    static async Task<T> BodyAsync<T>(HttpResponseMessage response) =>
        await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<T>() ?? throw new JsonException();

    static void Validate(PartWarehouse row, Guid part)
    {
        if (row.PartId != part || row.Kind != "Warehouse" || row.Id == Guid.Empty || row.Version <= 0 ||
            row.Stored == null || row.Effective == null || row.Sources == null ||
            row.Validation?.Issues == null || row.Validation.Issues.Any(i => i == null) || row.Evidence == null || row.Evidence.Any(i => i == null))
            throw new JsonException();
    }

    public async Task<Results<PartWarehouse>> ListAsync(Guid part, int page, bool inactive)
    {
        using var response = await ReadAsync(PartQueries.SearchUrl(Root(part), null, page, inactive));
        var result = await BodyAsync<Results<PartWarehouse>>(response);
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
                if (row.Id != except && row.Stored.ReferenceId is Guid id && id != Guid.Empty && !reserved.Add(id)) throw new JsonException();
            if (!result.HasMore) return reserved;
            if (result.Items.Length == 0) throw new JsonException();
        }
    }

    public async Task<PartWarehouse> DetailAsync(Guid part, Guid id)
    {
        using var response = await ReadAsync($"{Root(part)}/{id}");
        return await TaggedAsync(response, part, id);
    }

    internal static async Task<PartWarehouse> TaggedAsync(HttpResponseMessage response, Guid part, Guid? expected)
    {
        var row = await BodyAsync<PartWarehouse>(response);
        Validate(row, part);
        if (expected.HasValue && expected != row.Id || response.Headers.ETag?.ToString() != $"\"{row.Version}\"") throw new JsonException();
        return row;
    }

}
