using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Inspection.Wpf.Controls;
using Inspection.Wpf.ViewModels;
using Inspection.Wpf.Vision;

namespace Inspection.Wpf;

public partial class DetectorWindow : Window
{
    private readonly DetectorEditor editor;
    private readonly DispatcherTimer previewTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool rendering;

    internal DetectorWindow(DetectorEditor editor)
    {
        this.editor = editor;
        InitializeComponent();
        Title = editor.Title;
        var (width, height) = editor.Type switch
        {
            DefectType.Ovality => (880, 525),
            DefectType.Inclusion => (1437, 558),
            DefectType.Paint => (1308, 586),
            DefectType.Obloy => (1535, 578),
            DefectType.Underfill => (1587, 550),
            _ => throw new ArgumentOutOfRangeException(nameof(editor))
        };
        Width = Math.Min(width, SystemParameters.WorkArea.Width);
        Height = Math.Min(height + 36, SystemParameters.WorkArea.Height);
        EditorContent.ContentTemplate = (DataTemplate)FindResource(editor.Type + "Layout");
        EditorContent.Content = editor;

        previewTimer.Tick += async (_, _) => await PreviewAsync();
        ContentRendered += OnFirstRender;
        AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => QueuePreview()));
        AddHandler(ComboBox.SelectionChangedEvent, new SelectionChangedEventHandler((_, _) => QueuePreview()));
        AddHandler(CheckBox.CheckedEvent, new RoutedEventHandler((_, _) => QueuePreview()));
        AddHandler(CheckBox.UncheckedEvent, new RoutedEventHandler((_, _) => QueuePreview()));
        AddHandler(Button.ClickEvent, new RoutedEventHandler(OnButtonClick));
    }

    private async void OnFirstRender(object? sender, EventArgs e)
    {
        ContentRendered -= OnFirstRender;
        await PreviewAsync();
    }

    private void QueuePreview()
    {
        if (!IsLoaded)
            return;
        previewTimer.Stop();
        previewTimer.Start();
    }

    private async Task PreviewAsync()
    {
        if (rendering)
            return;
        previewTimer.Stop();
        try
        {
            rendering = true;
            NumericInput.ValidateVisibleValues(EditorContent);
            await editor.RefreshAsync();
        }
        catch (Exception ex) { editor.Report(ex.Message); }
        finally { rendering = false; }
    }

    private void OnButtonClick(object sender, RoutedEventArgs e)
    {
        if (e.Source is not Button { Tag: "Accept" })
            return;
        try
        {
            NumericInput.ValidateVisibleValues(EditorContent);
            editor.Validate();
            DialogResult = true;
        }
        catch (Exception ex) { editor.Report(ex.Message); }
    }

    protected override void OnClosed(EventArgs e)
    {
        previewTimer.Stop();
        editor.Close();
        base.OnClosed(e);
    }
}
