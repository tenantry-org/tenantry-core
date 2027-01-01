# GraphQL with Hot Chocolate

Queries and mutations over HTTP need nothing special: `UseTenantry()` resolves the tenant of the request, and it is
current in every resolver and DataLoader. Subscriptions take some care, as one WebSocket carries many operations and
events. This page was tested with Hot Chocolate 16, and applies to code-first and schema-first servers alike.

```csharp
app.UseWebSockets();
app.UseAuthentication();
app.UseAuthorization();
app.UseTenantry();

app.MapGraphQL().RequireTenant();
```

`RequireTenant()` covers the whole endpoint, so a request with no tenant is refused before any field runs. Hot Chocolate's
endpoint does not answer under a route template, so resolve the tenant from the host, a subdomain, a claim or a header,
and not from `/{tenant}/graphql`.

That covers the Nitro IDE and the schema download (`/graphql?sdl`) on the same address: a browser that names no tenant gets
an empty `400`. In development, give them addresses of their own:

```csharp
using ChilliCream.Nitro.App;

if (app.Environment.IsDevelopment())
{
    app.MapNitroApp("/ui").WithOptions(o => o.GraphQLEndpoint = "/graphql");
    app.MapGraphQLSchema("/schema");
}
```

Under `RequireTenantByDefault()`, add `.AllowMissingTenant()` to both. The IDE then sends its requests to `/graphql`, which
still needs a tenant: with a header, set it in the IDE's connection settings.

If a gateway sits in front of your services, it resolves the tenant and passes it on to each of them:
[Propagating the tenant over HTTP](http-propagation.md).

## Subscriptions

Prefer the tenant on the request that opens the WebSocket: the host, a subdomain, or a claim from a cookie. It then stays
current for every operation on the connection and every event sent to it, and the access validators have checked it.

Put the tenant's id in every topic name. The current tenant does not limit who receives an event, so with a plain
`note-added` topic each tenant would get every tenant's notes:

```csharp
using HotChocolate;
using HotChocolate.Execution;
using HotChocolate.Subscriptions;
using HotChocolate.Types;
using Tenantry;

public sealed record NoteAdded(string Text);

public sealed class Subscription
{
    public ValueTask<ISourceStream<string>> SubscribeToNotes(
        ITopicEventReceiver receiver, ITenantContext<Guid> tenant, CancellationToken ct) =>
        receiver.SubscribeAsync<string>($"note-added:{tenant.RequiredTenant.TenantId}", ct);

    [Subscribe(With = nameof(SubscribeToNotes))]
    public NoteAdded NoteAdded([EventMessage] string text) => new(text);
}

public sealed class Mutation
{
    public async Task<string> AddNote(
        string text, ITopicEventSender sender, ITenantContext<Guid> tenant, CancellationToken ct)
    {
        // … save the note, then:
        await sender.SendAsync($"note-added:{tenant.RequiredTenant.TenantId}", text, ct);
        return text;
    }
}
```

### When the tenant is in the connection's first message

A browser cannot set headers on a WebSocket, so some clients send the tenant in the payload of `connection_init`.
Tenantry's middleware has finished by then: it neither resolves that tenant nor checks that the user may use it. Do
both when the connection opens, then make the tenant current for each operation and each event:

```csharp
using System.Text.Json;
using HotChocolate.AspNetCore;
using HotChocolate.AspNetCore.Subscriptions;
using HotChocolate.AspNetCore.Subscriptions.Protocols;
using HotChocolate.Execution;
using HotChocolate.Execution.Instrumentation;
using Tenantry;

public sealed class TenantSocketInterceptor : DefaultSocketSessionInterceptor
{
    public override async ValueTask<ConnectionStatus> OnConnectAsync(
        ISocketSession session, IOperationMessagePayload message, CancellationToken ct)
    {
        var http = session.Connection.HttpContext;
        var tenants = http.RequestServices.GetRequiredService<ITenantLookup<Guid>>();

        if (message.Payload is not { ValueKind: JsonValueKind.Object } payload
            || !payload.TryGetProperty("tenant", out var value)
            || !value.TryGetGuid(out var tenantId)
            || !http.User.HasClaim("tenant_id", tenantId.ToString())   // may this user use this tenant?
            || await tenants.GetTenantAsync(tenantId, ct) is not { } tenant)
        {
            return ConnectionStatus.Reject("Unknown tenant.");
        }

        http.Items["tenant"] = tenant;
        return ConnectionStatus.Accept();
    }

    public override ValueTask OnRequestAsync(
        ISocketSession session, string operationSessionId, OperationRequestBuilder request, CancellationToken ct)
    {
        request.SetGlobalState("tenant", session.Connection.HttpContext.Items["tenant"]);
        return base.OnRequestAsync(session, operationSessionId, request, ct);
    }
}

public sealed class TenantExecutionListener(ITenantContextSetter<Guid> tenantContext) : ExecutionDiagnosticEventListener
{
    public override IDisposable ExecuteRequest(RequestContext context) => Enter(context);

    public override IDisposable OnSubscriptionEvent(RequestContext context, ulong subscriptionId) => Enter(context);

    private IDisposable Enter(RequestContext context) =>
        context.ContextData.TryGetValue("tenant", out var value) && value is ITenantDescriptor<Guid> tenant
            ? tenantContext.MakeCurrent(tenant)
            : EmptyScope;
}
```

```csharp
builder.Services.AddGraphQLServer()
    .AddSocketSessionInterceptor<TenantSocketInterceptor>()
    .AddApplicationService<ITenantContextSetter<Guid>>()
    .AddDiagnosticEventListener<TenantExecutionListener>();
```

`http.User` is the user of the request that opened the connection, so this suits an application that signs users in with
a cookie. If the client sends its token in the payload too, validate the token there and check the claims of the user it
gives you. The endpoint cannot have `RequireTenant()`, as the WebSocket request names no tenant.

Do not call `MakeCurrent` in the interceptor instead. It returns before the operation runs, so the tenant would not
reliably be current in DataLoaders and events.

### Tenants suspended while a subscription is open

The tenant is checked when the connection opens. A subscription that is already open keeps receiving events after its
tenant is suspended, so stop publishing them for that tenant, or close its connections.

## See also

- [Validating tenant access](access-control.md#validating-tenant-access)
- [SignalR and Blazor Server](aspnetcore-integration.md#signalr-and-blazor-server), where the same rules apply to groups
