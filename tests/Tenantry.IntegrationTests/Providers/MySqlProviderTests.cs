using AwesomeAssertions;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Testcontainers.MySql;

[assembly: AssemblyFixture(typeof(Tenantry.IntegrationTests.Providers.MySqlFixture))]

namespace Tenantry.IntegrationTests.Providers;

/// <summary>MySQL through Microting's provider, a fork of Pomelo's with releases for EF Core 10 and 11.</summary>
public sealed class MySqlFixture : DatabaseFixture
{
    internal static readonly ServerVersion Version = new MySqlServerVersion(new Version(8, 4, 0));

    protected override IDatabaseContainer Container => DatabaseContainers.MySql;

    public override DbContextOptionsBuilder UseProvider(DbContextOptionsBuilder options) =>
        options.UseMySql(ConnectionString, Version);

    public override string WithDatabase(string database) =>
        new MySqlConnectionStringBuilder(ConnectionString) { Database = database }.ConnectionString;

    public override string Quote(string identifier) => $"`{identifier}`";
}

public sealed class MySqlWriteIsolationTests(MySqlFixture fixture) : ProviderWriteIsolationTests(fixture);

public sealed class MySqlPooledDatabasePerTenantTests(MySqlFixture fixture) : ProviderPooledDatabasePerTenantTests(fixture);

public sealed class MySqlPooledGuardTests(MySqlFixture fixture) : ProviderPooledGuardTests(fixture);

/// <summary>MySQL's default collation ignores case (event 2007).</summary>
public sealed class MySqlTenantIdCollationTests
{
    [Fact]
    public void StringTenantIdsWithoutACollation_AreLoggedAsEvent2007() =>
        TenantIdCollationTests.Warnings<UncollatedContext, string>(UseMySql).Should().ContainSingle()
            .Which.Message.Should().Contain("'UncollatedContext' has string tenant ids in tables whose TenantId column has no collation: Order.");

    [Fact]
    public void ACollationOnTheTable_SilencesIt() =>
        TenantIdCollationTests.Warnings<TableCollationContext, string>(UseMySql).Should().BeEmpty();

    [Fact]
    public void ACollationOnTheColumn_SilencesIt() =>
        TenantIdCollationTests.Warnings<ColumnCollationContext, string>(UseMySql).Should().BeEmpty();

    [Fact]
    public void ACollationOnTheModel_SilencesIt() =>
        TenantIdCollationTests.Warnings<ModelCollationContext, string>(UseMySql).Should().BeEmpty();

    private sealed class ModelCollationContext(DbContextOptions options) : TenantIdCollationTests.ModelContext(options, modelBuilder =>
    {
        RelationalModelBuilderExtensions.UseCollation(modelBuilder, "utf8mb4_0900_bin");
        modelBuilder.Entity<TenantIdCollationTests.Order>();
    });

    private static DbContextOptionsBuilder<TContext> UseMySql<TContext>(DbContextOptionsBuilder<TContext> options)
        where TContext : DbContext =>
        options.UseMySql("Server=unused", MySqlFixture.Version);

    private sealed class UncollatedContext(DbContextOptions options) : TenantIdCollationTests.ModelContext(options, modelBuilder =>
        modelBuilder.Entity<TenantIdCollationTests.Order>());

    private sealed class TableCollationContext(DbContextOptions options) : TenantIdCollationTests.ModelContext(options, modelBuilder =>
        modelBuilder.Entity<TenantIdCollationTests.Order>().UseCollation("utf8mb4_0900_bin"));

    private sealed class ColumnCollationContext(DbContextOptions options) : TenantIdCollationTests.ModelContext(options, modelBuilder =>
        modelBuilder.Entity<TenantIdCollationTests.Order>().Property(order => order.TenantId).UseCollation("utf8mb4_0900_bin"));
}

internal static partial class DatabaseContainers
{
    // Root, because the database-per-tenant tests create a database per tenant.
    public static IDatabaseContainer MySql { get; } =
        new MySqlBuilder(ContainerImages.MySql).WithUsername("root").Build();

    static partial void AddMySql(List<(string Name, IDatabaseContainer Container)> containers) =>
        containers.Add(("MySQL", MySql));
}
