using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using OpenUI.Inventory;
using OpenUI.Shared;

sealed partial class Fixture
{
    const string FamilyRoot = "/api/v1/inventory/product-families";
    ProductFamily? savedFamily;
    ProductFamily CurrentFamily => savedFamily ?? new(family, 5, "BR", "Bearings", null, true);
    readonly List<string> familyKeys = [];
    int familyCalls, familyStatus;
    bool badFamilyTag;

    async Task<HttpResponseMessage> FamilyResponseAsync(HttpRequestMessage request, string path, CancellationToken ct)
    {
        familyCalls++;
        var detail = $"{FamilyRoot}/{family}";
        var current = CurrentFamily;
        if (request.Method == HttpMethod.Get)
        {
            if (path == FamilyRoot)
            {
                var query = QueryHelpers.ParseQuery(LastQuery);
                Check(query["pageSize"] == "25" && !query.ContainsKey("parentId"), "Flat search");
                var page = int.Parse(query["page"].Single()!);
                if (query.GetValueOrDefault("search") == "Malformed") return Json(new { items = new[] { current, current }, page, pageSize = 25, hasMore = false });
                ProductFamily[] items = current.IsActive || query["includeInactive"] == "true" ? [current] : [];
                return Json(new { items, page, pageSize = 25, hasMore = page < 3 });
            }
            Check(path == detail, "Unexpected family read: " + path);
        }
        else
        {
            bool archive = path == detail + "/archive";
            Check(path == FamilyRoot || path == detail || archive, "Unexpected family write");
            Check(request.Method == (path == detail ? HttpMethod.Put : HttpMethod.Post), "Family verb");
            Check(request.Headers.IfMatch.ToString() == (path == FamilyRoot ? "" : $"\"{current.Version}\""), "Family If-Match");
            familyKeys.Add(request.Headers.GetValues("Idempotency-Key").Single());
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (archive)
            {
                var reason = body.EnumerateObject().Single();
                Check(reason.Name == "reason" && reason.Value.GetString() is { Length: > 0 and <= 500 } text && text == text.Trim(), "Archive reason");
            }
            else
            {
                Check(body.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["code", "description", "isActive", "name"]), "Flat family body");
                if (BrowserMode) familyStatus = body.GetProperty("name").GetString() switch { "Conflict" => 412, "Invalid" => 422, _ => 0 };
            }
            if (familyStatus != 0) return Json(new { field = archive ? "reason" : "name", detail = "Review family" }, familyStatus);
            savedFamily = archive ? current with { IsActive = false, Version = current.Version + 1 }
                : new(family, current.Version + 1, body.GetProperty("code").GetString()!, body.GetProperty("name").GetString()!,
                    body.GetProperty("description").GetString(), body.GetProperty("isActive").GetBoolean());
        }
        var response = Json(CurrentFamily);
        response.Headers.ETag = new($"\"{CurrentFamily.Version}\"", badFamilyTag);
        return response;
    }

    public async Task CheckFamiliesAsync(HttpClient browser, ApiSession api)
    {
        Check((await browser.GetStringAsync("product-families")).Contains("Bearings"), "Family list without search");
        var families = await browser.GetStringAsync("product-families?search=A%2BB&page=2&includeInactive=true");
        var query = QueryHelpers.ParseQuery(LastQuery);
        Check(query["search"] == "A+B" && query["includeInactive"] == "true" && query["page"] == "2", "Family search parameters");
        Check(families.Contains("Bearings") && families.Contains("page=3") && families.Contains("A%2BB") && families.Contains("includeInactive=true") && families.Contains("/product-families/new"), "Family paging");
        var detail = $"product-families/{family}";
        var html = await browser.GetStringAsync(detail);
        Check(html.Contains("href=\"/product-families\"") && html.Contains("Bearings") && html.Contains(detail + "/edit") && html.Contains(detail + "/archive"), "Family SSR");
        foreach (var route in new[] { "product-families/new", detail + "/edit", detail + "/archive" })
        {
            var before = familyCalls;
            html = await browser.GetStringAsync(route);
            Check(html.Contains("<!--Blazor:") && !html.Contains(Secret) && familyCalls == before, "Interactive only: " + route);
        }
        badFamilyTag = true;
        foreach (var route in new[] { "product-families?search=Malformed", detail })
        {
            html = await browser.GetStringAsync(route);
            Check(html.Contains("unreadable") && html.Contains("Retry"), "Recoverable family read: " + route);
        }
        badFamilyTag = false;
        var commands = new ProductFamilyCommands(api);
        var original = await new ProductFamilyQueries(api).DetailAsync(family);
        var edit = new FamilyDraft(original) { Code = " br ", Name = " Bearings ", Description = "  " };
        Check(!edit.Dirty && await commands.SaveAsync(edit) == null, "Normalized no-op");
        edit.IsActive = false;
        await commands.SaveAsync(edit);
        foreach (var reason in new[] { "  ", new string('x', 501) })
        {
            edit.Reason = reason;
            await commands.ArchiveAsync(edit);
        }
        var create = new FamilyDraft { Code = "IN", Name = "Inactive", IsActive = false };
        edit.IsActive = true;
        edit.Name = "New name";
        edit.Reason = "  Retired  ";
        using var restricted = new ApiSession(new HttpClient(this, false) { BaseAddress = new("https://localhost/") },
            new FixtureUser(Secret, ["Inventory.Items.Read", "Inventory.Items.Create", "Inventory.Items.Groups.Edit", "Inventory.Items.Groups.Archive"]));
        var denied = new ProductFamilyCommands(restricted);
        await denied.SaveAsync(create);
        await denied.SaveAsync(edit);
        await denied.ArchiveAsync(edit);
        Check(familyKeys.Count == 0 && create.Issue != null && edit.Issue != null, "No invalid or unauthorized writes");
        familyStatus = 503;
        await commands.SaveAsync(edit);
        await commands.SaveAsync(edit);
        Check(familyKeys.Count == 2 && familyKeys[0] == familyKeys[1], "Stable retry key");
        foreach (var status in new[] { 422, 409, 412 })
        {
            familyStatus = status;
            edit.Name = "Draft " + status;
            await commands.SaveAsync(edit);
            Check(edit.Name == "Draft " + status && edit.Dirty && !edit.Saving && edit.Original == original && familyKeys[^1] != familyKeys[^2], "Preserve draft " + status);
            Check(status == 412 ? edit.Conflict : edit.Issue?.Field == "name", "Report family error");
        }
        familyStatus = 0;
        await commands.SaveAsync(edit);
        Check(familyKeys.Count == 5, "Require explicit reload after 412");
        Check(await commands.SaveAsync(create) == family && !CurrentFamily.IsActive, "Inactive creation");
        var inactive = new FamilyDraft(CurrentFamily) { Name = "Renamed" };
        Check(await commands.SaveAsync(inactive) == family && !CurrentFamily.IsActive, "Keep inactive");
        var reactivate = new FamilyDraft(CurrentFamily) { IsActive = true };
        Check(await commands.SaveAsync(reactivate) == family && CurrentFamily.IsActive, "Reactivate");
        var archive = new FamilyDraft(CurrentFamily) { Reason = "  Retired  " };
        familyStatus = 409;
        await commands.ArchiveAsync(archive);
        Check(archive.Issue?.Field == "reason" && archive.Reason == "  Retired  ", "Preserve archive reason");
        familyStatus = 0;
        Check(await commands.ArchiveAsync(archive) == family && !CurrentFamily.IsActive && familyKeys[^1] == familyKeys[^2], "Archive retry");
        Check(!(await browser.GetStringAsync(detail)).Contains(detail + "/archive"), "Hide inactive archive");
        savedFamily = null;
        Console.WriteLine("PASS: Product Families SSR, interactive routes, malformed reads, grants, flat writes, strong tags, retry, conflicts, reactivation and archive");
    }
}
