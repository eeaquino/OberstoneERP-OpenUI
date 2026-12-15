using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using OpenUI.Shared;

namespace OpenUI.Inventory;

public sealed class RevisionQueries(ApiSession api)
{
    internal static string Root(Guid part) => $"/api/v1/inventory/parts/{part}/revisions";
    public static string PageUrl(string path, int page, string? search = null) =>
        QueryHelpers.AddQueryString(path, new Dictionary<string, string?> {
            ["page"] = Math.Max(1, page).ToString(), ["pageSize"] = "25", ["search"] = search
        });

    async Task<HttpResponseMessage> GetAsync(string path)
    {
        if (!await api.AllowsAsync(RevisionDraft.Read)) throw new HttpRequestException(null, null, HttpStatusCode.Forbidden);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await api.SendAsync(request);
    }

    static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<T>() ?? throw new JsonException();

    static void Validate(Revision row, Guid part)
    {
        if (row.PartId != part || row.Id == Guid.Empty || row.Version <= 0 || string.IsNullOrWhiteSpace(row.RevisionCode) ||
            string.IsNullOrWhiteSpace(row.Status)) throw new JsonException();
    }

    public async Task<Results<Revision>> SearchAsync(Guid part, int page, string? search)
    {
        using var response = await GetAsync(PageUrl(Root(part), page, search));
        var rows = await ReadAsync<Results<Revision>>(response);
        PartQueries.ValidateRows(rows.Items, x => x.Id);
        foreach (var row in rows.Items) Validate(row, part);
        return rows;
    }

    public async Task<Results<Transition>> HistoryAsync(Guid part, Guid id, int page)
    {
        using var response = await GetAsync(PageUrl($"{Root(part)}/{id}/history", page));
        var rows = await ReadAsync<Results<Transition>>(response);
        PartQueries.ValidateRows(rows.Items, x => x.Id);
        if (rows.Items.Any(t => t.RevisionId != id)) throw new JsonException();
        return rows;
    }

    public async Task<Revision?> EffectiveAsync(Guid part, DateOnly date)
    {
        using var response = await GetAsync(FormattableString.Invariant($"{Root(part)}/effective?date={date:yyyy-MM-dd}"));
        if (response.StatusCode != HttpStatusCode.OK) { response.EnsureSuccessStatusCode(); throw new JsonException(); }
        var bytes = await response.Content.ReadAsByteArrayAsync();
        if (bytes.Length == 0) return null;
        var row = JsonSerializer.Deserialize<Revision>(bytes, JsonSerializerOptions.Web) ?? throw new JsonException();
        Validate(row, part);
        return row;
    }

    public async Task<Difference[]> DifferencesAsync(Guid part, Guid left, Guid right)
    {
        using var response = await GetAsync($"{Root(part)}/differences?leftId={left}&rightId={right}");
        var rows = await ReadAsync<Difference[]>(response);
        if (rows.Length > 5 || rows.Any(row => row == null)) throw new JsonException();
        return rows;
    }

    public async Task<Revision> DetailAsync(Guid part, Guid id)
    {
        using var response = await GetAsync($"{Root(part)}/{id}");
        return await TaggedAsync(response, part, id);
    }

    internal static async Task<Revision> TaggedAsync(HttpResponseMessage response, Guid part, Guid? expected)
    {
        var row = await ReadAsync<Revision>(response);
        Validate(row, part);
        if (expected.HasValue && row.Id != expected || response.Headers.ETag?.ToString() != $"\"{row.Version}\"")
            throw new JsonException();
        return row;
    }
}
