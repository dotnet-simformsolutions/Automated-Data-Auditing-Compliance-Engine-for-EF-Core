using Microsoft.EntityFrameworkCore;

namespace Simform.Data.Auditing.Tests.Fixtures;

/// <summary>A small model covering the cases the interceptor has to get right.</summary>
/// <param name="options">The context options.</param>
internal sealed class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options)
{
    public DbSet<Widget> Widgets => Set<Widget>();

    public DbSet<Gadget> Gadgets => Set<Gadget>();

    public DbSet<TenantItem> TenantItems => Set<TenantItem>();

    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<Ignored> Ignored => Set<Ignored>();

    public DbSet<CodedItem> CodedItems => Set<CodedItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Widget>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedOnAdd();
            entity.OwnsOne(e => e.Location);
            entity.Property<string>("Region");
        });

        modelBuilder.Entity<Gadget>(entity => entity.HasKey(e => e.Id));

        // A composite primary key.
        modelBuilder.Entity<TenantItem>(entity => entity.HasKey(e => new { e.TenantId, e.ItemCode }));

        modelBuilder.Entity<Account>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.PasswordHash).IsAuditMasked();
            entity.Property(e => e.Notes).IsAuditIgnored();
        });

        modelBuilder.Entity<Ignored>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.IsAuditIgnored();
        });

        // A string primary key.
        modelBuilder.Entity<CodedItem>(entity =>
        {
            entity.HasKey(e => e.Code);
            entity.Property(e => e.Code).HasMaxLength(64);
        });

        modelBuilder.ApplyAuditingConfiguration();
    }
}

internal sealed class Widget
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public decimal Price { get; set; }

    public Location Location { get; set; } = new();
}

internal sealed class Location
{
    public string City { get; set; } = string.Empty;

    public string Country { get; set; } = string.Empty;
}

internal sealed class Gadget
{
    public Guid Id { get; set; }

    public string Label { get; set; } = string.Empty;
}

internal sealed class TenantItem
{
    public int TenantId { get; set; }

    public string ItemCode { get; set; } = string.Empty;

    public int Quantity { get; set; }
}

internal sealed class Account
{
    public Guid Id { get; set; }

    public string UserName { get; set; } = string.Empty;

    /// <summary>Masked via model configuration in <see cref="TestDbContext.OnModelCreating"/>.</summary>
    public string PasswordHash { get; set; } = string.Empty;

    public string RefreshToken { get; set; } = string.Empty;

    /// <summary>Excluded via model configuration in <see cref="TestDbContext.OnModelCreating"/>.</summary>
    public string Notes { get; set; } = string.Empty;

    /// <summary>Masked via the <see cref="AuditMaskedAttribute"/> directly — mechanism 1.</summary>
    [Simform.Data.Auditing.AuditMasked]
    public string RecoveryCode { get; set; } = string.Empty;

    /// <summary>Excluded via the <see cref="AuditIgnoreAttribute"/> directly — mechanism 1.</summary>
    [Simform.Data.Auditing.AuditIgnore]
    public string InternalRating { get; set; } = string.Empty;
}

internal sealed class CodedItem
{
    public string Code { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string Confidential { get; set; } = string.Empty;
}

internal sealed class Ignored
{
    public int Id { get; set; }

    public string Value { get; set; } = string.Empty;
}
