using Npgsql;
using TsmDataExtractor.Data;

namespace TsmDataExtractor.Tests;

public class DatabaseStartupTests
{
    [Fact]
    public async Task Retries_a_connection_timeout_then_stops_on_success()
    {
        var attempts = 0;

        await DatabaseStartup.WaitUntilReadyAsync(() =>
        {
            if (++attempts == 1)
            {
                throw new NpgsqlException("Connection failed.", new TimeoutException());
            }

            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Stops_after_three_transient_failures()
    {
        var attempts = 0;
        var failure = new NpgsqlException("Connection failed.", new TimeoutException());

        var result = await Assert.ThrowsAsync<NpgsqlException>(() => DatabaseStartup.WaitUntilReadyAsync(() =>
        {
            attempts++;
            throw failure;
        }, TestContext.Current.CancellationToken));

        Assert.Same(failure, result);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task Does_not_retry_authentication_errors()
    {
        var attempts = 0;
        var failure = new PostgresException("Authentication failed.", "FATAL", "FATAL", "28P01");

        var result = await Assert.ThrowsAsync<PostgresException>(() => DatabaseStartup.WaitUntilReadyAsync(() =>
        {
            attempts++;
            throw failure;
        }, TestContext.Current.CancellationToken));

        Assert.Same(failure, result);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Cancellation_during_backoff_prevents_another_attempt()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var attempts = 0;
        var waiting = DatabaseStartup.WaitUntilReadyAsync(() =>
        {
            attempts++;
            throw new NpgsqlException("Connection failed.", new TimeoutException());
        }, cancellation.Token);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(1, attempts);
    }
}
