using System.Net;
using Microsoft.AspNetCore.WebUtilities;
using System.Text.Json.Nodes;
using OpenUI.Inventory;
using OpenUI.Shared;

sealed partial class Fixture
{
    readonly Guid barcodeId = Guid.NewGuid();
    const string Scan = "001a+B&#/";
    HttpResponseMessage BarcodeRead(HttpRequestMessage request, JsonObject item)
    {
        var uri = request.RequestUri!;
        var query = QueryHelpers.ParseQuery(uri.Query);
        var row = new { id = barcodeId, version = 3, partId = Id,
            value = new { barcode = Scan, barcodeType = "Code128", isActive = true, isPrimary = true, quantity = 4, description = "Box" },
            validation = new { isReady = true, issues = Array.Empty<object>() }, evidence = Array.Empty<object>() };
        if (request.Method != HttpMethod.Get) throw new Exception("Read must not post");
        if (uri.AbsolutePath.EndsWith("/by-barcode"))
        {
            item["name"] = "Roller bearing snapshot";
            return query["barcode"] == Scan ? Json(new { part = item, barcode = row, isSelectable = false }) : new(HttpStatusCode.NotFound);
        }
        if (uri.AbsolutePath.EndsWith($"/{barcodeId}"))
        {
            var detail = Json(row);
            detail.Headers.ETag = new("\"3\"");
            return detail;
        }
        if (query["includeInactive"] != "true") throw new Exception("Missing inactive rows");
        return Json(new { items = new[] { row }, page = int.Parse(query["page"].Single()!), pageSize = 25, hasMore = true });
    }

    public async Task CheckBarcodesAsync(HttpClient browser, string detail)
    {
        static void Assert(bool ok, string scenario) { if (!ok) throw new Exception(scenario); }
        string path = $"parts/{Id}/barcodes";
        Assert(detail.Contains($"href=\"/{path}\""), "Part detail must link to barcode management");
        var html = await browser.GetStringAsync($"{path}?page=2&saved={barcodeId}");
        Assert(html.Contains("Box") && html.Contains("page=3") && html.Contains($"/{barcodeId}/edit") && html.Contains($"/{path}/new") && html.Contains("Version 7"), "Paged maintenance and fresh saved detail");
        Assert((await browser.GetStringAsync("parts")).Contains("name=\"barcode\""), "Separate scanner on Parts");
        var match = await browser.GetStringAsync("parts?barcode=" + Uri.EscapeDataString(" " + Scan + " "));
        Assert(match.Contains("Not selectable") && match.Contains("Roller bearing snapshot") && match.Contains("Part overview") && match.Contains("Box"), "Exact scan opens matching snapshot with eligibility");
        Assert((await browser.GetStringAsync("parts?barcode=001a")).Contains("No active barcode"), "No partial matches");
        foreach (var route in new[] { path + "/new", $"{path}/{barcodeId}/edit" })
        {
            var editor = await browser.GetStringAsync(route);
            Assert(editor.Contains("<!--Blazor:") && editor.Contains("barcode") && !editor.Contains(Secret), "Interactive barcode editor");
        }
        await BarcodeWrites.RunAsync();
    }
}

sealed class BarcodeWrites : HttpMessageHandler
{
    readonly Guid part = Guid.NewGuid(), id = Guid.NewGuid(), unit = Guid.NewGuid();
    readonly List<(string Method, string Url, string Payload, string Key, string Tag, string Type)> writes = [];
    string outcome = "timeout";
    bool archived, weak, denyUnits;
    int reads;
    TaskCompletionSource? hold;
    static void Assert(bool ok, string name) { if (!ok) throw new Exception(name); }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        var root = $"/api/v1/inventory/parts/{part}";
        HttpResponseMessage Ok(object body, int? version = null)
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
            if (version != null) r.Headers.ETag = new($"\"{version}\"", weak && path.EndsWith(id.ToString()));
            return r;
        }
        BarcodeRow Row(long version, BarcodeValue value) => new(id, version, part, value, new(true, []), []);
        if (request.Method == HttpMethod.Get)
        {
            reads++;
            if (path == root) return Ok(new Part { Id = part, Version = 8, PartNumber = "BR", SetupStatus = archived ? "Archived" : "Active", SerialTracking = "SerialAtReceipt" }, 8);
            if (path == root + "/barcodes/" + id) return Ok(Row(3, new("001a", "QRCode", 1, unit, true, true, null)), 3);
            if (path == "/api/v1/inventory/parts/metadata") return Ok(new { barcodeTypes = new[] { "Code128", "QRCode" } });
            if (path == "/api/v1/uoms/options") return denyUnits ? new(HttpStatusCode.Forbidden) : Ok(new Results<Choice>([new(unit, "EA", "Each", true, true, true)], 1, 25, false));
            throw new Exception(path);
        }
        writes.Add((request.Method.Method, path, await request.Content!.ReadAsStringAsync(ct), request.Headers.GetValues("Idempotency-Key").Single(), request.Headers.IfMatch.Single().ToString(), request.Content.Headers.ContentType!.ToString()));
        if (hold != null) await hold.Task;
        if (outcome == "timeout") throw new TaskCanceledException();
        if (int.TryParse(outcome, out var status)) return new((HttpStatusCode)status) { Content = JsonContent.Create(new { field = "isPrimary", code = "DuplicatePrimary", detail = "Only one primary", correlationId = "trace-1" }) };
        bool post = request.Method == HttpMethod.Post;
        int v = post ? 1 : 4;
        var value = await request.Content.ReadFromJsonAsync<BarcodeValue>(ct);
        var result = Ok(Row(v, value! with { Description = null }), v);
        if (post) { result.StatusCode = HttpStatusCode.Created; result.Headers.Location = new(root + "/barcodes/" + id, UriKind.Relative); }
        if (outcome == "weak") result.Headers.ETag = new("\"1\"", true);
        return result;
    }

    public static async Task RunAsync()
    {
        var f = new BarcodeWrites();
        using var http = new HttpClient(f) { BaseAddress = new("https://localhost/") };
        BarcodeDraft Draft(Guid? id, params string[] grants) => new(new ApiSession(http, new FixtureUser("key", grants)), f.part, id);
        const string read = "Inventory.Items.Read", create = "Inventory.Items.Barcodes.Create", edit = "Inventory.Items.Barcodes.Edit";
        await Draft(null, create).ReloadAsync();
        await Draft(f.id, read, create, edit.ToLowerInvariant()).ReloadAsync();
        Assert(f.reads == 0, "Exact barcode grants");
        f.archived = true;
        var page = Draft(null, read, create, "inventory.uoms.read");
        await page.ReloadAsync();
        Assert(!page.CanEdit, "Archive is read-only");
        f.archived = false;
        await page.ReloadAsync();
        page.Code = " 001a "; page.Primary = true; page.Unit = f.unit;
        Assert(page.Units?.Items.Single().Id == f.unit, "UOM lookup");
        f.denyUnits = true;
        await page.SearchAsync(1);
        Assert(page.Units == null && page.UnitError != null && page.Unit == f.unit, "Forbidden lookup must discard old options but not selected ID");
        f.denyUnits = false;
        await page.SearchAsync(1);
        foreach (var invalid in new[] { "1.1", "-1", "0", "1,000", "1.00001", "abc" })
        {
            page.Quantity = invalid;
            page.Review();
            Assert(!page.Confirming && page.Field == "quantity", "Invalid quantity " + invalid);
        }
        page.Quantity = "4";
        page.Review();
        f.outcome = "422";
        await page.ConfirmAsync();
        Assert(page.Field == "isPrimary" && page.Error!.Contains("trace-1") && page.Code == " 001a ", "422 retains fields");
        page.Primary = false;
        page.Review();
        f.outcome = "timeout";
        f.hold = new();
        var first = page.ConfirmAsync();
        await page.ConfirmAsync();
        Assert(f.writes.Count == 2 && page.Busy, "One submission in flight");
        f.hold.SetResult();
        await first;
        await page.ReloadAsync();
        foreach (var failure in new[] { "400", "428", "401", "403", "500", "weak" })
        {
            f.outcome = failure;
            var count = f.writes.Count;
            Assert(await page.RetryAsync() == null && page.Uncertain && f.writes.Count == count + 1, "Retain retryable original intent after " + failure);
        }
        f.outcome = "success";
        Assert(await page.RetryAsync() == f.id, "Create replay");
        var post = f.writes.Skip(1).Distinct().Single();
        var body = JsonNode.Parse(post.Payload)!.AsObject();
        Assert(post.Method == "POST" && post.Url == $"/api/v1/inventory/parts/{f.part}/barcodes" && post.Tag == "\"8\"" && post.Key != f.writes[0].Key && Guid.TryParse(post.Key, out _) && post.Type.StartsWith("application/json") && body.Count == 7 && body["barcode"]!.ToString() == "001a" && body["uomId"]!.GetValue<Guid>() == f.unit && body["quantity"]!.GetValue<int>() == 4, "Parent tag and full exact request");
        var update = Draft(f.id, read, edit);
        f.weak = true;
        await update.ReloadAsync();
        Assert(!update.CanEdit, "Weak child tag");
        f.weak = false;
        await update.ReloadAsync();
        update.Description = " ";
        update.Review();
        Assert(!update.Confirming, "Blank description equivalent to null");
        update.Active = false;
        update.Review();
        f.outcome = "412";
        await update.ConfirmAsync();
        update.Review();
        Assert(!update.Confirming && !update.CanEdit && update.Code == "001a", "Conflict requires explicit refresh");
        await update.ReloadAsync();
        update.Active = false;
        update.Review();
        f.outcome = "success";
        Assert(await update.ConfirmAsync() == f.id, "Deactivate");
        var put = f.writes.Last();
        Assert(put.Method == "PUT" && put.Tag == "\"3\"" && put.Url == post.Url + "/" + f.id && put.Payload.Contains("\"isActive\":false") && put.Payload.Contains(f.unit.ToString()), "Child tag and retained unavailable UOM");
        Console.WriteLine("PASS: barcode scanner, paged maintenance, editor grants, validation, child/parent tags, 412, 422 and frozen retries across auth failures");
    }
}
