using Microsoft.AspNetCore.WebUtilities;
using OpenUI.Shared;
using System.Text.Json;

namespace OpenUI.Inventory;

public sealed class PartQueries(ApiSession api)
{
    const string Root = "/api/v1/inventory/parts";
    public static string SearchUrl(string path, string? search, int page, bool archived) =>
        QueryHelpers.AddQueryString(path, new Dictionary<string, string?> {
            ["search"] = search, ["includeInactive"] = archived ? "true" : "false",
            ["page"] = Math.Max(1, page).ToString(), ["pageSize"] = "25"
        });

    public Task<Results<Part>> SearchAsync(string? search, int page, bool archived) =>
        ReadAsync<Results<Part>>(SearchUrl(Root, search, page, archived));

    public Task<Results<Part>> HydrateAsync(IEnumerable<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var batch = ids.Take(101).ToArray();
        if (batch.Length is 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(ids), "Supply between 1 and 100 part IDs.");
        return ReadAsync<Results<Part>>(QueryHelpers.AddQueryString(Root + "/hydrate?pageSize=100", "ids", string.Join(',', batch.Distinct())));
    }

    public async Task<Part> DetailAsync(Guid id)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Root}/{id}");
        using var response = await api.SendAsync(request);
        return await TaggedPartAsync(response, id);
    }

    internal static async Task<Part> TaggedPartAsync(HttpResponseMessage response, Guid id)
    {
        var part = await BodyAsync<Part>(response);
        if (response.StatusCode != System.Net.HttpStatusCode.OK || part.Id != id ||
            !response.Headers.NonValidated.TryGetValues("ETag", out var tags) || tags.Count != 1 || tags.ToString() != $"\"{part.Version}\"")
            throw new JsonException("Unexpected part or version.");
        return part;
    }

    public async Task<Options> OptionsAsync(Part? saved)
    {
        var types = await ReadAsync<Metadata>(Root + "/metadata");
        return new(await LookupAsync(Catalog.Groups, saved), await LookupAsync(Catalog.Families, saved),
            await LookupAsync(Catalog.Units, saved), types);
    }

    public async Task<Results<Choice>> LookupAsync(Catalog catalog, PartFields? current, string? search = null, int page = 1)
    {
        (string resource, Guid?[] selected) = catalog switch
        {
            Catalog.Groups => ("inventory/item-groups", new Guid?[] { current?.ItemGroupId }),
            Catalog.Families => ("inventory/product-families", [current?.ProductFamilyId]),
            Catalog.Units => ("uoms", [current?.BaseUomId, current?.PurchaseUomId, current?.SalesUomId, current?.ProductionUomId]),
            _ => throw new ArgumentOutOfRangeException(nameof(catalog))
        };
        return await CatalogAsync(resource, selected, search, page);
    }

    internal async Task<Results<Choice>> CatalogAsync(string resource, Guid?[] selected, string? search, int page)
    {
        bool units = resource == "uoms";
        var path = $"/api/v1/{resource}";
        var options = await ReadAsync<Results<Choice>>(SearchUrl(path + "/options", search, page, false));
        ValidateRows(options.Items, x => x.Id);
        var rows = options.Items.ToDictionary(x => x.Id);
        var missing = selected.OfType<Guid>().Distinct().Where(id => id != Guid.Empty && !rows.ContainsKey(id)).ToArray();
        if (missing.Length > 0)
        {
            var saved = units
                ? await ReadAsync<Choice[]>(path + "/hydrate", new { ids = missing })
                : (await ReadAsync<Results<Choice>>($"{path}/hydrate?ids={string.Join(',', missing)}")).Items;
            ValidateRows(saved, x => x.Id);
            foreach (var row in saved)
            {
                if (!missing.Contains(row.Id)) throw new JsonException("Unexpected hydration ID.");
                rows[row.Id] = row with { IsSelectable = !units && row.IsActive };
            }
            foreach (var id in missing) rows.TryAdd(id, new(id, "Unresolved", id.ToString(), false, false, false));
        }
        return options with { Items = [.. rows.Values] };
    }

    internal static void ValidateRows<T>(T[]? rows, Func<T, Guid> getId)
    {
        if (rows == null) throw new JsonException("Missing items.");
        var ids = new HashSet<Guid>();
        foreach (var row in rows)
        {
            if (row == null) throw new JsonException("Missing item.");
            var id = getId(row);
            if (id == Guid.Empty || !ids.Add(id)) throw new JsonException("Invalid or duplicate item ID.");
        }
    }

    async Task<T> ReadAsync<T>(string path, object? data = null)
    {
        using var request = new HttpRequestMessage(data == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (data != null) request.Content = JsonContent.Create(data);
        using var result = await api.SendAsync(request);
        return await BodyAsync<T>(result);
    }
    static async Task<T> BodyAsync<T>(HttpResponseMessage result) =>
        await result.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<T>() ?? throw new JsonException();
}
