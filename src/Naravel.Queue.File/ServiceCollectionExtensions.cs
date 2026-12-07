using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Naravel.Queue.Drivers;
using Naravel.Queue.Extensions;

namespace Naravel.Queue.File;

/// <summary>Registration extension methods for the file-based queue driver.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the "file" driver for every configured store whose "Driver" is "file".
    /// Reads that store's own "Path" (default "storage/netqueue/{storeName}") and
    /// "VisibilityTimeoutSeconds" (default 300), which must be greater than zero,
    /// "QuarantineMaxBytes" (default 104857600), which must be greater than zero, and
    /// "QuarantineRetentionDays" (default 30), which must be greater than zero.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the store is first resolved (not when this method runs) if its "VisibilityTimeoutSeconds" is zero, negative or NaN,
    /// or if its quarantine size or retention setting is not a positive number. The message names the store and setting, and nothing is
    /// created on disk. A visibility timeout that is not a number at all still throws <see cref="FormatException"/>, as before.
    /// </exception>
    public static IServiceCollection AddFileDriver(this IServiceCollection services, IConfiguration configuration, string sectionName = "NaravelQueue")
        => services.AddQueueDriver(configuration, "file", (provider, store) =>
        {
            var path = store.GetOrDefault("Path", Path.Combine("storage", "netqueue", store.Key));
            var configured = store.GetOrDefault("VisibilityTimeoutSeconds", "300");
            var visibilitySeconds = double.Parse(configured);
            if (!(visibilitySeconds > 0)) // written this way so that NaN is refused too
                throw new InvalidOperationException(
                    $"The File queue store '{store.Key}' has VisibilityTimeoutSeconds '{configured}', which is not greater than zero. " +
                    "Set it above the longest job; the default is 300.");

            var configuredQuarantineMaxBytes = store.GetOrDefault("QuarantineMaxBytes", "104857600");
            if (!long.TryParse(configuredQuarantineMaxBytes, NumberStyles.Integer, CultureInfo.InvariantCulture, out var quarantineMaxBytes) ||
                quarantineMaxBytes <= 0)
                throw new InvalidOperationException(
                    $"The File queue store '{store.Key}' has QuarantineMaxBytes '{configuredQuarantineMaxBytes}', which is not a positive byte count.");

            var configuredQuarantineRetentionDays = store.GetOrDefault("QuarantineRetentionDays", "30");
            if (!int.TryParse(configuredQuarantineRetentionDays, NumberStyles.Integer, CultureInfo.InvariantCulture, out var quarantineRetentionDays) ||
                quarantineRetentionDays <= 0)
                throw new InvalidOperationException(
                    $"The File queue store '{store.Key}' has QuarantineRetentionDays '{configuredQuarantineRetentionDays}', which is not a positive number of days.");

            TimeSpan quarantineRetention;
            try { quarantineRetention = TimeSpan.FromDays(quarantineRetentionDays); }
            catch (OverflowException ex)
            {
                throw new InvalidOperationException(
                    $"The File queue store '{store.Key}' has QuarantineRetentionDays '{configuredQuarantineRetentionDays}', which exceeds the supported range.",
                    ex);
            }

            return new FileQueueDriver(
                path,
                TimeSpan.FromSeconds(visibilitySeconds),
                provider.GetRequiredService<TimeProvider>(),
                quarantineMaxBytes,
                quarantineRetention,
                provider.GetService<ILogger<FileQueueDriver>>());
        }, sectionName);
}
