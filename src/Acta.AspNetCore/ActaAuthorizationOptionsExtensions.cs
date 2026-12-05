using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Acta.AspNetCore;

/// <summary>The policies <see cref="ActaEndpointOptions.RequirePermissions"/> asks, defined from the scopes in a caller's token.</summary>
public static class ActaAuthorizationOptionsExtensions
{
    private const string Prefix = "acta";

    // The claims an identity provider puts scopes and application roles in, each as a token names it and as the JWT
    // handler maps it.
    private static readonly string[] ScopeClaimTypes =
    [
        "scope",
        "scp",
        "http://schemas.microsoft.com/identity/claims/scope",
        "roles",
        ClaimTypes.Role,
    ];

    /// <summary>
    /// Defines the four policies of <see cref="ActaPermissions"/> from the scope, scp and roles claims of an authenticated
    /// identity: <c>acta.read</c> holds read on every ledger, <c>acta.eu.read</c> on ledger <c>eu</c> alone. Admin covers
    /// control, enqueue and read; control and enqueue each cover read. The ledger asked about is the one
    /// <c>X-Acta-Ledger</c> names, else the host's own. Acta asks them only when RequirePermissions is on, and then, with
    /// no header on a hub or a host whose ledger has a name, a scope for any ledger admits the dashboard's pages,
    /// <c>GET /ledgers</c> and <c>GET /capabilities</c>. <c>RequireAuthorization("acta.read")</c> on the mount asks that
    /// one policy of every route, and admits no such caller.
    /// </summary>
    public static void AddActaScopePolicies(this AuthorizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        foreach (var permission in PermissionFilter.Permissions)
        {
            options.AddPolicy(permission, policy =>
                policy.RequireAuthenticatedUser().RequireAssertion(context => Holds(context, permission))
            );
        }
    }

    private static bool Holds(AuthorizationHandlerContext context, string permission)
    {
        // Asked outside a request, there is no ledger to ask about, and only a scope over every ledger counts.
        var http = context.Resource as HttpContext;
        var jobs = http?.RequestServices.GetService<IJobs>();
        var sent = http?.Request.Headers[LedgerSender.LedgerHeader] ?? default;
        var ledger =
            sent is [{ Length: > 0 } named] ? named
            : sent.Count == 0 ? jobs?.Ledger.Current?.LedgerName
            : null;

        // A route of the mount about the host, asked as a client that does not know the ledgers yet asks it, on a host
        // whose ledger has a name and on a hub. Every permission covers read. A route of the host's own that asks one of
        // these policies is about the host's ledger.
        var aboutHost =
            sent.Count == 0
            && (ledger is not null || jobs is { Provider: null })
            && permission == ActaPermissions.Read
            && http!.Items.ContainsKey(PermissionFilter.CallerKey)
            && http.GetEndpoint()?.Metadata.GetMetadata<ActaOperationAttribute>()?.OperationId
                is null
                    or ListLedgersEndpoint.OperationId
                    or GetCapabilitiesEndpoint.OperationId;

        var scopes = context
            .User.Identities.Where(identity => identity.IsAuthenticated)
            .SelectMany(identity => identity.Claims)
            .Where(claim => ScopeClaimTypes.Contains(claim.Type, StringComparer.Ordinal))
            .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        foreach (var scope in scopes)
        {
            // acta.read, or acta.eu.read: anything else is not a scope of Acta's and counts for nothing.
            var held = scope.Split('.') switch
            {
                [Prefix, var word] => Covers(Prefix + "." + word, permission),
                [Prefix, { Length: > 0 } name, var word] => Covers(Prefix + "." + word, aboutHost || name == ledger ? permission : null),
                _ => false,
            };
            if (held)
            {
                return true;
            }
        }

        return false;
    }

    // Whether holding one permission answers for another; null is a ledger the scope does not name.
    private static bool Covers(string held, string? asked) =>
        asked is not null
        && PermissionFilter.Permissions.Contains(held, StringComparer.Ordinal)
        && (held == asked || held == ActaPermissions.Admin || asked == ActaPermissions.Read);
}
