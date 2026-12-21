using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Inspection.Wpf.RecipeStudio;

public partial class PreviewWindow : Window
{
    private readonly StageCard[] steps;
    private int index;
    private bool zoomed;

    public PreviewWindow(StageCard[] available, StageCard selected)
    {
        InitializeComponent();
        steps = available;
        MaxWidth = SystemParameters.WorkArea.Width;
        MaxHeight = SystemParameters.WorkArea.Height;
        ShowStage(Array.IndexOf(steps, selected));
    }

    private void ShowStage(int n)
    {
        index = (n + steps.Length) % steps.Length;
        var step = steps[index];
        Title = StageTitle.Text = $"{step.Tag}   {step.Header}";
        Picture.Source = step.Picture;
        Info.Text = step.Caption;
        SetScale();
    }
    private void Back(object sender, RoutedEventArgs e) => ShowStage(index - 1);
    private void Forward(object sender, RoutedEventArgs e) => ShowStage(index + 1);
    private void ToggleZoom(object sender, RoutedEventArgs e)
    {
        zoomed = !zoomed;
        SetScale();
        if (zoomed)
            Dispatcher.InvokeAsync(() =>
            {
                Viewer.ScrollToHorizontalOffset(Viewer.ScrollableWidth / 2);
                Viewer.ScrollToVerticalOffset(Viewer.ScrollableHeight / 2);
            }, System.Windows.Threading.DispatcherPriority.Loaded);
    }
    private void SetScale()
    {
        Viewer.HorizontalScrollBarVisibility = Viewer.VerticalScrollBarVisibility =
            zoomed ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        Picture.Width = zoomed ? Picture.Source.Width * 2 : double.NaN;
        Picture.Height = zoomed ? Picture.Source.Height * 2 : double.NaN;
        RenderOptions.SetBitmapScalingMode(Picture,zoomed ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
        Zoom.Content = zoomed ? "Вписать в окно" : "Увеличить ×2";
    }
    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Left) ShowStage(index - 1);
        else if (e.Key == Key.Right) ShowStage(index + 1);
        else return;
        e.Handled = true;
    }
}
