using Hangfire;
using Hangfire.PostgreSql;
using Verdure.Mcp.Server.Tools;

await ImageProbe.Check();
var cs = new Npgsql.NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1", Port = int.Parse(args[0]), Database = "postgres",
    Username = "postgres", Password = Console.ReadLine()
};
await QuotaProbe.Check(cs.ConnectionString);
GlobalConfiguration.Configuration.SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer().UseRecommendedSerializerSettings()
    .UsePostgreSqlStorage(s => s.UseNpgsqlConnection(cs.ConnectionString));
var client = new BackgroundJobClient();
// Missing image and disconnected device keep the test free of external calls.
var id = Guid.NewGuid();
var immediate = client.Enqueue<ImageGenerationBackgroundJob>(j => j.ExecuteAsync(id, CancellationToken.None));
var delayed = client.Schedule<MusicPushBackgroundJob>(
    j => j.ExecuteAsync("test", "https://example.invalid", "test", CancellationToken.None),
    TimeSpan.FromSeconds(3));
using var connection = JobStorage.Current.GetConnection();
string? State(string job) => connection.GetStateData(job)?.Name;
if (State(delayed) != "Scheduled") throw new Exception("Expected scheduled job");
for (var i = 0; i < 50; i++)
{
    if (State(immediate) == "Succeeded" && State(delayed) == "Succeeded") return;
    await Task.Delay(1000);
}
throw new Exception($"Unexpected states: {State(immediate)}, {State(delayed)}");
