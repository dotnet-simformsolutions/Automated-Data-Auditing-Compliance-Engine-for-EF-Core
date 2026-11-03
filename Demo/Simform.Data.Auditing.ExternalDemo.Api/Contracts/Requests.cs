namespace Simform.Data.Auditing.ExternalDemo.Api.Contracts;

/// <summary>Request body for creating or updating a department.</summary>
/// <param name="Name">The department name.</param>
public sealed record DepartmentRequest(string Name);

/// <summary>Request body for creating an employee.</summary>
/// <param name="EmployeeNumber">A business-assigned employee number.</param>
/// <param name="FirstName">First name.</param>
/// <param name="LastName">Last name.</param>
/// <param name="Email">Work email.</param>
/// <param name="Salary">Annual salary.</param>
/// <param name="DepartmentId">The department this employee belongs to.</param>
public sealed record CreateEmployeeRequest(
    string EmployeeNumber,
    string FirstName,
    string LastName,
    string Email,
    decimal Salary,
    int DepartmentId);

/// <summary>Request body for updating an employee.</summary>
/// <param name="FirstName">First name.</param>
/// <param name="LastName">Last name.</param>
/// <param name="Email">Work email.</param>
/// <param name="Salary">Annual salary.</param>
/// <param name="DepartmentId">The department this employee belongs to.</param>
public sealed record UpdateEmployeeRequest(
    string FirstName,
    string LastName,
    string Email,
    decimal Salary,
    int DepartmentId);

/// <summary>
/// Request body for creating several employees in one call — demonstrates that every audit record
/// produced by one request shares a single correlation id, regardless of how many entities changed.
/// </summary>
/// <param name="Employees">The employees to create, all in one <c>SaveChangesAsync</c> call.</param>
public sealed record BatchCreateEmployeesRequest(IReadOnlyList<CreateEmployeeRequest> Employees);
