namespace Simform.Data.Auditing.ExternalDemo.Api.Data.Entities;

/// <summary>An organizational department.</summary>
public sealed class Department
{
    /// <summary>Primary key, database-generated.</summary>
    public int Id { get; set; }

    /// <summary>The department name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Employees currently in this department.</summary>
    public ICollection<Employee> Employees { get; } = [];
}
