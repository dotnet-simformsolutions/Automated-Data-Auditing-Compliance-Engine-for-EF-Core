namespace Simform.Data.Auditing.Tests.Identity;

/// <summary>
/// <see cref="AuditContext"/> and the providers backed by it — the ambient mechanism for hosts with
/// no request pipeline: background workers, message consumers, console applications and tests.
/// </summary>
public sealed class AuditContextTests
{
    [Fact]
    public void Nothing_set_yields_no_user_and_no_correlation_id()
    {
        AuditContext.CurrentUser.ShouldBeNull();
        AuditContext.CurrentCorrelationId.ShouldBeNull();
    }

    [Fact]
    public void SetUser_is_visible_through_AmbientCurrentUserProvider()
    {
        var user = new AuditUser("worker:queue-a");
        AuditContext.SetUser(user);
        try
        {
            new AmbientCurrentUserProvider().GetCurrentUser().ShouldBe(user);
        }
        finally
        {
            AuditContext.SetUser(null);
        }
    }

    [Fact]
    public void BeginScope_sets_and_restores_both_values()
    {
        AuditContext.CurrentUser.ShouldBeNull();
        AuditContext.CurrentCorrelationId.ShouldBeNull();

        using (AuditContext.BeginScope(new AuditUser("job:nightly-sync"), "corr-job-1"))
        {
            AuditContext.CurrentUser!.Value.UserId.ShouldBe("job:nightly-sync");
            AuditContext.CurrentCorrelationId.ShouldBe("corr-job-1");
        }

        // Restored, not merely cleared — this is what makes scopes nest correctly.
        AuditContext.CurrentUser.ShouldBeNull();
        AuditContext.CurrentCorrelationId.ShouldBeNull();
    }

    [Fact]
    public void Nested_scopes_restore_the_outer_values_on_inner_dispose()
    {
        using (AuditContext.BeginScope(new AuditUser("outer"), "corr-outer"))
        {
            using (AuditContext.BeginScope(new AuditUser("inner"), "corr-inner"))
            {
                AuditContext.CurrentUser!.Value.UserId.ShouldBe("inner");
            }

            // One message's handling calling into a helper that opens its own scope must not lose
            // the outer message's identity once the helper returns.
            AuditContext.CurrentUser!.Value.UserId.ShouldBe("outer");
            AuditContext.CurrentCorrelationId.ShouldBe("corr-outer");
        }
    }

    [Fact]
    public void Disposing_a_scope_twice_is_safe_and_restores_only_once()
    {
        AuditContext.SetUser(new AuditUser("pre-existing"));
        try
        {
            var scope = AuditContext.BeginScope(new AuditUser("scoped"));
            scope.Dispose();
            scope.Dispose();

            AuditContext.CurrentUser!.Value.UserId.ShouldBe("pre-existing");
        }
        finally
        {
            AuditContext.SetUser(null);
        }
    }

    [Fact]
    public void BeginScope_with_no_correlation_id_leaves_it_null_for_the_fallback_chain_to_fill()
    {
        using (AuditContext.BeginScope(new AuditUser("job")))
        {
            // A caller can bound only the user and let ActivityCorrelationIdProvider generate or
            // pick up a trace id, rather than being forced to supply both.
            AuditContext.CurrentCorrelationId.ShouldBeNull();
        }
    }

    [Fact]
    public async Task The_scope_flows_with_the_async_call_chain()
    {
        using (AuditContext.BeginScope(new AuditUser("async-owner")))
        {
            await Task.Delay(1);
            AuditContext.CurrentUser!.Value.UserId.ShouldBe("async-owner");

            await Task.Run(() => AuditContext.CurrentUser!.Value.UserId.ShouldBe("async-owner"));
        }
    }

    [Fact]
    public async Task Concurrent_flows_do_not_see_each_others_scope()
    {
        // The property this test exists for: two messages handled concurrently on a worker must
        // never leak one message's user into the other's audit trail.
        async Task<string?> RunWithUser(string userId, TimeSpan delay)
        {
            using (AuditContext.BeginScope(new AuditUser(userId)))
            {
                await Task.Delay(delay);
                return AuditContext.CurrentUser?.UserId;
            }
        }

        var first = RunWithUser("flow-a", TimeSpan.FromMilliseconds(30));
        var second = RunWithUser("flow-b", TimeSpan.FromMilliseconds(10));

        var results = await Task.WhenAll(first, second);

        results[0].ShouldBe("flow-a");
        results[1].ShouldBe("flow-b");
    }
}
