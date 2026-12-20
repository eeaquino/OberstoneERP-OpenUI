using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using OpenUI.Inventory;
using OpenUI.Shared;

var fixture = new Fixture();
using var http = new HttpClient(fixture) { BaseAddress = new("https://localhost/") };
var api = new ApiSession(http, new FixtureUser(fixture.Secret));
var queries = new PartQueries(api);
var commands = new PartCommands(api);
var page = await queries.SearchAsync("A+B & #4", 2, true);
Check(page.Items.Single().PartNumber == "BR-20" && page.HasMore && page.Page == 2, "Search paging");
var query = QueryHelpers.ParseQuery(fixture.LastQuery);
Check(query["search"] == "A+B & #4" && query["includeInactive"] == "true" && query["page"] == "2", "Search encoding");
var part = await queries.DetailAsync(fixture.Id);
var options = await queries.OptionsAsync(part);
Check(options.Groups.Items.Any(x => !x.Enabled && x.Code == "OLD") && options.Units.Items.Any(x => !x.Enabled && x.Code == "EA"), "Inactive hydration");
fixture.Status = 422;
foreach (var key in new[] { "Description", "SearchKeywords", "CommodityCode", "CountryOfOrigin", "DangerousGoodsCode" })
{
    var field = typeof(PartFields).GetProperty(key)!;
    foreach (var (saved, reverted) in new (string?, string?)[] { (null, ""), ("", null), (null, "  ") })
    {
        var original = part with { };
        field.SetValue(original, saved);
        var optional = new PartDraft(original);
        field.SetValue(optional.Fields, "Typed");
        Check(optional.Dirty, $"Entering {key} must be dirty");
        field.SetValue(optional.Fields, reverted);
        await commands.SaveAsync(optional);
        Check(!optional.Dirty && fixture.Keys.Count == 0, $"Reverted blank {key} must not demote Active");
    }
    var cleared = new PartDraft(part);
    field.SetValue(cleared.Fields, "");
    Check(cleared.Dirty, $"Clearing populated {key} must be dirty");
}
Console.WriteLine("PASS: optional blank reversions suppress PUT, populated clears remain dirty");
var batch = Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()).ToArray();
foreach (var count in new[] { 1, 100 })
{
    await queries.HydrateAsync(batch.Take(count));
    var hydration = QueryHelpers.ParseQuery(fixture.LastQuery);
    Check(hydration["pageSize"] == "100" && hydration["ids"] == string.Join(',', batch.Take(count)), "Part hydration boundaries");
}
foreach (var count in new[] { 101, 0 })
{
    try { await queries.HydrateAsync(batch.Take(count)); throw new Exception($"Accepted {count} IDs"); }
    catch (ArgumentException e) when (e.ParamName == "ids") { }
    Check(fixture.Hydrations == 2, "Invalid hydration reached HTTP");
}
Console.WriteLine("PASS: hydration accepts 1 and 100 IDs, rejects 0 and 101 before HTTP");
foreach (var key in new[] { "Name", "Description", "SearchKeywords", "CommodityCode", "CountryOfOrigin", "DangerousGoodsCode" })
{
    var field = typeof(PartFields).GetProperty(key)!;
    var unchanged = new PartDraft(part);
    var padded = $" {field.GetValue(part)} ";
    field.SetValue(unchanged.Fields, padded);
    await commands.SaveAsync(unchanged);
    Check(!unchanged.Dirty && fixture.Keys.Count == 0 && Equals(field.GetValue(unchanged.Fields), padded), $"Padding {key} must not send PUT or mutate draft");
}
var country = new PartDraft(part);
country.Fields.CountryOfOrigin = "us";
await commands.SaveAsync(country);
Check(!country.Dirty && fixture.Keys.Count == 0 && country.Fields.CountryOfOrigin == "us", "Country case must not send PUT or mutate draft");
country.Fields.CountryOfOrigin = "ca";
Check(country.Dirty, "Different country remains dirty");
Console.WriteLine("PASS: trimmed name and optional texts, invariant country comparison, unmodified draft");
var service = part with { ItemType = "Service", ProductType = "Service" };
var tracking = JsonSerializer.Deserialize<Problem>("""{"field":"productType","code":"IncompatibleTracking"}""", JsonSerializerOptions.Web)!;
Check(tracking.FocusTarget(service) == "serialTracking", "Focus incompatible serial first");
service.SerialTracking = "None";
Check(tracking.FocusTarget(service) == "lotTracking", "Focus incompatible lot next");
service.LotTracking = "None";
Check(tracking.FocusTarget(service) == "saveIssue" && new Problem("unknown", null).FocusTarget(service) == "saveIssue", "Fallback for disabled or unavailable inputs");
Console.WriteLine("PASS: Service tracking field targets and summary fallback");
var clean = new PartDraft(part);
fixture.Status = 422;
await commands.SaveAsync(clean);
clean.Fields.Name = "Changed";
clean.Fields.Name = part.Name;
await commands.SaveAsync(clean);
Check(fixture.Keys.Count == 0 && clean.Issue == null, "No PUT for clean or reverted edits");
Check(fixture.CatalogCalls == 3, "Editor eagerly fetched additional catalog pages");
var filtered = await queries.LookupAsync(Catalog.Units, part, "B & C", 2);
Check(filtered.Page == 2 && filtered.Items.Any(c => c.Code == "FOUND") && filtered.Items.Any(c => c.Code == "EA"), "Catalog search with selected IDs");
Check(options.Families.Items.Any(c => c.Code == "LAST" && !c.Enabled) && options.Units.Items.Select(c => c.Code).ToHashSet().IsSupersetOf(["BUY", "SELL", "MAKE"]), "Saved family and unit hydration");
var draft = new PartDraft();
foreach (var field in typeof(PartFields).GetProperties()) field.SetValue(draft.Fields, field.GetValue(part));
draft.Fields.Name = "New bearing";
draft.Fields.MinimumOrderQuantity = 123.4567m;
draft.Fields.OrderMultipleQuantity = 0.0625m;
draft.Fields.SerialTracking = "None";
fixture.Status = 503;
await commands.SaveAsync(draft);
fixture.Status = 201;
Check(await commands.SaveAsync(draft) == fixture.Id && fixture.Keys.Distinct().Count() == 1, "Create replay");
var created = await queries.DetailAsync(fixture.Id);
Check(created.Version == 8 && Payload(created) == Payload(draft.Fields), "All 26 create values");
var edit = new PartDraft(created);
edit.Fields.Name = "Revised bearing";
fixture.Status = 422;
await commands.SaveAsync(edit);
Check(edit.Issue?.Field == "name" && edit.Dirty, "Field issue");
edit.Fields.Name = "Modified bearing";
fixture.Status = 412;
await commands.SaveAsync(edit);
Check(edit.Conflict && edit.Dirty && edit.Fields.Name == "Modified bearing" && fixture.Keys.Distinct().Count() == 3, "Stale edit");
fixture.Status = 200;
var retry = new PartDraft(await queries.DetailAsync(fixture.Id));
retry.Fields.Name = "Saved bearing";
Check(await commands.SaveAsync(retry) == fixture.Id, "Reloaded edit");
var updated = await queries.DetailAsync(fixture.Id);
Check(retry.Original?.Version == 9 && updated.Version == 10 && Payload(updated) == Payload(retry.Fields), "All 26 edit values after reload");
fixture.Reset();
Console.WriteLine("PASS: encoding, paging, inactive hydration, no-op guards, full 26-field roundtrip, replay, strong ETags 7–10, 422 and dirty 412");
static string Payload(PartFields fields) => JsonSerializer.Serialize(fields, JsonSerializerOptions.Web);

await fixture.CheckGroupsAsync(api);
await using var site = Site.Build([], builder => {
    builder.WebHost.UseUrls("https://127.0.0.1:0");
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.Configuration["Api:DevelopmentKey"] = fixture.Secret;
    builder.Configuration["Api:Permissions:0"] = "*";
    builder.Configuration["Api:Origin"] = "https://localhost/";
    builder.Services.AddHttpClient("parts").ConfigurePrimaryHttpMessageHandler(() => fixture);
}, new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Site).Assembly.GetName().Name,
    ContentRootPath = Path.GetFullPath("../../../../../src/OpenUI", AppContext.BaseDirectory) });
await site.StartAsync();
// Only this process's ephemeral HTTPS listener is used. No real credentials or database.
using var browser = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert?.Subject == "CN=localhost" }) { BaseAddress = new(site.Urls.Single()) };
foreach (var (route, text) in new[] { ("parts?search=steel&page=2", "page=3"), ($"parts/{fixture.Id}", "Review costing"), ("parts/new", "Save draft"), ($"parts/{fixture.Id}/edit", "OLD") })
{
    var before = fixture.CatalogCalls;
    var html = await browser.GetStringAsync(route);
    if (route.EndsWith("/edit") || route.EndsWith("/new"))
    {
        Check(before == fixture.CatalogCalls && !html.Contains(fixture.Secret) && html.Contains("<!--Blazor:"), "Editor must load catalogs only when interactive");
        continue;
    }
    Check(!html.Contains("Loading parts") && !html.Contains("Loading record"), "Delayed SSR should not require JavaScript: " + route);
    Check(html.Contains(text) && !html.Contains(fixture.Secret), route);
}
Console.WriteLine("PASS: search, detail, create and edit HTML, no credential rendered");
foreach (var route in new[] { "part-groups?search=A%2BB&page=2&includeInactive=true", "part-groups?tree=true", $"part-groups/{fixture.Id}?partsPage=2&childrenPage=2", "part-groups/new", $"part-groups/{fixture.Id}/edit", $"part-groups/{fixture.Id}/archive" })
{
    var calls = fixture.GroupCalls;
    var html = await browser.GetStringAsync(route);
    Check(html.Contains("href=\"/parts\"") && html.Contains("href=\"/part-groups\"") && !html.Contains(fixture.Secret), route);
    if (route.EndsWith("/edit") || route.EndsWith("/new") || route.EndsWith("/archive"))
        Check(html.Contains("<!--Blazor:") && fixture.GroupCalls == calls, "Interactive only: " + route);
    else if (route.Contains("partsPage"))
        Check(html.Contains("BR-20") && html.Contains("Child group") && html.Contains("partsPage=3") && html.Contains("childrenPage=3") && html.Contains($"/part-groups/{fixture.Group}"), "Group relationships and impact");
    else if (route.Contains("tree")) Check(html.Contains("Top group"), "Group hierarchy");
    else Check(html.Contains("Materials") && html.Contains("page=3") && html.Contains("A%2BB") && html.Contains("includeInactive=true"), "Group paging");
}
Console.WriteLine("PASS: Part Groups SSR list, hierarchy, relationships and impact, interactive writes");
var detail = await browser.GetStringAsync($"parts/{fixture.Id}");
await fixture.CheckBarcodesAsync(browser, detail);
Check(detail.Contains($"href=\"/parts/{fixture.Id}/clone\""), "Part detail must link to Clone part");
var cloneHtml = await browser.GetStringAsync($"parts/{fixture.Id}/clone");
Check(cloneHtml.Contains("<!--Blazor:") && !cloneHtml.Contains(fixture.Secret), "Interactive Part clone without credentials");
Check(detail.Contains($"href=\"/parts/{fixture.Id}/readiness\""), "Part detail must link to saved readiness");
var readiness = await browser.GetStringAsync($"parts/{fixture.Id}/readiness");
Check(readiness.Contains("<!--Blazor:") && !readiness.Contains(fixture.Secret), "Interactive readiness without credentials");
Check(detail.Contains($"href=\"/parts/{fixture.Id}/lifecycle\""), "Part detail must link to setup lifecycle");
var lifecycle = await browser.GetStringAsync($"parts/{fixture.Id}/lifecycle");
Check(lifecycle.Contains("<!--Blazor:") && lifecycle.Contains("Part lifecycle") && !lifecycle.Contains(fixture.Secret), "Interactive lifecycle without credentials");
await CloneChecks.RunAsync();
await LifecycleChecks.RunAsync();
await ReadinessChecks.RunAsync();
await fixture.CheckFamiliesAsync(browser, api);
await fixture.CheckSitesAsync(browser, api);
await fixture.CheckWarehousesAsync(browser, api);
await fixture.CheckRevisionsAsync(browser, api);
await using var production = Site.Build([], builder => {
    builder.WebHost.UseUrls("https://127.0.0.1:0");
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.Configuration["Api:DevelopmentKey"] = fixture.Secret;
    builder.Configuration["Api:Origin"] = "https://localhost/";
    builder.Configuration["Authentication:Authority"] = "https://issuer.invalid/";
    builder.Configuration["Authentication:Audience"] = "fixture";
}, new WebApplicationOptions { EnvironmentName = "Production", ApplicationName = typeof(Site).Assembly.GetName().Name,
    ContentRootPath = site.Environment.ContentRootPath });
await production.StartAsync();
using var denied = await browser.GetAsync(production.Urls.Single() + "/parts?permission=*&companyId=" + fixture.Id);
Check(denied.StatusCode == HttpStatusCode.Unauthorized, "Anonymous request should not be able to assume development identity");
Console.WriteLine("PASS: production rejects anonymous scope and permission spoofing even with a development key configured");
await production.StopAsync();
await IdentityChecks.RunAsync();
if (args.Contains("--serve"))
{
    fixture.BrowserMode = true;
    fixture.CloneDemo = args.Contains("--clone");
    if (fixture.CloneDemo) fixture.Reset();
    fixture.ReadyDemo = args.Contains("--readiness");
    fixture.LifecycleDemo = args.Contains("--lifecycle");
    if (fixture.LifecycleDemo) fixture.Reset();
    Console.WriteLine(browser.BaseAddress);
    await site.WaitForShutdownAsync();
}

static void Check(bool ok, string scenario) { if (!ok) throw new Exception(scenario); }

sealed class FixtureUser(string secret, string[]? permissions = null) : Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider
{
    public override Task<Microsoft.AspNetCore.Components.Authorization.AuthenticationState> GetAuthenticationStateAsync() =>
        Task.FromResult(new Microsoft.AspNetCore.Components.Authorization.AuthenticationState(ApiUser.Local(secret, permissions ?? ["*"])));
}

sealed partial class Fixture : HttpMessageHandler
{
    public Guid Group => group;
    public int GroupCalls;
    public string Secret { get; } = Guid.NewGuid().ToString("N");
    public Guid Id { get; } = Guid.NewGuid();
    readonly Guid group = Guid.NewGuid(), family = Guid.NewGuid(), unit = Guid.NewGuid(), purchase = Guid.NewGuid(), sales = Guid.NewGuid(), production = Guid.NewGuid();
    public int CatalogCalls, Hydrations;
    public int Version = 7;
    public bool BrowserMode, FailReload, ReadyDemo, LifecycleDemo;
    public bool CloneDemo;
    Part? cloned;
    int demoChecks;
    System.Text.Json.Nodes.JsonObject? stored;
    public void Reset() { stored = null; Version = 7; }
    public string LastQuery = "";
    public List<string> Keys = [];
    public int Status;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Headers.GetValues("X-Api-Key").Single() != Secret) throw new Exception("Identity mismatch");
        var path = request.RequestUri!.AbsolutePath;
        await Task.Delay(60, ct);
        LastQuery = request.RequestUri.Query;
        var item = stored ?? JsonSerializer.SerializeToNode(new {
            Id, version = Version, partNumber = "BR-20", name = "Roller bearing", itemGroupId = group, baseUomId = unit,
            productFamilyId = family, description = "Bearing & seals", searchKeywords = "steel", itemType = "Purchased", productType = "Stock",
            purchaseUomId = purchase, salesUomId = sales, productionUomId = production, serialTracking = "SerialAtReceipt",
            lotTracking = "LotAtReceipt", revisionControl = "RevisionOptional", isShelfLifeControlled = true, shelfLifeDays = 345,
            minimumOrderQuantity = 15m, orderMultipleQuantity = 5m, procurementLeadTimeDays = 14, netWeight = 3.4567m,
            grossWeight = 4.9876m, volume = 0.038492m, commodityCode = "ABCD", countryOfOrigin = "US", dangerousGoodsCode = "UN123",
            setupStatus = "Active", lifecycleStatus = "Active", validation = new { isReady = false, issues = new[] { new { field = "costing", message = "Review costing" } } }
        }, JsonSerializerOptions.Web)!.AsObject();
        const string parts = "/api/v1/inventory/parts";
        if (path == parts + "/by-barcode" || path.StartsWith($"{parts}/{Id}/barcodes"))
            return BarcodeRead(request, item);
        if (path == parts + "/metadata") return Json(new { barcodeTypes = new[]{"Code128","QRCode"}, pickStrategies = new[]{"FIFO","FEFO"}, putawayStrategies = new[]{"None","FixedBin"}, itemTypes = new[]{"Purchased","Service"}, productTypes = new[]{"Stock","Service"}, serialTracking = new[]{"None", "SerialAtReceipt"}, lotTracking = new[]{"None", "LotAtReceipt"}, revisionControl = new[]{"None", "RevisionOptional"} });
        if (CloneDemo)
        {
            item["setupStatus"] = "Archived";
            if (request.Method == HttpMethod.Post && path == $"{parts}/{Id}/clone")
            {
                var cloneBody = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                var number = cloneBody.GetProperty("code").GetString()!.Trim().ToUpperInvariant();
                if (number == "RESERVED") return Json(new { field = "partNumber", detail = "Number reserved" }, 422);
                var receipt = item.Deserialize<Part>(JsonSerializerOptions.Web)! with {
                    Id = Guid.NewGuid(), PartNumber = number, SetupStatus = "Draft", Version = 1 };
                cloned = receipt with { Version = 2, Name = "Current bearing" };
                var result = Json(receipt, 201);
                result.Headers.ETag = new("\"1\"");
                result.Headers.Location = new($"{parts}/{receipt.Id}", UriKind.Relative);
                return result;
            }
            if (request.Method == HttpMethod.Get && cloned != null && path == $"{parts}/{cloned.Id}")
            {
                var result = Json(cloned);
                result.Headers.ETag = new("\"2\"");
                return result;
            }
        }
        if (LifecycleDemo && request.Method == HttpMethod.Post && path.StartsWith($"{parts}/{Id}/"))
        {
            var action = path.Split('/').Last();
            var status = item["setupStatus"]!.GetValue<string>();
            if (action == "validate" && status == "Draft" && ++demoChecks == 2)
                item["validation"] = JsonSerializer.SerializeToNode(new Readiness(true, []), JsonSerializerOptions.Web);
            if (action is "deactivate" or "return-to-draft" or "archive")
            {
                var next = (status, action, await request.Content!.ReadAsStringAsync(ct)) switch {
                    ("Active", "deactivate", "{\"reason\":\"Pause\"}") => "Inactive",
                    ("Inactive", "return-to-draft", "{}") => "Draft",
                    ("Active", "archive", "{\"reason\":\"Retire\"}") => "Archived",
                    _ => throw new Exception("Unexpected lifecycle request") };
                item["setupStatus"] = next;
                item["version"] = ++Version;
                stored = item;
                var result = Json(item);
                result.Headers.ETag = new($"\"{Version}\"");
                return result;
            }
        }
        if (ReadyDemo && stored == null)
        {
            item["setupStatus"] = "Draft";
            item["validation"] = JsonSerializer.SerializeToNode(new Readiness(false, [new("sites", "Check north"), new("sites", "Check south"), new("warehouses", "Check bins"), new("revisionControl", "Check effective date"), new($"barcodes[{Id}].quantity", "Check quantity")]), JsonSerializerOptions.Web);
            stored = item;
        }
        if (ReadyDemo && path == $"{parts}/{Id}/validate" && ++demoChecks == 2)
            item["validation"] = JsonSerializer.SerializeToNode(new Readiness(true, []), JsonSerializerOptions.Web);
        if (BrowserMode && request.Method == HttpMethod.Post && (path == $"{parts}/{Id}/validate" || path == $"{parts}/{Id}/activate"))
        {
            if (path.EndsWith("/validate")) return Json(item);
            if (item["setupStatus"]!.GetValue<string>() != "Draft" || !item["validation"]!["isReady"]!.GetValue<bool>()) return Json(new { }, 422);
            item["version"] = ++Version;
            item["setupStatus"] = "Active";
            item["validation"] = JsonSerializer.SerializeToNode(new Readiness(false, [new("costing", "Recertify costs", "ReferenceNotReady", "Error")]), JsonSerializerOptions.Web);
            stored = item;
            var response = Json(item);
            response.Headers.ETag = new($"\"{Version}\"");
            return response;
        }
        if (path.StartsWith(WarehousesRoot)) return await WarehouseResponseAsync(request, path, ct);
        if (path.StartsWith(SitesRoot) || path.StartsWith("/api/v1/sites/") || path.StartsWith("/api/v1/warehouses/") || path.StartsWith("/api/v1/bins/"))
            return await SiteResponseAsync(request, path, ct);
        if (path.StartsWith(RevisionRoot)) return await RevisionResponseAsync(request, path[RevisionRoot.Length..], ct);
        if (path.StartsWith(FamilyRoot) && path != FamilyRoot + "/options" && path != FamilyRoot + "/hydrate")
            return await FamilyResponseAsync(request, path, ct);
        if (path.StartsWith(GroupRoot)) GroupCalls++;
        if (path == malformedPath || BrowserMode && path == GroupRoot + "/options" && QueryHelpers.ParseQuery(LastQuery).GetValueOrDefault("search") == "Malformed")
            return Json(malformedPage);
        if (path.StartsWith(GroupRoot) && path != GroupRoot + "/options" && path != GroupRoot + "/hydrate")
            return await GroupResponseAsync(request, path, item, ct);
        if (path == GroupRoot + "/hydrate" && !LastQuery.Contains(group.ToString()))
            return Json(new { items = Array.Empty<object>() });
        if (path == parts + "/hydrate" && request.Method == HttpMethod.Get)
        {
            Hydrations++;
            return Json(new { items = Array.Empty<Part>(), page = 1, pageSize = 100, hasMore = false });
        }
        if (path == parts && request.Method == HttpMethod.Get) return Json(new { items = new[] { item }, page = 2, pageSize = 25, hasMore = true });
        if (path == $"{parts}/{Id}" && request.Method == HttpMethod.Get)
        {
            if (BrowserMode && FailReload) { FailReload = false; await Task.Delay(600, ct); return Json(new { }, 503); }
            var result = Json(item);
            result.Headers.ETag = new($"\"{Version}\"");
            return result;
        }
        if (path is "/api/v1/uoms/options" or "/api/v1/inventory/item-groups/options" or "/api/v1/inventory/product-families/options")
        {
            if (request.Method != HttpMethod.Get || request.Content != null) throw new Exception("Options must use GET");
            CatalogCalls++;
            var q = QueryHelpers.ParseQuery(LastQuery);
            var page = int.Parse(q["page"].Single()!);
            bool uom = path == "/api/v1/uoms/options";
            string code = q.GetValueOrDefault("search") == "B & C" ? "FOUND" : page == 2 ? "NEXT" : "STD";
            return Json(new { items = new[] { new { id = Id, code, name = "Standard", isEligible = uom, isSelectable = !uom } }, page, pageSize = 25, hasMore = page < 2 });
        }
        if (path == "/api/v1/inventory/product-families/hydrate" && LastQuery.Contains(family.ToString())) return Json(new { items = new[] { new { id = family, code = "LAST", name = "Old family", isActive = false } } });
        if (path == "/api/v1/inventory/item-groups/hydrate" && LastQuery.Contains(group.ToString())) return Json(new { items = new[] { new { id = group, code = "OLD", name = "Previous", isActive = false } } });
        var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
        if (path == "/api/v1/uoms/hydrate" && request.Method == HttpMethod.Post && body.GetProperty("ids")[0].GetGuid() == unit)
            return Json(body.GetProperty("ids").EnumerateArray().Select(x => x.GetGuid()).Select(id => new {
                id, code = id == unit ? "EA" : id == purchase ? "BUY" : id == sales ? "SELL" : id == production ? "MAKE" : throw new Exception("Unknown unit"),
                name = "Saved unit", isEligible = id != unit
            }).ToArray());
        if (path == parts && request.Method == HttpMethod.Post && request.Headers.IfMatch.Count == 0 ||
            path == $"{parts}/{Id}" && request.Method == HttpMethod.Put && request.Headers.IfMatch.Single().ToString() == $"\"{Version}\"")
        {
            const string fields = "partNumber name itemGroupId baseUomId productFamilyId description searchKeywords itemType productType purchaseUomId salesUomId productionUomId serialTracking lotTracking revisionControl isShelfLifeControlled shelfLifeDays minimumOrderQuantity orderMultipleQuantity procurementLeadTimeDays netWeight grossWeight volume commodityCode countryOfOrigin dangerousGoodsCode";
            if (!fields.Split(' ').ToHashSet().SetEquals(body.EnumerateObject().Select(p => p.Name))) throw new Exception("Unexpected payload: " + body);
            Keys.Add(request.Headers.GetValues("Idempotency-Key").Single());
            if (BrowserMode && body.GetProperty("name").GetString() == "Unavailable")
                return Json(new { field = "externalReference", detail = "Review references" }, 422);
            if (BrowserMode && body.GetProperty("itemType").GetString() == "Service")
                return Json(new { code = "IncompatibleTracking", field = "productType", detail = "Review tracking" }, 422);
            var status = BrowserMode ? body.GetProperty("name").GetString() switch { "Invalid" => 422, "Conflict" => 412, _ => 200 } : Status;
            if (status == 412) { Version++; item["version"] = Version; FailReload = BrowserMode; }
            if (status >= 400) return Json(new { field = "name", detail = "Check name" }, status);
            stored = System.Text.Json.Nodes.JsonNode.Parse(body.GetRawText())!.AsObject();
            stored["id"] = Id;
            stored["version"] = ++Version;
            stored["setupStatus"] = "Draft";
            stored["validation"] = item["validation"]!.DeepClone();
            var saved = Json(stored, status);
            saved.Headers.ETag = new($"\"{Version}\"");
            return saved;
        }
        throw new Exception("Unexpected request: " + path);
    }
    static HttpResponseMessage Json(object value, int status = 200) => new((HttpStatusCode)status) { Content = JsonContent.Create(value) };
}
