using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Inspection.Wpf.Equipment;
using Inspection.Camera;
using Inspection.Wpf.Archive;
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
    private readonly Func<Task<BitmapSource>> captureImage;
    private readonly ImageArchive archive;
    private bool busy;
    private readonly DispatcherTimer previewTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private bool refreshing;
    private bool recipePreviewPending;
    private bool detectorPreviewPending;
    private long editRevision;
    private CapRecipe recipe = new();
    private DefectSettings settings = new();
    private DefectSettings analysisSettingsSnapshot = new();
    private readonly HashSet<DefectType> enabledDetectors;
    private DefectType[] enabledSnapshot = [];
    private bool isAnalyzing;
    private string? selectedRecipe;
    private string? selectedDetectors;
    private BitmapSource? recipeInput;
    private Dictionary<ContourStage, BitmapSource> contourStages = [];
    private readonly List<AsyncCommand> commands = [];

    public VisionWorkspace(EquipmentSession equipment, Func<DetectorEditor, bool> showEditor, Action validateInputs, Func<Task<BitmapSource>> captureImage)
    {
        this.equipment = equipment;
        enabledDetectors = (equipment.Settings.EnabledDetectors ?? Enum.GetValues<DefectType>()).ToHashSet();
        enabledSnapshot = Enum.GetValues<DefectType>().Where(enabledDetectors.Contains).ToArray();
        OpenStage = new StageCommand(ShowStage);
        this.showEditor = showEditor;
        this.validateInputs = validateInputs;
        this.captureImage = captureImage;
        previewTimer.Tick += async (_, _) => await RefreshPreviewsAsync();
        archive = new ImageArchive(equipment.Files.ImagesFolder);
        recipes = equipment.Files.Profiles(ApplicationFiles.RecipeFolder, JsonSettings.ReadRecipe);
        detectors = equipment.Files.Profiles(ApplicationFiles.DetectorsFolder, JsonSettings.Read<DefectSettings>);
        FindContour = Add(FindContourAsync, () => recipeInput is not null, validate: true);
        Test = Add(TestAsync, () => TestInput is not null, validate: true);
        SaveRecipe = Add(() => Completed(StoreRecipe), validate: true);
        SaveDetectors = Add(() => Completed(StoreDetectors), validate: true);
        OpenRecipeFolder = Add(() => Completed(ShowRecipeFolder));
        EditOvality = Add(() => Completed(() => Edit(DefectType.Ovality)), () => !isAnalyzing);
        EditInclusion = Add(() => Completed(() => Edit(DefectType.Inclusion)), () => !isAnalyzing);
        EditPaint = Add(() => Completed(() => Edit(DefectType.Paint)), () => !isAnalyzing);
        EditObloy = Add(() => Completed(() => Edit(DefectType.Obloy)), () => !isAnalyzing);
        EditUnderfill = Add(() => Completed(() => Edit(DefectType.Underfill)), () => !isAnalyzing);

        Try(() =>
        {
            RefreshProfiles();
            if (equipment.Settings.Recipe is { } name && RecipeNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                LoadRecipe(name);
        });
        Try(() =>
        {
            if (equipment.Settings.Detectors is { } name && DetectorNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                LoadDetectors(name, remember: false);
            if (equipment.Settings.DetectorDraft is { } draft)
            {
                InspectionProcessor.Validate(draft);
                settings = JsonSettings.Clone(draft);
            }
        });
        PublishAnalysisSettings();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public CapRecipe Recipe => recipe;
    public DefectSettings Settings => settings;
    public bool CanEdit => !busy;
    public bool CanOpenDetectorSettings => !busy && !isAnalyzing;
    public IReadOnlyList<string> RecipeNames { get; private set; } = [];
    public IReadOnlyList<string> DetectorNames { get; private set; } = [];
    public string RecipeFolder => recipes.DirectoryPath;
    public void EnsureImageCycleFolder(DateTimeOffset now) => archive.EnsureCurrentCycle(equipment.Settings, now);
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

    public bool CheckOvality { get => enabledDetectors.Contains(DefectType.Ovality); set => SelectDetector(DefectType.Ovality, value); }
    public bool CheckInclusion { get => enabledDetectors.Contains(DefectType.Inclusion); set => SelectDetector(DefectType.Inclusion, value); }
    public bool CheckPaint { get => enabledDetectors.Contains(DefectType.Paint); set => SelectDetector(DefectType.Paint, value); }
    public bool CheckObloy { get => enabledDetectors.Contains(DefectType.Obloy); set => SelectDetector(DefectType.Obloy, value); }
    public bool CheckUnderfill { get => enabledDetectors.Contains(DefectType.Underfill); set => SelectDetector(DefectType.Underfill, value); }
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
        editRevision++;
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
        QueueRecipePreview();
    }

    public void QueueRecipePreview()
    {
        if (recipeInput is null)
            return;
        recipePreviewPending = true;
        QueueRefresh();
    }

    public void QueueDetectorPreview()
    {
        PublishAnalysisSettings();
        if (TestInput is null)
            return;
        detectorPreviewPending = true;
        QueueRefresh();
    }

    private void QueueRefresh()
    {
        editRevision++;
        previewTimer.Stop();
        previewTimer.Start();
    }

    private async Task RefreshPreviewsAsync()
    {
        if (refreshing || busy)
            return;
        previewTimer.Stop();
        refreshing = true;
        try
        {
            validateInputs();
            bool contour = recipePreviewPending;
            bool test = detectorPreviewPending;
            recipePreviewPending = detectorPreviewPending = false;
            if (contour)
                await FindContourAsync();
            if (test)
                await PreviewTestAsync(save: false);
        }
        catch (Exception ex)
        {
            recipePreviewPending = detectorPreviewPending = false;
            Status = TestStatus = ex.Message;
            TestOutput = null;
            NotifyPreviews();
        }
        finally { refreshing = false; }
    }

    private void NotifyPreviews()
    {
        foreach (var name in new[] { nameof(Status), nameof(RecipePreview), nameof(Original), nameof(Saturation),
                     nameof(Color), nameof(Window), nameof(Morphology), nameof(Median), nameof(Canny), nameof(Corrected),
                     nameof(TestOutput), nameof(TestStatus) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private async Task FindContourAsync()
    {
        long revision = editRevision;
        var input = recipeInput!;
        var snapshot = recipe with { };
        var stages = new Dictionary<ContourStage, BitmapSource>();
        var found = await Task.Run(() =>
        {
            using var image = VisionImages.Read(input);
            return InspectionProcessor.PreviewContour(image, snapshot, (stage, mat) => stages[stage] = VisionImages.Write(mat));
        });
        if (revision != editRevision)
            return;
        contourStages = stages;
        RecipePreview = Corrected;
        Status = found ? "" : "Контур крышки не найден";
        NotifyPreviews();
    }

    private Task TestAsync() => PreviewTestAsync(save: true);

    private async Task PreviewTestAsync(bool save)
    {
        TestOutput = null;
        TestStatus = "";
        NotifyPreviews();
        long revision = editRevision;
        var input = TestInput!;
        var currentRecipe = recipe with { };
        var currentSettings = JsonSettings.Clone(settings);
        var selected = EnabledDetectors();
        if (selected.Length == 0)
            throw new InvalidOperationException("Выберите хотя бы один детектор в таблице результатов.");
        BitmapSource? output = null;
        var defects = await Task.Run(() =>
        {
            using var image = VisionImages.Read(input);
            var result = InspectionProcessor.Inspect(image, currentRecipe, currentSettings, selected, mat => output = VisionImages.Write(mat));
            if (save)
                archive.Save(image, result.Count == 0 ? ImageCategory.OK : ImageCategory.NG, equipment.Settings, result);
            return result;
        });
        if (revision != editRevision)
            return;
        TestOutput = output;
        TestStatus = defects.Count == 0 ? "OK" : "NG · " + string.Join(", ", defects.Select(DetectorEditor.DisplayName));
        NotifyPreviews();
    }

    public InspectionRun BeginInspection(CameraSession camera, InspectionCounts initialCounts,
        Action<DateTimeOffset, IReadOnlyCollection<DefectType>> recordReport)
    {
        validateInputs();
        var snapshot = recipe with { };
        PublishAnalysisSettings();
        var detectors = JsonSettings.Clone(settings);
        if (EnabledDetectors().Length == 0)
            throw new InvalidOperationException("Включите хотя бы один детектор в таблице результатов.");
        InspectionProcessor.Validate(snapshot);
        InspectionProcessor.Validate(detectors);
        return new InspectionRun(camera, snapshot, GetAnalysisSettings, EnabledDetectors, archive,
            () => equipment.Settings, equipment.SendQualitySignalAsync, initialCounts, recordReport);
    }

    public void SetAnalyzing(bool value)
    {
        if (isAnalyzing == value)
            return;
        isAnalyzing = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanOpenDetectorSettings)));
        foreach (var command in commands)
            command.Refresh();
    }

    private void PublishAnalysisSettings() => Volatile.Write(ref analysisSettingsSnapshot, JsonSettings.Clone(settings));
    private DefectSettings GetAnalysisSettings() => JsonSettings.Clone(Volatile.Read(ref analysisSettingsSnapshot));

    private DefectType[] EnabledDetectors() => Volatile.Read(ref enabledSnapshot);

    private void SelectDetector(DefectType type, bool enabled)
    {
        if (enabled ? enabledDetectors.Add(type) : enabledDetectors.Remove(type))
        {
            var selected = Enum.GetValues<DefectType>().Where(enabledDetectors.Contains).ToArray();
            Volatile.Write(ref enabledSnapshot, selected);
            equipment.Save(equipment.Settings with { EnabledDetectors = selected });
            QueueDetectorPreview();
        }
    }

    private void Edit(DefectType type)
    {
        var draft = JsonSettings.Clone(settings);
        var editor = new DetectorEditor(type, recipe with { }, draft, TestInput ?? recipeInput, captureImage);
        if (showEditor(editor))
        {
            settings = draft;
            equipment.Save(equipment.Settings with { DetectorDraft = JsonSettings.Clone(draft) });
            TestOutput = null;
            TestStatus = "";
            QueueDetectorPreview();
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

    private void LoadDetectors(string name, bool remember = true)
    {
        var loaded = detectors.Read(name);
        InspectionProcessor.Validate(loaded);
        selectedDetectors = DetectorName = name;
        settings = loaded;
        TestOutput = null;
        TestStatus = "";
        if (remember)
            equipment.Save(equipment.Settings with { Detectors = name, DetectorDraft = null });
        Notify();
        QueueDetectorPreview();
    }

    private void StoreRecipe()
    {
        InspectionProcessor.Validate(recipe);
        var named = recipe with { Name = RecipeName.Trim() };
        if (!ProfileDialogs.Save(recipes, named.Name, named, "рецепта"))
            return;
        recipe = named;
        selectedRecipe = RecipeName = named.Name;
        RefreshProfiles();
        equipment.Save(equipment.Settings with { Recipe = named.Name });
        ProfileDialogs.Saved("рецепта", equipment.SettingsWarning);
    }

    private void StoreDetectors()
    {
        InspectionProcessor.Validate(settings);
        var copy = JsonSettings.Clone(settings);
        copy.Name = DetectorName.Trim();
        if (!ProfileDialogs.Save(detectors, copy.Name, copy, "детекторов"))
            return;
        settings = copy;
        PublishAnalysisSettings();
        selectedDetectors = DetectorName = copy.Name;
        RefreshProfiles();
        equipment.Save(equipment.Settings with { Detectors = copy.Name, DetectorDraft = null });
        ProfileDialogs.Saved("детекторов", equipment.SettingsWarning);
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
