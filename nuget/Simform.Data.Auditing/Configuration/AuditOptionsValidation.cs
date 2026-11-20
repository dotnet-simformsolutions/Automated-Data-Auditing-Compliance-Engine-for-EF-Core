using Microsoft.Extensions.Options;
using Simform.Data.Auditing.AspNetCore;

namespace Simform.Data.Auditing;

/// <summary>
/// Rejects <see cref="AuditOptions"/> that would make every audited save fail or record nothing.
/// </summary>
/// <remarks>
/// Under the fail-closed default, a bad value from configuration would otherwise start cleanly and
/// turn into an application-wide write outage on the first save. Validation runs at host start
/// (<c>ValidateOnStart</c>) and, without a host, the first time the options are resolved.
/// </remarks>
internal sealed class AuditOptionsValidator : IValidateOptions<AuditOptions>
{
    public ValidateOptionsResult Validate(string? name, AuditOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();

        if (options.MaxValueLength < AuditOptions.MinimumMaxValueLength)
        {
            failures.Add(
                $"{nameof(AuditOptions.MaxValueLength)} is {options.MaxValueLength}; it must be at least "
                + $"{AuditOptions.MinimumMaxValueLength}.");
        }

        if (options.BulkOperationMaxRows is <= 0)
        {
            failures.Add(
                $"{nameof(AuditOptions.BulkOperationMaxRows)} is {options.BulkOperationMaxRows}; it must be "
                + "greater than zero, or null for no limit.");
        }

        if (options.MaskText is null)
        {
            failures.Add($"{nameof(AuditOptions.MaskText)} must not be null.");
        }

        if (options.SensitivePropertyNames is null
            || options.NonSensitivePropertyNames is null
            || options.SensitiveEntityProperties is null
            || options.IgnoredEntities is null
            || options.IgnoredProperties is null)
        {
            failures.Add(
                $"{nameof(AuditOptions.SensitivePropertyNames)}, {nameof(AuditOptions.NonSensitivePropertyNames)}, "
                + $"{nameof(AuditOptions.SensitiveEntityProperties)}, "
                + $"{nameof(AuditOptions.IgnoredEntities)} and {nameof(AuditOptions.IgnoredProperties)} must not be null.");
        }
        else
        {
            foreach (var rule in options.SensitiveEntityProperties)
            {
                var separator = rule?.LastIndexOf('.') ?? -1;
                if (separator <= 0 || separator == rule!.Length - 1)
                {
                    failures.Add(
                        $"{nameof(AuditOptions.SensitiveEntityProperties)} entry '{rule}' must have the form "
                        + "'TypeName.PropertyName'.");
                }
            }
        }

        CheckDefined(options.FailureMode, nameof(AuditOptions.FailureMode), failures);
        CheckDefined(options.CaptureMode, nameof(AuditOptions.CaptureMode), failures);
        CheckDefined(options.ModifiedValues, nameof(AuditOptions.ModifiedValues), failures);
        CheckDefined(options.OwnedEntities, nameof(AuditOptions.OwnedEntities), failures);
        CheckDefined(options.SensitiveBehavior, nameof(AuditOptions.SensitiveBehavior), failures);
        CheckDefined(options.IdGeneration, nameof(AuditOptions.IdGeneration), failures);

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void CheckDefined<TEnum>(TEnum value, string name, List<string> failures)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            failures.Add($"{name} has the undefined value {value}.");
        }
    }
}

/// <summary>Rejects <see cref="AspNetCoreAuditOptions"/> that would break correlation handling.</summary>
internal sealed class AspNetCoreAuditOptionsValidator : IValidateOptions<AspNetCoreAuditOptions>
{
    public ValidateOptionsResult Validate(string? name, AspNetCoreAuditOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.CorrelationHeader))
        {
            failures.Add($"{nameof(AspNetCoreAuditOptions.CorrelationHeader)} must not be empty.");
        }

        if (options.MaxCorrelationIdLength <= 0)
        {
            failures.Add(
                $"{nameof(AspNetCoreAuditOptions.MaxCorrelationIdLength)} is {options.MaxCorrelationIdLength}; "
                + "it must be greater than zero.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
