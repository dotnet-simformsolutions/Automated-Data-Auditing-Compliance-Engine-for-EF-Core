using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Simform.Data.Auditing.ExternalDemo.Api.Contracts;
using Simform.Data.Auditing.ExternalDemo.Api.Data;
using Simform.Data.Auditing.ExternalDemo.Api.Data.Entities;

namespace Simform.Data.Auditing.ExternalDemo.Api.Controllers;

/// <summary>
/// Employees. Every action here is a plain EF Core operation — no controller in this project calls
/// into the auditing package, constructs an audit record, or knows the audit table exists.
/// </summary>
/// <param name="db">The database context.</param>
[ApiController]
[Route("api/[controller]")]
public sealed class EmployeesController(HrDbContext db) : ControllerBase
{
    /// <summary>Lists all employees.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<Employee>>> GetAll(CancellationToken cancellationToken) =>
        Ok(await db.Employees.AsNoTracking().OrderBy(e => e.EmployeeNumber).ToListAsync(cancellationToken));

    /// <summary>Gets one employee by id.</summary>
    /// <param name="id">The employee id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("{id:int}")]
    public async Task<ActionResult<Employee>> GetById(int id, CancellationToken cancellationToken)
    {
        var employee = await db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
        return employee is null ? NotFound() : Ok(employee);
    }

    /// <summary>
    /// Creates an employee.
    /// </summary>
    /// <remarks>
    /// Demonstration point 1–2 from the walkthrough: this is nothing but an <c>Add</c> and a
    /// <c>SaveChangesAsync</c>. An <c>Added</c> <c>AuditEntry</c> — with <c>NewValues</c> populated
    /// and <c>OldValues</c> null — appears in <c>GET /api/audits</c> afterwards with no further
    /// action from this method.
    /// </remarks>
    /// <param name="request">The employee to create.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPost]
    public async Task<ActionResult<Employee>> Create(CreateEmployeeRequest request, CancellationToken cancellationToken)
    {
        var employee = new Employee
        {
            EmployeeNumber = request.EmployeeNumber,
            FirstName = request.FirstName,
            LastName = request.LastName,
            Email = request.Email,
            Salary = request.Salary,
            DepartmentId = request.DepartmentId,
        };

        db.Employees.Add(employee);
        await db.SaveChangesAsync(cancellationToken);

        return CreatedAtAction(nameof(GetById), new { id = employee.Id }, employee);
    }

    /// <summary>
    /// Creates several employees in one request.
    /// </summary>
    /// <remarks>
    /// Demonstration point 7 from the walkthrough: every employee here is added to the same
    /// <see cref="HrDbContext"/> and saved in a single <c>SaveChangesAsync</c> call, so every
    /// resulting <c>AuditEntry</c> shares one <c>CorrelationId</c> — visible by calling
    /// <c>GET /api/audits?correlationId={id}</c> with the id returned in the response headers of
    /// this call (or from any of the created employees' own audit history).
    /// </remarks>
    /// <param name="request">The employees to create together.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPost("batch")]
    public async Task<ActionResult<IReadOnlyList<Employee>>> CreateBatch(
        BatchCreateEmployeesRequest request,
        CancellationToken cancellationToken)
    {
        var employees = new List<Employee>(request.Employees.Count);

        foreach (var item in request.Employees)
        {
            var employee = new Employee
            {
                EmployeeNumber = item.EmployeeNumber,
                FirstName = item.FirstName,
                LastName = item.LastName,
                Email = item.Email,
                Salary = item.Salary,
                DepartmentId = item.DepartmentId,
            };

            employees.Add(employee);
            db.Employees.Add(employee);
        }

        // One SaveChangesAsync call for every employee added above: one audit batch, one shared
        // correlation id, N Added AuditEntry rows.
        await db.SaveChangesAsync(cancellationToken);

        return Ok(employees);
    }

    /// <summary>
    /// Updates an employee.
    /// </summary>
    /// <remarks>
    /// Demonstration point 3–4: the resulting <c>Modified</c> <c>AuditEntry</c> carries both
    /// <c>OldValues</c> (what the row held before this call) and <c>NewValues</c> (what it holds
    /// after), with <c>ChangedColumns</c> naming only the properties actually changed.
    /// </remarks>
    /// <param name="id">The employee id.</param>
    /// <param name="request">The new values.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, UpdateEmployeeRequest request, CancellationToken cancellationToken)
    {
        var employee = await db.Employees.FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (employee is null)
        {
            return NotFound();
        }

        employee.FirstName = request.FirstName;
        employee.LastName = request.LastName;
        employee.Email = request.Email;
        employee.Salary = request.Salary;
        employee.DepartmentId = request.DepartmentId;

        await db.SaveChangesAsync(cancellationToken);

        return NoContent();
    }

    /// <summary>
    /// Deletes an employee.
    /// </summary>
    /// <remarks>
    /// Demonstration point 5–6: the resulting <c>Deleted</c> <c>AuditEntry</c> carries
    /// <c>OldValues</c> — the full state of the row just before it was removed — with
    /// <c>NewValues</c> null.
    /// </remarks>
    /// <param name="id">The employee id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken cancellationToken)
    {
        var employee = await db.Employees.FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (employee is null)
        {
            return NotFound();
        }

        db.Employees.Remove(employee);
        await db.SaveChangesAsync(cancellationToken);

        return NoContent();
    }
}
