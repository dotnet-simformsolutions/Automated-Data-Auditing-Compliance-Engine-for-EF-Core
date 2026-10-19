namespace Simform.Data.Auditing;

/// <summary>
/// Thrown when audit records could not be persisted and
/// <see cref="AuditFailureMode.FailClosed"/> is in force.
/// </summary>
/// <remarks>
/// The business write has been rolled back by the time this surfaces. That is the point: an audit
/// gap is harder to recover from than a failed request.
/// </remarks>
public sealed class AuditWriteException : Exception
{
    /// <summary>Creates an instance with the default message.</summary>
    public AuditWriteException()
        : base("Audit records could not be written and the change was rolled back.")
    {
    }

    /// <summary>Creates an instance with a message.</summary>
    /// <param name="message">The message.</param>
    public AuditWriteException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an instance with a message and an inner exception.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The underlying failure.</param>
    public AuditWriteException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown when the auditing pipeline is configured in a way that cannot work.
/// </summary>
/// <remarks>
/// Raised eagerly with an actionable message, rather than letting the problem surface later as a
/// confusing failure from inside EF Core.
/// </remarks>
public sealed class AuditingConfigurationException : Exception
{
    /// <summary>Creates an instance with the default message.</summary>
    public AuditingConfigurationException()
        : base("The auditing pipeline is misconfigured.")
    {
    }

    /// <summary>Creates an instance with a message.</summary>
    /// <param name="message">The message.</param>
    public AuditingConfigurationException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an instance with a message and an inner exception.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The underlying failure.</param>
    public AuditingConfigurationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown when an existing <see cref="AuditEntry"/> is modified or deleted.
/// </summary>
public sealed class AuditEntryImmutableException : Exception
{
    /// <summary>Creates an instance with the default message.</summary>
    public AuditEntryImmutableException()
        : base("Audit records are append-only and cannot be modified or deleted.")
    {
    }

    /// <summary>Creates an instance with a message.</summary>
    /// <param name="message">The message.</param>
    public AuditEntryImmutableException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an instance with a message and an inner exception.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The underlying failure.</param>
    public AuditEntryImmutableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown by <see cref="AuditedBulkOperations"/> when the rows a set-based operation affected are not
/// exactly the rows it read and audited, because another transaction changed them in between.
/// </summary>
/// <remarks>
/// Nothing is written: the bulk operation and its audit records are rolled back together when the
/// package opened the transaction. When the caller owns the transaction, the caller must roll it
/// back. Retrying the operation is safe.
/// </remarks>
public sealed class AuditConcurrencyException : Exception
{
    /// <summary>Creates an instance with the default message.</summary>
    public AuditConcurrencyException()
        : base("The rows affected by an audited bulk operation changed while it was running.")
    {
    }

    /// <summary>Creates an instance with a message.</summary>
    /// <param name="message">The message.</param>
    public AuditConcurrencyException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an instance with a message and an inner exception.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The underlying failure.</param>
    public AuditConcurrencyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
