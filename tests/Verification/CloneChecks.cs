using System.Net;
using OpenUI.Inventory;
using OpenUI.Shared;

sealed class CloneChecks : HttpMessageHandler
{
    static void Check(bool ok, string scenario) { if (!ok) throw new Exception(scenario); }
    Part source = new() { Id = Guid.NewGuid(), Version = 7, PartNumber = "BR-20", Name = "Bearing", SetupStatus = "Archived", LifecycleStatus = "Inactive" };
    readonly Guid created = Guid.NewGuid();
    readonly List<(string Body, string Key, string Tag, string Type)> posts = [];
    TaskCompletionSource? hold;
    int reads;
    string outcome = "timeout";
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = $"/api/v1/inventory/parts/{source.Id}";
        if (request.Method == HttpMethod.Get && request.RequestUri!.PathAndQuery == path)
        {
            reads++;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(source) };
            response.Headers.ETag = new($"\"{source.Version}\"", outcome == "weak");
            return response;
        }
        Check(request.Method == HttpMethod.Post && request.RequestUri!.PathAndQuery == path + "/clone", "Clone route");
        posts.Add((await request.Content!.ReadAsStringAsync(ct), request.Headers.GetValues("Idempotency-Key").Single(),
            request.Headers.IfMatch.Single().ToString(), request.Content.Headers.ContentType!.ToString()));
        if (hold != null) await hold.Task;
        if (outcome == "timeout") throw new TaskCanceledException();
        if (int.TryParse(outcome, out var status)) return new((HttpStatusCode)status) { Content = JsonContent.Create(new {
            field = "partNumber", code = "DuplicatePartNumber", detail = "Reserved", correlationId = "trace-8" }) };
        var result = source with { Id = outcome == "same" ? source.Id : created, Version = outcome == "version" ? 2 : 1,
            PartNumber = outcome == "wrong" ? "OTHER" : "BR  21", SetupStatus = outcome == "active" ? "Active" : "Draft", LifecycleStatus = "Active" };
        var r = new HttpResponseMessage(outcome == "ok" ? HttpStatusCode.OK : HttpStatusCode.Created) { Content = JsonContent.Create(result) };
        r.Headers.ETag = new("\"1\"", outcome == "tag");
        r.Headers.Location = new((outcome == "external" ? "https://example.invalid" : "") + $"/api/v1/inventory/parts/{result.Id}", UriKind.RelativeOrAbsolute);
        r.Headers.Add("Idempotent-Replay", "true");
        return r;
    }

    public static async Task RunAsync()
    {
        var f = new CloneChecks();
        using var http = new HttpClient(f) { BaseAddress = new("https://localhost/") };
        PartCloneDraft Page(params string[] grants) => new(new ApiSession(http, new FixtureUser("fixture", grants)), f.source.Id);
        const string read = "Inventory.Items.Read", clone = "Inventory.Items.Clone", number = " br  21 ";
        await Page(clone).ReloadAsync();
        await Page(read, clone.ToLowerInvariant(), "Inventory.Items.Revision.Clone", "Inventory.Items.Create", "Inventory.Items.Edit").ReloadAsync();
        Check(f.reads == 0, "Clone requires both exact grants");
        var page = Page(read, clone);
        f.outcome = "weak";
        await page.ReloadAsync();
        Check(page.Source == null && page.Error != null, "Reject weak source tag");
        f.outcome = "422";
        await page.ReloadAsync();
        Check(page.Source?.SetupStatus == "Archived", "Archived template allowed");
        foreach (var invalid in new[] { "  ", " br-20 ", new string('a', 49) + "😀" })
        {
            page.Code = invalid;
            page.Review();
            Check(!page.Confirming && page.NumberError, "New number validation");
        }
        page.Code = number;
        page.Review();
        page.Cancel();
        await page.ConfirmAsync();
        Check(f.posts.Count == 0, "Cancel cannot clone");
        page.Review();
        await page.ConfirmAsync();
        Check(page.Code == number && page.NumberError && page.Error!.Contains("trace-8") && page.Error.Contains("Reserved"), "Map partNumber and retain input");
        f.outcome = "412";
        page.Review();
        await page.ConfirmAsync();
        page.Review();
        await page.ConfirmAsync();
        Check(f.posts.Count == 2 && !page.Confirming && page.Code == number && page.Source == null, "Conflict requires reload");
        f.source = f.source with { Version = 8 };
        await page.ReloadAsync();
        page.Review();
        f.hold = new();
        f.outcome = "timeout";
        var first = page.ConfirmAsync();
        await page.ConfirmAsync();
        await page.ReloadAsync();
        Check(page.Busy && f.posts.Count == 3 && f.posts.DistinctBy(x => x.Key).Count() == 3, "One in flight, distinct intents");
        f.hold.SetResult();
        await first;
        page.Code = "different";
        await page.ReloadAsync();
        Check(page.Uncertain && page.Code == number && f.reads == 3, "Freeze uncertain intent");
        foreach (var bad in new[] { "500", "403", "same", "version", "active", "wrong", "ok", "tag", "external" })
        {
            f.outcome = bad;
            Check(await page.RetryAsync() == null && page.Uncertain, "Reject receipt: " + bad);
        }
        f.outcome = "success";
        Check(await page.RetryAsync() == f.created && !page.Uncertain, "Valid replay opens new unready Draft");
        var post = f.posts.Skip(2).Distinct().Single();
        Check(post.Body == "{\"code\":\" br  21 \"}" && post.Tag == "\"8\"" && Guid.TryParse(post.Key, out _) && post.Type.StartsWith("application/json"), "Exact retry");
        var stale = Page("*");
        await stale.ReloadAsync();
        stale.Code = number;
        stale.Review();
        f.hold = new();
        var pending = stale.ConfirmAsync();
        stale.Dispose();
        f.hold.SetResult();
        Check(await pending == null, "Late receipt cannot navigate after route change");
        Console.WriteLine("PASS: Part clone grants, Archived review, validation, overlap, 412, exact retries, receipt and route guards");
    }
}
