using Dapper;
using ISTDocAi.Application.Common.Interfaces.DocAi.Persistence;
using ISTDocAi.Infrastructure.Data.Sql.DocAi;
using ISTDocAi.Infrastructure.Configuration.DocAi;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
namespace ISTDocAi.Infrastructure.Data.Repositories.DocAi;

public sealed class SqlRetentionRepository : IRetention
{
    // [S15] without its 13-month part. S15 itself is frozen, so a test keeps these lines equal to it.
    internal const string KeepOldResults = """
        EXEC dbo.ReconcilePageReservations;

        WHILE 1 = 1
        BEGIN
            DELETE TOP (5000) FROM dbo.WebhookDeliveries
            WHERE Status IN ('Delivered', 'Superseded')
              AND COALESCE(DeliveredAtUtc, CreatedAtUtc) < DATEADD(day, -90, SYSUTCDATETIME());
            IF @@ROWCOUNT < 5000 BREAK;
        END
        """;

    private readonly SqlExecution execution;
    private readonly IOptions<RetentionOptions> options;
    internal SqlRetentionRepository(SqlExecution execution, IOptions<RetentionOptions> options)
    {
        this.execution = execution;
        this.options = options;
    }

    public async Task RunAsync(CancellationToken cancellationToken) => _ = options.Value.DeleteOldResults
        ? await execution.Execute("S15", null, cancellationToken)
        : await execution.ExecuteRetention(KeepOldResults, cancellationToken);
}
