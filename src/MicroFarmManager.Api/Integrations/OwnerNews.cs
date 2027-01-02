using MicroFarmManager.Api.Orders;
using Npgsql;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Emails a brand's owners at once, for news that shouldn't wait for the next round of <see cref="PlatformFeeWorker"/>.
/// What can't go out now, that round tries again.
/// </summary>
public sealed class OwnerNews(NpgsqlDataSource dataSource, IEmailSender email, IConfiguration configuration, ILogger<OwnerNews> logger)
{
    /// <returns>Whether something went out.</returns>
    public async Task<bool> SendAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        try
        {
            return await BillNotices.EmailDueAsync(
                dataSource, email, SupabaseInviteEmailSender.WebUrl(configuration), organizationId,
                (id, exception) => logger.LogError(exception, "Emailing a brand about {Notice} failed.", id), cancellationToken) > 0;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // It's saved already, and that's what was asked for.
            logger.LogError(exception, "Emailing {Organization} failed.", organizationId);
            return false;
        }
    }
}
