using System.Text.Json;
using OpenUI.Shared;

namespace OpenUI.Inventory;

public sealed class PartGroupQueries(ApiSession api)
{
    internal const string Root = "/api/v1/inventory/item-groups";

    public Task<Results<PartGroup>> SearchAsync(string? search, int page, bool inactive) =>
        PageAsync<PartGroup>(PartQueries.SearchUrl(Root, search, page, inactive), x => x.Id);

    public Task<Results<PartGroup>> ChildrenAsync(Guid? parentId, int page, bool inactive) =>
        PageAsync<PartGroup>(PartQueries.SearchUrl(Root + "/tree", null, page, inactive)
            + (parentId.HasValue ? $"&parentId={parentId}" : ""), x => x.Id);

    public Task<Results<Part>> AffectedAsync(Guid id, int page) =>
        PageAsync<Part>($"{Root}/{id}/affected-parts?page={Math.Max(1, page)}&pageSize=25", x => x.Id);

    public async Task<Results<Choice>> ParentsAsync(Guid? self, Guid? selected, string? search, int page)
    {
        var options = await new PartQueries(api).CatalogAsync("inventory/item-groups", [selected], search, page);
        return options with { Items = [.. options.Items.Where(x => x.Id != self)] };
    }

    async Task<Results<T>> PageAsync<T>(string path, Func<T, Guid> getId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await api.SendAsync(request);
        var result = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<Results<T>>() ?? throw new JsonException();
        PartQueries.ValidateRows(result.Items, getId);
        return result;
    }

    public async Task<PartGroup> DetailAsync(Guid id)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Root}/{id}");
        using var response = await api.SendAsync(request);
        return await ReadGroupAsync(response, id);
    }

    internal static async Task<PartGroup> ReadGroupAsync(HttpResponseMessage response, Guid? expectedId)
    {
        var group = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<PartGroup>();
        if (group == null || group.Id == Guid.Empty || expectedId.HasValue && group.Id != expectedId ||
            group.Version < 1 || response.Headers.ETag?.ToString() != $"\"{group.Version}\"")
            throw new JsonException("Unexpected group or version.");
        return group;
    }
}
