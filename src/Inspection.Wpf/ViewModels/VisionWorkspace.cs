using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Vision;
using Microsoft.Win32;

namespace Inspection.Wpf.ViewModels;

internal sealed class VisionWorkspace : INotifyPropertyChanged
{
    private readonly EquipmentSession equipment;
    private readonly Profiles<CapRecipe> recipes;
    private readonly Profiles<DefectSettings> detectors;
    private readonly Func<DetectorEditor, bool> showEditor;
    private readonly Action validateInputs;
    private bool busy;
    private CapRecipe recipe = new();
    private DefectSettings settings = new();
    private string? selectedRecipe;
    private string? selectedDetectors;
    private BitmapSource? recipeInput;
    private Dictionary<ContourStage, BitmapSource> contourStages = [];
    private readonly List<AsyncCommand> commands = [];

    public VisionWorkspace(EquipmentSession equipment, Func<DetectorEditor, bool> showEditor, Action validateInputs)
    {
        this.equipment = equipment;
        OpenStage = new StageCommand(ShowStage);
        this.showEditor = showEditor;
        this.validateInputs = validateInputs;
        recipes = new(Path.Combine(equipment.DataFolder, "recipes"), JsonSettings.ReadRecipe);
        detectors = new(Path.Combine(equipment.DataFolder, "detectors"), JsonSettings.Read<DefectSettings>);
        FindContour = Add(FindContourAsync, () => recipeInput is not null, validate: true);
        Test = Add(TestAsync, () => TestInput is not null, validate: true);
        SaveRecipe = Add(() => Completed(StoreRecipe), validate: true);
        SaveDetectors = Add(() => Completed(StoreDetectors), validate: true);
        OpenRecipeFolder = Add(() => Completed(ShowRecipeFolder));
        EditOvality = Add(() => Completed(() => Edit(DefectType.Ovality)));
        EditInclusion = Add(() => Completed(() => Edit(DefectType.Inclusion)));
        EditPaint = Add(() => Completed(() => Edit(DefectType.Paint)));
        EditObloy = Add(() => Completed(() => Edit(DefectType.Obloy)));
        EditUnderfill = Add(() => Completed(() => Edit(DefectType.Underfill)));

        Try(() =>
        {
            RefreshProfiles();
            if (equipment.Settings.Recipe is { } name && RecipeNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                LoadRecipe(name);
        });
        Try(() =>
        {
            if (equipment.Settings.Detectors is { } name && DetectorNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                LoadDetectors(name);
        });
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public CapRecipe Recipe => recipe;
    public DefectSettings Settings => settings;
    public bool CanEdit => !busy;
    public IReadOnlyList<string> RecipeNames { get; private set; } = [];
    public IReadOnlyList<string> DetectorNames { get; private set; } = [];
    public string RecipeFolder => recipes.DirectoryPath;
    public string RecipeName { get; set; } = "";
    public string DetectorName { get; set; } = "";
    public string Status { get; private set; } = "";
    public string TestStatus { get; private set; } = "";
    public ICommand OpenStage { get; }
    public ICommand FindContour { get; }
    public ICommand Test { get; }
    public ICommand SaveRecipe { get; }
    public ICommand SaveDetectors { get; }
    public ICommand OpenRecipeFolder { get; }
    public ICommand EditOvality { get; }
    public ICommand EditInclusion { get; }
    public ICommand EditPaint { get; }
    public ICommand EditObloy { get; }
    public ICommand EditUnderfill { get; }

    public bool CheckOvality { get; set; } = true;
    public bool CheckInclusion { get; set; } = true;
    public bool CheckPaint { get; set; } = true;
    public bool CheckObloy { get; set; } = true;
    public bool CheckUnderfill { get; set; } = true;
    public BitmapSource? TestInput { get; private set; }
    public BitmapSource? TestOutput { get; private set; }
    public BitmapSource? RecipePreview { get; private set; }
    public BitmapSource? Original => contourStages.GetValueOrDefault(ContourStage.Original) ?? recipeInput;
    public BitmapSource? Saturation => contourStages.GetValueOrDefault(ContourStage.Saturation);
    public BitmapSource? Color => contourStages.GetValueOrDefault(ContourStage.Color);
    public BitmapSource? Window => contourStages.GetValueOrDefault(ContourStage.Window);
    public BitmapSource? Morphology => contourStages.GetValueOrDefault(ContourStage.Morphology);
    public BitmapSource? Median => contourStages.GetValueOrDefault(ContourStage.Median);
    public BitmapSource? Canny => contourStages.GetValueOrDefault(ContourStage.Canny);
    public BitmapSource? Corrected => contourStages.GetValueOrDefault(ContourStage.Corrected);
    public IReadOnlyList<int> Windows { get; } = [1, 3, 5, 7, 9, 11, 13, 15, 17, 19, 21, 23, 25, 27, 29, 31];
    public IReadOnlyList<int> MorphSizes { get; } = Enumerable.Range(1, 15).ToArray();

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

    public bool CanChooseContrast => recipe.CapType == CapType.Colored && CanEdit;
    public bool UsesDarkContour => recipe.CapType == CapType.Dark;
    public bool UsesColorContour => !UsesDarkContour;
    public int RecipeTab => UsesDarkContour ? 1 : 0;
    public CapType SelectedCapType
    {
        get => recipe.CapType;
        set
        {
            if (recipe.CapType == value)
                return;
            recipe.CapType = value;
            if (value != CapType.Colored)
                recipe.Contrast = CapContrast.Unspecified;
            InvalidateContour();
        }
    }

    public CapContrast SelectedContrast
    {
        get => recipe.Contrast;
        set
        {
            if (recipe.CapType != CapType.Colored || recipe.Contrast == value)
                return;
            recipe.Contrast = value;
            InvalidateContour();
        }
    }

    public string? SelectedRecipe
    {
        get => selectedRecipe;
        set
        {
            if (value is not null && value != selectedRecipe)
                Try(() => LoadRecipe(value));
        }
    }

    public string? SelectedDetectors
    {
        get => selectedDetectors;
        set
        {
            if (value is not null && value != selectedDetectors)
                Try(() => LoadDetectors(value));
        }
    }

    public void SetRecipeImage(BitmapSource image)
    {
        recipeInput = VisionImages.Frozen(image);
        InvalidateContour();
    }

    public void SetTestImage(BitmapSource image)
    {
        TestInput = VisionImages.Frozen(image);
        TestOutput = null;
        TestStatus = "";
        Notify();
    }

    public void ShowStage(ContourStage stage)
    {
        if (contourStages.TryGetValue(stage, out var image))
            RecipePreview = image;
        else if (stage == ContourStage.Original)
            RecipePreview = recipeInput;
        Notify();
    }

    private void InvalidateContour()
    {
        contourStages = [];
        RecipePreview = recipeInput;
        Status = "";
        TestOutput = null;
        TestStatus = "";
        Notify();
        if (recipeInput is not null)
        {
            _ = Dispatcher.CurrentDispatcher.InvokeAsync(() =>
            {
                if (FindContour.CanExecute(null))
                    FindContour.Execute(null);
            }, DispatcherPriority.Background);
        }
    }

    private async Task FindContourAsync()
    {
        var input = recipeInput!;
        var snapshot = recipe with { };
        var stages = new Dictionary<ContourStage, BitmapSource>();
        var found = await Task.Run(() =>
        {
            using var image = VisionImages.Read(input);
            return InspectionProcessor.PreviewContour(image, snapshot, (stage, mat) => stages[stage] = VisionImages.Write(mat));
        });
        contourStages = stages;
        RecipePreview = Corrected;
        Status = found ? "Контур найден" : "Контур крышки не найден";
    }

    private async Task TestAsync()
    {
        TestOutput = null;
        TestStatus = "";
        Notify();
        var input = TestInput!;
        var currentRecipe = recipe with { };
        var currentSettings = JsonSettings.Clone(settings);
        var selected = EnabledDetectors();
        if (selected.Count == 0)
            throw new InvalidOperationException("Выберите хотя бы один детектор в таблице результатов.");
        BitmapSource? output = null;
        var defects = await Task.Run(() =>
        {
            using var image = VisionImages.Read(input);
            return InspectionProcessor.Inspect(image, currentRecipe, currentSettings, selected, mat => output = VisionImages.Write(mat));
        });
        TestOutput = output;
        TestStatus = defects.Count == 0 ? "OK" : "NG · " + string.Join(", ", defects.Select(DetectorEditor.DisplayName));
    }

    private List<DefectType> EnabledDetectors()
    {
        var result = new List<DefectType>();
        if (CheckOvality) result.Add(DefectType.Ovality);
        if (CheckInclusion) result.Add(DefectType.Inclusion);
        if (CheckPaint) result.Add(DefectType.Paint);
        if (CheckObloy) result.Add(DefectType.Obloy);
        if (CheckUnderfill) result.Add(DefectType.Underfill);
        return result;
    }

    private void Edit(DefectType type)
    {
        var draft = JsonSettings.Clone(settings);
        var editor = new DetectorEditor(type, recipe with { }, draft, TestInput ?? recipeInput);
        if (showEditor(editor))
        {
            settings = draft;
            TestOutput = null;
            TestStatus = "";
        }
    }

    private void LoadRecipe(string name)
    {
        var loaded = recipes.Read(name);
        InspectionProcessor.Validate(loaded);
        recipe = loaded;
        selectedRecipe = RecipeName = name;
        equipment.Save(equipment.Settings with { Recipe = name });
        InvalidateContour();
    }

    private void LoadDetectors(string name)
    {
        var loaded = detectors.Read(name);
        InspectionProcessor.Validate(loaded);
        selectedDetectors = DetectorName = name;
        settings = loaded;
        TestOutput = null;
        TestStatus = "";
        equipment.Save(equipment.Settings with { Detectors = name });
        Notify();
    }

    private void StoreRecipe()
    {
        InspectionProcessor.Validate(recipe);
        var named = recipe with { Name = RecipeName.Trim() };
        recipes.Write(named.Name, named);
        recipe = named;
        selectedRecipe = RecipeName = named.Name;
        RefreshProfiles();
        equipment.Save(equipment.Settings with { Recipe = named.Name });
        Status = equipment.SettingsWarning ?? "Рецепт сохранён";
    }

    private void StoreDetectors()
    {
        InspectionProcessor.Validate(settings);
        var copy = JsonSettings.Clone(settings);
        copy.Name = DetectorName.Trim();
        detectors.Write(copy.Name, copy);
        settings = copy;
        selectedDetectors = DetectorName = copy.Name;
        RefreshProfiles();
        equipment.Save(equipment.Settings with { Detectors = copy.Name });
        TestStatus = equipment.SettingsWarning ?? "Настройки детекторов сохранены";
    }

    private void RefreshProfiles()
    {
        RecipeNames = recipes.Names();
        DetectorNames = detectors.Names();
    }

    private void ShowRecipeFolder()
    {
        Directory.CreateDirectory(RecipeFolder);
        Process.Start(new ProcessStartInfo(RecipeFolder) { UseShellExecute = true });
    }

    private AsyncCommand Add(Func<Task> action, Func<bool>? allowed = null, bool validate = false)
    {
        var command = new AsyncCommand(async () =>
        {
            try
            {
                if (validate)
                    validateInputs();
                busy = true;
                Notify();
                await action();
            }
            catch (Exception ex) { ShowError(ex); }
            finally { busy = false; Notify(); }
        }, () => CanEdit && (allowed?.Invoke() ?? true));
        commands.Add(command);
        return command;
    }

    private static Task Completed(Action action)
    {
        action();
        return Task.CompletedTask;
    }

    private void Try(Action action)
    {
        try { action(); }
        catch (Exception ex) { ShowError(ex); Notify(); }
    }

    private void ShowError(Exception ex) =>
        MessageBox.Show(ex.Message, "Параметры инспекции", MessageBoxButton.OK, MessageBoxImage.Warning);

    private void Notify()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        foreach (var command in commands)
            command.Refresh();
    }

    private sealed class StageCommand(Action<ContourStage> display) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => parameter is ContourStage;
        public void Execute(object? parameter)
        {
            if (parameter is ContourStage stage)
                display(stage);
        }
    }

    public sealed record Choice<T>(T Value, string Label);
}
