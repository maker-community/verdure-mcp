using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Verdure.Mcp.Domain.Entities;
using Verdure.Mcp.Infrastructure.Data;

namespace Verdure.Mcp.Infrastructure.Services;

public sealed record ImageUsage(int Used, int Limit);

// One row per logical task. The database clock and lock are shared across pods.
public sealed class ImageQuota(McpDbContext db, IOptions<TokenValidationSettings> settings)
{
    public int Limit => Math.Max(0, settings.Value.DefaultDailyImageLimit);

    public static string? Account(ClaimsPrincipal? user) =>
        user?.Identity?.IsAuthenticated == true
            ? user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user.FindFirst("sub")?.Value
            : null;

    private Task<int> CountAsync(string account, CancellationToken ct) =>
        db.Database.SqlQuery<int>($"""
            SELECT count(*)::integer AS "Value" FROM image_quota_usage
            WHERE account_id = {account} AND state <> 'failed'
              AND usage_day = (statement_timestamp() AT TIME ZONE 'Asia/Shanghai')::date
            """).SingleAsync(ct);

    public async Task<ImageUsage> ReadAsync(string account, CancellationToken ct) =>
        new(await CountAsync(account, ct), Limit);

    public async Task<bool> ReserveAsync(string? account, string operation, CancellationToken ct,
        ImageGenerationTask? task = null)
    {
        if (string.IsNullOrWhiteSpace(account) || Limit == 0) return false;
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        // Acquire before counting in a separate statement to see the preceding transaction's commit.
        await db.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({account}, 127461))", ct);
        var added = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO image_quota_usage(operation_id, account_id, usage_day, state)
            SELECT {operation}, {account}, (statement_timestamp() AT TIME ZONE 'Asia/Shanghai')::date, 'reserved'
            WHERE (SELECT count(*) FROM image_quota_usage
                   WHERE account_id = {account} AND state <> 'failed'
                     AND usage_day = (statement_timestamp() AT TIME ZONE 'Asia/Shanghai')::date) < {Limit}
            ON CONFLICT (operation_id) DO NOTHING
            """, ct);
        if (added != 1) return false;
        if (task != null)
        {
            db.ImageGenerationTasks.Add(task);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return true;
    }

    public Task<int> CancelPendingAsync(string operation) =>
        db.Database.ExecuteSqlAsync($"""
            UPDATE image_quota_usage SET state='failed'
            WHERE operation_id={operation} AND state='reserved'
            """);

    public async Task<ImageGenerationResult?> RunAsync(string operation,
        Func<Task<ImageGenerationResult>> generate, CancellationToken ct)
    {
        // Never repeat a provider call on a redelivered Hangfire job, even after midnight.
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE image_quota_usage SET state='started'
            WHERE operation_id={operation} AND state='reserved'
            """, ct) != 1) return null;

        // No database transaction is held while waiting for the provider.
        var state = "unknown";
        try
        {
            var result = await generate();
            state = result.Success ? "succeeded" : result.OutcomeUnknown ? "unknown" : "failed";
            return result;
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE image_quota_usage SET state={state}
                WHERE operation_id={operation} AND state='started'
                """, CancellationToken.None);
        }
    }
}
