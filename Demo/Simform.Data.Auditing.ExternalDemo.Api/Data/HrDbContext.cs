using Microsoft.EntityFrameworkCore;
using Simform.Data.Auditing;
using Simform.Data.Auditing.ExternalDemo.Api.Data.Entities;

namespace Simform.Data.Auditing.ExternalDemo.Api.Data;

/// <summary>
/// The demo's data model.
/// </summary>
/// <remarks>
/// Search this file for the word "audit" and you will find it in exactly two places, both in
/// <see cref="OnModelCreating"/>: masking <see cref="Employee.Salary"/>, and mapping the audit
/// table itself. Everything else here — the entities, the relationships, the
/// <see cref="CreatedAt"/>/<see cref="UpdatedAt"/> stamping below — is ordinary EF Core, no
/// different from a DbContext that had never heard of auditing. That is the entire point of the
/// package: the controllers that use this context perform plain <c>SaveChangesAsync</c> calls, and
/// audit records — with the one genuinely sensitive field already masked — appear anyway.
/// </remarks>
/// <param name="options">The context options.</param>
public sealed class HrDbContext(DbContextOptions<HrDbContext> options) : DbContext(options)
{
    /// <summary>Departments.</summary>
    public DbSet<Department> Departments => Set<Department>();

    /// <summary>Employees.</summary>
    public DbSet<Employee> Employees => Set<Employee>();

    /// <summary>Audit records, exposed read-only for the demo's audit-query endpoints.</summary>
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<Department>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).HasMaxLength(200).IsRequired();
        });

        modelBuilder.Entity<Employee>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.EmployeeNumber).HasMaxLength(32).IsRequired();
            entity.HasIndex(e => e.EmployeeNumber).IsUnique();
            entity.Property(e => e.FirstName).HasMaxLength(100).IsRequired();
            entity.Property(e => e.LastName).HasMaxLength(100).IsRequired();
            entity.Property(e => e.Email).HasMaxLength(320).IsRequired();
            entity.Property(e => e.Salary).HasPrecision(18, 2);

            // Compensation data: kept in the audit snapshot (a salary change is exactly the kind of
            // event an audit trail exists to prove happened) but masked, not omitted — an omitted
            // property makes a changed value indistinguishable from an unchanged one, which defeats
            // the point. Email and names stay unmasked: they identify who the row is about, which the
            // audit trail needs to stay useful, and neither is a secret in the way a salary figure is.
            entity.Property(e => e.Salary).IsAuditMasked();

            entity.HasOne(e => e.Department)
                .WithMany(d => d.Employees)
                .HasForeignKey(e => e.DepartmentId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Two auditing-aware places in this file: the IsAuditMasked() call just above, and the
        // block below, which maps AuditEntry and its indexes. The callback here carries the
        // SQL Server-specific parts (table name, column types) — the audited package itself has no
        // dependency on a relational provider, so that mapping cannot live inside it.
        modelBuilder.ApplyAuditingConfiguration(configure: audit =>
        {
            audit.ToTable("AuditEntries", "dbo");
            audit.Property(a => a.OldValues).HasColumnType("nvarchar(max)");
            audit.Property(a => a.NewValues).HasColumnType("nvarchar(max)");
            audit.Property(a => a.ChangedColumns).HasColumnType("nvarchar(max)");
            audit.Property(a => a.MetadataJson).HasColumnType("nvarchar(max)");
        });

        base.OnModelCreating(modelBuilder);
    }

    /// <inheritdoc />
    public override int SaveChanges()
    {
        StampTimestamps();
        return base.SaveChanges();
    }

    /// <inheritdoc />
    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        StampTimestamps();
        return base.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Sets <see cref="Employee.CreatedAt"/> and <see cref="Employee.UpdatedAt"/>. Ordinary business
    /// bookkeeping, unrelated to auditing — the audit trail already records when a row changed, in
    /// <c>AuditEntry.TimestampUtc</c>; these columns exist because the business entity itself wants
    /// to know, which is a different and independent concern.
    /// </summary>
    private void StampTimestamps()
    {
        var now = DateTimeOffset.UtcNow;

        foreach (var entry in ChangeTracker.Entries<Employee>())
        {
            if (entry.State == EntityState.Added)
            {
                entry.Entity.CreatedAt = now;
                entry.Entity.UpdatedAt = now;
            }
            else if (entry.State == EntityState.Modified)
            {
                entry.Entity.UpdatedAt = now;
            }
        }
    }
}
