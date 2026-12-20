# OpenUI · Part master

Standalone .NET 11 Blazor client. Open `/parts` to search or `/parts/{id}` to review a saved record without JavaScript. `/parts/new` and `/parts/{id}/edit` need a live Interactive Server connection. No custom host API routes, database, private packages or sibling checkouts are required.

`/part-groups` supports paged search and hierarchy browsing. `/part-groups/{id}` shows direct children and a paged preview of parts in the subtree (up to 1,000 groups). Both pages work without JavaScript and require `Inventory.Items.Read`. Interactive `/part-groups/new`, `/part-groups/{id}/edit` and `/part-groups/{id}/archive` additionally require the respective group grants below. Only leaves can move. Edits preserve inactive status unless you choose reactivation. Archive requires a reason and affects only the selected group, not its children or parts.

`/product-families` supports paged search by code or name and an Include inactive filter. This flat list and `/product-families/{id}` work without JavaScript and require `Inventory.Items.Read`. Interactive `/product-families/new`, `/product-families/{id}/edit` and `/product-families/{id}/archive` additionally require the respective Families grants below. You can create an inactive family or explicitly reactivate one while editing. To deactivate, archive with a nonblank reason (up to 500 trimmed characters). The API validates the reason but does not store archive history.

From Part detail, open `/parts/{partId}/revisions` with `Inventory.Items.Read`. Search by code, choose a date for the currently released default, select two revisions across pages to compare changed fields, or open a revision for its transition history. Reads work without JavaScript. Interactive writes require Read plus the exact action grant below. Edit only drafts; clone to start a new draft. Release requires a start date and API readiness checks. End dates are exclusive. Obsoleting removes a revision from effective lookup even for earlier dates. Draft deletion requires confirmation and cannot be undone. Retry an uncertain write unchanged in the same editor to reuse its key; after a conflict copy your entries before discarding and reloading.

From Part detail, `/parts/{partId}/sites` and its assignment details work without JavaScript with `Inventory.Items.Read`. Include inactive assignments to find reserved sites. Interactive new requires Read plus `Inventory.Items.Policies.Assign`; editing, disabling or reactivating requires Read plus `Inventory.Items.Policies.Edit`. Catalog searches and saved labels require the separate grants below. Blank lead time inherits from the part; zero overrides it. Every write sends an Active part back to Draft. Recheck readiness before activation. Retry an uncertain save unchanged in the same editor; after a stale version copy your changes before discarding and reloading.

From Part detail, `/parts/{partId}/warehouses` and `/{assignmentId}` beneath it work without JavaScript with `Inventory.Items.Read`. Include inactive to find reserved warehouses. Stock parts only: interactive `/new` requires Read plus `Inventory.Items.Policies.Assign`; `/{assignmentId}/edit` requires Read plus `Inventory.Items.Policies.Edit`, including disable/reactivate. Choose a Part Site assignment first, not its catalog site. Warehouse and bin searches and saved catalog labels use `inventory.warehouses.read` and `inventory.bins.read`. Continue to Next even if role filtering leaves a page empty. Unavailable saved IDs are retained until cleared or replaced. Site changes clear the warehouse and all bins; warehouse changes clear all bins.

Edit stored quantities only: blank follows the site, zero overrides it. Business flags and lead time are read-only. Bins and strategies do not inherit; putaway `None` is distinct from blank. Save returns an Active part to Draft. Review both assignment and parent readiness after save. Retry uncertain saves unchanged in the same editor to reuse the exact payload and key. Create uses the part ETag; edit uses the assignment ETag. On version conflict copy changes before discarding and reloading.

Open **Part readiness** from Part detail (`/parts/{id}/readiness`, Interactive Server). Save edits first. `Inventory.Items.Read` allows refreshing the saved Part and checking all issues. Follow the available setup links, then refresh after corrections. With `Inventory.Items.Activate`, review a ready Draft, check the company and version, then confirm direct activation or cancel. Only Draft parts can be activated here; activation never runs automatically.

Open **Part lifecycle** from detail (`/parts/{id}/lifecycle`, Interactive Server). All actions require `Inventory.Items.Read` and explicit confirmation for the displayed company, Part and version. Deactivate an Active part with `Inventory.Items.Deactivate`. To reactivate an Inactive part, use **Return to Draft** with `Inventory.Items.Edit` (no reason). Finance cannot refresh Inactive parts. Obtain fresh Finance and applicable costing evidence for the returned Draft version, then open Part readiness, refresh and confirm activation separately.

With `Inventory.Items.Archive`, archive a Draft, Active or Inactive part directly. This is irreversible and reserves the number. Deactivation and archive require a reason (1–500 UTF-16 code units after trimming); it is validated but not recorded. Setup actions do not change operational lifecycle. After a conflict or uncertain outcome, use **Reload Part**, review the current status and confirm again only if necessary. In the same page and circuit, an unchanged uncertain request reuses its key; changed actions, payloads or versions use new keys.

After a conflict or failed check, review the latest saved version again. If the outcome is uncertain, stay on this page and check the status before retrying; the same version reuses its key in this circuit. Active is independent of readiness: new versions may need fresh accounting or costing evidence. Do not activate again to clear issues.

## Clone a Part

Choose **Clone part** on Part detail (`/parts/{id}/clone`, Interactive Server). This requires both `Inventory.Items.Read` and `Inventory.Items.Clone` (case-sensitive), or `*`. Create, Edit and Revision.Clone are not substitutes. Any saved Part in scope, including Archived or unready Parts, can be a template. Review the company, source ID and version, enter a unique number (1–50 UTF-16 units after trimming, saved in invariant uppercase), review and confirm. Archived and deleted numbers remain reserved.

The source is unchanged. The new Draft copies descriptive, classification, unit, tracking, ordering and trade settings, not related records, GL assignments or prices. Review costs and readiness separately before activation. On success the UI opens fresh detail by new ID, not the receipt or its Location. After a stale version, reload the source and review again; the number is retained. After uncertain results, retry the exact request in the same editor. Leaving or disconnecting loses the in-memory key; reconcile in Parts before starting another intent.

For a disposable browser check run `dotnet run --project tests/Verification -c Release -- --serve --clone`. Open the sample archived Part, try `RESERVED` for a number error, then confirm another number. The detail must show Current bearing, version 2 (the receipt is version 1).

## Local development (PowerShell)

Use the .NET 11 SDK and trusted localhost HTTPS certificates for both processes. Start a separate v1 API with a local development identity. Set `Api:DevelopmentKey` in this project's .NET user secrets (Manage User Secrets) to that identity's key; never put it in this checkout. Configure only the UI permission hints that match the development identity. The API independently checks every operation.

```powershell
dotnet restore tests/Verification --source https://api.nuget.org/v3/index.json
$env:ASPNETCORE_ENVIRONMENT='Development'
$env:Api__Origin='https://localhost:7040' # replace with the actual API origin
$env:Api__Permissions__0='Inventory.Items.Read'
$env:Api__Permissions__1='Inventory.Items.Create'
$env:Api__Permissions__2='Inventory.Items.Edit'
$env:Api__Permissions__3='Inventory.Items.Groups.Create'
$env:Api__Permissions__4='Inventory.Items.Groups.Edit'
$env:Api__Permissions__5='Inventory.Items.Groups.Archive'
$env:Api__Permissions__6='Inventory.Items.Families.Create'
$env:Api__Permissions__7='Inventory.Items.Families.Edit'
$env:Api__Permissions__8='Inventory.Items.Families.Archive'
$env:Api__Permissions__9='Inventory.Items.Revision.Create'
$env:Api__Permissions__10='Inventory.Items.Revision.Edit'
$env:Api__Permissions__11='Inventory.Items.Revision.Clone'
$env:Api__Permissions__12='Inventory.Items.Revision.Submit'
$env:Api__Permissions__13='Inventory.Items.Revision.Approve'
$env:Api__Permissions__14='Inventory.Items.Revision.Reject'
$env:Api__Permissions__15='Inventory.Items.Revision.ReturnToDraft'
$env:Api__Permissions__16='Inventory.Items.Revision.Release'
$env:Api__Permissions__17='Inventory.Items.Revision.Obsolete'
$env:Api__Permissions__18='Inventory.Items.Revision.Delete'
$env:Api__Permissions__19='Inventory.Items.Policies.Assign'
$env:Api__Permissions__20='Inventory.Items.Policies.Edit'
$env:Api__Permissions__21='scope.sites.read'
$env:Api__Permissions__22='inventory.warehouses.read'
$env:Api__Permissions__23='inventory.bins.read'
$env:Api__Permissions__24='Inventory.Items.Activate'
$env:Api__Permissions__25='Inventory.Items.Deactivate'
$env:Api__Permissions__26='Inventory.Items.Archive'
$env:Api__Permissions__27='Inventory.Items.Clone'
$env:Api__Permissions__28='Inventory.Items.Barcodes.Create'
$env:Api__Permissions__29='Inventory.Items.Barcodes.Edit'
$env:Api__Permissions__30='inventory.uoms.read'
dotnet run --project src/OpenUI --no-launch-profile --urls https://localhost:7240
```

Browse to https://localhost:7240/parts. Unit options also require `inventory.uoms.read` at the API. Without create/edit grants those actions are hidden. Local mode uses one identity for this workstation only; do not proxy, tunnel or share it. The development key requires a loopback origin and loopback client and is ignored outside Development.

## Part barcodes

On Parts, scan or type a complete code and press Enter. The scanner preserves case and leading zeros and opens the saved Part overview with eligibility. This GET lookup does not post a transaction. The scan is in the page URL; configure appropriate request-log redaction.

From a saved Part, open Part barcodes to search and page through active and inactive codes. Read requires `Inventory.Items.Read`. Interactive creation and editing additionally require the respective barcode grants above. Toggle Active to deactivate or reactivate. Archived parents are read-only. Inactive codes stay reserved. Unit lookup requires `inventory.uoms.read`. Changes advance the parent version without changing setup status; selection may pause until readiness catches up. Retry an uncertain write unchanged in the same editor, even after a denied replay. If disconnected, reconcile the records before starting another write. Copy changes before discarding and reloading a conflict.

## Hosted authentication

Set `Api__Origin` to a trusted HTTPS origin (no path or credentials), `Authentication__Authority` to the HTTPS issuer and `Authentication__Audience` to the API audience. Deploy behind an authenticated same-origin gateway that handles sign-in, strips incoming authorization headers and injects a short-lived **per-user** bearer token server-side on every upstream request, including SignalR negotiation, WebSocket upgrades and reconnects. Preserve the public Host and use HTTPS to the app. Restrict direct access to the host. This app does not issue tokens or provide a login page. No bearer is placed in the page, browser storage or URL. Configure log redaction at the gateway. The issuer must supply GUID `tenant_id`, `company_id`, `user_id` and individual `permission` claims. The API receives the original validated bearer, not scope headers. The API client rejects off-origin requests before adding credentials and disables redirects and cookies.

Hosted editors require WebSockets. Each socket owns a fresh circuit: reconnect and resume are rejected before Blazor can transfer the previous editor, even for the same user. A disconnect or token expiry can therefore lose unsaved edits. Sign in again if necessary and reload. Ordinary API save errors do not disconnect the editor. The gateway must close existing sockets on sign-out or account changes and prevent shared caching; a token on an open socket cannot reflect a change made elsewhere. Keep issuer and server clocks synchronized (no expiry grace period).

## Verification

Mobile lifecycle smoke: run `dotnet run --project tests/Verification -c Release -- --serve --lifecycle`, then `node tests/Verification/group-search.mjs PORT "C:/Program Files/Google/Chrome/Application/chrome.exe" --lifecycle` with the fresh fixture port. At 375px this deactivates the sample, follows the Inactive guidance, returns to Draft, refreshes readiness, confirms activation separately and finally archives the sample. Stop the fixture after use.

Mobile readiness smoke: run `dotnet run --project tests/Verification -c Release -- --serve --readiness`, then `node tests/Verification/group-search.mjs PORT "C:/Program Files/Google/Chrome/Application/chrome.exe" --readiness` with that fresh fixture's port. At 375px the sample Draft initially has five issues. Refresh simulates corrected dependencies; review, cancel, review again and confirm. The Active version needs fresh costing evidence.

Warehouse retry regression (fresh `--serve` fixture): open the sample part → Part warehouses → Assign warehouse. Enter 7 for Minimum stock. Select RETRY, then double-click Retry site after the simulated failure. Once SECONDARY appears, switch to NORTH. MAIN must remain visible after two seconds; the fixture should log only two Retry Works detail attempts. Choose Next sites, then Retry site page 2 after the simulated outage. SOUTH must appear without losing the NORTH selection, MAIN options or minimum of 7.

Optional keyboard regression: with the disposable `--serve` fixture running, use `node tests/Verification/group-search.mjs PORT` (Node 22+, trusted localhost certificate; optionally append the Chrome executable path). It tests Enter in parent search, a malformed response, retry and an explicit save. Use only the fixture port; the test changes fixture data.

```powershell
dotnet build src/OpenUI -c Release
dotnet run --project tests/Verification -c Release
```

The executable runs disposable in-memory API fixtures and loopback HTTPS page checks using a localhost development certificate. It does not call a real API. Add `-- --serve` to keep the fixture running, open the printed port on localhost and edit the sample bearing. Set Name to `Invalid` for a validation error or `Conflict` for a version conflict. The first conflict reload simulates a temporary service outage; retry to load the new version. Other names exercise successful saving. Copy unsaved work before explicitly discarding and reloading; local drafts and retry keys last only for the editor circuit. The API owns validation, activation readiness and concurrency. A save may succeed with unresolved external references.
