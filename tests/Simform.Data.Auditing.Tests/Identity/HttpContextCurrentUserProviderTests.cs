using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Simform.Data.Auditing.AspNetCore;

namespace Simform.Data.Auditing.Tests.Identity;

/// <summary>
/// <see cref="HttpContextCurrentUserProvider"/>: claims-based resolution, configurable claim names,
/// and — the case the spec calls out explicitly — unauthenticated behaviour.
/// </summary>
public sealed class HttpContextCurrentUserProviderTests
{
    [Fact]
    public void Authenticated_request_resolves_id_name_and_tenant_from_claims()
    {
        var provider = CreateProvider(BuildAuthenticatedContext(
            new Claim("sub", "user-42"),
            new Claim("name", "Priya Shah"),
            new Claim("tid", "tenant-7")));

        var user = provider.GetCurrentUser();

        user.ShouldNotBeNull();
        user!.Value.UserId.ShouldBe("user-42");
        user.Value.UserName.ShouldBe("Priya Shah");
        user.Value.TenantId.ShouldBe("tenant-7");
    }

    [Fact]
    public void Unauthenticated_request_resolves_to_null_not_a_placeholder_principal()
    {
        var context = new DefaultHttpContext
        {
            // The default identity on a fresh ClaimsPrincipal is unauthenticated.
            User = new ClaimsPrincipal(new ClaimsIdentity()),
        };

        var provider = CreateProvider(context);

        // This is the behaviour the spec asks to be explained: no user is invented. The audit
        // record ends up with UserId = null, which is honest — an unauthenticated write must not be
        // indistinguishable from a write by a user literally named "anonymous".
        provider.GetCurrentUser().ShouldBeNull();
    }

    [Fact]
    public void No_HttpContext_at_all_resolves_to_null()
    {
        // The state outside any request — a background task started from a controller action after
        // the response has completed, for example.
        var accessor = new HttpContextAccessor { HttpContext = null };
        var provider = new HttpContextCurrentUserProvider(accessor, DefaultOptions());

        provider.GetCurrentUser().ShouldBeNull();
    }

    [Fact]
    public void Authenticated_but_missing_the_configured_id_claim_resolves_to_null()
    {
        // Authenticated is necessary but not sufficient: without a usable identifier there is
        // nothing to attribute the change to.
        var provider = CreateProvider(BuildAuthenticatedContext(new Claim("name", "no id here")));

        provider.GetCurrentUser().ShouldBeNull();
    }

    [Fact]
    public void Claim_name_is_configurable_to_a_single_custom_claim()
    {
        // The spec's example: an Entra ID access token surfaces the object id as "oid", not "sub".
        // Nothing in the package assumes any particular identity provider's claim shape.
        var options = Options.Create(new AspNetCoreAuditOptions());
        options.Value.UserIdClaimTypes.Clear();
        options.Value.UserIdClaimTypes.Add("oid");

        var context = BuildAuthenticatedContext(new Claim("oid", "entra-object-id"), new Claim("sub", "should-be-ignored"));
        var provider = new HttpContextCurrentUserProvider(new HttpContextAccessor { HttpContext = context }, options);

        provider.GetCurrentUser()!.Value.UserId.ShouldBe("entra-object-id");
    }

    [Fact]
    public void Id_claim_types_are_tried_in_configured_order()
    {
        var options = DefaultOptions();

        // "sub" is first by default; only fall through to the mapped NameIdentifier claim when it
        // is absent, which is what lets the same provider work against a raw JWT principal or one
        // ASP.NET Core has already claim-mapped.
        var context = BuildAuthenticatedContext(new Claim(ClaimTypes.NameIdentifier, "mapped-id"));
        new HttpContextCurrentUserProvider(new HttpContextAccessor { HttpContext = context }, options)
            .GetCurrentUser()!.Value.UserId.ShouldBe("mapped-id");

        var context2 = BuildAuthenticatedContext(
            new Claim("sub", "raw-sub-id"), new Claim(ClaimTypes.NameIdentifier, "mapped-id"));
        new HttpContextCurrentUserProvider(new HttpContextAccessor { HttpContext = context2 }, options)
            .GetCurrentUser()!.Value.UserId.ShouldBe("raw-sub-id");
    }

    [Fact]
    public void Username_falls_back_through_the_configured_chain_when_the_preferred_claim_is_absent()
    {
        var provider = CreateProvider(BuildAuthenticatedContext(
            new Claim("sub", "user-1"),
            new Claim(ClaimTypes.Email, "user@example.com")));

        // preferred_username, then name, then ClaimTypes.Name are all absent; email is the last
        // configured fallback.
        provider.GetCurrentUser()!.Value.UserName.ShouldBe("user@example.com");
    }

    private static HttpContextCurrentUserProvider CreateProvider(HttpContext context) =>
        new(new HttpContextAccessor { HttpContext = context }, DefaultOptions());

    private static IOptions<AspNetCoreAuditOptions> DefaultOptions() => Options.Create(new AspNetCoreAuditOptions());

    private static DefaultHttpContext BuildAuthenticatedContext(params Claim[] claims) => new()
    {
        User = new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "TestAuth")),
    };
}
