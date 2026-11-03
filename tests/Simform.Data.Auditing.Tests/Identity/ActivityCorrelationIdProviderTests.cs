using System.Diagnostics;

namespace Simform.Data.Auditing.Tests.Identity;

/// <summary>
/// <see cref="ActivityCorrelationIdProvider"/>: the default outside ASP.NET Core, and the fallback
/// chain that makes an audit trail joinable to a distributed trace without any host-specific code.
/// </summary>
public sealed class ActivityCorrelationIdProviderTests
{
    [Fact]
    public void With_nothing_ambient_a_value_is_still_always_returned()
    {
        var id = new ActivityCorrelationIdProvider().GetCorrelationId();

        // The contract is "always returns a value, generating one if nothing is ambient" — never
        // null, never empty.
        id.ShouldNotBeNullOrWhiteSpace();
        Should.NotThrow(() => Guid.ParseExact(id, "D"));
    }

    [Fact]
    public void An_ambient_AuditContext_correlation_id_takes_precedence()
    {
        using (AuditContext.BeginScope(user: null, correlationId: "explicit-corr-id"))
        {
            new ActivityCorrelationIdProvider().GetCorrelationId().ShouldBe("explicit-corr-id");
        }
    }

    [Fact]
    public void An_active_W3C_activity_supplies_the_trace_id()
    {
        using var source = new ActivitySource("Simform.Data.Auditing.Tests");
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);

        using var activity = source.StartActivity("test-operation");
        activity.ShouldNotBeNull("the listener must be registered before the activity starts");

        var id = new ActivityCorrelationIdProvider().GetCorrelationId();

        // This is the point of preferring the trace id: an audit row can be pivoted straight into
        // the distributed trace that produced it.
        id.ShouldBe(activity!.TraceId.ToHexString());
    }

    [Fact]
    public void Two_calls_with_no_ambient_state_generate_different_ids()
    {
        var provider = new ActivityCorrelationIdProvider();

        provider.GetCorrelationId().ShouldNotBe(provider.GetCorrelationId());
    }
}
