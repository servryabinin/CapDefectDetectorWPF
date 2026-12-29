using System.Diagnostics;
using Inspection.Wpf.Logging;
using MvCameraControl;

namespace Inspection.Camera.Mvs;

// Keep metadata only. Read SDK counters on the grab worker between calls to
// GetImageBuffer, never concurrently with Start/Stop or while holding a native frame.
internal sealed class MvsDiagnostics(IDevice device)
{
    internal const uint RequestedNodes = 16;
    private const string Source = "Камера · MVS";
    private readonly Queue<Sample> recent = new(8);
    private readonly record struct Sample(FrameInfo Frame, double Interval, double Wait, double Copy, int NoData)
    {
        public override string ToString() =>
            $"№{Frame.Number} камера={Frame.DeviceTimestamp} ПК={Frame.HostTimestamp} триггер={Frame.TriggerIndex} "
            + $"пакеты потеряны={Frame.LostPackets} интервал={Interval:F1} ожидание={Wait:F1} копирование={Copy:F1} мс без данных={NoData}";
    }

    private long nextPoll, nextSummary, lastArrival;
    private ulong? lastNumber;
    private int noData, timeouts;
    private bool incident, disabled;
    private uint highWater;
    private NetTransInfo? previous;
    private (int Buffer, int? Network)? lastError;

    internal void Configure()
    {
        recent.Clear();
        nextPoll = nextSummary = lastArrival = 0;
        lastNumber = null;
        lastError = null;
        previous = null;
        timeouts = noData = 0;
        highWater = 0;
        incident = disabled = false;
        try
        {
            int code = device.StreamGrabber.SetImageNodeNum(RequestedNodes);
            if (code == MvError.MV_OK)
                SystemLog.Info(Source, $"SDK принял запрос на {RequestedNodes} буферов. Фактическая ёмкость недоступна для чтения.");
            else
                SystemLog.Warning(Source, $"Настройка буферов MVS 0x{code:X8}. Оставлены параметры SDK.");
        }
        catch (Exception ex) { SystemLog.Warning(Source, $"Настройка буферов недоступна. {ex.Message}"); }
    }

    public void Observe(CameraFrame? frame, long started)
    {
        if (frame is null) { noData++; timeouts++; return; }
        var info = frame.Info;
        double interval = lastArrival == 0 ? 0 : Stopwatch.GetElapsedTime(lastArrival, frame.ReceivedAt).TotalMilliseconds;
        if (recent.Count == 8) recent.Dequeue();
        recent.Enqueue(new(info, interval, Stopwatch.GetElapsedTime(started, frame.ReceivedAt).TotalMilliseconds,
            Stopwatch.GetElapsedTime(frame.ReceivedAt).TotalMilliseconds, noData));
        if (info.LostPackets > 0 || lastNumber is { } n && info.Number != n && !FrameInfo.IsNext(n, info.Number))
            incident = true;
        lastNumber = info.Number;
        lastArrival = frame.ReceivedAt;
        noData = 0;
    }

    public void Poll()
    {
        long now = Environment.TickCount64;
        if (!incident && (disabled || now < nextPoll)) return;
        nextPoll = now + 1000;
        try
        {
            if (incident)
                SystemLog.Sample(Source, "Последние кадры по данным SDK. " + string.Join(" | ", recent), warning: true);
            if (disabled) return;

            int result = device.StreamGrabber.GetValidImageNum(out uint ready);
            if (result == MvError.MV_OK) highWater = Math.Max(ready, highWater);
            int? network = null;
            NetTransInfo stats = default;
            if (device is IGigEDevice gige)
                network = gige.GetNetTransInfo(out stats);
            if (lastError != (result, network))
            {
                if (result != MvError.MV_OK || network != MvError.MV_OK)
                    SystemLog.Warning(Source, $"Чтение очереди 0x{result:X8}, статистика GigE "
                        + (network.HasValue ? $"0x{network:X8}" : "недоступна для этого устройства"));
                lastError = (result, network);
            }

            bool changed = network == MvError.MV_OK && previous is { } old &&
                (stats.LostPacketCount != old.LostPacketCount || stats.LostFrameCount != old.LostFrameCount
                || stats.RequestResendPacketCount != old.RequestResendPacketCount || stats.ResendPacketCount != old.ResendPacketCount);
            bool backlog = result == MvError.MV_OK && ready >= RequestedNodes / 2;
            if (incident || changed || backlog || now >= nextSummary)
            {
                string message = result == MvError.MV_OK ? $"Готовых кадров {ready}, максимум по замерам {highWater}." : "Размер очереди недоступен.";
                if (network == MvError.MV_OK)
                    message += $" Принято {stats.NetRecvFrameCount}, потеряно кадров {stats.LostFrameCount}, "
                        + $"потеряно пакетов {stats.LostPacketCount}, запросов повтора {stats.RequestResendPacketCount}, "
                        + $"повторных пакетов {stats.ResendPacketCount}.";
                message += $" Ожиданий без кадра за интервал {timeouts}.";
                timeouts = 0;
                SystemLog.Sample(Source, message, incident || changed || backlog);
                highWater = 0;
                nextSummary = now + 60000;
            }
            if (network == MvError.MV_OK) previous = stats;
        }
        catch (Exception ex)
        {
            disabled = true;
            SystemLog.Warning(Source, $"Опрос статистики приостановлен до следующего запуска. {ex.Message}");
        }
        finally { incident = false; }
    }
}
