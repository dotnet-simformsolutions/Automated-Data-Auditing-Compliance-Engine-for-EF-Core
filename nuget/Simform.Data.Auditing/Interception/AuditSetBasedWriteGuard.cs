using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;

namespace Simform.Data.Auditing.Interception;

/// <summary>
/// Refuses <c>ExecuteUpdate</c> and <c>ExecuteDelete</c> against <see cref="AuditEntry"/>.
/// </summary>
/// <remarks>
/// <para>
/// Set-based statements never reach a <c>SaveChangesInterceptor</c>, so
/// <see cref="AuditImmutabilityInterceptor"/> cannot see them. This guard inspects the LINQ tree as
/// the query is compiled, which works on every provider and does not depend on SQL text. A refused
/// query is never cached, so it is refused every time.
/// </para>
/// <para>
/// Raw SQL (<c>ExecuteSql</c>), other tools and other applications are out of its reach. The
/// database grants in <c>docs/sql/audit-immutability.sql</c> are what stop those.
/// </para>
/// <para>
/// EF treats query interceptors as part of its internal service provider, so this is a stateless
/// singleton shared by every context: one instance per application rather than one per service
/// provider, which keeps EF from building a new internal provider each time.
/// </para>
/// </remarks>
public sealed class AuditSetBasedWriteGuard : IQueryExpressionInterceptor
{
    /// <summary>The shared instance <c>AddDataAuditing</c> attaches to every audited context.</summary>
    public static AuditSetBasedWriteGuard Instance { get; } = new();

    private AuditSetBasedWriteGuard()
    {
    }

    /// <inheritdoc />
    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData)
    {
        ArgumentNullException.ThrowIfNull(queryExpression);

        if (queryExpression is MethodCallExpression call
            && IsSetBasedWrite(call.Method.Name)
            && call.Arguments.Count > 0
            && TargetsAuditEntries(call.Arguments[0], eventData?.Context))
        {
            throw new AuditEntryImmutableException(
                $"{call.Method.Name} against audit records was refused. Audit records are append-only: "
                + "correcting one means writing a new record, never changing or removing an existing one. "
                + "Retention purges belong in a database job running under its own permissions.");
        }

        return queryExpression;
    }

    private static bool IsSetBasedWrite(string methodName) =>
        methodName.StartsWith("ExecuteDelete", StringComparison.Ordinal)
        || methodName.StartsWith("ExecuteUpdate", StringComparison.Ordinal);

    private static bool TargetsAuditEntries(Expression source, DbContext? context)
    {
        var elementType = source.Type.IsGenericType ? source.Type.GetGenericArguments()[0] : null;
        if (elementType is not null && typeof(AuditEntry).IsAssignableFrom(elementType))
        {
            return true;
        }

        // A projection (ExecuteUpdate over a join or anonymous type) can still write to the audit
        // table. Refuse when the element is not itself an entity and the query reads AuditEntry.
        var elementIsEntity = elementType is not null && context?.Model.FindEntityType(elementType) is not null;
        return !elementIsEntity && AuditRootFinder.Contains(source);
    }

    private sealed class AuditRootFinder : ExpressionVisitor
    {
        private bool _found;

        public static bool Contains(Expression expression)
        {
            var finder = new AuditRootFinder();
            finder.Visit(expression);
            return finder._found;
        }

        protected override Expression VisitExtension(Expression node)
        {
            if (node is EntityQueryRootExpression root
                && typeof(AuditEntry).IsAssignableFrom(root.EntityType.ClrType))
            {
                _found = true;
                return node;
            }

            return node.CanReduce ? base.VisitExtension(node) : node;
        }
    }
}
