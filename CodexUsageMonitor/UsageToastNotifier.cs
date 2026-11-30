using System.Diagnostics;
using System.Security;
using System.Xml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;

namespace CodexUsageMonitor;

/// <summary>Sends retained Windows toasts and dispatches notification clicks to the tray UI.</summary>
internal sealed class UsageToastNotifier : IDisposable
{
    private const string DetailsAction = "usage-details";
    private const string NotificationTag = "usage-threshold";
    private const string NotificationGroup = "usage-monitor";
    private readonly Control dispatcher = new();
    private readonly Action showDetails;
    private readonly AppNotificationManager? manager;
    private readonly bool registered;
    private volatile bool disposed;

    /// <summary>Registers this executable for notifications and handles a retained toast launching the app.</summary>
    /// <param name="showDetails">The action to run on the creating Windows Forms thread when a toast is clicked.</param>
    public UsageToastNotifier(Action showDetails)
    {
        this.showDetails = showDetails;
        // The tray app has no main form. Create a handle before registration so
        // even an activation arriving before Application.Run can be queued.
        _ = this.dispatcher.Handle;
        try
        {
            if (!AppNotificationManager.IsSupported()) return;
            this.manager = AppNotificationManager.Default;
            // Subscribing first makes Windows route later clicks to this process.
            this.manager.NotificationInvoked += OnNotificationInvoked;
            this.manager.Register();
            this.registered = true;

            // The first click that launches a stopped app is supplied through
            // AppLifecycle; subsequent clicks arrive through NotificationInvoked.
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activation.Kind == ExtendedActivationKind.AppNotification
                && activation.Data is AppNotificationActivatedEventArgs args)
            {
                HandleActivation(args);
            }
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Could not initialize usage notifications: {exception.Message}");
        }
    }

    /// <summary>Replaces the previous alert with a reminder that stays visible until the user acts on it.</summary>
    /// <param name="body">The formatted threshold crossings to display.</param>
    public void Show(string body)
    {
        if (!this.registered || this.disposed) return;

        try
        {
            // Escaping markup does not reject invalid XML characters, so validate first.
            var escapedBody = SecurityElement.Escape(XmlConvert.VerifyXmlChars(body));
            // Reminders need a button to stay visible; system activation dismisses
            // the notification without launching the app.
            var payload = $"""
                <toast scenario="reminder" launch="action={DetailsAction}">
                    <visual>
                        <binding template="ToastGeneric">
                            <text>Codex usage threshold reached</text>
                            <text>{escapedBody}</text>
                        </binding>
                    </visual>
                    <actions>
                        <action content="Dismiss" arguments="dismiss" activationType="system" />
                    </actions>
                </toast>
                """;
            var notification = new AppNotification(payload)
            {
                // A stable tag/group replaces the previous banner and history entry,
                // including an alert retained from an earlier run of the app.
                Tag = NotificationTag,
                Group = NotificationGroup
            };
            this.manager!.Show(notification);
        }
        catch (Exception exception)
        {
            // Notification failures must not invalidate a successful usage reading.
            Debug.WriteLine($"Could not display usage notification: {exception.Message}");
        }
    }

    /// <summary>Receives notification clicks on a Windows callback thread.</summary>
    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args) =>
        HandleActivation(args);

    /// <summary>Queues recognized activations on the UI thread, tolerating shutdown races.</summary>
    private void HandleActivation(AppNotificationActivatedEventArgs args)
    {
        if (this.disposed || !args.Arguments.TryGetValue("action", out var action) || action != DetailsAction) return;
        try
        {
            this.dispatcher.BeginInvoke(() =>
            {
                if (!this.disposed) { this.showDetails(); }
            });
        }
        catch (InvalidOperationException)
        {
            // The UI handle can be destroyed between the callback and BeginInvoke.
        }
    }

    /// <summary>Releases the active COM callback and UI handle while preserving retained notifications.</summary>
    public void Dispose()
    {
        if (this.disposed) return;
        this.disposed = true;
        try
        {
            if (this.manager is not null)
            {
                this.manager.NotificationInvoked -= OnNotificationInvoked;
                // UnregisterAll would remove the registration needed for a
                // retained toast to launch the executable after it has exited.
                if (this.registered) { this.manager.Unregister(); }
            }
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Could not unregister usage notifications: {exception.Message}");
        }
        finally
        {
            this.dispatcher.Dispose();
        }
    }
}
