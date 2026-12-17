using Microsoft.AspNetCore.WebUtilities;
using OpenUI.Inventory;
using OpenUI.Shared;
using System.Text.Json;

sealed partial class Fixture
{
    string WarehousesRoot => $"/api/v1/inventory/parts/{Id}/warehouses";
    readonly Guid policy = Guid.NewGuid(), reserved = Guid.NewGuid();
    int warehouseFailure = 0;
    readonly List<(string Method, string Path, string Tag, string Key, string Body)> warehouseWrites = [];

    async Task<HttpResponseMessage> WarehouseResponseAsync(HttpRequestMessage request, string path, CancellationToken ct)
    {
        var q = QueryHelpers.ParseQuery(request.RequestUri!.Query);
        var page = int.Parse(q.GetValueOrDefault("page", "1").ToString());
        var fields = new { referenceId = warehouse, itemSiteId = first, isActive = true, isStocked = false,
            safetyStockQty = 0, minStockQty = (decimal?)null, reorderPointQty = 3, maxStockQty = 4,
            defaultPutawayBinId = group, defaultPickBinId = pick, defaultReceivingBinId = purchase,
            defaultShippingBinId = sales, fixedBinId = Guid.Empty, pickStrategy = "FIFO", putawayStrategy = "None" };
        object Row(Guid id, object values, long version = RevisionVersion) => new { id, partId = Id, version, kind = "Warehouse", stored = values,
            effective = new { minStockQty = 2, leadTimeDays = 14, isPurchasable = false, isSellable = true, isManufacturable = false },
            sources = new { leadTimeDays = "Part", minStockQty = "Site", isStocked = "Warehouse (explicit override)" },
            validation = new { isReady = false, issues = new[] { new { field = "fixedBinId", code = "ReferenceNotReady", message = "Check bin", severity = "Error" } } },
            evidence = new[] { new { id = warehouse, kind = "Warehouse", code = "WH1", name = "Main" } } };
        object value = fields;
        bool create = request.Method == HttpMethod.Post;
        if (request.Method != HttpMethod.Get)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            warehouseWrites.Add((request.Method.Method, path, request.Headers.IfMatch.ToString(), request.Headers.GetValues("Idempotency-Key").Single(), body));
            if (warehouseFailure == 1) throw new TaskCanceledException();
            if (warehouseFailure != 0) return Json(new { field = "referenceId", code = "DuplicateAssignment", detail = "Already assigned" }, warehouseFailure);
            value = JsonSerializer.Deserialize<JsonElement>(body);
        }
        else if (path == WarehousesRoot)
        {
            Check(q["pageSize"] == "25" && q["includeInactive"].Count == 1, "Bounded warehouse list");
            return Json(new { items = new[] { page == 1 ? Row(policy, fields) : Row(second, fields with { referenceId = reserved, isActive = false }) }, page, pageSize = 25, hasMore = page == 1 && q["includeInactive"] == "true" });
        }
        else Check(path == $"{WarehousesRoot}/{policy}", "Warehouse assignment id");
        long version = create ? 1 : request.Method == HttpMethod.Put ? RevisionVersion + 1 : RevisionVersion;
        var response = Json(Row(policy, value, version), create ? 201 : 200);
        response.Headers.ETag = new($"\"{version}\"", weakTag);
        return response;
    }

    public async Task CheckWarehousesAsync(HttpClient browser, ApiSession api)
    {
        var root = $"/parts/{Id}/warehouses";
        Check((await browser.GetStringAsync($"/parts/{Id}")).Contains(root), "Part detail must link to Part Warehouses");
        var list = await browser.GetStringAsync(root + "?includeInactive=true");
        Check(list.Contains("WH1") && list.Contains("page=2") && list.Contains(root + "/new") && list.Contains(root + $"/{policy}"), "Warehouse list and assignment links");
        var detail = await browser.GetStringAsync(root + $"/{policy}");
        foreach (var text in new[] { "Stored", "Effective", "Source", "Warehouse (explicit override)", "Check bin", "Review costing", "North Works", "FIFO", "None", "OLD-BIN", $"/{policy}/edit" })
            Check(detail.Contains(text), "Warehouse detail missing " + text);
        foreach (var suffix in new[] { "/new", $"/{policy}/edit" })
            Check((await browser.GetStringAsync(root + suffix)).Contains("<!--Blazor:"), "Interactive warehouse editor");

        var queries = new PartWarehouseQueries(api);
        var catalog = new PartSiteQueries(api);
        var parent = await new PartQueries(api).DetailAsync(Id);
        var strategies = await queries.StrategiesAsync();
        Check(strategies.PickStrategies.Contains("FEFO") && strategies.PutawayStrategies.Contains("None"), "Named strategies");
        var options = await queries.SitesAsync(Id, 1);
        Check(options.Items.Single(x => x.IsSelectable).Id == first && (await catalog.DetailAsync(Id, first)).Stored.ReferenceId == north, "Part site vs catalog id");
        Check((await queries.AssignedAsync(Id, policy)).SetEquals([reserved]), "Inactive warehouse on page two reserved");
        foreach (var (role, types) in new (SiteLookup, int[])[] { (SiteLookup.Receiving,[0,3]), (SiteLookup.Shipping,[0,4]), (SiteLookup.Fixed,[0,2,9]), (SiteLookup.Pick,[0,1,9]), (SiteLookup.Putaway,[0,2,9]) })
        {
            var bin = new SiteChoice(pick, "A", "Bin", true, false, true, north, warehouse, null);
            Check(Enumerable.Range(0, 10).Where(x => (bin with { BinType = x }).Available(role, warehouse)).SequenceEqual(types), "Role types " + role);
            Check(!bin.Available(role, warehouse) && !(bin with { BinType = 0 }).Available(role, north), "Missing type / wrong warehouse");
        }
        weakTag = true;
        try { await queries.DetailAsync(Id, policy); throw new Exception("Accepted weak warehouse tag"); }
        catch (JsonException) { }
        weakTag = false;
        var saved = await queries.DetailAsync(Id, policy);
        var draft = new PartWarehouseDraft(parent, saved);
        Check(!draft.CanSave && draft.Fields.MinStockQty == null && saved.Effective.MinStockQty == 2, "Stored inheritance and no-op");
        draft.Fields.IsActive = false;
        using var restricted = new ApiSession(new HttpClient(this, false) { BaseAddress = browser.BaseAddress }, new FixtureUser(Secret, ["Inventory.Items.Read", "inventory.items.policies.edit", "Inventory.Items.Policies.Assign"]));
        await new PartWarehouseCommands(restricted).SaveAsync(draft);
        Check(warehouseWrites.Count == 0, "Exact warehouse edit grant");
        var commands = new PartWarehouseCommands(api);
        warehouseFailure = 1;
        await commands.SaveAsync(draft);
        warehouseFailure = 412;
        await commands.SaveAsync(draft);
        await commands.SaveAsync(draft);
        Check(warehouseWrites.Count == 2 && warehouseWrites[0] == warehouseWrites[1] && draft.Conflict && draft.Dirty && !draft.CanSave, "Replay and stale guard");
        var put = warehouseWrites[0];
        var body = JsonSerializer.Deserialize<JsonElement>(put.Body);
        Check(put.Method == "PUT" && put.Path == $"{WarehousesRoot}/{policy}" && put.Tag == $"\"{saved.Version}\"" && body.EnumerateObject().Count() == 15 &&
            body.GetProperty("referenceId").GetGuid() == warehouse && body.GetProperty("itemSiteId").GetGuid() == first && !body.GetProperty("isActive").GetBoolean() && !body.GetProperty("isStocked").GetBoolean() &&
            body.GetProperty("minStockQty").ValueKind == JsonValueKind.Null && body.GetProperty("safetyStockQty").GetDecimal() == 0 && body.GetProperty("putawayStrategy").GetString() == "None" &&
            body.GetProperty("pickStrategy").GetString() == "FIFO" && body.GetProperty("fixedBinId").GetGuid() == Guid.Empty && body.GetProperty("defaultShippingBinId").GetGuid() == sales &&
            body.GetProperty("defaultReceivingBinId").GetGuid() == purchase && body.GetProperty("defaultPickBinId").GetGuid() == pick && body.GetProperty("defaultPutawayBinId").GetGuid() == group, "Flat stored warehouse fields, no site flags");
        draft.SelectWarehouse(unit);
        Check(draft.Fields.Bins().All(x => x == null), "Clear all five bins");
        draft.SelectSite(second);
        Check(draft.Fields.ReferenceId == null, "Clear warehouse on site change");
        var create = new PartWarehouseDraft(parent, null);
        create.SelectSite(first);
        create.SelectWarehouse(unit);
        warehouseFailure = 422;
        await commands.SaveAsync(create);
        Check(create.Issue?.Code == "DuplicateAssignment" && create.Dirty, "Correctable problem");
        warehouseFailure = 1;
        create.Fields.MinStockQty = 1.0m;
        await commands.SaveAsync(create);
        warehouseFailure = 0;
        create.Fields.MinStockQty = 1.00m;
        Check(await commands.SaveAsync(create) == policy, "Create success");
        var post = warehouseWrites[^1];
        Check(post == warehouseWrites[^2] && post.Key != warehouseWrites[^3].Key && post.Method == "POST" && post.Path == WarehousesRoot && post.Tag == $"\"{parent.Version}\"" && post.Body.Contains("\"pickStrategy\":null"), "Stable create retry, parent tag, null strategy");
        Console.WriteLine("PASS: Part Warehouses SSR, role filters, inactive reservations, grants, stored replacements, tags, retries and conflicts");
    }
}
