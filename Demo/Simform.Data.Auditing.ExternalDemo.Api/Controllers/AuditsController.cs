using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Simform.Data.Auditing;
using Simform.Data.Auditing.ExternalDemo.Api.Data;

namespace Simform.Data.Auditing.ExternalDemo.Api.Controllers;

/// <summary>
/// Read-only access to the audit trail the package generates automatically.
/// </summary>
/// <remarks>
/// This is the only controller in the project that queries <see cref="AuditEntry"/> at all — and
/// even here, it only *reads* the table. Nothing anywhere writes an <see cref="AuditEntry"/>
/// directly; every row visible through these two endpoints was produced by
/// <c>AuditSaveChangesInterceptor</c> reacting to an ordinary <c>SaveChangesAsync</c> call in
/// <see cref="DepartmentsController"/> or <see cref="EmployeesController"/>.
/// <para>
/// The trail holds personal data, and this demo has no authentication, so the endpoints answer only
/// in Development and return 404 everywhere else. A real application would put them behind an
/// authorization policy for auditors instead.
/// </para>
/// </remarks>
/// <param name="db">The database context.</param>
/// <param name="environment">The hosting environment, used to refuse requests outside Development.</param>
[ApiController]
[Route("api/audits")]
public sealed class AuditsController(HrDbContext db, IWebHostEnvironment environment) : ControllerBase
{
    private const int MaxRows = 500;

    /// <summary>
    /// Recent audit entries, most recent first.
    /// </summary>
    /// <param name="correlationId">
    /// Optional. Filters to the entries produced by one logical request — see
    /// <see cref="EmployeesController.CreateBatch"/> for a call that produces several entries
    /// sharing a single correlation id.
    /// </param>
    /// <param name="take">Maximum rows to return. Defaults to 50, capped at 500.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<AuditEntry>>> GetRecent(
        [FromQuery] string? correlationId,
        [FromQuery] int take,
        CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        var query = db.AuditEntries.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            query = query.Where(a => a.CorrelationId == correlationId);
        }

        var entries = await query
            .OrderByDescending(a => a.TimestampUtc)
            .Take(take <= 0 ? 50 : Math.Min(take, MaxRows))
            .ToListAsync(cancellationToken);

        return Ok(entries);
    }

    /// <summary>
    /// The full audit history of one entity, most recent first.
    /// </summary>
    /// <param name="entityType">
    /// The entity type's short name — e.g. <c>Employee</c> or <c>Department</c> — resolved to the
    /// model's entity type, whose full name is then matched exactly (an index seek, and never another
    /// type whose name merely ends the same way).
    /// </param>
    /// <param name="entityId">The entity's primary key, rendered as <see cref="AuditEntry.EntityId"/> stores it.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <remarks>Returns at most the 500 most recent entries.</remarks>
    [HttpGet("{entityType}/{entityId}")]
    public async Task<ActionResult<IReadOnlyList<AuditEntry>>> GetHistory(
        string entityType,
        string entityId,
        CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        var type = db.Model.GetEntityTypes()
            .FirstOrDefault(t => string.Equals(t.ClrType.Name, entityType, StringComparison.OrdinalIgnoreCase));
        if (type is null)
        {
            return NotFound();
        }

        // In typed code, prefer db.AuditEntries.ForEntity<Employee>(db, id): it also applies the
        // stored form of keys too long for the EntityId column.
        var typeName = type.Name;
        var entries = await db.AuditEntries
            .AsNoTracking()
            .Where(a => a.EntityType == typeName && a.EntityId == entityId)
            .OrderByDescending(a => a.TimestampUtc)
            .Take(MaxRows)
            .ToListAsync(cancellationToken);

        return Ok(entries);
    }
}
