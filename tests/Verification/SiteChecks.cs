using Microsoft.AspNetCore.WebUtilities;
using OpenUI.Inventory;
using OpenUI.Shared;
using System.Text.Json;

sealed partial class Fixture
{
    string SitesRoot => $"/api/v1/inventory/parts/{Id}/sites";
    readonly Guid north = Guid.NewGuid(), south = Guid.NewGuid(), warehouse = Guid.NewGuid(), pick = Guid.NewGuid();
    int siteCalls, siteFailure;
    readonly List<(string Method, string Path, string Tag, string Key, string Body)> siteWrites = [];

    int sitePageAttempts, retrySiteAttempts;
    async Task<HttpResponseMessage> SiteResponseAsync(HttpRequestMessage request, string path, CancellationToken ct)
    {
        siteCalls++;
        var q = QueryHelpers.ParseQuery(request.RequestUri!.Query);
        var page = int.Parse(q.GetValueOrDefault("page", "1").ToString());
        if (!path.StartsWith(SitesRoot))
        {
            object Option(Guid id, string code, int? binType = null, bool active = true) => new {
                id, code, name = "Catalog", siteId = north, warehouseId = warehouse, isActive = active, isEligible = active, isDeleted = false, binType };
            if (path.EndsWith("/hydrate"))
            {
                Check(request.Method == HttpMethod.Post && !request.Headers.Contains("Idempotency-Key"), "Catalog hydration POST");
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                return Json(body.GetProperty("ids").EnumerateArray().Select(x => Option(x.GetGuid(), x.GetGuid() == pick ? "OLD-BIN" : "Saved", 1, x.GetGuid() != pick)).ToArray());
            }
            Check(request.Method == HttpMethod.Get && q["pageSize"] == "25", "Bounded catalog reads");
            object[] items = path switch {
                "/api/v1/sites/options" => [Option(north, "NORTH"), Option(south, "SOUTH"), Option(unit, "FREE")],
                "/api/v1/warehouses/options" when q["siteId"] == south.ToString() => [new { id = sales, code = "SECONDARY", name = "Catalog", siteId = south, isActive = true, isEligible = true }],
                "/api/v1/warehouses/options" when q["siteId"] == north.ToString() => [Option(warehouse, "MAIN")],
                "/api/v1/bins/options" when q["warehouseId"] == warehouse.ToString() => page == 1 ? [Option(group, "OVER", 2)] : [Option(family, "FACE", 1), Option(unit, "BOTH", 9)],
                _ => throw new Exception("Incorrect parent for " + path)
            };
            return Json(new { items, page, pageSize = 25, hasMore = page == 1 });
        }
        var fields = new { referenceId = north, isActive = true, isStocked = true, isPurchasable = false, isSellable = true, isManufacturable = false,
            safetyStockQty = 1, minStockQty = 2, reorderPointQty = 3, maxStockQty = 4, leadTimeDays = (int?)null,
            defaultWarehouseId = warehouse, defaultPickBinId = pick, defaultPutawayBinId = (Guid?)null };
        object Row(Guid id, object values, long version = RevisionVersion) => new { id, partId = Id, version, kind = "Site", stored = values,
            effective = fields with { leadTimeDays = 14 }, sources = new { leadTimeDays = "Part" },
            validation = new { isReady = false, issues = new[] { new { field = "siteId", code = "InactiveReference", message = "Check projection", severity = "Error" } } },
            evidence = new[] { new { id = north, kind = "Site", code = "NORTH", name = "North Works" } } };
        object value = fields;
        var create = request.Method == HttpMethod.Post;
        if (request.Method != HttpMethod.Get)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            siteWrites.Add((request.Method.Method, path, request.Headers.IfMatch.ToString(), request.Headers.GetValues("Idempotency-Key").Single(), body));
            if (siteFailure == 1) throw new TaskCanceledException();
            if (siteFailure != 0) return Json(new { field = "siteId", code = "InactiveReference", detail = "Check site" }, siteFailure);
            value = JsonSerializer.Deserialize<JsonElement>(body);
        }
        else if (path == SitesRoot + "/options")
        {
            Check(q["pageSize"] == "25" && !q.ContainsKey("search"), "Paged assignment options, not catalog sites");
            if (BrowserMode && page == 2 && Interlocked.Increment(ref sitePageAttempts) % 2 == 1) return Json(new { }, 503);
            var northOption = new { id = first, code = "NORTH", name = "North Works", isSelectable = true };
            var southOption = new { id = second, code = "SOUTH", name = "South Works", isSelectable = false };
            var retry = new { id = unit, code = "RETRY", name = "Retry Works", isSelectable = true };
            return Json(new { items = page == 1 ? (BrowserMode ? new[] { northOption, retry } : new[] { northOption }) : new[] { southOption }, page, pageSize = 25, hasMore = page == 1 });
        }
        else if (BrowserMode && path == $"{SitesRoot}/{unit}")
        {
            int attempt = Interlocked.Increment(ref retrySiteAttempts);
            Console.WriteLine($"Retry Works detail attempt {attempt}");
            if (attempt == 1) return Json(new { }, 503);
            if (attempt > 2) await Task.Delay(1500, ct);
            var result = Json(Row(unit, fields with { referenceId = south }));
            result.Headers.ETag = new($"\"{RevisionVersion}\"");
            return result;
        }
        else if (path == SitesRoot)
        {
            if (q["includeInactive"] == "false") return Json(new { items = new[] { Row(first, fields) }, page, pageSize = 25, hasMore = false });
            Check(q["includeInactive"] == "true", "Include inactive site assignments");
            return Json(new { items = new[] { page == 1 ? Row(first, fields) : Row(second, fields with { referenceId = south, isActive = false }) }, page, pageSize = int.Parse(q["pageSize"].Single()!), hasMore = page == 1 });
        }
        else Check(path == $"{SitesRoot}/{first}", "Site assignment id");
        long version = create ? 1 : request.Method == HttpMethod.Put ? RevisionVersion + 1 : RevisionVersion;
        var response = Json(Row(first, value, version), create ? 201 : 200);
        response.Headers.ETag = new($"\"{version}\"", weakTag);
        return response;
    }

    async Task CheckEmptySiteDefaultsAsync(PartSiteQueries queries)
    {
        await using var services = new ServiceCollection().AddLogging().AddSingleton(queries).BuildServiceProvider();
        await using var renderer = new Microsoft.AspNetCore.Components.Web.HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        Task<string> Render(SiteLookup kind, Guid parent, Guid? value) => renderer.Dispatcher.InvokeAsync(async () => {
            var parameters = Microsoft.AspNetCore.Components.ParameterView.FromDictionary(new Dictionary<string, object?> {
                [nameof(SitePicker.Kind)] = kind, [nameof(SitePicker.Parent)] = parent, [nameof(SitePicker.Value)] = value,
                [nameof(SitePicker.Label)] = kind.ToString()
            });
            return (await renderer.RenderComponentAsync<SitePicker>(parameters)).ToHtmlString();
        });
        var before = siteCalls;
        foreach (var kind in new[] { SiteLookup.Putaway, SiteLookup.Pick })
        {
            var bin = await Render(kind, Guid.Empty, null);
            Check(bin.Contains("Select a warehouse first") && !bin.Contains("Search") && siteCalls == before, "Empty warehouse must block bin options");
        }
        var html = await Render(SiteLookup.Warehouse, north, Guid.Empty);
        Check(siteCalls == before + 1 && html.Contains(Guid.Empty.ToString()) && html.Contains("unavailable") && html.Contains("MAIN") &&
            html.Contains("disabled selected") && html.Contains("<option value>Select"), "Empty warehouse remains visible, clearable and replaceable without empty hydration");
    }

    public async Task CheckSitesAsync(HttpClient browser, ApiSession api)
    {
        var root = $"/parts/{Id}/sites";
        Check((await browser.GetStringAsync($"/parts/{Id}")).Contains(root), "Part detail must link to Part Sites");
        var html = await browser.GetStringAsync(root + "?includeInactive=true");
        Check(html.Contains("North Works") && html.Contains("page=2") && html.Contains("includeInactive=true") && html.Contains(root + "/new"), "Sites paging");
        var detail = await browser.GetStringAsync(root + $"/{first}");
        foreach (var text in new[] { "Stored", "Effective", "Source", "InactiveReference", "Check projection", "OLD-BIN", "Review costing", $"/{first}/edit" })
            Check(detail.Contains(text), "Site detail missing " + text);
        var before = siteCalls;
        foreach (var suffix in new[] { "/new", $"/{first}/edit" })
            Check((await browser.GetStringAsync(root + suffix)).Contains("<!--Blazor:") && before == siteCalls, "Interactive-only site writes");
        var queries = new PartSiteQueries(api);
        await CheckEmptySiteDefaultsAsync(queries);
        var parent = await new PartQueries(api).DetailAsync(Id);
        weakTag = true;
        try { await queries.DetailAsync(Id, first); throw new Exception("Accepted weak assignment tag"); }
        catch (JsonException) { }
        weakTag = false;
        var saved = await queries.DetailAsync(Id, first);
        var taken = await queries.AssignedAsync(Id, first);
        Check(taken.SetEquals([south]), "Inactive assignment on subsequent page must reserve site");
        var options = await queries.OptionsAsync(SiteLookup.Pick, warehouse, "A+B", 1);
        Check(options.Items.Length == 0 && options.HasMore && qSearch() == "A+B", "Empty filtered page is not end");
        string? qSearch() => QueryHelpers.ParseQuery(LastQuery)["search"];
        Check((await queries.OptionsAsync(SiteLookup.Putaway, warehouse, null, 2)).Items.Single().Id == unit, "Putaway rejects pick face");
        Check((await queries.OptionsAsync(SiteLookup.Warehouse, north, null, 1)).Items.Single().Id == warehouse, "Scoped warehouse");
        var draft = new PartSiteDraft(parent, saved);
        var commands = new PartSiteCommands(api);
        Check(!draft.CanSave && draft.Fields.LeadTimeDays == null, "No-op and stored inheritance");
        draft.Fields.IsActive = false;
        using var restricted = new ApiSession(new HttpClient(this, false) { BaseAddress = browser.BaseAddress }, new FixtureUser(Secret, ["Inventory.Items.Read", "Inventory.Items.Policies.Assign", "inventory.items.policies.edit"]));
        await new PartSiteCommands(restricted).SaveAsync(draft);
        Check(siteWrites.Count == 0, "Exact edit grant");
        siteFailure = 1;
        await commands.SaveAsync(draft);
        siteFailure = 412;
        await commands.SaveAsync(draft);
        await commands.SaveAsync(draft);
        Check(siteWrites.Count == 2 && siteWrites[0] == siteWrites[1] && draft.Conflict && draft.Dirty && !draft.CanSave, "Replay and stale guard");
        var put = siteWrites[0];
        Check(put.Method == "PUT" && put.Path == SitesRoot + "/" + first && put.Tag == $"\"{RevisionVersion}\"", "Assignment tag");
        var payload = JsonSerializer.Deserialize<JsonElement>(put.Body);
        Check(payload.EnumerateObject().Count() == 14 && payload.GetProperty("defaultPickBinId").GetGuid() == pick && !payload.GetProperty("isActive").GetBoolean() && payload.GetProperty("leadTimeDays").ValueKind == JsonValueKind.Null, "Full disable");
        draft.SelectWarehouse(null);
        Check(draft.Fields.DefaultPickBinId == null, "Clear bins");
        draft.SelectWarehouse(warehouse);
        draft.Fields.DefaultPutawayBinId = family;
        draft.SelectSite(unit);
        Check(draft.Fields.DefaultWarehouseId == null && draft.Fields.DefaultPutawayBinId == null, "Clear descendants");
        var create = new PartSiteDraft(parent, null);
        create.SelectSite(unit);
        create.Fields.LeadTimeDays = 0;
        siteFailure = 422;
        await commands.SaveAsync(create);
        Check(create.Issue?.Field == "referenceId" && create.Dirty, "Mapped validation");
        siteFailure = 1;
        create.Fields.MinStockQty = 1.0m;
        await commands.SaveAsync(create);
        siteFailure = 0;
        create.Fields.MinStockQty = 1.00m;
        Check(await commands.SaveAsync(create) == first, "Create success");
        var post = siteWrites[^1];
        Check(post == siteWrites[^2] && post.Key != siteWrites[^3].Key && post.Method == "POST" && post.Path == SitesRoot && post.Tag == $"\"{parent.Version}\"" && post.Body.Contains("\"leadTimeDays\":0"), "Byte-stable POST with parent tag and explicit zero");
        Console.WriteLine("PASS: Part Sites SSR, catalog dependencies, inactive reservations, stored values, grants, tags, retry and conflict safety");
    }
}
