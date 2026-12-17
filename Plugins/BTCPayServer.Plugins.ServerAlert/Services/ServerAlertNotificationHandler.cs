using System;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Plugins.ServerAlert.Data;

namespace BTCPayServer.Plugins.ServerAlert.Services;

internal class ServerAlertNotificationHandler : INotificationHandler
{
    public const string NotificationType = "serveralert_announcement";
    string INotificationHandler.NotificationType => NotificationType;

    public Type NotificationBlobType => typeof(ServerAlertAnnouncement);

    public (string identifier, string name)[] Meta =>  new[] { (NotificationType, "Server Alert") };

    public void FillViewModel(object notification, NotificationViewModel vm)
    {
        if (notification is not ServerAlertAnnouncement data) return;

        var severityPrefix = data.Severity switch
        {
            AnnouncementSeverity.Critical => "CRITICAL: ",
            AnnouncementSeverity.Warning => "WARNING: ",
            _ => ""
        };
        vm.Identifier = NotificationType;
        vm.Body = $"{severityPrefix}{data.Title}: {Truncate(data.Message, 100)}";
    }

    private static string Truncate(string s, int max) => string.IsNullOrEmpty(s) ? string.Empty : s.Length <= max ? s : s[..max] + "…";

}
