using System.Net;
using System.Text.Json;
using OpenUI.Shared;

namespace OpenUI.Inventory;

public sealed class ProductFamilyQueries(ApiSession api)
{
    internal const string Root = "/api/v1/inventory/product-families";

    async Task<HttpResponseMessage> GetAsync(string path)
    {
        if (!await api.AllowsAsync(FamilyPermissions.Read))
            throw new HttpRequestException("Missing family read permission.", null, HttpStatusCode.Forbidden);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await api.SendAsync(request);
    }

    public async Task<Results<ProductFamily>> SearchAsync(string? search, int page, bool includeInactive)
    {
        using var response = await GetAsync(PartQueries.SearchUrl(Root, search, page, includeInactive));
        var result = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<Results<ProductFamily>>();
        if (result == null || result.Page != Math.Max(1, page) || result.PageSize != 25)
            throw new JsonException("Unexpected family page.");
        PartQueries.ValidateRows(result.Items, row => row.Id);
        foreach (var row in result.Items) Validate(row);
        return result;
    }

    public async Task<ProductFamily> DetailAsync(Guid id)
    {
        using var response = await GetAsync($"{Root}/{id}");
        return await ReadFamilyAsync(response, id);
    }

    internal static async Task<ProductFamily> ReadFamilyAsync(HttpResponseMessage response, Guid? expectedId)
    {
        var family = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ProductFamily>() ?? throw new JsonException();
        Validate(family);
        if (expectedId.HasValue && family.Id != expectedId || response.Headers.ETag?.ToString() != $"\"{family.Version}\"")
            throw new JsonException("Unexpected family or version.");
        return family;
    }

    static void Validate(ProductFamily family)
    {
        if (family.Id == Guid.Empty || family.Version < 1 || string.IsNullOrWhiteSpace(family.Code) || string.IsNullOrWhiteSpace(family.Name))
            throw new JsonException("Incomplete product family.");
    }
}
