using System;
using Avalonia.Controls.Notifications;

namespace CollimationCircles.Services
{
    public interface INotificationService
    {
        void Initialize(WindowNotificationManager manager);
        void ShowInfo(string title, string message);
        void ShowSuccess(string title, string message);
        void ShowWarning(string title, string message);
        void ShowError(string title, string message);
    }

    public class NotificationService : INotificationService
    {
        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

        private WindowNotificationManager? _manager;

        public void Initialize(WindowNotificationManager manager)
        {
            ArgumentNullException.ThrowIfNull(manager);
            _manager = manager;
        }

        public void ShowInfo(string title, string message) =>
            Show(title, message, NotificationType.Information);

        public void ShowSuccess(string title, string message) =>
            Show(title, message, NotificationType.Success);

        public void ShowWarning(string title, string message) =>
            Show(title, message, NotificationType.Warning);

        public void ShowError(string title, string message) =>
            Show(title, message, NotificationType.Error);

        private void Show(string title, string message, NotificationType type)
        {
            if (_manager is null)
            {
                logger.Warn($"Notification dropped before initialization: {title} - {message}");
                return;
            }

            _manager.Show(new Notification(title, message, type));
        }
    }
}
