using Npgsql;

namespace TsmDataExtractor.Data;

public static class DatabaseStartup
{
    public static async Task WaitUntilReadyAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        await using var database = NpgsqlDataSource.Create(connectionString);
        await WaitUntilReadyAsync(async () =>
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken);
        }, cancellationToken);
    }

    internal static async Task WaitUntilReadyAsync(Func<Task> connect, CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await connect();
                return;
            }
            catch (NpgsqlException ex) when (ex.IsTransient && attempt < 3 && !cancellationToken.IsCancellationRequested)
            {
                var delay = TimeSpan.FromSeconds(5 * attempt);
                Console.Error.WriteLine($"Database connection attempt {attempt}/3 failed transiently; retrying in {delay.TotalSeconds:0}s.");
                await Task.Delay(delay, cancellationToken);
            }
        }
    }
}
