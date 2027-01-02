<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Interface DB Designer

Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

**License.** [InterfaceDB Source-Available License 1.0](https://github.com/ToolMaker/InterfaceDB/blob/main/LICENSE). Each graphical app using the database must display “Powered by InterfaceDB” once on its landing page. This also covers RadixForge included through InterfaceDB. Keep credit out of agent messages and API results. Headless tools need no new UI. Managed database services require separate written permission. See section 2A for reverse engineering restrictions and sections 5–9 before use for data loss risks, limits on liability and the business indemnity. [Licensing guide](https://github.com/ToolMaker/InterfaceDB/blob/main/documentation/licensing.md).

Interface DB Designer is a .NET 10 MAUI Blazor Hybrid app. Start with **Open folder** to inspect a local C# application or **New interface** to design a contract. A folder works without a Visual Studio solution, a Designer project file or a database connection. C# is the only source language in this preview.

**Explore the sample** and **Connect to a workspace** open a separate, read-only viewer. The connected viewer still uses the `InterfaceDB.Tools.Designer.Workspace` APIs, project names and host registrations. Its Razor components can also run in an existing Blazor Hybrid app. The standalone Designer is separate from the published database packages.

The Designer start page and workspace viewer link to the original project.
The app carries the distribution credits and license texts with its assets. When embedding the viewer,
place the credit on the host application's landing page. If you control only the embedded
view, use its start screen. One placement per application is sufficient. The viewer leaves contract source, data and API responses unchanged.

## Run the app

Open `apps/InterfaceDB.Studio.slnx` with the .NET MAUI workload and set `InterfaceDB.Studio.Maui` as the startup project. Alternatively, run the Windows app from the repository root.

```powershell
dotnet run --project apps/InterfaceDB.Studio.Maui -c Release -f net10.0-windows10.0.19041.0
```

On Windows, `--architecture` opens the folder chooser for the namespace explorer. Add `--source` to scan a specific folder, project or solution at startup. Quote the entire argument if the path contains spaces.

```powershell
dotnet run --project apps/InterfaceDB.Studio.Maui -c Release -f net10.0-windows10.0.19041.0 -- "--source=C:\Projects\Shop"
dotnet run --project apps/InterfaceDB.Studio.Maui -c Release -f net10.0-windows10.0.19041.0 -- --architecture
dotnet run --project apps/InterfaceDB.Studio.Maui -c Release -f net10.0-windows10.0.19041.0 -- "--source=C:\Projects\Shop" --architecture
```

Build an Android APK with the Android SDK and MAUI workload installed.

```powershell
dotnet build apps/InterfaceDB.Studio.Maui -c Release -f net10.0-android -p:AndroidPackageFormats=apk
```

## Open a C# folder

1. On Windows, choose **Open folder** and select the smallest directory containing the projects you want to review. Alternatively, choose **Open solution or project** for a `.sln`, `.slnx` or `.csproj`. You can also paste a path that the app has permission to read. Platforms without the Windows pickers use the path field.
2. Follow the scan progress or cancel. **Stored** lists interfaces marked with `StorageScope` or deriving from `IStoredContract<T>`. Choose **All** to include the rest. A solution in the top folder gets priority for the first selection. Use the solution and project filters to narrow a folder scan without rereading the files.
3. Press **Ctrl+K** to search for an interface, property, type or file. Press Enter to select the first match. Select a property in **Design** for its declaration, index information and source location. Select a related interface to follow the link. Use the back and forward buttons to retrace your steps. **Fit diagram to view** shows an overview of a large contract. Click the zoom percentage to return to 100%.
4. **C# source** shows the declaration with the original line numbers. Switch files for partial interfaces. **View declaration** in the inspector follows an inherited property to its original interface. **Compare** starts with a previous version when available. Pick another interface or reverse the comparison to inspect changes to attributes, base interfaces, members and properties.
5. **Scan details** in the footer lists solutions and any read or syntax issues. Use **Rescan** after changes on disk. The app keeps the selected interface and filters when possible. **Open** returns to the home screen. Up to six recent paths are kept in local preferences. Remove a path with the adjacent close button.

The scanner parses C# locally with Roslyn. It reads solution membership and associates files with their nearest project directory. It skips hidden directories, links, common build and dependency folders, generated sources and files over 2 MiB. Select a smaller folder if the scope exceeds 12,000 C# files or 96 MiB of source. A solution only includes projects under its directory. Select a common parent folder to include sibling projects.

When you open a checkout folder, Designer also skips literal top-level folder entries such as `/Archive/` in its local `.git/info/exclude`. The scan notes list skipped folders. Open a skipped folder directly to inspect it. Wildcards are ignored and any negation disables these exclusions. This rule only applies to folder scans. File-based C# directives are parsed without executing them.

The scan does not evaluate MSBuild, restore packages, execute the selected application, load application assemblies or query stored records. Conditional compilation, linked files, custom project rules, external types and generated code can change the compiled model. Repository calls and index modes are inferred from declarations. Use the connected viewer to verify what the running host actually exposes.

## Explore the architecture

On the home screen choose **Architecture**, then **Choose folder**. You can also paste a local path and select **Generate roots**, or switch to **Architecture** from an open design. The source bar shows the exact path. **Change folder** starts a fresh scan and clears previous branches and filters. Canceling the picker leaves the current review intact.

**Namespaces** groups C# declarations in the chosen folder and its subfolders by the first segment of each namespace. For example, `Shop.Orders` and `Shop.Billing.Payments` share the `Shop` root. A parent folder can contain several projects with distinct roots. Recent paths, directory names and `using` directives never add roots. Each card lists the top-level folders where that root occurs. Hover over the folders for example files relative to the source folder. **Global namespace** groups declarations outside named namespaces and files with top-level statements. The root count covers named roots only.

### Choose namespaces

1. Open a **name** to see its immediate children and the declarations directly at that level. Select **Roots** or a name in the path to move up. **Ctrl+K** searches namespace paths across the tree. Browsing leaves the checkboxes alone.
2. Check a **branch** to include that namespace and every descendant. You can combine branches from different roots. A minus sign means part of the branch is checked. Uncheck a child to exclude it. **Include this level** changes only the current namespace and leaves its children alone.
3. The first check starts the map. A single namespace shows its types. With several namespaces, each card represents one namespace. The number on the card counts interfaces. Check **Group by selected branch** to combine descendants under their selected parent for a higher-level comparison. **Between namespaces only** or **Between branches only** excludes internal links.
4. For example, check `Shop.Orders` and `Shop.Billing`, then choose **Only** beside **Calls**. Select an arrow to inspect the calling types and their source locations. **Hide explorer** makes more room for the graph.
5. **Projects**, **Interfaces** and **Connections** honor the checked namespaces. Both endpoints of a link must belong to the selection. **Clear** removes the selection and returns these three views to the whole scan. The namespace explorer waits for a new selection before drawing another graph. **Rescan** retains the current path and selections where possible.

The explorer includes classes, records, structs, enums, delegates and interfaces even if they have no detected relationships. Links describe references to interfaces in the C# scan. An isolated card can still have other dependencies.

### Read a relationship map

Each arrow points from the caller, consumer or derived type toward the interface it references. The legend uses color, line patterns and names. A gray arrow combines multiple kinds of relationship between the same pair.

1. Choose **Projects** for an overview. The number on a project is its interface count. Without a namespace selection the map includes projects with an interface or a link to one. Select a project to see incoming, outgoing and internal links. **Explore types** opens that project's internal map.
2. Switch to **Interfaces** to see individual interfaces and the types that reference them. Try **Only** next to **Extends** for a smaller map, then check **Implements** and **Uses**. Click a relationship count to isolate that kind. **All** and **None** change every checkbox. The filters work without rescanning.
3. Hover over a card to trace its arrows. Drag the background to pan, use Ctrl and the mouse wheel to zoom, or choose **Fit map to view**. **Show unlinked** adds cards without a visible relationship. Press **Ctrl+K**, type a name and press Enter to focus the first match, including an unlinked interface.
4. Select a card to see what points to it on the left and what it references on the right. Focusing a type also reveals links outside its project within the selected solution. Select a name to follow it or **Open design** to inspect the interface. The previous and next buttons retrace your steps.
5. Select an arrow or a relationship label to inspect the C# snippets, file paths, lines and columns. **List links** keeps the current map selection. **Connections** lets you search the links by type, project, method or file. A relationship counts once per pair of types, direction and kind. Several source sites can contribute to it.

| Filter | What it shows |
| --- | --- |
| Extends | An interface directly inherits another interface. |
| Implements | A class, record or struct directly declares an interface. Follow **Extends** to see inherited contracts. |
| Uses | A field, property, event, method signature or positional record parameter refers to an interface. |
| Calls | A C# invocation resolves to an interface method in the scan. |
| Injection | A constructor parameter or an `[Inject]` property accepts an interface. These are possible injection sites. |
| Repository | A recognized repository reference or registration targets an interface. |
| Storage link | A storage relationship attribute or registration connects two interfaces. |

For an interface-to-interface call map, select **Interfaces**, isolate **Calls**, then check **Interfaces only** and **Calls by interface**. When a calling method implements exactly one matching interface contract, the map can show that interface as the caller. The evidence still names the implementation. Clear **Calls by interface** and **Interfaces only** to see the original callers, including helpers and top-level code. The **Projects** map always uses the project containing the call.

Use the solution and project selectors to narrow the scan. **Include test projects** uses project names to identify tests. **Rescan** refreshes the graph from disk and keeps the filters and focus when possible. The map describes static source relationships. Dynamic dispatch, dependency injection at runtime, generated source and code outside the scan can produce different behavior.

## Design a C# contract

Choose **New interface** or select an interface and use **Edit draft**. A new draft starts with `IStoredContract<T>`, a version and an indexed `Guid`. **Edit details** changes the name, namespace, version, index policy, access declaration and encryption requirements. The host is responsible for configuring and enforcing policies.

Use **Add property** or select an existing property. Choose a C# type, search mode and optional relationship target. Enabling field encryption excludes that property from search indexing. Apply changes to update the C# preview. You can reorder or remove properties, undo or redo changes and use **Edit C#** for custom members and annotations.

Drafts live in memory. **Copy C#** copies the draft. **Save new file** asks for a destination and creates one new `.cs` file. Existing files are never overwritten. Close the editor and rescan to see a saved file under the selected folder. A draft contains the selected interface and its imports, including partial declarations. Inherited members remain in their declaring types. Nested interfaces are available for inspection only. Check type names, dependencies, consumers and migrations in your project before adopting changes. Draft validation checks syntax and some contract rules and does not compile your project.

## Run the sample

Choose **Explore the sample** to open **Stationery shop**. It creates new sample repositories under the application's cache directory and uses an isolated in-process identity and a temporary encryption key. No external connection is made. Close the sample to dispose the stores and remove their files. A forced shutdown can leave sample files in the application cache.

In the sample and connected viewer, **Design** shows enrolled storage interfaces, inherited properties, approved implementations, versions, repository types, access scopes and registered relationships. **Data** requests approved records one page at a time. Select a row to inspect its projected properties and nested values. The host omits unselected values and masks declared encrypted fields. The viewer offers no record editor or decryption control.

1. Select `IOrder` to see SegmentCore, a user scope, an inherited number and an encrypted note.
2. Follow the product link to the shared Atlas catalogue. Return to the order and follow the incoming delivery link to File storage.
3. Open **Data** on orders. Inspect the line items and masked notes. Move through 45 fictional orders in pages of 20, 20 and 5.
4. Use **Refresh page** to reissue a read. **Refresh workspace** rechecks the catalogue, drops displayed results and returns to the first page when that registration and read policy remain available.
5. Select `ICartItem` under **Design**. The card shows **Local · Memory**, **Memory only** and the link to `IProduct`. Under **Data** there are three cart lines. Under **Add group**, sum **Quantity** by **Name** to see six items in total. Closing the sample discards the cart.

The [Memory repository](memory-repository.md) is one storage choice for an interface. The host chooses **Memory only**, **Write through** or **Write behind** when it registers the repository. Studio displays that setting on the card and in the inspector when the host supplies the layer information. The viewer cannot change it or discover the backing store names and paths. Build the Studio host and viewer from the same source revision to see the new setting.

## Add a cache or a group

Choose **Design → IOrder**. The main card shows the repository manager, storage provider and scope. The inspector shows the provider's existing object-cache setting. Below the implementation name, two independent controls appear when the host offers them.

| On the interface card | In the inspector | What to expect |
| --- | --- | --- |
| **Add cache** | Choose **Read through → Enable cache**. Open **Data**, then return to the same page. | The first read loads up to 20 orders. A repeat shows **Memory hit** with the original capture time. |
| **Add group** | Choose **Status**, **Sum**, **Total** and **Add group & run**. | The four rows add up to 10,807.20 across all 45 orders, including 2,775.90 for delivered orders. The report needs no prior page reads. |
| **Sum of Total by Status** | Set **Report cache** to **Read through** and run twice. | The first calculation fills a separate results cache. The second can reuse the totals without scanning the orders. |

On a phone the editor occupies the diagram area. **Diagram** returns to the card. Select the colored row on the card to edit it. Choose **Bypass cache** to turn the record layer off, or **Remove group** to clear the group definition. Both actions change only this viewer session. The underlying database, application write path, storage policy and deployment configuration are unchanged.

**Cache only** shows **Not cached** on a miss. **Load from repository** or the explicit refresh action reads from the source and attempts to populate that entry. A workspace refresh keeps permitted selections per alias. Losing cache-only access returns the viewer to Design instead of issuing a storage read. Changing the interface, refreshing or ending the session clears displayed results. A capture time describes when the host started reading the snapshot. Reissue the read for updated data.

The sample also supports Atlas products and File deliveries. Deliveries offer **Count records** because no numeric measure is enrolled. The [cache and grouping guide](cache-and-groups.md) explains the runtime and the limits of these operations.

## Choose a color scheme

Open the palette button in the toolbar or beside the Designer name on the sign-in screen. Choose **Light**, **Dark** or **System** and one of six accents. **System** follows the device setting. **Reset to default** restores the original light workspace with teal highlights. Changes take effect immediately. Press Escape or click outside the picker to close it.

The standalone app remembers the choice in device preferences across workspaces and restarts. This setting contains only the mode and accent. Changing the appearance preserves your current diagram, page and selected row. It does not open a database connection or change access rules.

The main `InterfaceDB.sln` contains the libraries, sample and tests without a mobile workload dependency. The native host has its own solution. Studio has no dependency on a web server or a WebAssembly runtime. See [Blazor Hybrid](https://learn.microsoft.com/en-us/aspnet/core/blazor/hybrid/?view=aspnetcore-10.0).

## Enroll application repositories

The application owns authentication, authorization, repository lifetime, encryption, serialization and migration. Studio borrows existing typed repositories. Configure the trusted host, including any production role or claim settings. The viewer cannot specify its own privileges.

| Project | Purpose |
| --- | --- |
| `src/InterfaceDB.Studio.Core` | Studio policies, schema discovery and read-only projections |
| `src/InterfaceDB.Studio` | `StudioExplorer` and its Razor components |
| `src/InterfaceDB.Studio.Transport` | Optional authenticated TCP endpoint, client and Keycloak device approval |
| `samples/InterfaceDB.Studio.Sample` | Working composition root for three storage providers |

Reference the required projects in your application. Use the same registration key as the existing InterfaceDB repository. The public Studio alias can differ. This example assumes an existing shared product repository, a validated issuer and a role called `studio-designer`. Only a caller with the additional `studio-reader` role can open records.

```csharp
using InterfaceDB.Tools.Designer.Workspace;
using Microsoft.Extensions.DependencyInjection;

services.AddInterfaceDbStudio(new StudioAccessOptions
{
    RequiredRole = "studio-designer",
    DataRole = "studio-reader"
});

services.AddSharedStudioRepository<IProduct>(
    new StudioStoreOptions("products")
    {
        RepositoryKey = "catalogue",
        Fields = [nameof(IProduct.Id), nameof(IProduct.Name)]
    },
    authority: "https://login.example.org/realms/shop",
    authorize: identity => identity.Principal.HasClaim("catalogue", "read"));
```

Select only the repositories and columns that belong in the viewer. Omitting `Fields` gives design-only access. `Implementations` can narrow the list of registered implementation names. Without an explicit list, Studio uses the keyed stored-type allowlist or the contract assembly's default allowlist. The host discovers registered InterfaceDB relationships when both endpoints are visible. The diagram never joins or fetches related data.

### Enable layers per registration

Add `Layers` to the existing `StudioStoreOptions` for each enrolled alias. Omit it to retain the ordinary catalogue and page experience. An empty `new StudioLayerOptions()` requests the repository profile only. The host reads the manager and object-cache setting through `IRepositoryReadProfile`. Missing details are shown as undisclosed.

When you register the same interface for two stores, give each a unique alias and repository key. Each alias can expose different fields. Studio validates and prepares the report fields once per registration when the host first resolves them. Each request still checks the caller’s access and selects the authorized repository. Cached reads also check the current snapshot.

This example uses the `IOrderSessions` resolver described below. The application owns `snapshots` and must coordinate **all** changes to this data and its visibility. The [generation example](cache-and-groups.md#coordinate-writes-and-access-changes) shows how to do that for one process. This configuration assumes one currency and one coordinated dataset. Use separate generations for independent datasets.

```csharp
using InterfaceDB.Engine.Caching;
using InterfaceDB.Tools.Designer.Workspace;
using Microsoft.Extensions.DependencyInjection;

ICacheGeneration snapshots = new CacheGeneration();
services.AddKeyedSingleton<ICacheGeneration>("orders", snapshots);
services.AddStudioRepository<IOrder>(
    new StudioStoreOptions("orders")
    {
        Fields = ["Number", "Status", "Total", "Notes"],
        Layers = new StudioLayerOptions
        {
            SnapshotId = _ => snapshots.Current,
            AllowRecordCache = true,
            AllowReportCache = true,
            DefaultRecordRead = CacheRead.Bypass,
            DefaultReportRead = CacheRead.Bypass,
            Dimensions = ["Status"],
            Measures = ["Total"],
            LifetimeSeconds = 60,
            MaximumRows = 10_000,
            MaximumGroups = 100
        }
    },
    (sp, identity) =>
    {
        var session = sp.GetRequiredService<IOrderSessions>().FindAuthorized(identity);
        return session is null ? null
            : StudioRepository<IOrder>.ForUser(session.Repository, session.Owner);
    });
```

Use this as an alternative to the plain orders registration below. A page or report cache requires a local repository that explicitly permits detached reads. For TCP, enable the layers on the host's authorized repository and use the **Studio** endpoint. Wrapping a TCP or managed local/remote client in another cache could skip its own access checks. The endpoint does the work near storage and sends a projected page or totals to the viewer. The ordinary data path remains available when the host has not enabled layers.

For a standalone TCP profile add `"Layers": true` only after updating the endpoint. Embedded clients can call `TcpStudioClient.ForToken("db.example.org", 7443, Tokens).WithLayers()`. Clients with layers disabled request only the catalogue and ordinary pages. An in-process `AuthenticatedStudioClient` discovers the optional host capability directly. A client flag cannot enable a host capability or grant a permission.

### Account and membership boundaries

For a user repository, supply the already authorized, account-specific repository. The following example uses an application service called `IOrderSessions`. Its `FindAuthorized` method checks the application's normal read permission for the authenticated identity and returns an existing binding or null. Its `Owner` comes from the opened store's trusted session. This service belongs to the application.

```csharp
services.AddStudioRepository<IOrder>(
    new StudioStoreOptions("orders")
    {
        Fields = ["Number", "Status", "Items.Description", "Items.Quantity", "Notes"]
    },
    (sp, identity) =>
    {
        var session = sp.GetRequiredService<IOrderSessions>().FindAuthorized(identity);
        return session is null ? null
            : StudioRepository<IOrder>.ForUser(session.Repository, session.Owner);
    });
```

- Return null to hide both design and data. The resolver must be safe to call repeatedly during the same operation and return the same repository and binding throughout a page read.
- Use `ForMembership(repository, authority, "Team", authorizedTeamId)` for a repository already restricted to one authorized membership. The membership must appear in the authenticated provider identity. Resolve ambiguous memberships in the application.
- Use `Shared` only for a deliberately shared dataset. A Studio role never implies cross-account read permission. A declared `StorageAccess` must agree with the binding.
- **A binding describes an existing boundary.** It cannot partition an unfiltered physical store. Never label a common repository with a requesting user's ID. Do not register a credential store, raw mixed-partition store or another user's cache. Studio cannot infer application-specific ownership or row policies.
- Whole-record `[EncryptedStorage]` contracts and contracts using `[StorageAccessClaim]` expose design only in this version. `[EncryptedStorageField]` getters are skipped by Studio's projection even when explicitly listed. Keep sensitive properties outside `Fields`. Other storage encryption settings or application-specific sensitivity attributes do not imply automatic masking.
- Nested data must be explicitly selected by path. Separately protected contracts cannot be expanded into a parent. Keep implementation-specific properties outside the schema. The host publishes approved type and property names, without physical paths, encryption profile names or key material.

## Use an existing authenticated TCP host

Register a dedicated alias on the same listener. Reserve it exclusively for Studio. The endpoint requires an authenticated subject and a read-only capability set, then runs the host's Studio policy in the caller's context. Each request gets its own DI scope. No existing database alias is made discoverable automatically.

```csharp
using InterfaceDB.Tools.Designer.Workspace;
using InterfaceDB.Tools.Designer.Workspace.Transport;
using InterfaceDB.Networking.Tcp;
using Microsoft.Extensions.DependencyInjection;

// provider is the host's root service provider. existing is its TcpStoreHostOptions.
await using var studio = new StudioTcpEndpoint(
    provider.GetRequiredService<IServiceScopeFactory>(),
    provider.GetRequiredService<IStudioAccessPolicy>());
var original = existing.AuthorizeIdentity
    ?? throw new InvalidOperationException("Configure authenticated database access first.");

var options = existing with
{
    Stores = [.. existing.Stores, studio.Registration],
    AuthorizeIdentity = (identity, alias, capabilities) =>
        alias == studio.Registration.Alias
            ? studio.Allows(identity, alias, capabilities)
            : original(identity, alias, capabilities)
};
await using var host = await TcpStoreHost.StartAsync(options);
// Keep the host alive for the application's lifetime.
```

Keep any other host-wide admission rules in effect for the new alias as well. For example, apply an existing organization-wide check before dispatching to either branch. A combined certificate and JWT host must also authorize the certificate for this alias. Certificate-only connections do not supply the required account. The default alias is `idb-studio-v1`. It accepts catalogue and page reads, plus optional layer metadata, cached-page reads and grouped reports. The TCP protocol and database serializers are unchanged. Studio uses a versioned JSON representation only for its own projected responses inside the transport.

The host must be able to resolve the application-owned repositories locally or via a trusted session service. Registering Studio alongside an opaque TCP store alone does not make the server able to read encrypted records or materialize unknown application types.

## Configure sign-in

Set exactly one entry criterion on `StudioAccessOptions` in trusted server configuration. Bind these options at the composition root, for example with `configuration.GetRequiredSection("StudioAccess").Get<StudioAccessOptions>()` using the .NET configuration binder. The following example uses the roles of one Keycloak client.

```json
{
  "StudioAccess": {
    "RequiredRole": "studio-designer",
    "DataRole": "studio-reader",
    "KeycloakClientId": "studio-api"
  }
}
```

- **Provider role** uses the role claim type from the authenticated principal. Omit the Keycloak-specific settings for ordinary roles, including native database account roles.
- **Exact claim** uses `RequiredClaim` and `RequiredValue` in place of `RequiredRole`. Both strings must match exactly.
- **Keycloak** can use either `KeycloakRealmRoles: true` for `realm_access.roles` or `KeycloakClientId` for the roles under the selected `resource_access` client. Assign the roles in Keycloak and include them in the access token. Keep issuer, audience, signing-key and lifetime checks in InterfaceDB's existing token validator.
- **DataRole** is optional. If omitted, the entry rule, repository authorization and field selection still apply. A failing or expired identity cannot open the catalogue. Choose a separate data role when design access should be wider than record access.

Match the token validator to the token format of the trusted issuer. The isolated Keycloak 26.7.1 device sign-in check used a `JWT` header type and a `Bearer` payload type. For a realm issuing that format, configure both checks on that authority in `JwtAccessTokenValidatorOptions.Authorities`. Keep the API audience distinct from the public login client. This example uses the same settings as the repository's Keycloak integration tests.

```csharp
var issuer = "https://login.example.org/realms/shop";
var validation = new JwtAccessTokenValidatorOptions
{
    Authorities = [new()
    {
        Id = "shop",
        Issuer = issuer,
        Audiences = ["studio-api"],
        TokenTypes = ["JWT"],
        RequiredClaimValues = new Dictionary<string, string> { ["typ"] = "Bearer" },
        MetadataAddress = new(issuer + "/.well-known/openid-configuration"),
        JwksAddress = new(issuer + "/protocol/openid-connect/certs")
    }]
};
```

Use the host's existing validator when the correct authority is already configured. Keep the default `at+jwt` check for authorities using that format. Verify the selected role mapping, API audience and rejection of unauthorized accounts against the target realm before enabling a live profile.

For the standalone app, edit `apps/InterfaceDB.Studio.Maui/Resources/Raw/studio.json` before building. Each profile names a trusted server and an authentication mode. **Connect to a workspace** appears on the home screen when profiles are configured. These are example addresses. The file contains no tokens, client secrets, passwords, roles or encryption keys.

```json
{
  "Profiles": [
    {
      "Name": "Shop",
      "Host": "db.example.org",
      "Port": 7443,
      "Authentication": "Keycloak",
      "Issuer": "https://login.example.org/realms/shop",
      "ClientId": "studio-desktop"
    },
    {
      "Name": "Local accounts",
      "Host": "accounts.example.org",
      "Port": 7443,
      "Authentication": "Password"
    }
  ]
}
```

The Keycloak profile uses a public client with [device authorization](https://www.keycloak.org/securing-apps/oidc-layers) enabled. Grant access to the intended database audience. The public login client can have a different ID from the client that owns the roles. Use a trusted HTTPS realm with a verification page on the same origin. Sign-in opens the system browser, follows the [OAuth device flow](https://www.rfc-editor.org/rfc/rfc8628) and retains the access token in memory for this session. It does not save or renew a refresh token. Approval checks end at cancellation or expiry. Database reads run on demand.

The password profile uses InterfaceDB's existing `Provider` mode with a username and password. It keeps one authenticated Studio connection until disconnect or expiry. A second simultaneous password session for the same user and alias may encounter the server's exclusive lease. Reconnect after the host's idle timeout. Database TLS uses platform certificate and hostname checks. Standalone profiles do not install custom trust roots.

## Embed the viewer in a MAUI Blazor Hybrid app

Include the normal Blazor Hybrid stylesheet bundle for your app in its host page, for example `MyApp.styles.css`. It imports the Razor library's isolated CSS. Supply an authenticated client for one sign-in and give the component a container with a defined height.

```razor
@using InterfaceDB.Tools.Designer.Workspace
@using InterfaceDB.Tools.Designer.Workspace.Transport
@using InterfaceDB.Security.Authentication
@implements IAsyncDisposable
@inject IAccessTokenProvider Tokens

@if (_client is not null)
{
    <div style="height:100dvh">
        <StudioExplorer @key="_client" Client="_client" WorkspaceName="Shop" OnClose="CloseAsync" />
    </div>
}

@code {
    private TcpStudioClient? _client;

    protected override void OnInitialized()
        => _client = TcpStudioClient.ForToken("db.example.org", 7443, Tokens);

    private async Task CloseAsync()
    {
        var old = _client;
        _client = null;
        if (old is not null) await old.DisposeAsync();
    }

    public async ValueTask DisposeAsync() => await CloseAsync();
}
```

When embedded, the picker works without registration. Its choice lasts for the component's lifetime. To share or persist the setting in the host, add `@bind-Appearance="_appearance"` to `StudioExplorer` and initialize `private StudioAppearance _appearance = StudioAppearance.Default;` in the parent. You can also set `new StudioAppearance(StudioColorMode.System, StudioAccent.Teal)` to start with the system theme.

Remove and dispose the view on logout, account or membership switch, and create a new client on the next sign-in. Clear the parent app's session separately. Studio's **Disconnect** closes its view without logging the entire application out of the identity provider. The client pins the first approved account scope and the component clears displayed data on expiry or denied access. A change in provider privileges can take effect at the next request or token expiry.

For trusted in-process use, create a scoped `IStudioHost` and call `AuthenticatedStudioClient.SignInAsync(host, authenticationProvider, credentialsProvider)`. Keep that scope alive for the view's lifetime. Use the TCP endpoint to enforce server-side permissions for remote data.

## Limits and verification

- Each read requests up to 20 rows with one lookahead. The existing typed repository enumerator skips to the requested offset. Later pages can cost more and concurrent edits can move rows between pages. Use refresh for a new read. This is a viewer with no cross-page snapshot or bulk export.
- Studio bounds aliases, page positions, projection depth, collection expansion and text length. Long scalar values are shortened at 512 characters. There is a page text budget of 100,000 characters and a maximum encoded response of 1 MiB, subject to stricter transport limits.
- Run `dotnet test tests/InterfaceDB.Studio.Tests -c Release`. The suite covers the sample stores, schema projection, expiry, Keycloak-style JWT roles over TLS, provider password sessions, account changes, concurrent cache fills, committed edits and deletes, and simulated device approval. A real identity-provider deployment needs its own integration check.
- The Android sample build keeps reflection metadata and disables trimming and AOT. Qualify each distribution build separately. Apple targets require the corresponding Mac toolchain. No Apple or physical-device qualification is implied by the Windows and Android emulator checks.
