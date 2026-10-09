namespace Simform.Data.Auditing.ExternalDemo.Api.Data.Entities;

/// <summary>An employee.</summary>
/// <remarks>
/// Nothing on this type, or anywhere else in this project, knows that changes to it are audited.
/// That is entirely a property of how <c>HrDbContext</c> is configured and registered — see
/// <c>Program.cs</c> and <c>HrDbContext.OnModelCreating</c>.
/// </remarks>
public sealed class Employee
{
    /// <summary>Primary key, database-generated.</summary>
    public int Id { get; set; }

    /// <summary>A business-assigned employee number, distinct from the primary key.</summary>
    public string EmployeeNumber { get; set; } = string.Empty;

    /// <summary>First name.</summary>
    public string FirstName { get; set; } = string.Empty;

    /// <summary>Last name.</summary>
    public string LastName { get; set; } = string.Empty;

    /// <summary>Work email.</summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>Annual salary.</summary>
    public decimal Salary { get; set; }

    /// <summary>The department this employee belongs to.</summary>
    public int DepartmentId { get; set; }

    /// <summary>Navigation to the department.</summary>
    public Department? Department { get; set; }

    /// <summary>When the row was created, in UTC. Stamped by <c>HrDbContext.SaveChangesAsync</c>.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When the row was last modified, in UTC. Stamped by <c>HrDbContext.SaveChangesAsync</c>.</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}
