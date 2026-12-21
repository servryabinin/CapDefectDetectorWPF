using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Inspection.Wpf.Controls;
using Inspection.Wpf.Logging;
using Inspection.Wpf.ViewModels;
using Microsoft.Win32;

namespace Inspection.Wpf.Studio;

public partial class StudioWindow : Window
{
    private static readonly string[] Extensions = [".bmp", ".png", ".jpg", ".jpeg", ".tif", ".tiff"];
    private readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private readonly SemaphoreSlim worker = new(1, 1);
    private readonly StudioEditor editor;
    private StageCard[] stages = [];
    private string[] files = [];
    private string? archive;
    private int index;
    private int revision;
    private int sourceRevision;
    public RoutedCommand ZoomCommand { get; } = new();

    internal StudioWindow(StudioEditor editor)
    {
        this.editor = editor;
        InitializeComponent();
        Title = editor.Title;
        Heading.Text = editor.Heading;
        CommandBindings.Add(new CommandBinding(ZoomCommand, (_, e) =>
        {
            if (e.Parameter is StageCard { Picture: not null } card)
                new PreviewWindow(stages.Where(x => x.Picture != null).ToArray(), card) { Owner = this }.ShowDialog();
        }));
        BuildCards();
        debounce.Tick += (_, _) => { debounce.Stop(); _ = CalculateAsync(); };
        Closed += (_, _) => { debounce.Stop(); revision++; sourceRevision++; };
        if (editor.Input != null) SetSingleImage(editor.Input, editor.InputTitle);
    }

    private void BuildCards()
    {
        var steps = editor.CreateSteps(OptionChanged);
        Cards.Children.Clear();
        Grid.SetIsSharedSizeScope(Cards, editor is RecipeEditor);
        stages = new StageCard[steps.Length];
        for (int i = 0; i < steps.Length; i++)
        {
            var step = steps[i];
            var content = new StackPanel();
            content.Children.Add(new ItemsControl
            {
                ItemTemplate = (DataTemplate)FindResource(step.Template),
                ItemsSource = step.Fields
            });
            if (step.Hint != null) content.Children.Add(new TextBlock
            {
                Text = step.Hint, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 5, 0, 0)
            });
            stages[i] = new StageCard
            {
                Header = step.Header, Tag = (i + 1).ToString("00"), Margin = new Thickness(5),
                Content = step.Fields.Count > 0 || step.Hint != null ? content : null
            };
            Cards.Children.Add(stages[i]);
        }
        ArrangeCards(Viewport.ActualWidth);
    }

    private void ViewportChanged(object sender, SizeChangedEventArgs e) => ArrangeCards(e.NewSize.Width);

    private void ArrangeCards(double width)
    {
        int columns = stages.Length == 8 ? 4 : 3;
        Cards.Columns = stages.Length == 3 || width >= columns * 290 ? columns : 2;
        int rows = (stages.Length + Cards.Columns - 1) / Cards.Columns;
        Cards.MinHeight = rows * 276;
    }

    private void OpenImage(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите изображение крышки или архив кадров",
            Filter = "Изображения и архивы|*.bmp;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.zip|Все файлы|*.*"
        };
        if (dialog.ShowDialog(this) == true) SelectFile(dialog.FileName);
    }

    private void DragFile(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void DropFile(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
            SelectFile(paths[0]);
    }

    internal void SelectFile(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(full)) throw new IOException("Перетащите файл изображения.");
            if (Path.GetExtension(full).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = ZipFile.OpenRead(full);
                var entries = zip.Entries.Where(e => Extensions.Contains(Path.GetExtension(e.Name), StringComparer.OrdinalIgnoreCase))
                    .Select(e => e.FullName).ToArray();
                if (entries.Length == 0) throw new IOException("В архиве нет изображений.");
                if (entries.Distinct().Count() != entries.Length) throw new IOException("В архиве повторяются пути к изображениям.");
                archive = full;
                files = entries;
                Navigate(0);
                return;
            }
            var folder = Path.GetDirectoryName(full)!;
            var siblings = Directory.EnumerateFiles(folder)
                .Where(x => Extensions.Contains(Path.GetExtension(x), StringComparer.OrdinalIgnoreCase))
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            int selected = Array.FindIndex(siblings, x => string.Equals(x, full, StringComparison.OrdinalIgnoreCase));
            archive = null;
            files = selected >= 0 ? siblings : [full];
            Navigate(Math.Max(0,selected));
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Загрузка изображения", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private static async Task<byte[]> ReadFrame(string? sourceZip, string file)
    {
        if (sourceZip == null) return await File.ReadAllBytesAsync(file);
        // Ни один путь из ZIP не используется для записи на диск.
        using var zip = ZipFile.OpenRead(sourceZip);
        var entry = zip.GetEntry(file) ?? throw new IOException("Архив изменился. Откройте его заново.");
        if (entry.Length > 128 * 1024 * 1024) throw new IOException("Размер кадра в архиве превышает 128 МБ.");
        using var data = new MemoryStream((int)entry.Length);
        using var input = entry.Open();
        await input.CopyToAsync(data);
        return data.ToArray();
    }

    internal void Navigate(int target)
    {
        if (target < 0 || target >= files.Length) return;
        index = target;
        FileTitle.Text = Path.GetFileName(files[index]);
        FileTitle.ToolTip = archive == null ? files[index] : Path.GetFileName(archive) + "  /  " + files[index];
        Position.Text = $"{index + 1} / {files.Length}";
        Previous.IsEnabled = index > 0;
        Next.IsEnabled = index + 1 < files.Length;
        _ = LoadAsync(archive, files[index]);
    }

    private async Task LoadAsync(string? sourceZip, string file)
    {
        int request = ++sourceRevision;
        editor.Input = null;
        ClearStages();
        AcceptButton.IsEnabled = false;
        SetStatus("Загрузка кадра…");
        try
        {
            var image = await Task.Run(async () =>
            {
                var bytes = await ReadFrame(sourceZip, file);
                using var mat = OpenCvSharp.Cv2.ImDecode(bytes, OpenCvSharp.ImreadModes.Color);
                if (mat.Empty()) throw new IOException("Не удалось прочитать изображение.");
                return VisionImages.Write(mat);
            });
            if (request != sourceRevision) return;
            editor.Input = image;
            await CalculateAsync();
        }
        catch (Exception ex)
        {
            if (request == sourceRevision) SetStatus(ex.GetBaseException().Message, true);
        }
        finally { if (request == sourceRevision) AcceptButton.IsEnabled = true; }
    }

    private async void Capture(object sender, RoutedEventArgs e)
    {
        int request = ++sourceRevision;
        CameraButton.IsEnabled = AcceptButton.IsEnabled = false;
        SetStatus("Получение кадра с камеры…");
        try
        {
            var image = await editor.CaptureAsync();
            if (request != sourceRevision) return;
            SetSingleImage(image, "Кадр с камеры");
            SystemLog.Info(editor.Heading, "Получен кадр с камеры для настройки параметров");
        }
        catch (Exception ex)
        {
            if (request == sourceRevision) SetStatus(ex.GetBaseException().Message, true);
            SystemLog.Error(editor.Heading, "Не удалось получить кадр с камеры", ex);
        }
        finally
        {
            CameraButton.IsEnabled = true;
            if (request == sourceRevision) AcceptButton.IsEnabled = true;
        }
    }

    private void SetSingleImage(BitmapSource image, string title)
    {
        files = [];
        archive = null;
        index = 0;
        Previous.IsEnabled = Next.IsEnabled = false;
        Position.Text = "1 / 1";
        FileTitle.Text = title;
        FileTitle.ToolTip = null;
        editor.Input = VisionImages.Frozen(image);
        ClearStages();
        _ = CalculateAsync();
    }

    private void PreviousFile(object sender, RoutedEventArgs e) => Navigate(index - 1);
    private void NextFile(object sender, RoutedEventArgs e) => Navigate(index + 1);
    private void RunAgain(object sender, RoutedEventArgs e) => _ = CalculateAsync();

    private void Reset(object sender, RoutedEventArgs e)
    {
        editor.Reset();
        BuildCards();
        if (editor.Input is null)
            SetStatus("Восстановлены параметры по умолчанию.");
        _ = CalculateAsync();
    }

    private void Confirm(object sender, RoutedEventArgs e)
    {
        if (ValidateFields()) DialogResult = true;
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control) OpenImage(this, e);
        else if (e.Key == Key.F5) _ = CalculateAsync();
        else if (Keyboard.FocusedElement is not (TextBox or ComboBox) && e.Key == Key.Left) Navigate(index - 1);
        else if (Keyboard.FocusedElement is not (TextBox or ComboBox) && e.Key == Key.Right) Navigate(index + 1);
        else return;
        e.Handled = true;
    }

    private void OptionChanged()
    {
        if (editor.Input == null) return;
        revision++;
        debounce.Stop();
        SetStatus("Изменены параметры. Пересчёт…");
        debounce.Start();
    }

    private bool ValidateFields()
    {
        try
        {
            NumericInput.ValidateVisibleValues(Cards);
            editor.Validate();
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            SetStatus(ex.Message, true);
            return false;
        }
    }

    private void ClearStages()
    {
        revision++;
        debounce.Stop();
        Recalculate.IsEnabled = false;
        Elapsed.Text = "— мс";
        foreach (var card in stages)
        {
            card.Picture = null;
            card.Caption = "";
        }
    }

    private void SetStatus(string message, bool warning = false)
    {
        Status.Text = message;
        Status.ToolTip = message;
        Status.Foreground = warning ? Brushes.Firebrick : (Brush)FindResource("Muted");
    }

    private async Task CalculateAsync()
    {
        if (editor.Input is not { } input) return;
        debounce.Stop();
        int request = ++revision;
        Recalculate.IsEnabled = true;
        if (!ValidateFields()) return;
        SetStatus("Обработка кадра…");
        Elapsed.Text = "— мс";
        Recalculate.IsEnabled = false;
        await worker.WaitAsync();
        try
        {
            if (request != revision) return;
            var process = editor.PreparePreview(input);
            var preview = await Task.Run(process);
            if (request != revision) return;
            for (int i = 0; i < stages.Length; i++)
            {
                stages[i].Picture = preview.Pictures[i];
                stages[i].Caption = preview.Captions[i] ?? "Этап не выполнен";
            }
            Elapsed.Text = $"{preview.Milliseconds:F2} мс";
            SetStatus(preview.Status, preview.Warning);
            if (preview.HasDefect is bool defect)
            {
                var brush = defect ? Brushes.Firebrick : Brushes.ForestGreen;
                Status.Foreground = brush;
                stages[^1].CaptionBrush = brush;
            }
        }
        catch (Exception ex)
        {
            if (request != revision) return;
            ClearStages();
            stages[0].Picture = input;
            Recalculate.IsEnabled = true;
            SetStatus("Не удалось обработать кадр. " + ex.GetBaseException().Message, true);
        }
        finally
        {
            worker.Release();
            if (request == revision) Recalculate.IsEnabled = true;
        }
    }
}
