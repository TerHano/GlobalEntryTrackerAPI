using Database.Entities;
using Database.Entities.NotificationSettings;
using Database.Repositories;
using Microsoft.Extensions.Logging;
using Service.Dto;
using Service.Enum;
using Service.Notification;

namespace Service;

public class NotificationManagerService(
    ILogger<NotificationManagerService> logger,
    UserNotificationRepository userNotificationRepository,
    IServiceProvider serviceProvider)
{
    /// <summary>
    ///     Sends the alert on every enabled channel that is under its daily cap. Channel failures are
    ///     logged, not thrown.
    /// </summary>
    /// <returns>True if at least one channel delivered the alert.</returns>
    public async Task<bool> SendAppointmentAvailableNotifications(
        List<LocationAppointmentDto> locationAppointments,
        AppointmentLocationEntity appointmentLocation, string userId,
        NotificationDeliveryContext deliveryContext)
    {
        var userNotification =
            await userNotificationRepository.GetUserWithNotificationSettings(userId);

        var discordSettings = userNotification.DiscordNotificationSettings;
        var emailSettings = userNotification.EmailNotificationSettings;

        var discordAllowed = IsWithinDailyLimit(discordSettings);
        var emailAllowed = IsWithinDailyLimit(emailSettings);

        var discordTask = discordAllowed
            ? SendNotificationForService(NotificationServiceType.Discord, locationAppointments,
                appointmentLocation, discordSettings, deliveryContext, userId)
            : Task.FromResult(false);
        var emailTask = emailAllowed
            ? SendNotificationForService(NotificationServiceType.Email, locationAppointments,
                appointmentLocation, emailSettings, deliveryContext, userId)
            : Task.FromResult(false);

        await Task.WhenAll(discordTask, emailTask);
        var discordSent = discordTask.Result;
        var emailSent = emailTask.Result;

        // Only count messages that actually went out against the daily cap.
        if (discordSent && discordSettings != null)
            IncrementDailyCount(discordSettings);
        if (emailSent && emailSettings != null)
            IncrementDailyCount(emailSettings);

        if (discordSent || emailSent)
            await userNotificationRepository.UpdateChannelNotificationCounts(
                discordSent ? discordSettings : null,
                emailSent ? emailSettings : null);

        return discordSent || emailSent;
    }

    public async Task SendTestMessageForService<T>(NotificationServiceType notificationServiceType,
        T notificationSettings)
    {
        var service = GetNotificationInstanceForService(notificationServiceType);
        if (service == null) throw new ApplicationException("No service found");
        await service.SendTestNotification(notificationSettings);
    }

    private static bool IsWithinDailyLimit(INotificationSettings? settings)
    {
        if (settings == null || !settings.Enabled) return false;
        if (!settings.MaxNotificationsPerDay.HasValue) return true;

        // Reset the rolling window if more than 24 hours have passed
        if (settings.DailyNotificationWindowStart.HasValue &&
            DateTime.UtcNow > settings.DailyNotificationWindowStart.Value.AddHours(24))
        {
            settings.DailyNotificationCount = 0;
            settings.DailyNotificationWindowStart = null;
        }

        return settings.DailyNotificationCount < settings.MaxNotificationsPerDay.Value;
    }

    private static void IncrementDailyCount(INotificationSettings settings)
    {
        if (settings.DailyNotificationWindowStart == null)
            settings.DailyNotificationWindowStart = DateTime.UtcNow;
        settings.DailyNotificationCount++;
    }

    /// <returns>True if the channel delivered the message; false if it failed.</returns>
    private async Task<bool> SendNotificationForService<T>(NotificationServiceType serviceType,
        List<LocationAppointmentDto> locationAppointments,
        AppointmentLocationEntity locationInformation, T userNotificationSettings,
        NotificationDeliveryContext deliveryContext, string userId)
    {
        var service = GetNotificationInstanceForService(serviceType);
        if (service == null)
        {
            logger.LogError("Service not found");
            return false;
        }

        try
        {
            await service.SendNotification(locationAppointments, locationInformation,
                userNotificationSettings, deliveryContext);
            return true;
        }
        catch (Exception ex)
        {
            // A dead webhook or SMTP failure is a per-user, per-channel problem. Swallow it here so
            // the user's other channel still counts and the rest of the batch carries on.
            logger.LogError(ex, "{Channel} notification failed for user {UserId}", serviceType,
                userId);
            return false;
        }
    }

    private INotificationService? GetNotificationInstanceForService(
        NotificationServiceType notificationServiceType)
    {
        Type serviceType;
        switch (notificationServiceType)
        {
            case NotificationServiceType.Discord:
                serviceType = typeof(DiscordNotificationService);
                break;
            case NotificationServiceType.Email:
                serviceType = typeof(EmailNotificationService);
                break;
            default:
                throw new ApplicationException("Unknown notification service type");
        }

        return (INotificationService?)serviceProvider.GetService(
            serviceType);
    }
}