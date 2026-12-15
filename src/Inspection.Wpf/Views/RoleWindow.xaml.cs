using System.Windows;
using Inspection.Wpf.ViewModels;

namespace Inspection.Wpf;

public partial class RoleWindow : Window
{
    private readonly MainViewModel model;

    internal RoleWindow(MainViewModel model)
    {
        this.model = model;
        InitializeComponent();
        Role.SelectedIndex = model.IsAdministrator ? 1 : 0;
        Role.SelectionChanged += (_, _) => UpdatePassword();
        UpdatePassword();
    }

    private void UpdatePassword()
    {
        Password.Clear();
        Password.IsEnabled = Role.SelectedIndex == 1;
        Error.Text = "";
    }

    private void SignIn(object sender, RoutedEventArgs e)
    {
        if (!model.TryChangeRole(Role.SelectedIndex == 1, Password.Password))
        {
            Password.Clear();
            Error.Text = "Неверный пароль.";
            Password.Focus();
            return;
        }
        DialogResult = true;
    }
}
