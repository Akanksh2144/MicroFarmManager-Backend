using MicroFarmManager.Infrastructure.Realtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MicroFarmManager.Infrastructure.Push;

public static class PushServiceCollectionExtensions
{
    /// <summary>
    /// Enables FCM pushes when <c>Push:FirebaseServiceAccountJson</c> or
    /// <c>Push:FirebaseServiceAccountPath</c> is configured; otherwise does nothing.
    /// Every replica that registers this pushes each event, so run the API as a single replica.
    /// </summary>
    public static IServiceCollection AddMicroFarmPush(this IServiceCollection services, IConfiguration configuration)
    {
        var json = configuration["Push:FirebaseServiceAccountJson"];
        var path = configuration["Push:FirebaseServiceAccountPath"];
        if (string.IsNullOrWhiteSpace(json) && !string.IsNullOrWhiteSpace(path))
        {
            if (!File.Exists(path))
            {
                throw new InvalidOperationException($"Push:FirebaseServiceAccountPath points at '{path}', which does not exist.");
            }

            json = File.ReadAllText(path);
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return services;
        }

        services.AddSingleton(FirebaseServiceAccount.Parse(json));
        services.AddSingleton<FcmSender>();
        services.AddSingleton<IPushSender>(provider => provider.GetRequiredService<FcmSender>());
        services.AddHostedService<BuyerPushWorker>();
        services.AddHostedService<CustomerPushWorker>();
        services.AddSingleton<PushDispatcher>();
        services.AddSingleton<IRealtimeEventObserver>(provider => provider.GetRequiredService<PushDispatcher>());
        services.AddHostedService(provider => provider.GetRequiredService<PushDispatcher>());
        return services;
    }
}
