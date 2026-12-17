using System.ComponentModel;
using System.Collections.ObjectModel;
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
using Inspection.Wpf.Logging;
using Microsoft.Win32;
using OpenCvSharp;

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
    private CapRecipe? savedRecipe;
    private readonly DispatcherTimer recipeDraftTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool recipeDraftPending;
    private bool recipeDirty;
    private bool detectorsDirty;
    private IReadOnlyList<string> recipeFileNames = [];
    private IReadOnlyList<string> detectorFileNames = [];
    private DefectSettings settings = new();
    private DefectSettings savedDetectorSettings = new();
    private DefectSettings analysisSettingsSnapshot = new();
    private readonly HashSet<DefectType> enabledDetectors;
    private DefectType[] enabledSnapshot = [];
    private bool isAnalyzing;
    private string? selectedRecipe;
    private string? selectedDetectors;
    private BitmapSource? recipeInput;
    private Dictionary<ContourStage, BitmapSource> contourStages = [];
    private ContourStage selectedStage = ContourStage.Original;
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
        recipeDraftTimer.Tick += (_, _) => FlushRecipeDraft();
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
            string name = recipes.ResolveInitial(equipment.Settings.Recipe, n => new CapRecipe { Name = n });
            LoadRecipe(name, remember: false);
            if (equipment.Settings.RecipeDraft is { } draft)
            {
                InspectionProcessor.Validate(draft);
                recipe = draft with { };
                recipeDirty = savedRecipe is null || !JsonSettings.AreEqual(recipe, savedRecipe);
            }
            if (equipment.Settings.Recipe != name)
                equipment.Save(equipment.Settings with { Recipe = name });
            RefreshProfiles();
        });
        Try(() =>
        {
            string name = detectors.ResolveInitial(equipment.Settings.Detectors, n => new DefectSettings { Name = n });
            LoadDetectors(name, remember: false);
            if (equipment.Settings.DetectorDraft is { } draft)
            {
                InspectionProcessor.Validate(draft);
                settings = JsonSettings.Clone(draft);
                detectorsDirty = !JsonSettings.AreEqual(settings, savedDetectorSettings);
            }
            if (equipment.Settings.Detectors != name)
                equipment.Save(equipment.Settings with { Detectors = name });
            RefreshProfiles();
        });
        BuildDetectorParameterRows();
        PublishAnalysisSettings();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public CapRecipe Recipe => recipe;
    public DefectSettings Settings => settings;
    public ObservableCollection<DetectorParameterRow> DetectorParameterRows { get; } = [];
    public bool CanEdit => !busy;
    public bool CanOpenDetectorSettings => !busy && !isAnalyzing;
    public IReadOnlyList<string> RecipeNames { get; private set; } = [];
    public IReadOnlyList<string> DetectorNames { get; private set; } = [];
    public bool RecipeIsDirty => recipeDirty;
    public bool DetectorsAreDirty => detectorsDirty;
    public string? CurrentRecipeName => selectedRecipe;
    public string? CurrentDetectorName => selectedDetectors;
    public string RecipeSaveHeader => recipeDirty ? "Сохранение настроек рецепта (не сохранено)" : "Сохранение настроек рецепта";
    public string DetectorSaveHeader => detectorsDirty ? "Сохранение настроек дефектов (не сохранено)" : "Сохранение настроек дефектов";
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
    public IReadOnlyList<RecipeStagePreview> RecipeStages =>
        (UsesDarkContour
            ? new[] { ContourStage.Original, ContourStage.Saturation, ContourStage.Median, ContourStage.Canny, ContourStage.Corrected }
            : new[] { ContourStage.Original, ContourStage.Saturation, ContourStage.Color, ContourStage.Window, ContourStage.Morphology, ContourStage.Corrected })
        .Select(stage => new RecipeStagePreview(stage, RecipeStageName(stage), GetStage(stage), selectedStage == stage))
        .ToArray();
    public ContourStage SelectedStage => selectedStage;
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
    public IReadOnlyList<int> MedianFilters { get; } = [1, 3, 5, 7, 9];

    public IReadOnlyList<Choice<CapType>> CapTypes { get; } = EnumHelper.Values<CapType>()
        .Select(item => new Choice<CapType>(item.Value, item.Label)).ToArray();
    public IReadOnlyList<Choice<CapContrast>> Contrasts { get; } = EnumHelper.Values<CapContrast>()
        .Select(item => new Choice<CapContrast>(item.Value, item.Label)).ToArray();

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
            RecipeEdited();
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
            RecipeEdited();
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
        var image = GetStage(stage);
        if (image is null)
            return;

        selectedStage = stage;
        RecipePreview = image;
        Notify();
    }

    private BitmapSource? GetStage(ContourStage stage) => stage == ContourStage.Original
        ? contourStages.GetValueOrDefault(stage) ?? recipeInput
        : contourStages.GetValueOrDefault(stage);

    private static string RecipeStageName(ContourStage stage) => stage switch
    {
        ContourStage.Original => "Исходное изображение",
        ContourStage.Saturation => "Насыщенность камеры",
        ContourStage.Color => "Порог цвета крышки",
        ContourStage.Window => "Размер окна фильтра",
        ContourStage.Morphology => "Размеры дилатации и эрозии",
        ContourStage.Median => "Размер медианного фильтра",
        ContourStage.Canny => "Порог Canny",
        ContourStage.Corrected => "Коррекция контура",
        _ => EnumHelper.Description(stage)
    };

    private void InvalidateContour()
    {
        contourStages = [];
        selectedStage = ContourStage.Original;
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

    public void RecipeEdited()
    {
        bool wasDirty = recipeDirty;
        recipeDirty = savedRecipe is null || !JsonSettings.AreEqual(recipe, savedRecipe);
        if (recipeDirty && !wasDirty)
            SystemLog.Info("Рецепт", $"Изменены параметры рецепта «{selectedRecipe}»; нужно сохранить настройки");
        NotifySaveState();
        recipeDraftPending = true;
        recipeDraftTimer.Stop();
        recipeDraftTimer.Start();
        QueueRecipePreview();
    }

    public void FlushRecipeDraft()
    {
        recipeDraftTimer.Stop();
        if (!recipeDraftPending)
            return;
        recipeDraftPending = false;
        try
        {
            InspectionProcessor.Validate(recipe);
            CapRecipe? draft = recipe == savedRecipe ? null : recipe with { };
            equipment.Save(equipment.Settings with { RecipeDraft = draft });
        }
        catch (ArgumentException ex) { Trace.TraceWarning("Черновик рецепта не сохранён: {0}", ex.Message); }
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
        foreach (var name in new[] { nameof(Status), nameof(RecipePreview), nameof(SelectedStage), nameof(Original), nameof(Saturation),
                     nameof(Color), nameof(Window), nameof(Morphology), nameof(Median), nameof(Canny), nameof(Corrected), nameof(RecipeStages),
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
        RecipePreview = GetStage(selectedStage) ?? Corrected;
        if (GetStage(selectedStage) is null)
            selectedStage = ContourStage.Corrected;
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
        TestStatus = defects.Count == 0 ? "OK" : "NG · " + string.Join(", ", defects.Select(EnumHelper.Description));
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
            detectorsDirty = !JsonSettings.AreEqual(settings, savedDetectorSettings);
            NotifySaveState();
            RefreshDetectorParameterRows();
            equipment.Save(equipment.Settings with { DetectorDraft = JsonSettings.Clone(draft) });
            TestOutput = null;
            TestStatus = "";
            QueueDetectorPreview();
        }
    }

    private void LoadRecipe(string name, bool remember = true)
    {
        var loaded = recipes.Read(name);
        InspectionProcessor.Validate(loaded);
        recipe = loaded;
        savedRecipe = loaded with { };
        recipeDirty = false;
        recipeDraftTimer.Stop();
        recipeDraftPending = false;
        selectedRecipe = RecipeName = name;
        SystemLog.Info("Рецепт", $"Загружен профиль «{name}»");
        if (remember)
            equipment.Save(equipment.Settings with { Recipe = name, RecipeDraft = null });
        RefreshProfileChoices();
        NotifySaveState();
        InvalidateContour();
    }

    private void LoadDetectors(string name, bool remember = true)
    {
        var loaded = detectors.Read(name);
        InspectionProcessor.Validate(loaded);
        selectedDetectors = DetectorName = name;
        SystemLog.Info("Детекторы", $"Загружен профиль «{name}»");
        settings = loaded;
        savedDetectorSettings = JsonSettings.Clone(loaded);
        detectorsDirty = false;
        RefreshDetectorParameterRows();
        TestOutput = null;
        TestStatus = "";
        if (remember)
            equipment.Save(equipment.Settings with { Detectors = name, DetectorDraft = null });
        RefreshProfileChoices();
        NotifySaveState();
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
        savedRecipe = named with { };
        recipeDirty = false;
        recipeDraftTimer.Stop();
        recipeDraftPending = false;
        selectedRecipe = RecipeName = named.Name;
        RefreshProfiles();
        equipment.Save(equipment.Settings with { Recipe = named.Name, RecipeDraft = null });
        SystemLog.Info("Рецепт", $"Сохранён профиль «{named.Name}»");
        NotifySaveState();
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
        savedDetectorSettings = JsonSettings.Clone(copy);
        detectorsDirty = false;
        RefreshDetectorParameterRows();
        PublishAnalysisSettings();
        selectedDetectors = DetectorName = copy.Name;
        RefreshProfiles();
        equipment.Save(equipment.Settings with { Detectors = copy.Name, DetectorDraft = null });
        SystemLog.Info("Детекторы", $"Сохранён профиль «{copy.Name}»");
        NotifySaveState();
        ProfileDialogs.Saved("детекторов", equipment.SettingsWarning);
    }

    private void RefreshProfiles()
    {
        recipeFileNames = recipes.Names();
        detectorFileNames = detectors.Names();
        RefreshProfileChoices();
    }

    private void RefreshProfileChoices()
    {
        RecipeNames = recipeFileNames;
        DetectorNames = detectorFileNames;
    }

    private void NotifySaveState()
    {
        RefreshProfileChoices();
        foreach (var name in new[] { nameof(RecipeIsDirty), nameof(DetectorsAreDirty), nameof(RecipeSaveHeader),
                     nameof(DetectorSaveHeader), nameof(RecipeNames), nameof(DetectorNames), nameof(SelectedRecipe),
                     nameof(SelectedDetectors) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public void SavePendingSettings()
    {
        if (recipeDirty)
        {
            InspectionProcessor.Validate(recipe);
            string name = selectedRecipe ?? throw new InvalidOperationException("Не выбраны настройки рецепта для сохранения.");
            recipes.Write(name, recipe with { Name = name }, overwrite: true);
            recipe = recipe with { Name = name };
            savedRecipe = recipe with { };
            recipeDirty = false;
            recipeDraftPending = false;
            recipeDraftTimer.Stop();
        }
        if (detectorsDirty)
        {
            InspectionProcessor.Validate(settings);
            string name = selectedDetectors ?? throw new InvalidOperationException("Не выбраны настройки дефектов для сохранения.");
            var copy = JsonSettings.Clone(settings);
            copy.Name = name;
            detectors.Write(name, copy, overwrite: true);
            settings = copy;
            savedDetectorSettings = JsonSettings.Clone(copy);
            detectorsDirty = false;
        }
        equipment.Save(equipment.Settings with { RecipeDraft = null, DetectorDraft = null });
        RefreshProfiles();
        NotifySaveState();
    }

    public void ValidatePendingSettings()
    {
        if (recipeDirty)
            InspectionProcessor.Validate(recipe);
        if (detectorsDirty)
            InspectionProcessor.Validate(settings);
    }

    public void DiscardPendingSettings()
    {
        recipeDraftTimer.Stop();
        recipeDraftPending = false;
        recipeDirty = false;
        detectorsDirty = false;
        equipment.Save(equipment.Settings with { RecipeDraft = null, DetectorDraft = null });
        NotifySaveState();
    }

    private void BuildDetectorParameterRows()
    {
        void Add(DetectorParameterRow row) => DetectorParameterRows.Add(row);
        Add(DetectorParameterRow.Category("Овальность", EditOvality));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.OvalityThreshold, () => settings.Ovality.OvalityThreshold,
            v => settings.Ovality.OvalityThreshold = v, 0.1m, 1m, 0.001m, DetectorParameterChanged));

        Add(DetectorParameterRow.Category("Вкрапления", EditInclusion));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.InclusionRadiusCoefficient, () => settings.Inclusion.CoefCapRadiusInclusion,
            v => settings.Inclusion.CoefCapRadiusInclusion = v, 0.1m, 0.99m, 0.01m, DetectorParameterChanged));
        Add(EnumChoice(DetectorParameterLabels.InclusionAdaptiveType, () => settings.Inclusion.AdaptiveType,
            v => settings.Inclusion.AdaptiveType = v, Enum.GetValues<AdaptiveThresholdTypes>()));
        Add(EnumChoice(DetectorParameterLabels.InclusionThresholdType, () => settings.Inclusion.ThresholdType,
            v => settings.Inclusion.ThresholdType = v, new[] { ThresholdTypes.Binary, ThresholdTypes.BinaryInv }));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.InclusionBlockSize, () => settings.Inclusion.BlockSize,
            v => settings.Inclusion.BlockSize = v, 3, 51, 2, DetectorParameterChanged));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.InclusionOffsetC, () => settings.Inclusion.C,
            v => settings.Inclusion.C = v, -20, 20, 1, DetectorParameterChanged));
        Add(EnumChoice(DetectorParameterLabels.InclusionMorphType, () => settings.Inclusion.MorphType,
            v => settings.Inclusion.MorphType = v, Enum.GetValues<MorphTypes>()));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.InclusionKernelSize, () => settings.Inclusion.KernelSize,
            v => settings.Inclusion.KernelSize = v, 1, 15, 2, DetectorParameterChanged));
        Add(EnumChoice(DetectorParameterLabels.InclusionMorphShape, () => settings.Inclusion.MorphShape,
            v => settings.Inclusion.MorphShape = v, Enum.GetValues<MorphShapes>()));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.InclusionMorphIterations, () => settings.Inclusion.MorphIterations,
            v => settings.Inclusion.MorphIterations = v, 1, 10, 1, DetectorParameterChanged));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.InclusionMinimumArea, () => settings.Inclusion.MinAreaInclusion,
            v => settings.Inclusion.MinAreaInclusion = v, 1, 10000, 1, DetectorParameterChanged));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.InclusionMaximumArea, () => settings.Inclusion.MaxAreaInclusion,
            v => settings.Inclusion.MaxAreaInclusion = v, 1, 10000, 1, DetectorParameterChanged));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.InclusionRoundness, () => settings.Inclusion.InclusionThreshold,
            v => settings.Inclusion.InclusionThreshold = v, 0.01m, 1m, 0.01m, DetectorParameterChanged));

        Add(DetectorParameterRow.Category("Непрокрас", EditPaint));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.PaintMinimumSaturation, () => settings.Paint.SMin,
            v => settings.Paint.SMin = v, 0.01m, 1, 0.01m, DetectorParameterChanged));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.PaintMaximumSaturation, () => settings.Paint.SMax,
            v => settings.Paint.SMax = v, 0.01m, 1, 0.01m, DetectorParameterChanged));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.PaintMinimumBrightness, () => settings.Paint.VMin,
            v => settings.Paint.VMin = v, 0.01m, 1, 0.01m, DetectorParameterChanged));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.PaintMaximumBrightness, () => settings.Paint.VMax,
            v => settings.Paint.VMax = v, 0.01m, 1, 0.01m, DetectorParameterChanged));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.PaintMinimumArea, () => settings.Paint.MinAreaInpaintDefect,
            v => settings.Paint.MinAreaInpaintDefect = v, 1, 10000, 1, DetectorParameterChanged));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.PaintWhiteThreshold, () => settings.Paint.MinInpaintWhiteThreshold,
            v => settings.Paint.MinInpaintWhiteThreshold = v, 1, 255, 1, DetectorParameterChanged));

        Add(DetectorParameterRow.Category("Облой", EditObloy));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.ObloyContourOffset, () => settings.Obloy.CapFlashOffset,
            v => settings.Obloy.CapFlashOffset = v, 1, 100, 1, DetectorParameterChanged));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.ObloyNoiseThreshold, () => settings.Obloy.NoiseContourArea,
            v => settings.Obloy.NoiseContourArea = v, 1, 1000, 1, DetectorParameterChanged));
        Add(EnumChoice(DetectorParameterLabels.ObloyMorphType, () => settings.Obloy.MorphType,
            v => settings.Obloy.MorphType = v, Enum.GetValues<MorphTypes>()));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.ObloyKernelSize, () => settings.Obloy.KernelSize,
            v => settings.Obloy.KernelSize = v, 1, 11, 2, DetectorParameterChanged));
        Add(EnumChoice(DetectorParameterLabels.ObloyMorphShape, () => settings.Obloy.MorphShape,
            v => settings.Obloy.MorphShape = v, Enum.GetValues<MorphShapes>()));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.ObloyMorphIterations, () => settings.Obloy.MorphIterations,
            v => settings.Obloy.MorphIterations = v, 1, 50, 1, DetectorParameterChanged));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.ObloyMinimumArea, () => settings.Obloy.MinAreaObloy,
            v => settings.Obloy.MinAreaObloy = v, 1, 10000, 1, DetectorParameterChanged));

        Add(DetectorParameterRow.Category("Недолив", EditUnderfill));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.UnderfillCorrectionIntensity, () => settings.Underfill.CapsColor,
            v => settings.Underfill.CapsColor = v, 1, 255, 1, DetectorParameterChanged));
        Add(DetectorParameterRow.Choice(DetectorParameterLabels.UnderfillCapType, () => settings.Underfill.CapType,
            v => settings.Underfill.CapType = v, EnumHelper.Values<CapType>()
                .Select(x => new DetectorParameterChoice(x.Value, x.Label)), DetectorParameterChanged));
        Add(DetectorParameterRow.Choice(DetectorParameterLabels.UnderfillContrast, () => settings.Underfill.Contrast,
            v => settings.Underfill.Contrast = v, EnumHelper.Values<CapContrast>()
                .Select(x => new DetectorParameterChoice(x.Value, x.Label)), DetectorParameterChanged));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.UnderfillCrownRadiusPart, () => settings.Underfill.CoefCapRadiusUnderFill,
            v => settings.Underfill.CoefCapRadiusUnderFill = v, 0.001m, 1m, 0.01m, DetectorParameterChanged));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.UnderfillCrownHeightCoefficient, () => settings.Underfill.RectHeightCoef,
            v => settings.Underfill.RectHeightCoef = v, 0, 1m, 0.01m, DetectorParameterChanged));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.UnderfillInnerOffset, () => settings.Underfill.InnerOffset,
            v => settings.Underfill.InnerOffset = v, 0, 30, 1, DetectorParameterChanged));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.UnderfillCrownWidth, () => settings.Underfill.UnderfillRectWidth,
            v => settings.Underfill.UnderfillRectWidth = v, 64, 1024, 32, DetectorParameterChanged));
        Add(DetectorParameterRow.Number(DetectorParameterLabels.UnderfillCorrugationsCount, () => settings.Underfill.CorrugationsCountForUnderFill,
            v => settings.Underfill.CorrugationsCountForUnderFill = v, 1, 20, 1, DetectorParameterChanged));
    }

    private DetectorParameterRow EnumChoice<T>(string name, Func<T> get, Action<T> set, IEnumerable<T> values)
        where T : struct, Enum => DetectorParameterRow.Choice(name, get, set,
            values.Select(value => new DetectorParameterChoice(value, EnumHelper.Description(value))), DetectorParameterChanged);

    private void RefreshDetectorParameterRows()
    {
        foreach (var row in DetectorParameterRows)
            row.RefreshValue();
    }

    private void DetectorParameterChanged()
    {
        bool wasDirty = detectorsDirty;
        detectorsDirty = !JsonSettings.AreEqual(settings, savedDetectorSettings);
        if (detectorsDirty && !wasDirty)
            SystemLog.Info("Детекторы", $"Изменены параметры профиля «{selectedDetectors}»; нужно сохранить настройки");
        NotifySaveState();
        var draft = JsonSettings.Clone(settings);
        equipment.Save(equipment.Settings with { DetectorDraft = draft });
        TestOutput = null;
        TestStatus = "";
        QueueDetectorPreview();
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
    public sealed record RecipeStagePreview(ContourStage Stage, string Name, BitmapSource? Image, bool IsSelected);
}
