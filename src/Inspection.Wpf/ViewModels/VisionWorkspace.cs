using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Inspection.Wpf.Equipment;
using Inspection.Wpf.Archive;
using Inspection.Wpf.Settings;
using Inspection.Wpf.Vision;
using Inspection.Wpf.Logging;
using Microsoft.Win32;
using OpenCvSharp;

namespace Inspection.Wpf.ViewModels;

internal sealed class VisionWorkspace : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly EquipmentSession equipment;
    private readonly Profiles<CapRecipe> recipes;
    private readonly Profiles<DefectSettings> detectors;
    private readonly Func<DetectorEditor, bool> showEditor;
    private readonly Func<RecipeEditor, bool> showRecipeEditor;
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
    private DetectorParameterRow? obloyThreshold;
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
    private static readonly DefectType[] DetectorTypes = Enum.GetValues<DefectType>()
        .Where(type => type != DefectType.ContourNotFound).ToArray();
    private readonly HashSet<DefectType> enabledDetectors;
    private DefectType[] enabledSnapshot = [];
    private bool isAnalyzing;
    private string? selectedRecipe;
    private string? selectedDetectors;
    private BitmapSource? recipeInput;
    private RecipeParameters? recipeFields;
    private readonly List<AsyncCommand> commands = [];

    public VisionWorkspace(EquipmentSession equipment, Func<DetectorEditor, bool> showEditor,
        Func<RecipeEditor, bool> showRecipeEditor, Action validateInputs, Func<Task<BitmapSource>> captureImage)
    {
        this.equipment = equipment;
        enabledDetectors = (equipment.Settings.EnabledDetectors ?? DetectorTypes).ToHashSet();
        enabledSnapshot = DetectorTypes.Where(enabledDetectors.Contains).ToArray();
        this.showRecipeEditor = showRecipeEditor;
        this.showEditor = showEditor;
        this.validateInputs = validateInputs;
        this.captureImage = captureImage;
        previewTimer.Tick += async (_, _) => await RefreshPreviewsAsync();
        recipeDraftTimer.Tick += (_, _) => FlushRecipeDraft();
        archive = new ImageArchive(equipment.Files.ImagesFolder);
        recipes = equipment.Files.Profiles(ApplicationFiles.RecipeFolder, JsonSettings.ReadRecipe);
        detectors = equipment.Files.Profiles(ApplicationFiles.DetectorsFolder, JsonSettings.Read<DefectSettings>);
        EditColorRecipe = Add(() => Completed(() => EditRecipe(RecipeAlgorithm.Color)), () => !isAnalyzing, validate: true);
        EditDarkRecipe = Add(() => Completed(() => EditRecipe(RecipeAlgorithm.Dark)), () => !isAnalyzing, validate: true);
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

    public ValueTask DisposeAsync()
    {
        previewTimer.Stop();
        recipeDraftTimer.Stop();
        return archive.DisposeAsync();
    }
    public string RecipeName { get; set; } = "";
    public string DetectorName { get; set; } = "";
    public string Status { get; private set; } = "";
    public string TestStatus { get; private set; } = "";
    public ICommand EditColorRecipe { get; }
    public ICommand EditDarkRecipe { get; }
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
    public BitmapSource? RecipeInput => recipeInput;
    public RecipeParameters RecipeFields => recipeFields ??= new RecipeParameters(recipe, RecipeEdited);

    private void EditRecipe(RecipeAlgorithm algorithm)
    {
        var editor = new RecipeEditor(recipe, algorithm, recipeInput, captureImage);
        if (!showRecipeEditor(editor)) return;

        // Настраивать можно обе ветки, не меняя выбранный алгоритм рецепта.
        var updated = editor.Accept(recipe.Algorithm);
        InspectionProcessor.Validate(updated);
        if (updated != recipe)
        {
            recipe = updated;
            recipeFields = null;
            RecipeEdited();
        }
        if (editor.Input != null) recipeInput = editor.Input;
        InvalidateContour();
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

    private void InvalidateContour()
    {
        RecipePreview = null;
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

    private void RecipeEdited()
    {
        if (settings.Obloy.Mode == ObloyMode.Recipe) obloyThreshold?.RefreshValue();
        RecipePreview = TestOutput = null;
        Status = TestStatus = "";
        NotifyPreviews();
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
            RecipePreview = TestOutput = null;
            NotifyPreviews();
        }
        finally { refreshing = false; }
    }

    private void NotifyPreviews()
    {
        foreach (var name in new[] { nameof(Status), nameof(RecipePreview), nameof(RecipeInput), nameof(TestOutput), nameof(TestStatus) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private async Task FindContourAsync()
    {
        long revision = editRevision;
        var input = recipeInput!;
        var snapshot = recipe with { };
        BitmapSource? output = null;
        string status = await Task.Run(() =>
        {
            using var image = VisionImages.Read(input);
            return InspectionProcessor.PreviewContour(image, snapshot, mat => output = VisionImages.Write(mat));
        });
        if (revision != editRevision)
            return;
        RecipePreview = output;
        Status = status;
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
                archive.EnqueueTest(image, equipment.Settings, result);
            return result;
        });
        if (revision != editRevision)
            return;
        TestOutput = output;
        TestStatus = defects.Count == 0 ? "OK" : "NG · " + string.Join(", ", defects.Select(EnumHelper.Description));
        NotifyPreviews();
    }

    public InspectionRun PrepareInspection(InspectionCounts initialCounts,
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
        return new InspectionRun(snapshot, GetAnalysisSettings, EnabledDetectors, archive,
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
            var selected = DetectorTypes.Where(enabledDetectors.Contains).ToArray();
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
            if (editor.Input is { } input && input != TestInput)
                SetTestImage(input);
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
        if (settings.Obloy.Mode == ObloyMode.Recipe) obloyThreshold?.RefreshValue();
        recipeFields = null;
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
        recipe.Name = named.Name;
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
            recipe.Name = name;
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
        void Add(DefectType type, ICommand command)
        {
            DetectorParameterRows.Add(DetectorParameterRow.Category(EnumHelper.Description(type), command));
            foreach (var step in DetectorParameters.Create(type, () => settings, DetectorParameterChanged, () => recipe.CapType))
                foreach (var field in step.Fields)
                {
                    if (step.Stage == DetectorStage.FlashBinary && field.IsNumeric)
                        obloyThreshold = field;
                    DetectorParameterRows.Add(field);
                }
        }

        Add(DefectType.Ovality, EditOvality);
        Add(DefectType.Inclusion, EditInclusion);
        Add(DefectType.Paint, EditPaint);
        Add(DefectType.Obloy, EditObloy);
        Add(DefectType.Underfill, EditUnderfill);
    }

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

}
