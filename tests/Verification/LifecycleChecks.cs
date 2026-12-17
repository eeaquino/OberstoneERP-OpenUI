using OpenUI.Inventory;
using OpenUI.Shared;
using System.Net;
using static OpenUI.Inventory.SetupAction;

sealed class LifecycleChecks : HttpMessageHandler
{
    static void Check(bool ok, string scenario) { if (!ok) throw new Exception(scenario); }
    Part current = new() { Id = Guid.NewGuid(), PartNumber = "A", Name = "Bearing", Version = 7, SetupStatus = "Active", LifecycleStatus = "OnHold" };
    readonly List<(string Action, string Body, string Key)> writes = [];
    int outcome = 200, reads;
    TaskCompletionSource? hold;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = $"/api/v1/inventory/parts/{current.Id}";
        HttpResponseMessage Tagged(Part part) {
            var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(part) };
            r.Headers.ETag = new($"\"{part.Version}\"");
            return r;
        }
        if (request.Method == HttpMethod.Get && request.RequestUri!.PathAndQuery == path) { reads++; return Tagged(current); }
        Check(request.Method == HttpMethod.Post && request.RequestUri!.PathAndQuery.StartsWith(path + "/") &&
            request.Content?.Headers.ContentType?.MediaType == "application/json" && request.Headers.IfMatch.Single().ToString() == $"\"{current.Version}\"", "Strong reviewed Part tag and JSON POST");
        var action = request.RequestUri!.PathAndQuery[(path.Length + 1)..];
        var key = request.Headers.GetValues("Idempotency-Key").Single();
        Check(!string.IsNullOrWhiteSpace(key) && key.Length <= 200, "Intent key");
        writes.Add((action, await request.Content!.ReadAsStringAsync(ct), key));
        if (hold != null) await hold.Task;
        if (outcome == 0) throw new HttpRequestException();
        if (outcome == 1) return Tagged(current with { Version = current.Version + 2, SetupStatus = "Archived" });
        if (outcome != 200) return new((HttpStatusCode)outcome) { Content = JsonContent.Create(new { field = "reason", code = "Blocked", detail = "Try again", correlationId = "trace-9" }) };
        current = current with { Version = current.Version + 1, SetupStatus = action switch {
            "deactivate" => "Inactive", "return-to-draft" => "Draft", "archive" => "Archived", _ => throw new Exception(action) } };
        return Tagged(current);
    }

    public static async Task RunAsync()
    {
        var f = new LifecycleChecks();
        using var http = new HttpClient(f) { BaseAddress = new("https://localhost/") };
        PartSetup Page(params string[] grants) => new(new ApiSession(http, new FixtureUser("fixture", grants)), f.current.Id);
        const string read = "Inventory.Items.Read", edit = "Inventory.Items.Edit", archive = "Inventory.Items.Archive", stop = "Inventory.Items.Deactivate";
        await Page(edit, archive, stop).ReloadAsync();
        Check(f.reads == 0, "Requires Read");
        var denied = Page(read, archive.ToLowerInvariant(), stop.ToLowerInvariant(), "Inventory.Items.Lifecycle", "Inventory.Items.Activate");
        await denied.ReloadAsync();
        Check(!denied.Can(Archive) && !denied.Can(Deactivate), "Exact grants only");
        var p = Page(read, edit, archive, stop);
        await p.ReloadAsync();
        Check(p.Can(Archive) && p.Can(Deactivate) && !p.Can(ReturnToDraft), "Active actions independent of operational status");
        foreach (var action in new[] { Archive, Deactivate }) {
            foreach (var reason in new[] { "   ", new string('a', 499) + "😀" }) {
                p.SetReason(action, reason);
                p.Review(action);
                Check(p.Confirming == null && p.Error != null, "Trim and count UTF-16");
            }
        }
        p.SetReason(Archive, " Retire ");
        p.Review(Archive);
        p.Cancel();
        await p.ConfirmAsync(Archive);
        p.SetReason(Deactivate, " Pause ");
        p.Review(Deactivate);
        await p.ConfirmAsync(Archive);
        Check(f.writes.Count == 0, "Cancel and cross-action cannot submit");
        f.hold = new();
        f.outcome = 0;
        var write = p.ConfirmAsync(Deactivate);
        var count = f.reads;
        await p.ReloadAsync();
        await p.ConfirmAsync(Deactivate);
        Check(p.Busy && f.reads == count && f.writes.Count == 1, "No overlaps");
        f.hold.SetResult();
        await write;
        Check(p.Error != null && p.Reason(Deactivate) == " Pause ", "Uncertain write retains edits");
        await p.ReloadAsync();
        f.outcome = 503;
        p.Review(Deactivate);
        await p.ConfirmAsync(Deactivate);
        Check(p.Locked && p.Error!.Contains("not confirmed") && p.Error.Contains("trace-9"), "Server failures are uncertain, not definitive refusals");
        await p.ReloadAsync();
        f.outcome = 422;
        p.Review(Deactivate);
        await p.ConfirmAsync(Deactivate);
        Check(f.writes[0] == f.writes[1] && f.writes[1] == f.writes[2] && f.writes[0].Body == "{\"reason\":\"Pause\"}" && p.Error!.Contains("trace-9"), "Retry exactly, show problem");
        f.outcome = 412;
        p.SetReason(Deactivate, "Temporary");
        p.Review(Deactivate);
        await p.ConfirmAsync(Deactivate);
        Check(!p.Can(Deactivate) && !p.Can(Archive) && p.Reason(Deactivate) == "Temporary", "Conflict locks both actions until reload");
        f.current = f.current with { Version = 8 };
        await p.ReloadAsync();
        f.outcome = 200;
        p.Review(Deactivate);
        await p.ConfirmAsync(Deactivate);
        await denied.ReloadAsync();
        Check(!denied.Can(ReturnToDraft) && p.Can(ReturnToDraft) && !p.Can(Deactivate) && p.Can(Archive), "Inactive needs Edit to return");
        p.Review(ReturnToDraft);
        await p.ConfirmAsync(ReturnToDraft);
        Check(f.writes.Last() is ("return-to-draft", "{}", _) && p.Saved is { SetupStatus: "Draft", Version: 10 } && !p.Can(ReturnToDraft) && p.Can(Archive), "Return only; no activation");
        f.outcome = 1;
        p.SetReason(Archive, " " + new string('z', 500));
        p.Review(Archive);
        await p.ConfirmAsync(Archive);
        Check(p.Error != null && p.Saved?.SetupStatus != "Archived", "Reject skipped version");
        await p.ReloadAsync();
        f.outcome = 200;
        p.SetReason(Archive, "Retire");
        p.Review(Archive);
        await p.ConfirmAsync(Archive);
        Check(f.writes.Last() is ("archive", "{\"reason\":\"Retire\"}", _) && !Enum.GetValues<SetupAction>().Any(p.Can) && p.Saved?.SetupStatus == "Archived", "Terminal archive");
        Check(f.writes.Skip(1).Select(x => x.Key).Distinct().Count() == 6, "New keys for changed intents");
        Console.WriteLine("PASS: lifecycle grants, reason limits, confirmation, retry, overlap, conflict, Draft return and terminal archive");
    }
}
