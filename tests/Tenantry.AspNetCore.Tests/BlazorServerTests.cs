using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Infrastructure;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.AspNetCore.TestHost;
using Tenantry.AspNetCore.Internal;

namespace Tenantry.AspNetCore.Tests;

/// <summary>
/// The circuit handler <c>AddInteractiveServerComponents().AddTenantry()</c> adds: in a circuit opened over Blazor
/// Server's hub, with <c>hubOptions.AddTenantry()</c> on every hub as well, and called directly with the tenant current,
/// as Blazor calls it when it opens a circuit and for the circuit's inbound activity.
/// </summary>
public sealed partial class BlazorServerTests
{
    private static readonly TenantDescriptor<string> Acme = new() { TenantId = "acme", Name = "Acme" };
    private static readonly TenantDescriptor<string> Globex = new() { TenantId = "globex", Name = "Globex" };

    private readonly SignalRTests.Tenants _tenants = new();
    private int _runs;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A circuit that stops responding fails the test at the time limit.
    [Fact(Timeout = 30_000)]
    public async Task ACircuit_EndsAtItsNextActivity_OnceItsTenantIsSuspended()
    {
        await using var app = await StartAsync();
        await using var circuit = await CircuitConnection.OpenAsync(app, "acme");

        await circuit.SendActivityAsync();
        await circuit.ReceiveCallAsync("JS.EndInvokeDotNet");

        _tenants.Suspend("acme");
        await circuit.SendActivityAsync();

        // The hub filter lets Blazor's own hub through, so the circuit handler refuses the activity and the circuit ends.
        (await circuit.ReceiveErrorAsync()).Should().Contain("this circuit will be terminated");
        await app.Services.GetRequiredService<ClosedCircuits>().First.WaitAsync(TestContext.Current.CancellationToken);
    }

    // A reconnect after acme is suspended: the new connection's request resolves no tenant, and /_blazor does not
    // require one, so the activity would otherwise run unchecked.
    [Theory(Timeout = 30_000)]
    [InlineData("acme")]
    [InlineData("globex")]
    public async Task ACircuit_EndsAtItsNextActivity_WhenItReconnectsWithoutItsTenant(string reconnectingTenant)
    {
        await using var app = await StartAsync();
        await using var opened = await CircuitConnection.OpenAsync(app, "acme");
        _tenants.Suspend("acme");

        await using var circuit = await opened.ReconnectAsync(app, reconnectingTenant);
        await circuit.SendActivityAsync();

        (await circuit.ReceiveCallAsync("JS.EndInvokeDotNet", "JS.Error")).Should().Be("JS.Error");
        await app.Services.GetRequiredService<ClosedCircuits>().First.WaitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ACircuitsActivityRuns_AfterItReconnectsWithItsTenant()
    {
        await using var app = await StartAsync();
        await using var opened = await CircuitConnection.OpenAsync(app, "acme");

        await using var circuit = await opened.ReconnectAsync(app, "acme");
        await circuit.SendActivityAsync();

        (await circuit.ReceiveCallAsync("JS.EndInvokeDotNet", "JS.Error")).Should().Be("JS.EndInvokeDotNet");
    }

    [Fact]
    public async Task AnActiveTenantsActivityRuns()
    {
        await using var provider = Build();
        using var circuit = provider.CreateScope();

        using (Current(provider))
        {
            await Activity(circuit)(null!);
        }

        _runs.Should().Be(1);
    }

    [Fact]
    public async Task ASuspendedTenantsActivity_IsRefused()
    {
        await using var provider = Build();
        using var circuit = provider.CreateScope();
        _tenants.Suspend("acme");

        using (Current(provider))
        {
            await Activity(circuit).Awaiting(run => run(null!)).Should().ThrowAsync<TenantInactiveException>();
        }

        _runs.Should().Be(0);
    }

    [Fact]
    public async Task ADeletedTenantsActivity_IsRefused()
    {
        await using var provider = Build();
        using var circuit = provider.CreateScope();
        _tenants.Delete("acme");

        using (Current(provider))
        {
            await Activity(circuit).Awaiting(run => run(null!)).Should().ThrowAsync<TenantNotFoundException>();
        }

        _runs.Should().Be(0);
    }

    [Fact]
    public async Task ACircuitWithoutATenant_IsNotChecked()
    {
        await using var provider = Build();
        using var circuit = provider.CreateScope();
        _tenants.Suspend("acme");

        await Open(circuit);
        await Activity(circuit)(null!);

        _runs.Should().Be(1);
    }

    [Fact]
    public async Task AnActivityWithoutTheCircuitsTenant_IsRefused()
    {
        await using var provider = Build();
        using var circuit = provider.CreateScope();

        using (Current(provider))
        {
            await Open(circuit);
        }

        await Activity(circuit).Awaiting(run => run(null!)).Should().ThrowAsync<TenantNotResolvedException>()
            .WithMessage("*opened for tenant 'acme'*identifies no tenant*");
        _runs.Should().Be(0);
    }

    [Fact]
    public async Task AnActivityWithAnotherTenant_IsRefused()
    {
        await using var provider = Build();
        using var circuit = provider.CreateScope();

        using (Current(provider))
        {
            await Open(circuit);
        }

        using (provider.GetRequiredService<ITenantContextSetter<string>>().MakeCurrent(Globex))
        {
            await Activity(circuit).Awaiting(run => run(null!)).Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*opened for tenant 'acme'*identifies tenant 'globex'*");
        }

        _runs.Should().Be(0);
    }

    [Fact]
    public async Task AnActivityWithATenant_IsRefused_InACircuitOpenedWithoutOne()
    {
        await using var provider = Build();
        using var circuit = provider.CreateScope();
        await Open(circuit);

        using (Current(provider))
        {
            await Activity(circuit).Awaiting(run => run(null!)).Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*opened without a tenant*identifies tenant 'acme'*");
        }

        _runs.Should().Be(0);
    }

    [Fact]
    public async Task APausedCircuit_RendersAgain_WhenItsTenantResumesIt()
    {
        await using var app = await StartAsync();
        await using var opened = await CircuitConnection.OpenAsync(app, "acme");
        var paused = await opened.PauseAsync();

        await using var circuit = await paused.ResumeAsync(app, "acme");

        (await circuit.ReceiveCallAsync("JS.RenderBatch", "JS.Error")).Should().Be("JS.RenderBatch");
    }

    // The resuming request resolves another tenant, or none for a tenant suspended while the circuit was paused, and
    // /_blazor does not require one, so the paused state would otherwise render in a circuit of the resuming tenant.
    [Theory(Timeout = 30_000)]
    [InlineData("globex", false)]
    [InlineData("acme", true)]
    public async Task APausedCircuit_EndsBeforeItRenders_WhenResumedWithoutItsTenant(string tenant, bool suspendAcme)
    {
        await using var app = await StartAsync();
        await using var opened = await CircuitConnection.OpenAsync(app, "acme");
        var paused = await opened.PauseAsync();
        if (suspendAcme)
        {
            _tenants.Suspend("acme");
        }

        await using var circuit = await paused.ResumeAsync(app, tenant);

        // The paused circuit closed first, then the resumed one, which sent no render batch: the hub refuses the next
        // call, as the circuit is gone.
        await app.Services.GetRequiredService<ClosedCircuits>().Second.WaitAsync(TestContext.Current.CancellationToken);
        await circuit.SendActivityAsync();
        (await circuit.ReceiveCallAsync("JS.RenderBatch", "JS.Error")).Should().Be("JS.Error");
    }

    [Fact]
    public async Task AResumedCircuitsActivityRuns_WithTheTenantItsStateRecords()
    {
        await using var provider = Build();
        using var circuit = provider.CreateScope();
        await Resume(circuit, "acme");

        using (Current(provider))
        {
            await Open(circuit);
            await Activity(circuit)(null!);
        }

        _runs.Should().Be(1);
    }

    [Fact]
    public async Task AResumedCircuitsActivity_IsRefused_WithoutTheTenantItsStateRecords()
    {
        await using var provider = Build();
        using var circuit = provider.CreateScope();
        await Resume(circuit, "acme");
        await Open(circuit);

        await Activity(circuit).Awaiting(run => run(null!)).Should().ThrowAsync<TenantNotResolvedException>()
            .WithMessage("*state of a circuit of tenant 'acme'*identifies no tenant*");
        _runs.Should().Be(0);
    }

    [Fact]
    public async Task AResumedCircuitsActivity_IsRefused_WithATenant_WhenItsStateRecordsNone()
    {
        await using var provider = Build();
        using var circuit = provider.CreateScope();
        await Resume(circuit, null);

        using (Current(provider))
        {
            await Open(circuit);
            await Activity(circuit).Awaiting(run => run(null!)).Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*state of a circuit without a tenant*identifies tenant 'acme'*");
        }

        _runs.Should().Be(0);
    }

    [Fact]
    public async Task AResumedCircuitsActivity_IsRefused_WhenItsStateDoesNotSayItsTenant()
    {
        await using var provider = Build();
        using var circuit = provider.CreateScope();
        await Restore(circuit, new Dictionary<string, byte[]>(), RestoreContext.LastSnapshot);

        using (Current(provider))
        {
            await Open(circuit);
            await Activity(circuit).Awaiting(run => run(null!)).Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*does not say its tenant*");
        }

        _runs.Should().Be(0);
    }

    // Prerendering's state is not a paused circuit's, and records no tenant.
    [Fact]
    public async Task ACircuitWithPrerenderedState_IsNotRefused()
    {
        await using var provider = Build();
        using var circuit = provider.CreateScope();
        await Restore(circuit, new Dictionary<string, byte[]>(), RestoreContext.InitialValue);

        using (Current(provider))
        {
            await Open(circuit);
            await Activity(circuit)(null!);
        }

        _runs.Should().Be(1);
    }

    // Globex's request raises the event, so the component's handler starts with globex current, in InvokeAsync too.
    [Fact(Timeout = 30_000)]
    public async Task WorkAnotherTenantsRequestStarts_RunsAsTheCircuitsTenant()
    {
        await using var app = await StartAsync();
        await using var circuit = await CircuitConnection.OpenAsync(app, "acme");
        var orders = app.Services.GetRequiredService<OrderEvents>();

        using (app.Services.GetRequiredService<ITenantContextSetter<string>>().MakeCurrent(Globex))
        {
            orders.Raise();
        }

        (await orders.Handled.WaitAsync(TestContext.Current.CancellationToken)).Should().Be(("globex", "acme", "globex"), "before, in and after RunAsync");
    }

    [Fact]
    public async Task ACircuitWithoutATenant_RunsWorkWithoutOne()
    {
        await using var provider = Build();
        using var circuit = provider.CreateScope();
        await Open(circuit);

        using (Current(provider))
        {
            var tenant = circuit.ServiceProvider.GetRequiredService<ITenantCircuit>();
            tenant.Tenant.Should().BeNull();
            (await tenant.RunAsync(() => Task.FromResult(CurrentId(provider)))).Should().BeNull();
            CurrentId(provider).Should().Be("acme");
        }
    }

    [Theory]
    [InlineData(true, typeof(TenantNotFoundException))]
    [InlineData(false, typeof(TenantInactiveException))]
    public async Task WorkOfATenantDeletedOrSuspendedSince_DoesNotRun(bool deleted, Type expected)
    {
        await using var provider = Build();
        using var circuit = provider.CreateScope();

        using (Current(provider))
        {
            await Open(circuit);
        }

        if (deleted)
        {
            _tenants.Delete("acme");
        }
        else
        {
            _tenants.Suspend("acme");
        }

        // ReSharper disable once AccessToDisposedClosure
        var run = () => circuit.ServiceProvider.GetRequiredService<ITenantCircuit>().RunAsync(() =>
        {
            _runs++;
            return Task.CompletedTask;
        });

        (await run.Should().ThrowAsync<Exception>()).Which.Should().BeOfType(expected);
        _runs.Should().Be(0);
        CurrentId(provider).Should().BeNull();
    }

    [Fact]
    public void AddingItTwice_AddsOneHandler()
    {
        ServiceCollection services = new();
        services.AddServerSideBlazor().AddTenantry().AddTenantry();

        services.Count(descriptor => descriptor.ImplementationType == typeof(TenantActivityCircuitHandler)).Should().Be(1);
    }

    // An app with both of Tenantry's checks, which renders an interactive server component on its home page.
    private async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddTenantry<string>(tenant => tenant
            .ResolveFromQueryString("tenant")
            .UseStore(_ => _tenants)
            .ValidateTenantActivity(t => !t.As<SignalRTests.AppTenant>().Suspended));
        builder.Services.AddSignalR(options => options.AddTenantry());
        builder.Services.AddRazorComponents().AddInteractiveServerComponents().AddTenantry();
        builder.Services.AddSingleton<ClosedCircuits>();
        builder.Services.AddSingleton<OrderEvents>();
        builder.Services.AddScoped<CircuitHandler, ClosedCircuitHandler>();

        var app = builder.Build();
        app.UseTenantry();
        app.UseAntiforgery();
        app.MapRazorComponents<HomePage>().AddInteractiveServerRenderMode();
        await app.StartAsync(Ct);
        return app;
    }

    private ServiceProvider Build()
    {
        // A web application's services, with the environment and configuration that restoring a circuit's state needs.
        var services = WebApplication.CreateBuilder().Services;
        services.AddTenantry<string>(tenant => tenant
            .UseStore(_ => _tenants)
            .ValidateTenantActivity(t => !t.As<SignalRTests.AppTenant>().Suspended));
        services.AddRazorComponents().AddInteractiveServerComponents().AddTenantry();
        return services.BuildServiceProvider();
    }

    private static IDisposable Current(IServiceProvider provider) =>
        provider.GetRequiredService<ITenantContextSetter<string>>().MakeCurrent(Acme);

    private static string? CurrentId(IServiceProvider provider) =>
        provider.GetRequiredService<ITenantContext<string>>().CurrentTenantId;

    private static TenantActivityCircuitHandler Handler(IServiceScope circuit) =>
        circuit.ServiceProvider.GetServices<CircuitHandler>().OfType<TenantActivityCircuitHandler>().Single();

    // The handler does not read the circuit, which only Blazor can create.
    private static Task Open(IServiceScope circuit) => Handler(circuit).OnCircuitOpenedAsync(null!, Ct);

    // The handler from the circuit's scope, around an activity that counts its runs.
    private Func<CircuitInboundActivityContext, Task> Activity(IServiceScope circuit) =>
        Handler(circuit)
            .CreateInboundActivityHandler(_ =>
            {
                _runs++;
                return Task.CompletedTask;
            });

    // Restores the state of a paused circuit of the tenant given, or of none, into the circuit's scope, as Blazor does
    // before it opens a resumed circuit.
    private static Task Resume(IServiceScope circuit, string? tenant) =>
        Restore(
            circuit,
            new Dictionary<string, byte[]>
            {
                [TenantActivityCircuitHandler.StateKey] = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(tenant),
            },
            RestoreContext.LastSnapshot);

    private static Task Restore(IServiceScope circuit, IDictionary<string, byte[]> state, RestoreContext context) =>
        circuit.ServiceProvider.GetRequiredService<ComponentStatePersistenceManager>()
            .RestoreStateAsync(new StateStore(state), context);

    private sealed class StateStore(IDictionary<string, byte[]> state) : IPersistentComponentStateStore
    {
        public Task<IDictionary<string, byte[]>> GetPersistedStateAsync() => Task.FromResult(state);

        public Task PersistStateAsync(IReadOnlyDictionary<string, byte[]> persisted) => Task.CompletedTask;
    }

    [Route("/")]
    public sealed class HomePage : ComponentBase
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<Greeting>(0);
            builder.AddComponentRenderMode(new InteractiveServerRenderMode(prerender: false));
            builder.CloseComponent();
        }
    }

    public sealed class Greeting : ComponentBase, IDisposable
    {
        [Inject]
        public OrderEvents Orders { get; set; } = null!;

        [Inject]
        public ITenantCircuit Circuit { get; set; } = null!;

        [Inject]
        public ITenantContext<string> Tenant { get; set; } = null!;

        protected override void OnInitialized() => Orders.Saved += OnSaved;

        protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, "Hello");

        public void Dispose() => Orders.Saved -= OnSaved;

        private void OnSaved(object? sender, EventArgs e) =>
            _ = InvokeAsync(async () =>
            {
                var before = Tenant.CurrentTenantId;
                var during = await Circuit.RunAsync(async () =>
                {
                    await Task.Yield();
                    StateHasChanged();
                    return Tenant.CurrentTenantId;
                });
                Orders.Handle((before, during, Tenant.CurrentTenantId));
            });
    }

    /// <summary>An event in the process, which one tenant's request raises and every tenant's components handle.</summary>
    public sealed class OrderEvents
    {
        private readonly TaskCompletionSource<(string? Before, string? During, string? After)> _handled =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event EventHandler? Saved;

        public Task<(string? Before, string? During, string? After)> Handled => _handled.Task;

        public void Raise() => Saved?.Invoke(this, EventArgs.Empty);

        public void Handle((string? Before, string? During, string? After) tenants) => _handled.TrySetResult(tenants);
    }

    /// <summary>Completes when the first circuit closes, and when the second does.</summary>
    private sealed class ClosedCircuits
    {
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _closed;

        public Task First => _first.Task;

        // Read by the pause and resume tests, which exist only on .NET 10 and later.
        // ReSharper disable once UnusedMember.Local
        public Task Second => _second.Task;

        public void Closed()
        {
            _first.TrySetResult();
            if (Interlocked.Increment(ref _closed) == 2)
            {
                _second.TrySetResult();
            }
        }
    }

    private sealed class ClosedCircuitHandler(ClosedCircuits closed) : CircuitHandler
    {
        public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
        {
            closed.Closed();
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A Blazor Server circuit, opened as its browser script opens one: the page's component marker, a hub connection
    /// over a WebSocket in Blazor's MessagePack protocol, then the calls that start the circuit and add the component.
    /// </summary>
    private sealed partial class CircuitConnection : IAsyncDisposable, IInvocationBinder
    {
        // The invocations of ConnectCircuit and PauseCircuit, whose results are a bool where StartCircuit's and
        // ResumeCircuit's are the circuit's id.
        private const string ConnectCircuitInvocation = "2";
        private const string PauseCircuitInvocation = "3";

        private readonly WebSocket _socket;
        private readonly IHubProtocol _protocol;
        private readonly Queue<HubMessage> _received = new();
        private byte[] _unread = [];
        private string _circuitId = "";
        private string _operations = "";

        private CircuitConnection(WebSocket socket, IHubProtocol protocol)
        {
            _socket = socket;
            _protocol = protocol;
        }

        public static async Task<CircuitConnection> OpenAsync(WebApplication app, string tenant)
        {
            using var client = app.GetTestClient();
            var page = await client.GetStringAsync($"/?tenant={tenant}", Ct);
            var marker = BlazorMarker().Match(page).Groups[1].Value;

            var circuit = await ConnectAsync(app, tenant);
            await circuit.SendAsync(new InvocationMessage(
                "1", "StartCircuit", ["http://localhost/", "http://localhost/", "[]", ""]));
            var started = await circuit.ReceiveAsync<CompletionMessage>(_ => true);
            started.Error.Should().BeNull();
            circuit._circuitId = (string)started.Result!;

            circuit._operations =
                $$"""{"batchId":1,"operations":[{"type":"add","ssrComponentId":1,"marker":{{marker}}}]}""";
            await circuit.SendAsync(new InvocationMessage("UpdateRootComponents", [circuit._operations, ""]));
            await circuit.ReceiveCallAsync("JS.RenderBatch");
            return circuit;
        }

        // Closes this connection and connects to the circuit again over a new one, as Blazor's script does when its
        // connection drops.
        public async Task<CircuitConnection> ReconnectAsync(WebApplication app, string tenant)
        {
            await DisposeAsync();

            var circuit = await ConnectAsync(app, tenant);
            circuit._circuitId = _circuitId;
            await circuit.SendAsync(new InvocationMessage(ConnectCircuitInvocation, "ConnectCircuit", [_circuitId]));
            var connected = await circuit.ReceiveAsync<CompletionMessage>(_ => true);
            connected.Result.Should().Be(true, "the server still has the circuit");
            return circuit;
        }

        // Pauses the circuit as Blazor.pauseCircuit() does, keeps the state the server sends, as Blazor's script does,
        // and closes this connection.
        public async Task<PausedCircuit> PauseAsync()
        {
            await SendAsync(new InvocationMessage(PauseCircuitInvocation, "PauseCircuit", []));
            var save = await ReceiveAsync<InvocationMessage>(message => message.Target == "JS.SavePersistedState");
            await SendAsync(CompletionMessage.WithResult(save.InvocationId!, true));
            await DisposeAsync();
            return new(_circuitId, _operations, (string)save.Arguments[1]!, (string)save.Arguments[2]!);
        }

        // Resumes a paused circuit over a new connection, as Blazor's script does, with the state it kept.
        public static async Task<CircuitConnection> ResumeAsync(WebApplication app, string tenant, PausedCircuit paused)
        {
            var circuit = await ConnectAsync(app, tenant);
            await circuit.SendAsync(new InvocationMessage(
                "4",
                "ResumeCircuit",
                [paused.CircuitId, "http://localhost/", "http://localhost/", paused.RootComponents, paused.State]));
            var resumed = await circuit.ReceiveAsync<CompletionMessage>(_ => true);
            resumed.Result.Should().NotBeNull("the server resumes the circuit");
            circuit._circuitId = (string)resumed.Result!;

            await circuit.SendAsync(new InvocationMessage("UpdateRootComponents", [paused.Operations, ""]));
            return circuit;
        }

        private static async Task<CircuitConnection> ConnectAsync(WebApplication app, string tenant)
        {
            var protocol = app.Services.GetServices<IHubProtocol>().Single(p => p.Name == "blazorpack");
            var socket = await app.GetTestServer().CreateWebSocketClient()
                .ConnectAsync(new Uri($"ws://localhost/_blazor?tenant={tenant}"), Ct);
            CircuitConnection circuit = new(socket, protocol);

            await socket.SendAsync(
                Encoding.UTF8.GetBytes("""{"protocol":"blazorpack","version":1}""" + "\u001e"),
                WebSocketMessageType.Text,
                endOfMessage: true,
                Ct);
            Encoding.UTF8.GetString(await circuit.ReceiveFrameAsync()).Should().Be("{}\u001e", "the server accepts the handshake");
            return circuit;
        }

        // The interactive component's marker in the server-rendered page.
        [GeneratedRegex("<!--Blazor:(\\{.*?\\})-->")]
        private static partial Regex BlazorMarker();

        // A JavaScript interop call to a .NET method that does not exist: Blazor answers it with a failure, and it is
        // the circuit's inbound activity.
        public ValueTask SendActivityAsync() =>
            SendAsync(new InvocationMessage("BeginInvokeDotNetFromJS", ["1", "NoSuchAssembly", "NoSuchMethod", 0L, "[]"]));

        // Skips the messages before the next call of one of the browser methods named, and returns its name.
        public async Task<string?> ReceiveCallAsync(params string[] targets) =>
            Target(await ReceiveAsync<HubInvocationMessage>(message => targets.Contains(Target(message))));

        // The error Blazor's script shows when the circuit ends.
        public async Task<string?> ReceiveErrorAsync() =>
            (await ReceiveAsync<InvocationMessage>(message => message.Target == "JS.Error")).Arguments[0] as string;

        public async ValueTask DisposeAsync()
        {
            if (_socket.State == WebSocketState.Open)
            {
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, Ct);
            }

            _socket.Dispose();
        }

        // Only the error message's argument is read: the other browser methods' arguments fail to bind, which still
        // gives their names.
        Type IInvocationBinder.GetReturnType(string invocationId) =>
            invocationId is ConnectCircuitInvocation or PauseCircuitInvocation ? typeof(bool) : typeof(string);

        IReadOnlyList<Type> IInvocationBinder.GetParameterTypes(string methodName) => methodName switch
        {
            "JS.Error" => [typeof(string)],
            "JS.SavePersistedState" => [typeof(string), typeof(string), typeof(string)],
            _ => Type.EmptyTypes,
        };

        Type IInvocationBinder.GetStreamItemType(string streamId) => typeof(object);

        private async Task<TMessage> ReceiveAsync<TMessage>(Func<TMessage, bool> match)
            where TMessage : HubMessage
        {
            while (true)
            {
                while (_received.Count == 0)
                {
                    ReadOnlySequence<byte> input = new([.. _unread, .. await ReceiveFrameAsync()]);

                    while (_protocol.TryParseMessage(ref input, this, out var message))
                    {
                        _received.Enqueue(message);
                    }

                    _unread = input.ToArray();
                }

                if (_received.Dequeue() is TMessage received && match(received))
                {
                    return received;
                }
            }
        }

        private static string? Target(HubMessage message) => message switch
        {
            InvocationMessage invocation => invocation.Target,
            InvocationBindingFailureMessage failure => failure.Target,
            _ => null,
        };

        private ValueTask SendAsync(HubMessage message) =>
            _socket.SendAsync(_protocol.GetMessageBytes(message), WebSocketMessageType.Binary, endOfMessage: true, Ct);

        private async Task<byte[]> ReceiveFrameAsync()
        {
            var buffer = new byte[4096];
            using MemoryStream frame = new();
            WebSocketReceiveResult result;

            do
            {
                result = await _socket.ReceiveAsync(buffer, Ct);
                frame.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            return frame.ToArray();
        }
    }

    /// <summary>
    /// What Blazor's script keeps of a paused circuit: its id, its components, and the state the server sent it.
    /// </summary>
    private sealed record PausedCircuit(string CircuitId, string Operations, string RootComponents, string State)
    {
        public Task<CircuitConnection> ResumeAsync(WebApplication app, string tenant) =>
            CircuitConnection.ResumeAsync(app, tenant, this);
    }
}
