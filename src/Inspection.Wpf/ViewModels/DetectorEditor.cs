using System.ComponentModel;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Vision;
using Microsoft.Win32;
using OpenCvSharp;

namespace Inspection.Wpf.ViewModels;

internal sealed class DetectorEditor : INotifyPropertyChanged
{
    public sealed record Choice<T>(T Value, string Label);
    private readonly CapRecipe recipe;
    private readonly DefectSettings draft;
    private readonly Func<Task<BitmapSource>> captureImage;
    private bool grabbing;
    private BitmapSource? input;
    private long revision;
    private bool closed;

    public DetectorEditor(DefectType type, CapRecipe recipe, DefectSettings draft, BitmapSource? input, Func<Task<BitmapSource>> captureImage)
    {
        Type = type;
        this.recipe = recipe;
        this.draft = draft;
        this.input = input;
        this.captureImage = captureImage;
        LoadCamera = new AsyncCommand(LoadCameraAsync, () => !closed && !grabbing);
        LoadImage = new AsyncCommand(LoadAsync, () => !closed);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public DefectType Type { get; }
    public string Title => $"Настройка параметров · {DisplayName(Type)}";
    public string Status { get; private set; } = "";
    public bool HasResult => Status is "OK" or "NG";
    public string Error { get; private set; } = "";
    public ICommand LoadImage { get; }
    public AsyncCommand LoadCamera { get; }
    public StageImages Stages { get; private set; } = new(new());
    public AdaptiveThresholdTypes[] AdaptiveTypes { get; } = Enum.GetValues<AdaptiveThresholdTypes>();
    public ThresholdTypes[] ThresholdTypes { get; } = [OpenCvSharp.ThresholdTypes.Binary, OpenCvSharp.ThresholdTypes.BinaryInv];
    public MorphTypes[] MorphTypes { get; } = Enum.GetValues<MorphTypes>();
    public MorphShapes[] MorphShapes { get; } = Enum.GetValues<MorphShapes>();
    public IReadOnlyList<Choice<CapType>> CapTypes { get; } =
    [
        new(CapType.Unspecified, "Не указано"), new(CapType.Dark, "Крышка черная/коричневая"),
        new(CapType.Colorless, "Крышка бесцветная (белая, серая и т.д.)"), new(CapType.Colored, "Крышка цветная")
    ];
    public IReadOnlyList<Choice<CapContrast>> Contrasts { get; } =
    [
        new(CapContrast.Unspecified, "Не указано"),
        new(CapContrast.Low, "Крышка слабоконтрастная (желтая, оранжевая, и т.д.)"),
        new(CapContrast.High, "Крышка сильноконтрастная (зеленая, синяя и т.д.)")
    ];
    public bool CanChooseContrast => ((DefectSettings)Parameters).Underfill.CapType == CapType.Colored;
    public CapType SelectedUnderfillCapType
    {
        get => ((DefectSettings)Parameters).Underfill.CapType;
        set
        {
            var underfill = ((DefectSettings)Parameters).Underfill;
            if (underfill.CapType == value) return;
            underfill.CapType = value;
            if (value != CapType.Colored) underfill.Contrast = CapContrast.Unspecified;
            PropertyChanged?.Invoke(this, new(nameof(SelectedUnderfillCapType)));
            PropertyChanged?.Invoke(this, new(nameof(SelectedUnderfillContrast)));
            PropertyChanged?.Invoke(this, new(nameof(CanChooseContrast)));
        }
    }
    public CapContrast SelectedUnderfillContrast
    {
        get => ((DefectSettings)Parameters).Underfill.Contrast;
        set
        {
            if (!CanChooseContrast) return;
            ((DefectSettings)Parameters).Underfill.Contrast = value;
            PropertyChanged?.Invoke(this, new(nameof(SelectedUnderfillContrast)));
        }
    }
    public object Parameters => Type switch
    {
        DefectType.Ovality => draft.Ovality,
        DefectType.Inclusion => draft.Inclusion,
        DefectType.Paint => draft.Paint,
        DefectType.Obloy => draft.Obloy,
        DefectType.Underfill => draft.Underfill,
        _ => throw new ArgumentOutOfRangeException(nameof(Type))
    };

    public static string DisplayName(DefectType type) => type switch
    {
        DefectType.Ovality => "Овальность",
        DefectType.Inclusion => "Вкрапления",
        DefectType.Paint => "Непрокрас",
        DefectType.Obloy => "Облой",
        DefectType.Underfill => "Недолив",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    private async Task LoadCameraAsync()
    {
        grabbing = true;
        LoadCamera.Refresh();
        try
        {
            input = await captureImage();
            await RefreshAsync();
        }
        catch (Exception ex) { Report(ex.Message); }
        finally
        {
            grabbing = false;
            LoadCamera.Refresh();
        }
    }

    private Task LoadAsync()
    {
        var dialog = new OpenFileDialog { Filter = "Изображения|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff" };
        if (dialog.ShowDialog() != true)
            return Task.CompletedTask;
        try
        {
            input = VisionImages.Frozen(BitmapFrame.Create(new Uri(dialog.FileName),
                BitmapCreateOptions.None, BitmapCacheOption.OnLoad));
            return RefreshAsync();
        }
        catch (Exception ex)
        {
            Report(ex.Message);
            return Task.CompletedTask;
        }
    }

    public void Validate() => InspectionProcessor.Validate(draft, [Type]);

    public void Close()
    {
        closed = true;
        revision++;
    }

    public void Report(string message)
    {
        revision++;
        Error = message;
        Notify();
    }

    public async Task RefreshAsync()
    {
        if (closed || input is not { } image)
            return;
        long request = ++revision;
        try
        {
            Validate();
            var snapshot = JsonSettings.Clone(draft);
            var (views, failed) = await Task.Run(() =>
            {
                using var mat = VisionImages.Read(image);
                var views = new Dictionary<string, BitmapSource>();
                var result = InspectionProcessor.Inspect(mat, recipe, snapshot, [Type], _ => { },
                    (name, stage) => views[name] = VisionImages.Write(stage));
                return (views, result.Count > 0);
            });
            if (request != revision || closed)
                return;
            Stages = new(views);
            Status = failed ? "NG" : "OK";
            Error = "";
        }
        catch (Exception ex)
        {
            if (request != revision || closed)
                return;
            Stages = new(new() { ["Оригинал"] = image });
            Status = "";
            Error = ex.Message;
        }
        Notify();
    }

    public sealed class StageImages(Dictionary<string, BitmapSource> images)
    {
        public BitmapSource? this[string key] => images.GetValueOrDefault(key);
    }

    private void Notify()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Stages)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasResult)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Error)));
    }
}
