using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Verdure.Mcp.Infrastructure.Data;
using Verdure.Mcp.Infrastructure.Services;

static class QuotaProbe
{
    public static async Task Check(string connection)
    {
        var options = new DbContextOptionsBuilder<McpDbContext>().UseNpgsql(connection).Options;
        var settings = Options.Create(new TokenValidationSettings { DefaultDailyImageLimit = 2 });
        var ct = CancellationToken.None;
        static void Require(bool condition)
        {
            if (!condition) throw new Exception("Account quota invariant failed");
        }
        async Task<bool> Reserve(string op)
        {
            await using var db = new McpDbContext(options);
            return await new ImageQuota(db, settings).ReserveAsync("quota-a", op, ct);
        }
        var ids = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid().ToString()).ToArray();
        var accepted = await Task.WhenAll(ids.Select(Reserve));
        var winners = ids.Where((_, i) => accepted[i]).ToArray();
        Require(winners.Length == 2);
        await using var context = new McpDbContext(options);
        var quota = new ImageQuota(context, settings);
        Require(await quota.ReserveAsync("quota-b", "independent", ct));
        Require(!await quota.ReserveAsync("", "anonymous", ct));
        int calls = 0;
        async Task Run()
        {
            await using var db = new McpDbContext(options);
            await new ImageQuota(db, settings).RunAsync(winners[0], () =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(new ImageGenerationResult { Success = true });
            }, ct);
        }
        await Task.WhenAll(Run(), Run());
        Require(calls == 1);
        await quota.RunAsync(winners[1], () => Task.FromResult(new ImageGenerationResult()), ct);
        Require(await Reserve("unknown"));
        await quota.RunAsync("unknown", () => Task.FromResult(new ImageGenerationResult { OutcomeUnknown = true }), ct);
        Require(!await Reserve("full"));
        await context.Database.ExecuteSqlRawAsync("UPDATE image_quota_usage SET usage_day=usage_day-1 WHERE account_id IN ('quota-a','quota-b')");
        Require((await quota.ReadAsync("quota-a", ct)).Used == 0);
        Require(await quota.ReserveAsync("quota-b", "today", ct));
        Require(await quota.CancelPendingAsync("independent") == 1);
        Require((await quota.ReadAsync("quota-b", ct)).Used == 1);
        await Run();
        Require(calls == 1);
    }
}
