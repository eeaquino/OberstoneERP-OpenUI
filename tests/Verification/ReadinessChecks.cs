using OpenUI.Inventory;
using OpenUI.Shared;
using System.Net;

sealed class ReadinessChecks : HttpMessageHandler
{
    static void Check(bool ok, string scenario) { if (!ok) throw new Exception(scenario); }
    Part current = new() { Id = Guid.NewGuid(), PartNumber = "A", Name = "Bearing", Version = 7, SetupStatus = "Draft", Validation = new(true, []) };
    Part? validation;
    string? badTag;
    int outcome = 200, reads, checks;
    readonly List<string> keys = [];
    TaskCompletionSource? hold;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = $"/api/v1/inventory/parts/{current.Id}";
        HttpResponseMessage Detail() {
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(current) };
            result.Headers.TryAddWithoutValidation("ETag", badTag ?? $"\"{current.Version}\"");
            return result;
        }
        if (request.Method == HttpMethod.Get && request.RequestUri!.PathAndQuery == path) { reads++; return Detail(); }
        Check(request.Method == HttpMethod.Post && request.Content?.Headers.ContentType?.MediaType == "application/json" && await request.Content.ReadAsStringAsync(ct) == "{}", "Empty JSON POST");
        if (request.RequestUri!.PathAndQuery == path + "/validate")
        {
            checks++;
            Check(!request.Headers.Contains("If-Match") && !request.Headers.Contains("Idempotency-Key"), "No write headers on validate");
            if (hold != null) await hold.Task;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(validation ?? current) };
        }
        Check(request.RequestUri.PathAndQuery == path + "/activate" && request.Headers.IfMatch.Single().ToString() == $"\"{current.Version}\"", "Direct activation with reviewed strong tag");
        var key = request.Headers.GetValues("Idempotency-Key").Single();
        Check(!string.IsNullOrWhiteSpace(key) && key.Length <= 200, "Valid intent key");
        keys.Add(key);
        if (hold != null) await hold.Task;
        if (outcome == 0) throw new HttpRequestException();
        if (outcome == 412) current = current with { Version = 8 };
        if (outcome == 422) current = current with { Validation = new(false, [new("sites", "First"), new("sites", "Second")]) };
        if (outcome != 200) return new((HttpStatusCode)outcome) { Content = JsonContent.Create(new { detail = "Blocked", correlationId = "trace-77" }) };
        current = current with { SetupStatus = "Active", Version = current.Version + 1, Validation = new(false, [new("costing", "Recertify")]) };
        return Detail();
    }

    public static async Task RunAsync()
    {
        var f = new ReadinessChecks();
        using var http = new HttpClient(f) { BaseAddress = new("https://localhost/") };
        PartReview Review(params string[] grants) => new(new ApiSession(http, new FixtureUser("fixture", grants)), f.current.Id);
        const string read = "Inventory.Items.Read";
        var denied = Review("Inventory.Items.Activate");
        await denied.RefreshAsync();
        Check(f.reads == 0, "No reads without permission");
        var reader = Review(read, "inventory.items.activate");
        await reader.RefreshAsync();
        Check(reader.Saved != null && !reader.CanReview, "Case sensitive activation grant");
        var r = Review(read, "Inventory.Items.Activate");
        var draft = f.current;
        foreach (var status in new[] { "Inactive", "Active", "Archived" }) {
            f.current = draft with { SetupStatus = status };
            await r.RefreshAsync();
            Check(!r.CanReview, "Draft only");
        }
        f.current = draft;
        foreach (var tag in new[] { "W/\"7\"", "*", "7", "\"8\"", "\"7\", \"8\"" }) {
            f.badTag = tag;
            await r.RefreshAsync();
            Check(!r.CanReview, "Reject " + tag);
        }
        f.badTag = null;
        foreach (var stale in new[] { draft with { Id = Guid.NewGuid() }, draft with { Version = 9 }, draft with { SetupStatus = "Active" }, draft with { Validation = new(false, [new("sites", "Missing")]) } }) {
            f.validation = stale;
            await r.RefreshAsync();
            Check(!r.CanReview, "Validation must match and be ready");
        }
        f.validation = null;
        await r.RefreshAsync();
        await r.ConfirmAsync();
        Check(r.CanReview && f.keys.Count == 0, "Explicit review required");
        await r.ReviewAsync();
        Check(r.Confirming, "Ready for confirmation");
        r.Cancel();
        await r.ConfirmAsync();
        await r.ReviewAsync();
        f.badTag = "*";
        await r.RefreshAsync();
        await r.ConfirmAsync();
        Check(!r.Confirming && !r.CanReview && f.keys.Count == 0, "Cancel and failed refresh invalidate approval");
        f.badTag = null;
        f.hold = new();
        var refresh = r.RefreshAsync();
        var count = f.checks;
        await r.RefreshAsync();
        await r.ReviewAsync();
        Check(r.Busy && f.checks == count, "No overlapping checks");
        f.hold.SetResult();
        await refresh;
        f.hold = null;
        f.current = draft with { Version = 8 };
        await r.ReviewAsync();
        Check(!r.Confirming, "Review changed version again");
        f.current = draft;
        await r.RefreshAsync();
        foreach (int status in new[] { 0, 422, 412, 200 }) {
            f.outcome = status;
            await r.ReviewAsync();
            Check(r.Confirming, "Fresh confirmation required");
            f.hold = new();
            var submit = r.ConfirmAsync();
            var before = f.reads;
            await r.ConfirmAsync();
            await r.RefreshAsync();
            Check(r.Busy && before == f.reads, "No overlapping activation or refresh");
            f.hold.SetResult();
            await submit;
            f.hold = null;
            Check(!r.Confirming && f.reads > before, "Reconcile and invalidate confirmation");
            if (status == 422) {
                Check(r.Saved?.Validation.Issues.Length == 2 && !r.CanReview && r.Error?.Contains("trace-77") == true, "Show all refreshed issues and support ID");
                f.current = draft;
                await r.RefreshAsync();
            }
            if (status == 412) Check(r.Saved?.Version == 8 && r.Error != null, "Conflict reload");
        }
        Check(f.keys.Count == 4 && f.keys[0] == f.keys[1] && f.keys.Distinct().Count() == 3, "Retry same intent only");
        Check(r.Saved is { SetupStatus: "Active", Version: 9, Validation.IsReady: false } && !r.CanReview, "Active with new issues");
        Console.WriteLine("PASS: saved readiness, permissions, stale reviews, cancel, overlaps, retry, 422/412 reconciliation and Active with issues");
    }
}
