using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Tenantry;
using Tenantry.EfCore;

namespace TenantryApi;

public sealed class Note : ITenantEntity<string>
{
    public int Id { get; set; }

    [MaxLength(64)]
    public string TenantId { get; set; } = string.Empty;

    [MaxLength(500)]
    public string Text { get; set; } = string.Empty;
}

// A plain DbContext: UseTenantry() in AddNotesDbContext isolates its tenant-owned entities. After you change an entity:
//   dotnet ef migrations add <Name>
public sealed class NotesDbContext(DbContextOptions<NotesDbContext> options) : DbContext(options)
{
    public DbSet<Note> Notes => Set<Note>();

    // Every query is filtered by TenantId, so lead indexes with it.
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Note>().HasIndex(note => new { note.TenantId, note.Id });
}

public static class NotesRegistration
{
    /// <summary>
    /// The one registration of <see cref="NotesDbContext"/>, which Program.cs and an isolation test both call, so the test fails
    /// if UseTenantry() is ever lost here.
    /// </summary>
    public static IServiceCollection AddNotesDbContext(
        this IServiceCollection services, Action<DbContextOptionsBuilder> database) =>
        services.AddDbContext<NotesDbContext>(options =>
        {
            database(options);

            // Filters queries and checks writes by the current tenant. An entity that is neither ITenantEntity nor marked
            // [SharedAcrossTenants] is an error, so a new table cannot be shared by every tenant by mistake.
            options.UseTenantry(isolation => isolation.OnUnmarkedEntityType = UnmarkedEntityTypeBehavior.Reject);
        });
}

public sealed record CreateNote(string Text);

public sealed record NoteResponse(int Id, string Text);
