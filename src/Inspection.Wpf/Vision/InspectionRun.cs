using System.Threading.Channels;
using Inspection.Camera;
using Inspection.Wpf.Archive;
using Inspection.Wpf.Equipment;
using OpenCvSharp;

namespace Inspection.Wpf.Vision;

internal sealed record InspectionCounts(int Total = 0, int Good = 0, int Bad = 0, int Duplicates = 0,
    int Ovality = 0, int Inclusion = 0, int Paint = 0, int Obloy = 0, int Underfill = 0);

internal sealed class InspectionRun : IAsyncDisposable
{
    private readonly CameraSession camera;
    private readonly Channel<(CameraFrame Frame, DateTimeOffset CapturedAt)> input =
        Channel.CreateBounded<(CameraFrame, DateTimeOffset)>(new BoundedChannelOptions(32)
        {
            SingleReader = true,
            SingleWriter = true
        });
    private InspectionCounts counts = new();

    public InspectionRun(CameraSession camera, CapRecipe recipe, DefectSettings settings, IReadOnlyList<DefectType> enabled,
        ImageArchive archive, Func<LocalConfig> archiveOptions)
    {
        this.camera = camera;
        Completion = Task.Run(() => ProcessAsync(recipe, settings, enabled, archive, archiveOptions));
        camera.FrameReceived += Enqueue;
    }

    public Task Completion { get; }
    public InspectionCounts Counts => Volatile.Read(ref counts);

    private void Enqueue(CameraFrame frame)
    {
        if (!input.Writer.TryWrite((frame, DateTimeOffset.Now)))
            input.Writer.TryComplete(new InvalidOperationException("Очередь кадров заполнена. Анализ остановлен."));
    }

    private async Task ProcessAsync(CapRecipe recipe, DefectSettings settings, IReadOnlyList<DefectType> enabled,
        ImageArchive archive, Func<LocalConfig> archiveOptions)
    {
        var recent = new HashSet<(ulong, ulong)>();
        var order = new Queue<(ulong, ulong)>();
        try
        {
            await foreach (var (frame, time) in input.Reader.ReadAllAsync())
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
                if (duplicate)
                {
                    archive.Save(image, ImageCategory.Duplicate, archiveOptions(), time);
                    Volatile.Write(ref counts, previous with { Duplicates = previous.Duplicates + 1 });
                    continue;
                }

                var defects = InspectionProcessor.Inspect(image, recipe, settings, enabled, _ => { });
                archive.Save(image, defects.Count == 0 ? ImageCategory.OK : ImageCategory.NG, archiveOptions(), time);
                Volatile.Write(ref counts, previous with
                {
                    Total = previous.Total + 1, Good = previous.Good + (defects.Count == 0 ? 1 : 0),
                    Bad = previous.Bad + (defects.Count != 0 ? 1 : 0),
                    Ovality = previous.Ovality + (defects.Contains(DefectType.Ovality) ? 1 : 0),
                    Inclusion = previous.Inclusion + (defects.Contains(DefectType.Inclusion) ? 1 : 0),
                    Paint = previous.Paint + (defects.Contains(DefectType.Paint) ? 1 : 0),
                    Obloy = previous.Obloy + (defects.Contains(DefectType.Obloy) ? 1 : 0),
                    Underfill = previous.Underfill + (defects.Contains(DefectType.Underfill) ? 1 : 0)
                });
            }
        }
        finally
        {
            input.Writer.TryComplete();
            camera.FrameReceived -= Enqueue;
        }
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
