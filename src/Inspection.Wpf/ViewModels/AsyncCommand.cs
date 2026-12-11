using System.Windows.Input;

namespace Inspection.Wpf.ViewModels;

internal sealed class AsyncCommand(Func<Task> execute, Func<bool> enabled) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => enabled();
    public void Execute(object? parameter)
    {
        if (CanExecute(parameter))
            _ = execute();
    }

    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
