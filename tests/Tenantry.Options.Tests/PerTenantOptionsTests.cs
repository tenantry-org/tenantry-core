using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tenantry.Options.Internal;
using Tenantry.Tests.Shared;

namespace Tenantry.Options.Tests;

/// <summary>
/// <c>ConfigurePerTenant</c>: the snapshot and the monitor give the current tenant's value, built once per tenant from the
/// ordinary configuration and the tenant, until the tenant is invalidated or the configuration changes.
/// </summary>
public sealed class PerTenantOptionsTests
{
    private static readonly TenantDescriptor<string> Acme = new() { TenantId = "acme", Name = "Acme" };
    private static readonly TenantDescriptor<string> Globex = new() { TenantId = "globex", Name = "Globex" };

    private readonly TaskCompletionSource _slowBuildStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _built;
    private string? _slowName;

    [Fact]
    public void TheSnapshotAndTheMonitor_GiveTheCurrentTenantsValue_AndTheOrdinaryOneWithoutATenant()
    {
        using var provider = Build();
        using var scope = provider.CreateScope();

        foreach (var (tenant, colour) in new[] { (Acme, "red"), (Globex, "blue"), (null, "grey") })
        {
            using var _ = tenant is null ? null : MakeCurrent(provider, tenant);

            scope.ServiceProvider.GetRequiredService<IOptionsSnapshot<BrandingOptions>>().Value.Colour.Should().Be(colour);
            provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>().CurrentValue.Colour.Should().Be(colour);
            provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>().CurrentValue.Name.Should().Be("default", "the ordinary configuration applies first");
        }
    }

    [Fact]
    public void AKeyTypeThatWritesEveryIdAlike_IsRefused_RatherThanSharingValues()
    {
        ServiceCollection services = new();
        services.AddTenantry<AlikeId>(tenant => tenant.ConfigurePerTenant(perTenant =>
            perTenant.Configure<BrandingOptions>((options, t) => options.Name = t.Name)));
        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>();

        using var acme = provider.GetRequiredService<ITenantContextSetter<AlikeId>>()
            .MakeCurrent(new TenantDescriptor<AlikeId> { TenantId = new AlikeId { Value = "acme" }, Name = "Acme" });

        monitor.Invoking(m => m.CurrentValue)
            .Should().Throw<InvalidOperationException>().WithMessage("*AlikeId.TryParse does not read back*");
    }

    [Fact]
    public void IOptions_GivesTheOrdinaryValue_WhicheverTenantIsCurrent()
    {
        using var provider = Build();

        foreach (var tenant in new[] { Acme, Globex })
        {
            using (MakeCurrent(provider, tenant))
                provider.GetRequiredService<IOptions<BrandingOptions>>().Value.Should().Match<BrandingOptions>(o => o.Colour == "grey" && o.Name == "default");
        }

        _built.Should().Be(0, "no tenant's step runs for IOptions");
    }

    [Fact]
    public void ReadingIOptionsAsATenant_LogsAWarningOnce_SinceTheCodeLikelyExpectsTheTenantsValue()
    {
        RecordingLoggers loggers = new();
        using var provider = Build(services => services.AddSingleton<ILoggerFactory>(loggers));
        var options = provider.GetRequiredService<IOptions<BrandingOptions>>();

        _ = options.Value;
        loggers.Entries.Should().BeEmpty("without a tenant the ordinary value is what is meant");

        using (MakeCurrent(provider, Acme))
            _ = options.Value;

        using (MakeCurrent(provider, Globex))
            _ = options.Value;

        loggers.Entries.Should().ContainSingle().Which.Should().Match<(string Category, int EventId, string Message)>(e =>
            e.Category == "Tenantry.Options" && e.EventId == 2008 &&
            e.Message.Contains("IOptions<BrandingOptions> was read while tenant acme is current"));
    }

    [Fact]
    public void ReadingIOptionsAsATenant_LogsNothing_WhenTheApplicationIgnoresTheWarning()
    {
        RecordingLoggers loggers = new();
        using var provider = Build(services => services
            .AddSingleton<ILoggerFactory>(loggers)
            .AddTenantry<string>(tenant => tenant.IgnoreWarnings(TenantryWarnings.OrdinaryOptionsReadAsTenant)));

        using (MakeCurrent(provider, Acme))
            provider.GetRequiredService<IOptions<BrandingOptions>>().Value.Colour.Should().Be("grey");

        loggers.Entries.Should().BeEmpty();
    }

    [Fact]
    public void ASingletonThatReadsIOptionsInItsConstructor_DoesNotKeepTheTenantThatCreatedIt()
    {
        // The usual pattern, _settings = options.CurrentValue: whatever it keeps, it keeps for every tenant.
        using var provider = Build(services => services.AddSingleton<CapturedBranding>());

        using (MakeCurrent(provider, Acme))
            provider.GetRequiredService<CapturedBranding>().Colour.Should().Be("grey");

        using (MakeCurrent(provider, Globex))
            provider.GetRequiredService<CapturedBranding>().Colour.Should().Be("grey");
    }

    [Fact]
    public void ASingletonHoldingTheMonitor_ReadsTheTenantOfTheCodeThatCallsIt()
    {
        using var provider = Build(services => services.AddSingleton<Branding>());
        var branding = provider.GetRequiredService<Branding>();

        using (MakeCurrent(provider, Acme))
            branding.Colour.Should().Be("red");

        using (MakeCurrent(provider, Globex))
            branding.Colour.Should().Be("blue");
    }

    [Fact]
    public void ASingletonHoldingTheSnapshot_FailsScopeValidation()
    {
        FluentActions.Invoking(() => Build(services => services.AddSingleton<SnapshotBranding>()))
            .Should().Throw<AggregateException>().WithMessage("*Cannot consume scoped service*IOptionsSnapshot*");
    }

    [Fact]
    public async Task ATenantsValue_IsBuiltOnce_UntilTheTenantIsInvalidated()
    {
        await using var provider = Build();
        var options = provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>();
        var tenants = provider.GetRequiredService<ITenantInvalidator<string>>();

        ReadAs(provider, options, Acme, Globex, Acme, Globex);
        _built.Should().Be(2);

        await tenants.InvalidateAsync("acme", TestContext.Current.CancellationToken);
        ReadAs(provider, options, Acme, Globex);
        _built.Should().Be(3, "only acme's value is built again");

        await tenants.InvalidateAllAsync(TestContext.Current.CancellationToken);
        ReadAs(provider, options, Acme, Globex);
        _built.Should().Be(5);
    }

    [Fact]
    public void ATenantsId_IsFormattedOncePerDescriptor_AndAgainWhenItChanges()
    {
        // A Guid, as formatting one makes a new string each time. A string id is its own text, so it would prove
        // nothing.
        var acme = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var globex = Guid.Parse("00000000-0000-0000-0000-000000000002");
        ServiceCollection services = new();
        services.AddTenantry<Guid>(tenant => tenant
            .UseInMemoryStore([new TenantDescriptor<Guid> { TenantId = acme, Name = "Acme" }])
            .ConfigurePerTenant(perTenant => perTenant.Configure<BrandingOptions>((o, t) => o.Name = t.Name)));
        using var provider = services.BuildServiceProvider(Conformance.ProviderOptions);
        var currentTenantId = provider.GetRequiredService<ICurrentTenantId>();
        var tenant = new ChangingIdTenant { TenantId = acme };

        using (provider.GetRequiredService<ITenantContextSetter<Guid>>().MakeCurrent(tenant))
        {
            var first = currentTenantId.Current;
            first.Should().Be(acme.ToString());
            currentTenantId.Current.Should().BeSameAs(first);

            tenant.TenantId = globex;
            currentTenantId.Current.Should().Be(globex.ToString());
        }
    }

    [Fact]
    public void TheTenantsStep_RunsAfterEveryOrdinaryConfigure_WhateverTheOrderTheyWereAddedIn()
    {
        using var provider = Build(services => services.Configure<BrandingOptions>(o => o.Colour = "green"));

        using (MakeCurrent(provider, Acme))
            provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>().CurrentValue.Colour.Should().Be("red");

        provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>().CurrentValue.Colour.Should().Be("green", "without a tenant");
    }

    [Fact]
    public void SeveralSteps_ApplyInTheOrderAdded_ToOneCache()
    {
        ServiceCollection services = new();
        services.AddTenantry<string>(tenant => tenant
            .UseInMemoryStore([Acme])
            .ConfigurePerTenant(perTenant => perTenant
                .Configure<BrandingOptions>((o, _) => o.Colour = "red")
                .Configure<BrandingOptions>((o, t) => o.Colour += $"-{t.Name}")));
        using var provider = services.BuildServiceProvider(Conformance.ProviderOptions);

        using (MakeCurrent(provider, Acme))
            provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>().CurrentValue.Colour.Should().Be("red-Acme");

        services.Count(d => d.ServiceType == typeof(IOptionsMonitorCache<BrandingOptions>)).Should().Be(1);
    }

    [Fact]
    public void TheBuilder_KeepsTheKeyType_ForTheStepsAndTheMethodsAfterIt()
    {
        ServiceCollection services = new();
        services.AddTenantry<string>(tenant => tenant
            .UseInMemoryStore([Acme])
            .ConfigurePerTenant(perTenant => perTenant.Configure<BrandingOptions>((o, t) => o.Name = t.TenantId.ToUpperInvariant()))
            .CacheTenants());
        using var provider = services.BuildServiceProvider(Conformance.ProviderOptions);

        using (MakeCurrent(provider, Acme))
            provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>().CurrentValue.Name.Should().Be("ACME");
    }

    [Fact]
    public void AStepWithServices_GetsAScopeOfItsOwn_WhichIsDisposedAfterIt()
    {
        ServiceCollection services = new();
        services.AddScoped<ColourSource>();
        services.AddTenantry<string>(tenant => tenant
            .UseInMemoryStore([Acme])
            .ConfigurePerTenant(perTenant => perTenant.Configure<BrandingOptions>((o, t, sp) => o.Colour = sp.GetRequiredService<ColourSource>().For(t))));
        using var provider = services.BuildServiceProvider(Conformance.ProviderOptions);

        using (MakeCurrent(provider, Acme))
            provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>().CurrentValue.Colour.Should().Be("from-store-Acme");

        ColourSource.Disposed.Should().BeGreaterThan(0);
    }

    [Fact]
    public void AnOrdinaryStepWithAScopedService_RunsOncePerTenant_WithTheFirstRequestsService()
    {
        // Pinned: a tenant's snapshot is its cached value, not one built per request as Microsoft's snapshot is.
        ServiceCollection services = new();
        services.AddScoped<SignedInUser>();
        services.AddOptions<BrandingOptions>().Configure<SignedInUser>((o, user) => o.Name = user.Name);
        services.AddTenantry<string>(tenant => tenant
            .UseInMemoryStore([Acme])
            .ConfigurePerTenant(perTenant => perTenant.Configure<BrandingOptions>((o, _) => o.Colour = "red")));
        using var provider = services.BuildServiceProvider(Conformance.ProviderOptions);
        List<string> names = [];

        foreach (var user in new[] { "ada", "grace" })
        {
            using var scope = provider.CreateScope();
            scope.ServiceProvider.GetRequiredService<SignedInUser>().Name = user;

            using (MakeCurrent(provider, Acme))
                names.Add(scope.ServiceProvider.GetRequiredService<IOptionsSnapshot<BrandingOptions>>().Value.Name);
        }

        names.Should().Equal("ada", "ada");
    }

    [Fact]
    public void AChangeToTheBoundConfiguration_ClearsEveryTenantsValue()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("Branding:Name", "first")]).Build();
        using var provider = Build(services => services.Configure<BrandingOptions>(configuration.GetSection("Branding")));
        var options = provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>();

        using (MakeCurrent(provider, Acme))
            options.CurrentValue.Name.Should().Be("first");

        configuration["Branding:Name"] = "second";
        configuration.Reload();

        using (MakeCurrent(provider, Acme))
            options.CurrentValue.Should().Match<BrandingOptions>(o => o.Name == "second" && o.Colour == "red");
    }

    [Fact]
    public void OnlyTheTypesConfiguredPerTenant_AreAffected()
    {
        using var provider = Build(services => services.Configure<OtherOptions>(o => o.Value = "plain"));

        provider.GetRequiredService<IOptions<OtherOptions>>().GetType().Assembly
            .Should().NotBeSameAs(typeof(TenantryOptionsTenantBuilderExtensions).Assembly);

        using (MakeCurrent(provider, Acme))
            provider.GetRequiredService<IOptions<OtherOptions>>().Value.Value.Should().Be("plain");
    }

    [Fact]
    public void ANamedValue_IsKeptPerTenant_AndADefaultNameStepDoesNotApplyToIt()
    {
        using var provider = Build(services => services.Configure<BrandingOptions>("print", o => o.Name = "print"));
        using var scope = provider.CreateScope();

        using (MakeCurrent(provider, Acme))
            scope.ServiceProvider.GetRequiredService<IOptionsSnapshot<BrandingOptions>>().Get("print")
                .Should().Match<BrandingOptions>(o => o.Name == "print" && o.Colour == "grey");
    }

    [Fact]
    public void ANamedStep_AppliesToItsNameOnly()
    {
        using var provider = Build(services =>
        {
            services.Configure<BrandingOptions>("print", o => o.Name = "print");
            services.Configure<BrandingOptions>("web", o => o.Name = "web");
            services.AddTenantry<string>(tenant => tenant.ConfigurePerTenant(perTenant => perTenant.Configure<BrandingOptions>("print", (o, t) => o.Colour = $"ink-{t.Name}")));
        });
        var monitor = provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>();

        using (MakeCurrent(provider, Acme))
        {
            monitor.Get("print").Should().Match<BrandingOptions>(o => o.Name == "print" && o.Colour == "ink-Acme");
            monitor.Get("web").Colour.Should().Be("grey");
            monitor.CurrentValue.Colour.Should().Be("red", "the default name keeps its own step");
        }

        using (MakeCurrent(provider, Globex))
            monitor.Get("print").Colour.Should().Be("ink-Globex");

        monitor.Get("print").Colour.Should().Be("grey", "without a tenant");
    }

    [Fact]
    public void AStepForEveryName_AppliesToTheDefaultAndEveryNamedValue()
    {
        using var provider = Build(services => services.AddTenantry<string>(tenant =>
            tenant.ConfigurePerTenant(perTenant => perTenant.ConfigureAll<BrandingOptions>((o, t, _) => o.Name = $"all-{t.Name}"))));
        var monitor = provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>();

        using (MakeCurrent(provider, Acme))
        {
            monitor.Get("anything").Name.Should().Be("all-Acme");
            monitor.CurrentValue.Should().Match<BrandingOptions>(o => o.Name == "all-Acme" && o.Colour == "red");
        }
    }

    [Fact]
    public void AStepForEveryName_WithoutServices_AppliesToTheDefaultAndEveryNamedValue()
    {
        using var provider = Build(services => services.AddTenantry<string>(tenant =>
            tenant.ConfigurePerTenant(perTenant => perTenant.ConfigureAll<BrandingOptions>((o, t) => o.Name = $"all-{t.Name}"))));
        var monitor = provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>();

        using (MakeCurrent(provider, Globex))
        {
            monitor.Get("anything").Name.Should().Be("all-Globex");
            monitor.CurrentValue.Name.Should().Be("all-Globex");
        }
    }

    [Fact]
    public void ANamedStepWithServices_ReadsThemFromAScopeOfItsOwn_ForThatNameOnly()
    {
        using var provider = Build(services =>
        {
            services.AddScoped<Ink>();
            services.AddTenantry<string>(tenant => tenant.ConfigurePerTenant(perTenant =>
                perTenant.Configure<BrandingOptions>("print", (o, t, sp) => o.Colour = $"{sp.GetRequiredService<Ink>().Name}-{t.Name}")));
        });
        var monitor = provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>();

        using (MakeCurrent(provider, Acme))
        {
            monitor.Get("print").Colour.Should().Be("ink-Acme");
            monitor.CurrentValue.Colour.Should().Be("red", "the default value is not the step's");
        }
    }

    [Fact]
    public void TheTenantsSteps_RunBeforeEveryPostConfigure_WhateverTheOrderTheyWereAddedIn()
    {
        // As an authentication handler's post-configuration does: it builds what it needs from the settings it sees.
        using var provider = Build(services =>
        {
            services.PostConfigureAll<BrandingOptions>(o => o.Name = $"built-from-{o.Colour}");
            services.AddTenantry<string>(tenant => tenant.ConfigurePerTenant(perTenant => perTenant.Configure<BrandingOptions>("print", (o, _) => o.Colour = "ink")));
        });
        var monitor = provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>();

        using (MakeCurrent(provider, Acme))
        {
            monitor.CurrentValue.Name.Should().Be("built-from-red");
            monitor.Get("print").Name.Should().Be("built-from-ink");
        }
    }

    [Fact]
    public void Validation_RunsOnEachTenantsValue_WhenItIsBuilt()
    {
        using var provider = Build(services => services.AddOptions<BrandingOptions>().Validate(o => o.Colour != "blue", "No blue."));
        var options = provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>();

        using (MakeCurrent(provider, Acme))
            options.CurrentValue.Colour.Should().Be("red");

        using (MakeCurrent(provider, Globex))
            FluentActions.Invoking(() => options.CurrentValue).Should().Throw<OptionsValidationException>().WithMessage("No blue.");
    }

    [Fact]
    public void AStepThatThrows_IsRunAgainOnTheNextRead()
    {
        var calls = 0;
        ServiceCollection services = new();
        services.AddTenantry<string>(tenant => tenant
            .UseInMemoryStore([Acme])
            .ConfigurePerTenant(perTenant => perTenant.Configure<BrandingOptions>((o, _) =>
            {
                if (++calls == 1)
                    throw new TimeoutException("The database did not answer.");

                o.Colour = "red";
            })));
        using var provider = services.BuildServiceProvider(Conformance.ProviderOptions);
        var monitor = provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>();

        using (MakeCurrent(provider, Acme))
        {
            FluentActions.Invoking(() => monitor.CurrentValue).Should().Throw<TimeoutException>();
            monitor.CurrentValue.Colour.Should().Be("red");

            using var scope = provider.CreateScope();
            scope.ServiceProvider.GetRequiredService<IOptionsSnapshot<BrandingOptions>>().Value.Colour.Should().Be("red");
        }

        calls.Should().Be(2);
    }

    [Fact]
    public async Task AReadAfterAnInvalidation_BuildsFromTheStoresTenant_NotTheCopyAnEarlierRequestCarries()
    {
        // A request resolved before the tenant changed reads the options after the invalidation.
        var store = new ChangingStore(Acme);
        ServiceCollection services = new();
        services.AddTenantry<string>(tenant => tenant
            .UseStore(_ => store)
            .ConfigurePerTenant(perTenant => perTenant.Configure<BrandingOptions>((o, t) => o.Name = t.Name)));
        await using var provider = services.BuildServiceProvider(Conformance.ProviderOptions);
        var monitor = provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>();

        using (MakeCurrent(provider, Acme))
        {
            monitor.CurrentValue.Name.Should().Be("Acme");

            store.Tenant = new TenantDescriptor<string> { TenantId = "acme", Name = "Acme Renamed" };
            await provider.GetRequiredService<ITenantInvalidator<string>>().InvalidateAsync("acme", TestContext.Current.CancellationToken);

            monitor.CurrentValue.Name.Should().Be("Acme Renamed");
        }

        using (MakeCurrent(provider, store.Tenant))
            monitor.CurrentValue.Name.Should().Be("Acme Renamed");
    }

    [Fact]
    public async Task ACopyThatDiffersFromTheStores_GetsTheStoresValue_BeforeAndAfterAnInvalidation()
    {
        var store = new ChangingStore(Acme);
        await using var provider = BuildNamedAfterTheTenant(tenant => tenant.UseStore(_ => store));
        var reader = Reader(provider);
        TenantDescriptor<string> forged = new() { TenantId = "acme", Name = "Forged" };

        reader.Names(forged, Acme).Should().Equal("Acme", "Acme");

        await provider.GetRequiredService<ITenantInvalidator<string>>()
            .InvalidateAsync("acme", TestContext.Current.CancellationToken);

        reader.Names(forged, Acme).Should().Equal("Acme", "Acme");
    }

    [Fact]
    public void IdsTheStoreDoesNotHold_AreBuiltFromTheCallersCopy_AndNotKept()
    {
        using var provider = BuildNamedAfterTheTenant(tenant => tenant.UseInMemoryStore([Acme]));
        var reader = Reader(provider);
        ITenantDescriptor<string>[] unknown =
        [
            .. Enumerable.Range(0, 1000).Select(i => new TenantDescriptor<string> { TenantId = $"x{i}", Name = $"X{i}" }),
        ];

        reader.Names(unknown).Should().Equal(unknown.Select(t => t.Name));
        reader.Names(new TenantDescriptor<string> { TenantId = "x0", Name = "X0 again" })
            .Should().Equal("X0 again");

        _built.Should().Be(1001);
        KeptValues(provider).Should().Be(0);
    }

    [Fact]
    public void WithoutAStore_TheCallersCopyIsBuiltOnceAndKept()
    {
        using var provider = BuildNamedAfterTheTenant(_ => { });
        var reader = Reader(provider);

        reader.Names(Acme, new TenantDescriptor<string> { TenantId = "acme", Name = "Other copy" })
            .Should().Equal("Acme", "Acme");

        _built.Should().Be(1);
        KeptValues(provider).Should().Be(1);
    }

    [Fact]
    public async Task ReadersSharingABuildForAnIdTheStoreDoesNotHold_EachGetTheirOwnCopysValue()
    {
        _slowName = "A";
        await using var provider = BuildNamedAfterTheTenant(tenant => tenant.UseInMemoryStore([Acme]));
        var reader = Reader(provider);

        var first = Task.Run(
            () => reader.Names(new TenantDescriptor<string> { TenantId = "x", Name = "A" }),
            TestContext.Current.CancellationToken);
        // The second read must start while the first is inside its build, or it builds alone and proves nothing.
        await _slowBuildStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var second = reader.Names(new TenantDescriptor<string> { TenantId = "x", Name = "B" });

        (await first).Should().Equal("A");
        second.Should().Equal("B");
        KeptValues(provider).Should().Be(0);
    }

    [Fact]
    public void AStoreThatAnswersWithAnotherId_GivesItsCopysValue_ButItIsNotKept()
    {
        // A store whose ids match without regard to case: invalidating "acme" would never clear a value kept as "ACME".
        using var provider = BuildNamedAfterTheTenant(tenant => tenant.UseStore(_ => new FuncStore((id, _) =>
            ValueTask.FromResult<ITenantDescriptor<string>?>(
                string.Equals(id, "acme", StringComparison.OrdinalIgnoreCase) ? Acme : null))));
        var reader = Reader(provider);

        reader.Names(new TenantDescriptor<string> { TenantId = "ACME", Name = "Forged" })
            .Should().Equal("Acme");
        KeptValues(provider).Should().Be(0);

        reader.Names(Acme).Should().Equal("Acme");
        KeptValues(provider).Should().Be(1);
    }

    [Fact]
    public async Task AStoreThatAwaitsOnTheCallersScheduler_IsReadWithoutHanging_AsNoTenant()
    {
        bool? hadTenant = null;
        await using var provider = BuildNamedAfterTheTenant(tenant => tenant.UseStore(sp =>
        {
            var ambient = sp.GetRequiredService<ITenantContext<string>>();
            return new FuncStore(async (id, ct) =>
            {
                await Task.Delay(20, ct);
                hadTenant = ambient.HasTenant;
                return id == "acme" ? Acme : null;
            });
        }));
        var reader = Reader(provider);
        TenantDescriptor<string> copy = new() { TenantId = "acme", Name = "Copy" };

        var read = Task.Factory.StartNew(
            () => reader.Names(copy),
            TestContext.Current.CancellationToken,
            TaskCreationOptions.None,
            new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler);

        (await read.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Should().Equal("Acme");
        hadTenant.Should().BeFalse("the store is read as no tenant");
    }

    [Fact]
    public async Task AStoreThatAwaitsOnTheCallersSynchronizationContext_IsReadWithoutHanging()
    {
        await using var provider = BuildNamedAfterTheTenant(tenant => tenant.UseStore(_ => new FuncStore(async (id, ct) =>
        {
            await Task.Delay(20, ct);
            return id == "acme" ? Acme : null;
        })));
        var reader = Reader(provider);
        TaskCompletionSource<List<string>> result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // A context that never runs what is posted to it: a continuation captured on it would never run.
        Thread thread = new(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new NeverRunsContext());
            try
            {
                result.SetResult(
                    reader.Names(new TenantDescriptor<string> { TenantId = "acme", Name = "Copy" }));
            }
            catch (Exception e)
            {
                result.SetException(e);
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();

        (await result.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))
            .Should().Equal("Acme");
    }

    [Fact]
    public void EveryRegistration_Resolves_InAValidatedProvider()
    {
        using var provider = Build();
        using var scope = provider.CreateScope();

        Conformance.ResolveEveryTenantryService(Services(), scope.ServiceProvider);
    }

    private ServiceCollection Services(Action<IServiceCollection>? configure = null)
    {
        ServiceCollection services = new();
        services.Configure<BrandingOptions>(o => o.Name = "default");
        services.AddTenantry<string>(tenant => tenant
            .UseInMemoryStore([Acme, Globex])
            .ConfigurePerTenant(perTenant => perTenant.Configure<BrandingOptions>((o, t) =>
            {
                _built++;
                o.Colour = t.Name == "Acme" ? "red" : "blue";
            })));
        configure?.Invoke(services);
        return services;
    }

    private ServiceProvider Build(Action<IServiceCollection>? configure = null) =>
        Services(configure).BuildServiceProvider(Conformance.ProviderOptions);

    private static IDisposable MakeCurrent(IServiceProvider provider, ITenantDescriptor<string> tenant) =>
        provider.GetRequiredService<ITenantContextSetter<string>>().MakeCurrent(tenant);

    // A provider whose step names the options after the tenant it is given, and counts its runs.
    private ServiceProvider BuildNamedAfterTheTenant(Action<ITenantBuilder<string>> store)
    {
        ServiceCollection services = new();
        services.AddTenantry<string>(tenant =>
        {
            store(tenant);
            tenant.ConfigurePerTenant(perTenant => perTenant.Configure<BrandingOptions>((o, t) =>
            {
                Interlocked.Increment(ref _built);

                if (t.Name == _slowName)
                {
                    _slowBuildStarted.TrySetResult();
                    Thread.Sleep(300);
                }

                o.Name = t.Name;
            }));
        });
        return services.BuildServiceProvider(Conformance.ProviderOptions);
    }

    private static int KeptValues(IServiceProvider provider) =>
        provider.GetRequiredService<TenantOptionsCache<BrandingOptions>>().Count;

    private static NameReader Reader(IServiceProvider provider) =>
        new(provider.GetRequiredService<ITenantContextSetter<string>>(), provider.GetRequiredService<IOptionsMonitor<BrandingOptions>>());

    // Reads the options' name as each copy of a tenant in turn.
    private sealed class NameReader(ITenantContextSetter<string> tenantContext, IOptionsMonitor<BrandingOptions> options)
    {
        public List<string> Names(params ITenantDescriptor<string>[] copies)
        {
            List<string> names = [];

            foreach (var copy in copies)
            {
                using (tenantContext.MakeCurrent(copy))
                    names.Add(options.CurrentValue.Name);
            }

            return names;
        }
    }

    private static void ReadAs(IServiceProvider provider, IOptionsMonitor<BrandingOptions> options, params ITenantDescriptor<string>[] tenants)
    {
        foreach (var tenant in tenants)
        {
            using (MakeCurrent(provider, tenant))
                _ = options.CurrentValue;
        }
    }

    public sealed class BrandingOptions
    {
        public string Colour { get; set; } = "grey";

        public string Name { get; set; } = "";
    }

    public sealed class OtherOptions
    {
        public string Value { get; set; } = "";
    }

    private sealed class Branding(IOptionsMonitor<BrandingOptions> monitor)
    {
        public string Colour => monitor.CurrentValue.Colour;
    }

    private sealed class CapturedBranding(IOptions<BrandingOptions> settings)
    {
        public string Colour { get; } = settings.Value.Colour;
    }

    // Scope validation refuses this singleton before anything reads it.
    private sealed class SnapshotBranding(IOptionsSnapshot<BrandingOptions> snapshot)
    {
        // ReSharper disable once UnusedMember.Local
        public string Colour => snapshot.Value.Colour;
    }

    private sealed class RecordingLoggers : ILoggerFactory
    {
        public List<(string Category, int EventId, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        private sealed class Logger(RecordingLoggers loggers, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                loggers.Entries.Add((category, eventId.Id, formatter(state, exception)));
        }
    }

    // A descriptor whose id the application changes after the tenant was made current.
    private sealed class ChangingIdTenant : ITenantDescriptor<Guid>
    {
        public required Guid TenantId { get; set; }

        public string Name => "Changing";
    }

    private sealed class ChangingStore(ITenantDescriptor<string> tenant) : ITenantStore<string>
    {
        public ITenantDescriptor<string> Tenant { get; set; } = tenant;

        public ValueTask<ITenantDescriptor<string>?> GetTenantAsync(string tenantId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(tenantId == Tenant.TenantId ? Tenant : null);

        public ValueTask<IReadOnlyList<ITenantDescriptor<string>>> GetAllTenantsAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<ITenantDescriptor<string>>>([Tenant]);
    }

    private sealed class Ink
    {
        public string Name { get; } = "ink";
    }

    private sealed class FuncStore(Func<string, CancellationToken, ValueTask<ITenantDescriptor<string>?>> get)
        : ITenantStore<string>
    {
        public ValueTask<ITenantDescriptor<string>?> GetTenantAsync(
            string tenantId, CancellationToken cancellationToken = default) => get(tenantId, cancellationToken);

        public ValueTask<IReadOnlyList<ITenantDescriptor<string>>> GetAllTenantsAsync(
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<ITenantDescriptor<string>>>([]);
    }

    private sealed class NeverRunsContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            // Dropped: nothing runs what is posted here.
        }
    }

    private sealed class SignedInUser
    {
        public string Name { get; set; } = "";
    }

    private sealed class ColourSource : IDisposable
    {
        public static int Disposed;

#pragma warning disable CA1822 // The test calls it on the instance it resolves in the tenant's scope
        public string For(ITenantDescriptor tenant) => $"from-store-{tenant.Name}";
#pragma warning restore CA1822

        public void Dispose() => Interlocked.Increment(ref Disposed);
    }

    // A class without a ToString() of its own.
    private sealed class AlikeId : IEquatable<AlikeId>, IParsable<AlikeId>
    {
        public required string Value { get; init; }

        public static AlikeId Parse(string s, IFormatProvider? provider) => new() { Value = s };

        public static bool TryParse(string? s, IFormatProvider? provider, [NotNullWhen(true)] out AlikeId? result)
        {
            result = s is null ? null : new AlikeId { Value = s };
            return result is not null;
        }

        public bool Equals(AlikeId? other) => other?.Value == Value;

        public override bool Equals(object? obj) => Equals(obj as AlikeId);

        public override int GetHashCode() => Value.GetHashCode(StringComparison.Ordinal);
    }
}
