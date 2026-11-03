using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Simform.Data.Auditing.ExternalDemo.Api.Contracts;
using Simform.Data.Auditing.ExternalDemo.Api.Data;
using Simform.Data.Auditing.ExternalDemo.Api.Data.Entities;

namespace Simform.Data.Auditing.ExternalDemo.Api.Controllers;

/// <summary>
/// Departments. Every action here is a plain EF Core operation — nothing in this class knows that
/// changes are audited.
/// </summary>
/// <param name="db">The database context.</param>
[ApiController]
[Route("api/[controller]")]
public sealed class DepartmentsController(HrDbContext db) : ControllerBase
{
    /// <summary>Lists all departments.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<Department>>> GetAll(CancellationToken cancellationToken) =>
        Ok(await db.Departments.AsNoTracking().OrderBy(d => d.Name).ToListAsync(cancellationToken));

    /// <summary>Gets one department by id.</summary>
    /// <param name="id">The department id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("{id:int}")]
    public async Task<ActionResult<Department>> GetById(int id, CancellationToken cancellationToken)
    {
        var department = await db.Departments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        return department is null ? NotFound() : Ok(department);
    }

    /// <summary>
    /// Creates a department. <c>SaveChangesAsync</c> below is the only auditing-relevant line in
    /// this method, and it does not mention auditing — the interceptor does the rest.
    /// </summary>
    /// <param name="request">The department to create.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPost]
    public async Task<ActionResult<Department>> Create(DepartmentRequest request, CancellationToken cancellationToken)
    {
        var department = new Department { Name = request.Name };

        db.Departments.Add(department);
        await db.SaveChangesAsync(cancellationToken);

        return CreatedAtAction(nameof(GetById), new { id = department.Id }, department);
    }

    /// <summary>Updates a department's name.</summary>
    /// <param name="id">The department id.</param>
    /// <param name="request">The new values.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, DepartmentRequest request, CancellationToken cancellationToken)
    {
        var department = await db.Departments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (department is null)
        {
            return NotFound();
        }

        department.Name = request.Name;
        await db.SaveChangesAsync(cancellationToken);

        return NoContent();
    }
}
