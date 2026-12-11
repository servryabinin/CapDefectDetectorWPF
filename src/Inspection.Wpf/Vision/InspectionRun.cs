using System.Threading.Channels;
using System.Runtime.InteropServices;
using Inspection.Camera;
using Inspection.Wpf.Archive;
using Inspection.Wpf.Equipment;
using OpenCvSharp;

namespace Inspection.Wpf.Vision;

internal sealed record InspectionCounts(int Total = 0, int Good = 0, int Bad = 0, int Duplicates = 0,
    int Ovality = 0, int Inclusion = 0, int Paint = 0, int Obloy = 0, int Underfill = 0,
    double ElapsedSeconds = 0, double OvalitySeconds = 0, double InclusionSeconds = 0,
    double PaintSeconds = 0, double ObloySeconds = 0, double UnderfillSeconds = 0)
{
    public double OvalityPercent => Percent(Ovality);
    public double InclusionPercent => Percent(Inclusion);
    public double PaintPercent => Percent(Paint);
    public double ObloyPercent => Percent(Obloy);
    public double UnderfillPercent => Percent(Underfill);
    public double GoodPercent => Percent(Good);
    public double BadPercent => Percent(Bad);
    private double Percent(int count) => Total == 0 ? 0 : count * 100.0 / Total;
}

internal sealed record InspectionFrameResult(long Sequence, byte[] Bgr24, int Width, int Height,
    ImageCategory Category, IReadOnlyList<DefectType> Defects);

internal sealed class InspectionRun : IAsyncDisposable
{
    private readonly CameraSession camera;
    private readonly Channel<CameraFrame> input =
        Channel.CreateUnbounded<CameraFrame>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
    private InspectionCounts counts = new();
    private InspectionFrameResult? latestResult;
    private long resultSequence;
    private readonly DateTimeOffset startedAt = DateTimeOffset.Now;

    public InspectionRun(CameraSession camera, CapRecipe recipe, DefectSettings settings, Func<DefectType[]> getEnabled,
        ImageArchive archive, Func<LocalConfig> archiveOptions)
    {
        this.camera = camera;
        Completion = Task.Run(() => ProcessAsync(recipe, settings, getEnabled, archive, archiveOptions));
        camera.FrameReceived += Enqueue;
    }

    public Task Completion { get; }
    public InspectionCounts Counts
    {
        get
        {
            var snapshot = Volatile.Read(ref counts);
            return snapshot with { ElapsedSeconds = (DateTimeOffset.Now - startedAt).TotalSeconds };
        }
    }
    public InspectionFrameResult? LatestResult => Volatile.Read(ref latestResult);

    private void Enqueue(CameraFrame frame)
    {
        if (!input.Writer.TryWrite(frame))
            input.Writer.TryComplete(new InvalidOperationException("Очередь кадров заполнена. Анализ остановлен."));
    }

    private async Task ProcessAsync(CapRecipe recipe, DefectSettings settings, Func<DefectType[]> getEnabled,
        ImageArchive archive, Func<LocalConfig> archiveOptions)
    {
        var recent = new HashSet<(ulong, ulong)>();
        var order = new Queue<(ulong, ulong)>();
        try
        {
            await foreach (var frame in input.Reader.ReadAllAsync())
            {
                var info = frame.Info;
                var key = (info.Number, info.DeviceTimestamp);
                bool hasIdentity = key != (0UL, 0UL);
                bool duplicate = hasIdentity && !recent.Add(key);
                if (hasIdentity && !duplicate)
                {
                    order.Enqueue(key);
                    if (order.Count > 64)
                        recent.Remove(order.Dequeue());
                }

                using var image = CreateImage(frame);
                var previous = Counts;
                var enabled = getEnabled();
                if (enabled.Length == 0)
                    throw new InvalidOperationException("Включите хотя бы один детектор в таблице результатов.");
                var elapsed = new Dictionary<DefectType, double>();
                byte[]? rendered = null;
                var defects = InspectionProcessor.Inspect(image, recipe, settings, enabled,
                    annotated => rendered = CopyBgr(annotated), detectorTiming: (type, duration) => elapsed[type] = duration.TotalSeconds);
                var category = duplicate ? ImageCategory.Duplicate : defects.Count == 0 ? ImageCategory.OK : ImageCategory.NG;
                archive.Save(image, category, archiveOptions(), defects);
                var good = defects.Count == 0;
                Volatile.Write(ref latestResult, new InspectionFrameResult(Interlocked.Increment(ref resultSequence),
                    rendered ?? CopyBgr(image), image.Width, image.Height,
                    category, defects.ToArray()));
                Volatile.Write(ref counts, previous with
                {
                    Total = previous.Total + (duplicate ? 0 : 1), Good = previous.Good + (!duplicate && good ? 1 : 0),
                    Bad = previous.Bad + (!duplicate && !good ? 1 : 0),
                    Duplicates = previous.Duplicates + (duplicate ? 1 : 0),
                    Ovality = previous.Ovality + (!duplicate && defects.Contains(DefectType.Ovality) ? 1 : 0),
                    Inclusion = previous.Inclusion + (!duplicate && defects.Contains(DefectType.Inclusion) ? 1 : 0),
                    Paint = previous.Paint + (!duplicate && defects.Contains(DefectType.Paint) ? 1 : 0),
                    Obloy = previous.Obloy + (!duplicate && defects.Contains(DefectType.Obloy) ? 1 : 0),
                    Underfill = previous.Underfill + (!duplicate && defects.Contains(DefectType.Underfill) ? 1 : 0),
                    ElapsedSeconds = (DateTimeOffset.Now - startedAt).TotalSeconds,
                    OvalitySeconds = previous.OvalitySeconds + (duplicate ? 0 : elapsed.GetValueOrDefault(DefectType.Ovality)),
                    InclusionSeconds = previous.InclusionSeconds + (duplicate ? 0 : elapsed.GetValueOrDefault(DefectType.Inclusion)),
                    PaintSeconds = previous.PaintSeconds + (duplicate ? 0 : elapsed.GetValueOrDefault(DefectType.Paint)),
                    ObloySeconds = previous.ObloySeconds + (duplicate ? 0 : elapsed.GetValueOrDefault(DefectType.Obloy)),
                    UnderfillSeconds = previous.UnderfillSeconds + (duplicate ? 0 : elapsed.GetValueOrDefault(DefectType.Underfill))
                });
            }
        }
        finally
        {
            input.Writer.TryComplete();
            camera.FrameReceived -= Enqueue;
        }
    }

    private static byte[] CopyBgr(Mat image)
    {
        using var bgr = image.Type() == MatType.CV_8UC3 ? image.Clone() : image.CvtColor(ColorConversionCodes.GRAY2BGR);
        int length = checked(bgr.Width * bgr.Height * 3);
        var pixels = new byte[length];
        Marshal.Copy(bgr.Data, pixels, 0, length);
        return pixels;
    }

    private static Mat CreateImage(CameraFrame frame)
    {
        var pixels = frame.PreviewBgr24 ?? throw new InvalidOperationException("Для анализа нужен кадр BGR.");
        var info = frame.Info;
        if (pixels.Length != checked(info.Width * info.Height * 3))
            throw new InvalidOperationException("Некорректный размер кадра камеры.");
        var image = new Mat(info.Height, info.Width, MatType.CV_8UC3);
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, image.Data, pixels.Length);
        return image;
    }

    public async ValueTask DisposeAsync()
    {
        camera.FrameReceived -= Enqueue;
        input.Writer.TryComplete();
        await Completion;
    }
}
