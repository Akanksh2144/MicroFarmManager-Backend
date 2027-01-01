using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Operations;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Integrations;

/// <summary>Tells the worker that someone just started an import, so it doesn't wait for its next look.</summary>
public sealed class CustomerImportBell
{
    private readonly SemaphoreSlim _rings = new(0);

    public void Ring() => _rings.Release();

    public Task WaitAsync(TimeSpan longest, CancellationToken cancellationToken) => _rings.WaitAsync(longest, cancellationToken);
}

/// <summary>
/// Brings in the customers of the files brands started, a few hundred rows at a time. It looks in the database for
/// running ones, so an import goes on when its page is closed and after a restart.
/// </summary>
public sealed class CustomerImportWorker(
    ILogger<CustomerImportWorker> logger,
    IServiceScopeFactory scopeFactory,
    CustomerImportBell bell,
    WorkerHeartbeats heartbeats) : BackgroundService
{
    private const string Name = "Customer files";
    private const int RowsAtOnce = 200;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        heartbeats.Expect(Name, Interval * 20);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                await BringInDueAsync(scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>(), logger, stoppingToken).ConfigureAwait(false);
                heartbeats.Succeeded(Name);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                heartbeats.Failed(Name);
                logger.LogError(exception, "Bringing in customers from files failed.");
            }

            try
            {
                await bell.WaitAsync(Interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Works through every running import, some rows of each in turn, so a big file doesn't hold up another brand's.
    /// One that fails waits for the next look. Files that were read and never brought in are removed after a day.
    /// </summary>
    public static async Task BringInDueAsync(NpgsqlDataSource dataSource, ILogger logger, CancellationToken cancellationToken)
    {
        await using (var forget = dataSource.CreateCommand("select private.forget_customer_files()"))
        {
            await forget.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var failed = new HashSet<Guid>();
        while (await RunningAsync(dataSource, cancellationToken).ConfigureAwait(false) is { Count: > 0 } running
               && running.Any(id => !failed.Contains(id)))
        {
            foreach (var id in running.Where(id => !failed.Contains(id)))
            {
                try
                {
                    await using var next = dataSource.CreateCommand("select private.bring_in_customers(@id, @rows)");
                    next.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("rows", NpgsqlDbType.Integer, RowsAtOnce);
                    await next.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (NpgsqlException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    failed.Add(id);
                    logger.LogError(exception, "Customer import {ImportId} stopped partway. It goes on at the next look.", id);
                }
            }
        }
    }

    private static async Task<List<Guid>> RunningAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        var ids = new List<Guid>();
        await using var find = dataSource.CreateCommand("select id from public.customer_imports where state = 'running' order by started_at, id");
        await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }
}
