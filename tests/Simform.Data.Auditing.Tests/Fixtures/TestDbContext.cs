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

    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<LongKeyed> LongKeyed => Set<LongKeyed>();

    public DbSet<Versioned> Versioned => Set<Versioned>();

    public DbSet<SuperGadget> SuperGadgets => Set<SuperGadget>();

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

        // EF Core complex types: a nested complex property and a JSON complex collection.
        modelBuilder.Entity<Customer>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.ComplexProperty(e => e.Address, address => address.ComplexProperty(a => a.Geo));
            entity.ComplexCollection(e => e.Phones, phones => phones.ToJson());
        });

        // A natural string key at SQL Server's default string-key width (nvarchar(450)): wider than
        // the 256-character EntityId column, which is exactly the case column fitting exists for.
        modelBuilder.Entity<LongKeyed>(entity =>
        {
            entity.HasKey(e => e.Code);
            entity.Property(e => e.Code).HasMaxLength(450);
        });

        // An application-managed concurrency token: audited bulk operations compare only key and
        // token for such an entity.
        modelBuilder.Entity<Versioned>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Version).IsConcurrencyToken();
        });

        // Its name ends with "Gadget": a suffix match on EntityType would confuse it with Gadget.
        modelBuilder.Entity<SuperGadget>(entity => entity.HasKey(e => e.Id));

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

internal sealed class Customer
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public Address Address { get; set; } = new();

    public List<Phone> Phones { get; set; } = [];
}

/// <summary>A complex type (value object), with a nested complex type of its own.</summary>
internal sealed class Address
{
    public string Street { get; set; } = string.Empty;

    public string City { get; set; } = string.Empty;

    /// <summary>Masked via the attribute, inside a complex type.</summary>
    [Simform.Data.Auditing.AuditMasked]
    public string DoorCode { get; set; } = string.Empty;

    public GeoPoint Geo { get; set; } = new();
}

internal sealed class GeoPoint
{
    public double Latitude { get; set; }

    public double Longitude { get; set; }
}

/// <summary>An element of a complex collection.</summary>
internal sealed class Phone
{
    public string Kind { get; set; } = string.Empty;

    public string Number { get; set; } = string.Empty;
}

internal sealed class LongKeyed
{
    public string Code { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
}

internal sealed class Versioned
{
    public Guid Id { get; set; }

    public string Label { get; set; } = string.Empty;

    public int Version { get; set; }
}

internal sealed class SuperGadget
{
    public Guid Id { get; set; }

    public string Label { get; set; } = string.Empty;
}
