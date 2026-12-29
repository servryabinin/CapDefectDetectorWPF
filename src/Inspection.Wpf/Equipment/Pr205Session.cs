using System.IO;
using System.Net;
using System.Net.Sockets;
using Inspection.Wpf.Logging;
using Inspection.Wpf.Settings;

namespace Inspection.Wpf.Equipment;

internal sealed record LineStatus(LineEquipmentState Sensor, LineEquipmentState Encoder,
    bool? Red = null, bool? Orange = null, bool? Green = null, bool? Buzzer = null,
    ushort? TrackingStatus = null, Pr205Start? Start = null);

internal sealed class Pr205Session : IAsyncDisposable
{
    private Link? link;
    public bool IsConnected => link is { Poll.IsCompleted: false, Connected: true };
    public bool CaptureActive => IsConnected && link is { CaptureActive: true };
    public string? Error => link?.Error;
    public LineStatus LineStatus => link is { Connected: true } current
        ? current.LineStatus : new(LineEquipmentState.Unknown, LineEquipmentState.Unknown);

    public async Task ConfirmTestModeAsync(bool testMode)
    {
        var current = link ?? throw new InvalidOperationException("ПР205 не подключён.");
        // The Modbus write is echoed before cap_tracking necessarily runs a scan.
        // On exit its interlock may still be waiting for the previous TP pulse to end.
        long start = Environment.TickCount64;
        do
        {
            var status = await current.TestAsync();
            if (testMode ? status.TrackingStatus == 3 : status.TrackingStatus == 0)
                return;
            // Both run commands have already been cleared. Recover an interrupted
            // geometry transfer before writing the complete stopped configuration.
            if (!testMode && status.TrackingStatus == 5)
                await current.ClearGeometryHoldAsync();
            await Task.Delay(80);
        } while (Environment.TickCount64 - start < 2000);

        throw new InvalidOperationException(testMode
            ? "ПР205 не подтвердил тестовый режим. Проверьте версию схемы и регистры тестового режима и состояния очереди."
            : "ПР205 не снял блокировку тестового режима. Дождитесь окончания импульса сдува и повторите применение.");
    }

    public void ConfigureLineRegisters(Pr205RegisterMap registers, bool testMode)
    {
        _ = checked((ushort)registers.SensorStatusRegister);
        _ = checked((ushort)registers.EncoderStatusRegister);
        _ = checked((ushort)registers.RedLightRegister);
        _ = checked((ushort)registers.OrangeLightRegister);
        _ = checked((ushort)registers.GreenLightRegister);
        _ = checked((ushort)registers.BuzzerRegister);
        _ = checked((ushort)registers.TrackingStatusRegister);
        _ = checked((ushort)registers.TestModeRegister);
        _ = checked((ushort)registers.GeometryHoldRegister);
        link?.ConfigureLineRegisters(registers, testMode);
    }

    public async Task ConnectAsync(IPAddress address, int port, ushort connectTestRegister = 16403)
    {
        if (IsConnected && link!.Address.Equals(address) && link.Port == port && link.ConnectTestRegister == connectTestRegister)
            return;

        var client = await OpenAsync(address, port, connectTestRegister);
        try
        {
            await DisposeAsync();
            link = new Link(client, address, port, connectTestRegister);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task TestAsync(IPAddress address, int port, ushort connectTestRegister = 16403)
    {
        if (IsConnected && link!.Address.Equals(address) && link.Port == port)
        {
            if (link.ConnectTestRegister != connectTestRegister)
                throw new InvalidOperationException("Адрес регистра проверки соединения изменился. Переподключите ПР205.");
            await link.TestAsync();
            return;
        }

        using var client = await OpenAsync(address, port, connectTestRegister);
    }

    private const string MonitorLog = "ПР205 · мониторинг";
    private const string ControlLog = "ПР205 · команды";
    private const string QualityLog = "ПР205 · качество";

    private static async Task<Pr205Connection> OpenAsync(IPAddress address, int port, ushort connectTestRegister,
        CancellationToken token = default)
    {
        var client = await Pr205Connection.OpenAsync(address, port, ControlLog, token).ConfigureAwait(false);
        try
        {
            await client.ReadAsync(connectTestRegister, 1, ControlLog, token).ConfigureAwait(false);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public Task WriteRegisterAsync(ushort register, ushort value) =>
        link?.WriteRegisterAsync(register, value) ?? Task.FromException(new InvalidOperationException("ПР205 не подключён."));

    public Task WriteLiveAsync(int register, int value, bool testMode) =>
        link?.WriteRegisterAsync(checked((ushort)register), checked((ushort)value), requireCapture: !testMode)
        ?? Task.FromException(new InvalidOperationException("ПР205 не подключён."));

    private Link Current => link ?? throw new InvalidOperationException("ПР205 не подключён.");

    public Task<long> ReadCapturePhotosAsync() => Current.ReadCapturePhotosAsync();
    public Task<long> ReadRunningPhotosAsync() => Current.ReadRunningPhotosAsync();
    public void WatchCapture(CaptureAlignment alignment) => Current.WatchCapture(alignment);
    public Task<ushort> ReadStartSkippedAsync() => Current.ReadStartWordAsync(m => m.StartSkippedRegister);

    public async Task WaitForPhaseAsync(StartPhase phase)
    {
        var current = Current;
        long start = Environment.TickCount64;
        StartPhase actual;
        do
        {
            try
            {
                // Verify all four addresses before pausing K7. During the transition
                // poll only the phase and fetch the fault code only when needed.
                var preflight = phase == StartPhase.Preview ? await current.ReadStartAsync().ConfigureAwait(false) : null;
                actual = preflight?.Phase ?? (StartPhase)await current.ReadStartWordAsync(m => m.StartPhaseRegister).ConfigureAwait(false);
                if ((uint)actual is >= 1 and <= 4 or >= 101 and <= 104)
                    throw new InvalidOperationException("Старая схема ПР205. Для анализа с передачей пропусков в одном слове "
                        + "нужна PR205_K7_GapQuality.owle (этапы 201–204).");
                if (actual == phase)
                    return;
                if (actual == StartPhase.Idle)
                {
                    var fault = preflight?.Fault ?? (TrackingFault)await current.ReadStartWordAsync(m => m.FaultReasonRegister).ConfigureAwait(false);
                    if (fault != TrackingFault.None)
                        throw new InvalidOperationException(Pr205Start.DescribeFault(fault));
                }
            }
            catch (ModbusRegisterException ex)
            {
                throw new InvalidOperationException($"Не удалось подтвердить этап «{EnumHelper.Description(phase)}». {ex.Message}", ex);
            }
            await Task.Delay(10).ConfigureAwait(false);
        } while (Environment.TickCount64 - start < 1500);

        throw new InvalidOperationException($"ПР205 не подтвердил этап «{EnumHelper.Description(phase)}». "
            + $"Текущий этап — {EnumHelper.Description(actual)}. Проверьте схему и адреса регистров согласованного запуска.");
    }

    public async Task SetGeometryHoldAsync(Pr205RegisterMap map, bool hold)
    {
        var current = link ?? throw new InvalidOperationException("ПР205 не подключён.");
        await WriteLiveAsync(map.GeometryHoldRegister, hold ? 1 : 0, testMode: false);
        // An FC06 echo alone does not mean the PLC has run cap_tracking. Release
        // the socket between status reads so the quality FIFO keeps flowing.
        long start = Environment.TickCount64;
        do
        {
            var status = await current.ReadTrackingAsync();
            if (status == (hold ? 5 : 0))
                return;
            if (status == 6 && !hold)
                throw new InvalidOperationException("ПР205 отклонил расстояния и допуски. Анализ продолжается с прежними значениями.");
            if (status is 1 or 2 or 3 or 4)
                throw new InvalidOperationException($"ПР205 не подтвердил обновление расстояний. Статус очереди {status}.");
            await Task.Delay(15);
        } while (Environment.TickCount64 - start < 1000);
        throw new InvalidOperationException("ПР205 не подтвердил обновление расстояний на ходу. Проверьте версию схемы и регистр " + map.GeometryHoldRegister + ".");
    }

    public Task WriteQualityAsync(int register, PhotoQuality quality) =>
        Current.WriteQualityAsync(checked((ushort)register), quality);

    public async ValueTask DisposeAsync()
    {
        var previous = link;
        link = null;
        if (previous != null)
            await previous.DisposeAsync();
    }

    private sealed class LineConfiguration(Pr205RegisterMap registers, bool testMode)
    {
        public Pr205RegisterMap Registers { get; } = registers;
        public bool TestMode { get; } = testMode;

        // Only group consecutive configured addresses. Never read unassigned gaps.
        private readonly (ushort Start, int Count)[] blocks = BuildBlocks(registers);

        private static (ushort, int)[] BuildBlocks(Pr205RegisterMap map)
        {
            int[] addresses = [map.SensorStatusRegister, map.EncoderStatusRegister, map.RedLightRegister,
                map.OrangeLightRegister, map.GreenLightRegister, map.BuzzerRegister, map.TrackingStatusRegister];
            Array.Sort(addresses);
            List<(ushort, int)> result = [];
            for (int i = 0; i < addresses.Length;)
            {
                int start = i++;
                while (i < addresses.Length && addresses[i] == addresses[i - 1] + 1) i++;
                result.Add((checked((ushort)addresses[start]), i - start));
            }
            return result.ToArray();
        }

        public async Task<LineStatus> ReadAsync(Pr205Connection connection, ushort probe, CancellationToken token)
        {
            await connection.ReadAsync(probe, 1, MonitorLog, token).ConfigureAwait(false);
            Dictionary<int, ushort> values = new(7);
            foreach (var (address, count) in blocks)
            {
                try
                {
                    var block = await connection.ReadAsync(address, count, MonitorLog, token).ConfigureAwait(false);
                    for (int i = 0; i < block.Length; i++)
                        values[address + i] = block[i];
                }
                catch (ModbusRegisterException)
                {
                    // A valid exception response leaves the stream aligned. Degrade
                    // only unsupported inputs, never retry a write or a broken stream.
                    if (count == 1) continue;
                    for (int i = 0; i < count; i++)
                    {
                        try
                        {
                            var single = await connection.ReadAsync((ushort)(address + i), 1, MonitorLog, token).ConfigureAwait(false);
                            values[address + i] = single[0];
                        }
                        catch (ModbusRegisterException) { }
                    }
                }
            }

            ushort? Value(int address) => values.TryGetValue(address, out var value) ? value : null;
            LineEquipmentState Device(int address) => Value(address) switch
            {
                0 => LineEquipmentState.Healthy, 1 => LineEquipmentState.Fault, _ => LineEquipmentState.Unknown
            };
            bool? Light(int address) => Value(address) switch { 0 => false, 1 => true, _ => null };
            return new(Device(Registers.SensorStatusRegister), Device(Registers.EncoderStatusRegister),
                Light(Registers.RedLightRegister), Light(Registers.OrangeLightRegister),
                Light(Registers.GreenLightRegister), Light(Registers.BuzzerRegister), Value(Registers.TrackingStatusRegister));
        }
    }

    private sealed class Link : IAsyncDisposable
    {
        private static readonly LineStatus Unknown = new(LineEquipmentState.Unknown, LineEquipmentState.Unknown);
        private Pr205Connection client;
        private volatile bool connected = true;
        private volatile CapturePhotoCounter? capture;
        public bool CaptureActive => capture is not null;
        private readonly CancellationTokenSource stop = new();
        private readonly SemaphoreSlim io = new(1, 1);
        private volatile LineConfiguration configuration = new(new(), false);
        private volatile LineStatus lineStatus = Unknown;
        private long lastControlSuccess = Environment.TickCount64;
        public LineStatus LineStatus => lineStatus;

        public void ConfigureLineRegisters(Pr205RegisterMap registers, bool testMode)
        {
            configuration = new(registers, testMode);
            lineStatus = Unknown;
        }

        public Link(Pr205Connection client, IPAddress address, int port, ushort connectTestRegister)
        {
            this.client = client;
            Address = address;
            Port = port;
            ConnectTestRegister = connectTestRegister;
            Poll = PollAsync();
        }

        public IPAddress Address { get; }
        public int Port { get; }
        public ushort ConnectTestRegister { get; }
        public Task Poll { get; }
        public bool Connected => connected;
        public string? Error { get; private set; }

        public void WatchCapture(CaptureAlignment alignment)
        {
            var session = capture ?? throw new InvalidOperationException("Сеанс захвата на ПР205 прерван.");
            session.Alignment = alignment;
        }

        private void EndCapture()
        {
            // Invalidate any FC03 still awaiting a reply on the monitor socket.
            if (capture is { } session) session.Alignment = null;
            capture = null;
        }

        // Explicit startup/configuration checks use the command connection, so
        // a background snapshot can never acknowledge a change interlock.
        public Task<LineStatus> TestAsync() => ExchangeAsync(async token =>
        {
            var snapshot = configuration;
            var status = await snapshot.ReadAsync(client, ConnectTestRegister, token).ConfigureAwait(false);
            if (ReferenceEquals(snapshot, configuration))
                lineStatus = status;
            return status;
        });

        public Task ClearGeometryHoldAsync() =>
            WriteRegisterAsync(checked((ushort)configuration.Registers.GeometryHoldRegister), 0);

        public Task<ushort> ReadTrackingAsync() =>
            ExchangeAsync(async token => (await client.ReadAsync(checked((ushort)configuration.Registers.TrackingStatusRegister),
                1, ControlLog, token).ConfigureAwait(false))[0], requireCapture: true);

        public Task<Pr205Start> ReadStartAsync() =>
            ExchangeAsync(token => Pr205Start.ReadAsync(client, configuration.Registers, capture!, ControlLog, token), requireCapture: true);

        public Task<ushort> ReadStartWordAsync(Func<Pr205RegisterMap, int> address) =>
            ExchangeAsync(token => client.ReadWordAsync(address(configuration.Registers), ControlLog, token), requireCapture: true);

        public Task<long> ReadCapturePhotosAsync() =>
            ExchangeAsync(token => capture!.ReadAsync(client, configuration.Registers.CapturePhotosRegister, ControlLog, token),
                requireCapture: true);

        public Task<long> ReadRunningPhotosAsync() => ExchangeAsync(async token =>
        {
            var map = configuration.Registers;
            var phase = await client.ReadWordAsync(map.StartPhaseRegister, QualityLog, token).ConfigureAwait(false);
            if (phase != (ushort)StartPhase.Running || capture!.Alignment?.Fault != null)
                throw new CaptureMismatchException("ПР205 не подтвердил режим анализа при проверке пропуска кадров.");
            return await capture.ReadAsync(client, map.CapturePhotosRegister, QualityLog, token).ConfigureAwait(false);
        }, requireCapture: true);

        public Task WriteRegisterAsync(ushort register, ushort value, bool requireCapture = false, string source = ControlLog) =>
            ExchangeAsync(async token =>
            {
                await client.WriteAsync(register, value, source, token).ConfigureAwait(false);
                if (register == configuration.Registers.CaptureActiveRegister)
                {
                    if (value is 1 or 2) capture ??= new CapturePhotoCounter();
                    else EndCapture();
                }
                if (register == configuration.Registers.StartRecognizeProcessingRegister && value == 0
                    && capture is { Alignment: { Phase: StartPhase.Running } watch } session)
                    session.Alignment = watch.Preview();
                return value;
            }, requireCapture);

        // A Modbus echo alone does not mean the PLC has processed the previous
        // word. For a combined result and its backlog, wait for the PLC reset.
        private async Task WaitForResetAsync(ushort register, ushort? expected, CancellationToken token)
        {
            long start = Environment.TickCount64;
            while (true)
            {
                ushort value = await client.ReadWordAsync(register, QualityLog, token).ConfigureAwait(false);
                if (Environment.TickCount64 - start > 100 || (value != 0 && expected != null && value != expected))
                    throw new CaptureMismatchException($"ПР205 не подтвердил сброс регистра {register} при компенсации. "
                        + $"Прочитано {value}. Новые результаты не отправляются.");
                if (value == 0) return;
                await Task.Delay(2, token).ConfigureAwait(false);
            }
        }

        // A missing FC06 echo is ambiguous. Never replay it. If the socket is
        // unusable, verify the live run before the next write, still under io.
        public async Task WriteQualityAsync(ushort register, PhotoQuality quality)
        {
            var word = quality.Encode();
            Exception? failure = null;
            await ExchangeAsync(async token =>
            {
                // Check after taking the command lock, including for results already queued
                // when the monitor latched a mismatch. Never retry an in-flight FC06.
                if (quality.MissedBefore > 0)
                {
                    await WaitForResetAsync(register, null, token).ConfigureAwait(false);
                    var session = capture;
                    // The detector or a busy register may have delayed us since the two
                    // matching reads. Also account for frames that arrived meanwhile.
                    if (session?.Alignment is not { Phase: StartPhase.Running } watch ||
                        !quality.FitsActiveWindow(session.Total, watch.Frames))
                        throw new CaptureMismatchException($"Фото №{quality.Photo} вне активного диапазона ПР205. Передача отменена.");
                }
                if (capture?.Alignment is { Phase: StartPhase.Running, Fault: { } reason })
                    throw new CaptureMismatchException(reason);
                try
                {
                    await client.WriteAsync(register, word, QualityLog, token, TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
                }
                catch (ModbusRegisterException) { throw; } // valid response, socket still aligned
                catch (Exception ex) when (IsConnectionError(ex) && !token.IsCancellationRequested)
                {
                    failure = ex;
                    client.Dispose();
                    using var recovery = CancellationTokenSource.CreateLinkedTokenSource(token);
                    recovery.CancelAfter(TimeSpan.FromMilliseconds(350));
                    var replacement = await Pr205Connection.OpenAsync(Address, Port, QualityLog, recovery.Token).ConfigureAwait(false);
                    try
                    {
                        var map = configuration.Registers;
                        var phase = await replacement.ReadWordAsync(map.StartPhaseRegister, QualityLog, recovery.Token).ConfigureAwait(false);
                        var photos = await replacement.ReadWordAsync(map.CapturePhotosRegister, QualityLog, recovery.Token).ConfigureAwait(false);
                        if (phase != (ushort)StartPhase.Running || unchecked((ushort)(photos - quality.Photo)) > 16)
                            throw new IOException("ПР205 не подтвердил текущий сеанс и счётчик фото после разрыва связи.");
                        client = replacement;
                    }
                    catch (ModbusRegisterException readFailure)
                    {
                        replacement.Dispose();
                        throw new IOException("ПР205 отклонил проверку сеанса после разрыва связи.", readFailure);
                    }
                    catch
                    {
                        replacement.Dispose();
                        throw;
                    }
                }
                if (failure == null && (quality.WaitForReset || quality.MissedBefore > 0))
                    await WaitForResetAsync(register, word, token).ConfigureAwait(false);
                return word;
            }, requireCapture: true).ConfigureAwait(false);
            if (failure != null)
                throw new IOException($"Связь восстановлена после ошибки записи. {failure.Message}", failure);
        }

        private async Task<T> ExchangeAsync<T>(Func<CancellationToken, Task<T>> exchange, bool requireCapture = false)
        {
            var expected = client;
            await io.WaitAsync(stop.Token).ConfigureAwait(false);
            try
            {
                // Check after taking the lock. A request queued before a disconnect
                // must never use a disposed client or migrate to its replacement.
                if (!connected || !ReferenceEquals(expected, client) || (requireCapture && !CaptureActive))
                    throw new InvalidOperationException("Сеанс связи с ПР205 прерван. Запрос отменён.");
                try
                {
                    var result = await exchange(stop.Token).ConfigureAwait(false);
                    lastControlSuccess = Environment.TickCount64;
                    return result;
                }
                catch (ModbusRegisterException) { throw; }
                catch (Exception ex) when (IsConnectionError(ex))
                {
                    Disconnect(ex);
                    throw;
                }
            }
            finally { io.Release(); }
        }

        private static bool IsConnectionError(Exception ex) =>
            ex is IOException or SocketException or OperationCanceledException or InvalidOperationException or TimeoutException;

        // Only called while holding io.
        private void Disconnect(Exception error)
        {
            Error = error.Message;
            connected = false;
            EndCapture();
            lineStatus = Unknown;
            client.Dispose();
        }

        private async Task CheckControlAsync(bool monitorFailed)
        {
            // No read on the command channel during healthy background polling.
            // If monitoring alone failed, recent successful writes already prove
            // connectivity. Probe an idle channel only if there is no such evidence.
            if (!await io.WaitAsync(0, stop.Token).ConfigureAwait(false)) return;
            try
            {
                if (!connected) return;
                if (client.PeerClosed)
                {
                    var error = new EndOfStreamException($"ПР205 {Address}:{Port} закрыл канал команд TCP.");
                    SystemLog.Warning(ControlLog, error.Message);
                    Disconnect(error);
                    return;
                }
                if (monitorFailed && Environment.TickCount64 - lastControlSuccess >= 2000)
                {
                    await client.ReadAsync(ConnectTestRegister, 1, ControlLog, stop.Token).ConfigureAwait(false);
                    lastControlSuccess = Environment.TickCount64;
                }
            }
            catch (ModbusRegisterException)
            {
                // An exception reply to the probe also proves the peer is alive.
                lastControlSuccess = Environment.TickCount64;
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                Disconnect(ex);
            }
            finally { io.Release(); }
        }

        private async Task PollAsync()
        {
            Pr205Connection? monitor = null;
            bool failed = false;
            long nextFullPoll = Environment.TickCount64 + 1000;
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    // Keep the original status poll. Between polls only the monitor
                    // socket reads the single photo register, never the command socket.
                    long untilPoll = nextFullPoll - Environment.TickCount64;
                    int interval = capture?.Alignment?.IntervalMs ?? CaptureAlignment.PollIntervalMs;
                    if (untilPoll > 0)
                        await Task.Delay((int)Math.Min(untilPoll, Math.Min(interval, CaptureAlignment.PollIntervalMs)), stop.Token).ConfigureAwait(false);
                    var session = capture;
                    var watch = session?.Alignment;
                    bool fullPoll = Environment.TickCount64 >= nextFullPoll;
                    if (!fullPoll && (failed || !connected || watch is null || watch.IntervalMs >= 1000))
                        continue;
                    if (fullPoll || monitor is null)
                    {
                        fullPoll = true;
                        nextFullPoll = Environment.TickCount64 + 1000;
                    }
                    if (!connected)
                    {
                        monitor?.Dispose();
                        monitor = null;
                        await ReconnectAsync().ConfigureAwait(false);
                        continue;
                    }

                    if (fullPoll) await CheckControlAsync(false).ConfigureAwait(false);
                    if (!connected) continue;
                    var snapshot = configuration;
                    try
                    {
                        monitor ??= await Pr205Connection.OpenAsync(Address, Port, MonitorLog, stop.Token).ConfigureAwait(false);
                        if (!fullPoll)
                        {
                            try
                            {
                                await session!.ReadAsync(monitor, snapshot.Registers.CapturePhotosRegister, MonitorLog,
                                    stop.Token, watch).ConfigureAwait(false);
                            }
                            catch (ModbusRegisterException) { } // No sample, no evidence of a mismatch.
                            continue;
                        }
                        var status = await snapshot.ReadAsync(monitor, ConnectTestRegister, stop.Token).ConfigureAwait(false);
                        if (session is not null || status.TrackingStatus is 1 or 2)
                        {
                            try
                            {
                                var diagnostics = await Pr205Start.ReadAsync(monitor, snapshot.Registers,
                                    session ?? new CapturePhotoCounter(), MonitorLog, stop.Token, watch).ConfigureAwait(false);
                                if (session is not null && diagnostics.Phase is StartPhase.Running or StartPhase.Preview)
                                {
                                    int address = snapshot.Registers.MissedPhotoRegister;
                                    try
                                    {
                                        ushort missed = await monitor.ReadWordAsync(address, MonitorLog, stop.Token).ConfigureAwait(false);
                                        if (ReferenceEquals(session, capture) && ReferenceEquals(snapshot, configuration))
                                            session.ObserveMissed(address, missed, diagnostics.Photos);
                                        diagnostics = diagnostics with { MissedPhotos = missed };
                                    }
                                    catch (ModbusRegisterException) { } // Optional on older controllers.
                                }
                                status = status with { Start = diagnostics };
                            }
                            catch (ModbusRegisterException) { } // Preview can run with an older PLC drawing.
                        }
                        if (connected && ReferenceEquals(snapshot, configuration) && ReferenceEquals(session, capture))
                            lineStatus = status;
                        if (failed)
                            SystemLog.Info(MonitorLog, $"Опрос {Address}:{Port} восстановлен.");
                        failed = false;
                    }
                    catch (Exception ex) when (IsConnectionError(ex))
                    {
                        if (stop.IsCancellationRequested) break;
                        monitor?.Dispose();
                        monitor = null;
                        failed = true;
                        if (ReferenceEquals(snapshot, configuration))
                            lineStatus = Unknown;
                        // Never reset the PLC queue solely because a status read failed.
                        await CheckControlAsync(true).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { monitor?.Dispose(); }
        }

        private async Task ReconnectAsync()
        {
            Pr205Connection? candidate = null;
            try
            {
                candidate = await OpenAsync(Address, Port, ConnectTestRegister, stop.Token).ConfigureAwait(false);
                await io.WaitAsync(stop.Token).ConfigureAwait(false);
                try
                {
                    if (stop.IsCancellationRequested)
                        return;
                    // Never resume the old FIFO after a broken connection. The operator
                    // starts a fresh stream after the stops have been acknowledged.
                    var snapshot = configuration;
                    var registers = snapshot.Registers;
                    await candidate.WriteAsync(checked((ushort)registers.CaptureActiveRegister), 0, ControlLog, stop.Token).ConfigureAwait(false);
                    await candidate.WriteAsync(checked((ushort)registers.StartRecognizeProcessingRegister), 0, ControlLog, stop.Token).ConfigureAwait(false);
                    if (snapshot.TestMode)
                    {
                        await candidate.WriteAsync(checked((ushort)registers.BreakerAllowRegister), 0, ControlLog, stop.Token).ConfigureAwait(false);
                        await candidate.WriteAsync(checked((ushort)registers.TestModeRegister), 1, ControlLog, stop.Token).ConfigureAwait(false);
                    }
                    if (!ReferenceEquals(snapshot, configuration)) return;
                    EndCapture();
                    var previous = client;
                    client = candidate;
                    candidate = null;
                    previous.Dispose();
                    Error = null;
                    lastControlSuccess = Environment.TickCount64;
                    connected = true;
                }
                finally
                {
                    io.Release();
                }
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                if (!stop.IsCancellationRequested)
                    Error = ex is OperationCanceledException ? "ПР205 не ответил за 2 секунды." : ex.Message;
            }
            finally
            {
                candidate?.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await Poll.ConfigureAwait(false);
            await io.WaitAsync().ConfigureAwait(false);
            try
            {
                connected = false;
                EndCapture();
                client.Dispose();
            }
            finally
            {
                io.Release();
                io.Dispose();
                stop.Dispose();
            }
        }
    }
}
