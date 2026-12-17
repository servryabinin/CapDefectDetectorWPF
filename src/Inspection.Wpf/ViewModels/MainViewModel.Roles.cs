using System.Diagnostics;
using Inspection.Wpf.Security;
using Inspection.Wpf.Logging;

namespace Inspection.Wpf.ViewModels;

internal sealed partial class MainViewModel
{
    private readonly Stopwatch administratorSession = new();
    private bool administrator;
    private int roleSecondsRemaining;

    public bool IsAdministrator => administrator &&
        administratorSession.Elapsed < TimeSpan.FromSeconds(equipment.Settings.AdminSessionSeconds);
    public string ProfileName => IsAdministrator ? "Администратор" : "Оператор";
    public int RoleSecondsRemaining => roleSecondsRemaining;

    public bool TryChangeRole(bool useAdministrator, string password)
    {
        if (useAdministrator && !AdminPassword.Verify(password, equipment.Settings.AdminPasswordHash))
        {
            SystemLog.Warning("Авторизация", "Отклонена попытка входа администратора: неверный пароль");
            return false;
        }

        administrator = useAdministrator;
        administratorSession.Reset();
        if (administrator)
            administratorSession.Start();
        roleSecondsRemaining = administrator ? equipment.Settings.AdminSessionSeconds : 0;
        SystemLog.Info("Авторизация", $"Активирована роль «{ProfileName}»");
        Notify();
        return true;
    }

    private void UpdateRoleTime()
    {
        if (!administrator)
            return;

        int remaining = Math.Max(0, (int)Math.Ceiling(equipment.Settings.AdminSessionSeconds -
            administratorSession.Elapsed.TotalSeconds));
        if (remaining == 0)
        {
            administrator = false;
            administratorSession.Reset();
            roleSecondsRemaining = 0;
            SystemLog.Info("Авторизация", "Время администратора истекло; активирована роль «Оператор»");
            Notify();
        }
        else if (roleSecondsRemaining != remaining)
        {
            roleSecondsRemaining = remaining;
            PropertyChanged?.Invoke(this, new(nameof(RoleSecondsRemaining)));
        }
    }

    private void RequireCameraAdministrator()
    {
        if (!IsAdministrator)
            throw new InvalidOperationException("Настройки камеры доступны только администратору.");
    }
}
