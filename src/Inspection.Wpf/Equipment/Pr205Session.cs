using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace Inspection.Wpf.Equipment;

internal sealed record LineStatus(LineEquipmentState Sensor, LineEquipmentState Encoder,
    bool? Red = null, bool? Orange = null, bool? Green = null, bool? Buzzer = null,
    ushort? TrackingStatus = null);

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
            await current.TestAsync();
            if (testMode ? current.LineStatus.TrackingStatus == 3 : current.LineStatus.TrackingStatus == 0)
                return;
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
        link?.ConfigureLineRegisters(registers, testMode);
    }

    public async Task ConnectAsync(IPAddress address, int port, ushort connectTestRegister = 16403)
    {
        if (IsConnected && link!.Address.Equals(address) && link.Port == port && link.ConnectTestRegister == connectTestRegister)
            return;

        var client = await OpenAsync(address, port, connectTestRegister);
        await DisposeAsync();
        link = new Link(client, address, port, connectTestRegister);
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

    private static async Task<TcpClient> OpenAsync(IPAddress address, int port, ushort connectTestRegister,
        CancellationToken cancellationToken = default)
    {
        var client = new TcpClient(address.AddressFamily) { NoDelay = true };
        bool tcpConnected = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await client.ConnectAsync(address, port, timeout.Token);
            tcpConnected = true;
            await ReadStatusAsync(client, 1, connectTestRegister, timeout.Token);
            return client;
        }
        catch (OperationCanceledException)
        {
            client.Dispose();
            if (cancellationToken.IsCancellationRequested)
                throw;
            throw new TimeoutException(tcpConnected
                ? $"TCP подключён, но ПР205 не ответил на чтение регистра {connectTestRegister} за 2 секунды."
                : $"Нет TCP-ответа от {address}:{port} за 2 секунды.");
        }
        catch (SocketException ex)
        {
            client.Dispose();
            throw new IOException($"Не удалось подключиться к {address}:{port}: {ex.Message}", ex);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    // Same holding register and Unit ID as the WinForms project.
    private const byte UnitId = 1;
    private const byte ReadHoldingRegisters = 3;
    private const byte WriteSingleRegister = 6;

    public Task WriteRegisterAsync(ushort register, ushort value) =>
        link?.WriteRegisterAsync(register, value) ?? Task.FromException(new InvalidOperationException("ПР205 не подключён."));

    private sealed class ModbusRegisterException(string message) : IOException(message);

    private static async Task<ushort> ReadStatusAsync(TcpClient client, ushort transaction, ushort statusRegister, CancellationToken token)
    {
        byte[] request = [0, 0, 0, 0, 0, 6, UnitId, ReadHoldingRegisters, 0, 0, 0, 1];
        BinaryPrimitives.WriteUInt16BigEndian(request, transaction);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(8), statusRegister);
        var stream = client.GetStream();
        await stream.WriteAsync(request, token);

        byte[] header = new byte[7];
        await stream.ReadExactlyAsync(header, token);
        int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4, 2));
        if (BinaryPrimitives.ReadUInt16BigEndian(header) != transaction
            || BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2, 2)) != 0
            || header[6] != UnitId || length is not (3 or 5))
            throw new IOException("Некорректный заголовок ответа Modbus TCP.");

        byte[] response = new byte[length - 1];
        await stream.ReadExactlyAsync(response, token);
        if (length == 3 && response[0] == (ReadHoldingRegisters | 0x80))
            throw new ModbusRegisterException($"ПР205 отклонил чтение регистра {statusRegister} (Modbus 0x{response[1]:X2}).");
        if (length != 5 || response[0] != ReadHoldingRegisters || response[1] != 2)
            throw new IOException("Некорректный ответ Modbus TCP на чтение регистра.");
        return BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(2));
    }

    public async ValueTask DisposeAsync()
    {
        var previous = link;
        link = null;
        if (previous != null)
            await previous.DisposeAsync();
    }

    private sealed class Link : IAsyncDisposable
    {
        private TcpClient client;
        private volatile bool connected = true;
        private volatile bool captureActive;
        public bool CaptureActive => captureActive;
        private readonly CancellationTokenSource stop = new();
        private readonly SemaphoreSlim io = new(1, 1);
        private ushort transaction = 1;
        private sealed record LineConfiguration(Pr205RegisterMap Registers, bool TestMode);
        private volatile LineConfiguration configuration = new(new(), false);
        private volatile LineStatus lineStatus = new(LineEquipmentState.Unknown, LineEquipmentState.Unknown);
        public LineStatus LineStatus => lineStatus;

        public void ConfigureLineRegisters(Pr205RegisterMap registers, bool testMode)
        {
            configuration = new(registers, testMode);
            lineStatus = new(LineEquipmentState.Unknown, LineEquipmentState.Unknown);
        }

        public Link(TcpClient client, IPAddress address, int port, ushort connectTestRegister)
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

        public async Task TestAsync()
        {
            await io.WaitAsync(stop.Token).ConfigureAwait(false);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                await ReadStatusAsync(client, unchecked(++transaction), ConnectTestRegister, timeout.Token).ConfigureAwait(false);
                var snapshot = configuration;
                var registers = snapshot.Registers;
                async Task<ushort?> ReadLineAsync(int register)
                {
                    try
                    {
                        return await ReadStatusAsync(client, unchecked(++transaction), checked((ushort)register), timeout.Token).ConfigureAwait(false);
                    }
                    catch (ModbusRegisterException) { return null; }
                }
                static LineEquipmentState EquipmentState(ushort? value) => value switch
                {
                    0 => LineEquipmentState.Healthy, 1 => LineEquipmentState.Fault, _ => LineEquipmentState.Unknown
                };
                static bool? LightState(ushort? value) => value switch { 0 => false, 1 => true, _ => null };
                var sensor = EquipmentState(await ReadLineAsync(registers.SensorStatusRegister).ConfigureAwait(false));
                var encoder = EquipmentState(await ReadLineAsync(registers.EncoderStatusRegister).ConfigureAwait(false));
                var red = LightState(await ReadLineAsync(registers.RedLightRegister).ConfigureAwait(false));
                var orange = LightState(await ReadLineAsync(registers.OrangeLightRegister).ConfigureAwait(false));
                var green = LightState(await ReadLineAsync(registers.GreenLightRegister).ConfigureAwait(false));
                var buzzer = LightState(await ReadLineAsync(registers.BuzzerRegister).ConfigureAwait(false));
                var tracking = await ReadLineAsync(registers.TrackingStatusRegister).ConfigureAwait(false);
                if (ReferenceEquals(snapshot, configuration))
                    lineStatus = new(sensor, encoder, red, orange, green, buzzer, tracking);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidOperationException)
            {
                Error = ex is OperationCanceledException ? "ПР205 не ответил за 2 секунды." : ex.Message;
                connected = false;
                lineStatus = new(LineEquipmentState.Unknown, LineEquipmentState.Unknown);
                client.Dispose();
                if (ex is OperationCanceledException && !stop.IsCancellationRequested)
                    throw new TimeoutException(Error, ex);
                throw;
            }
            finally
            {
                io.Release();
            }
        }

        // The caller holds io, including while a replacement socket is being initialized.
        private async Task WriteCoreAsync(TcpClient target, ushort register, ushort value, CancellationToken token)
        {
            byte[] request = [0, 0, 0, 0, 0, 6, UnitId, WriteSingleRegister, 0, 0, 0, 0];
            BinaryPrimitives.WriteUInt16BigEndian(request, unchecked(++transaction));
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(8), register);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(10), value);
            var stream = target.GetStream();
            await stream.WriteAsync(request, token).ConfigureAwait(false);
            byte[] header = new byte[7];
            await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
            int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4, 2));
            if (BinaryPrimitives.ReadUInt16BigEndian(header) != transaction
                || BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2, 2)) != 0
                || header[6] != UnitId || length is not (3 or 6))
                throw new IOException("Некорректный заголовок ответа Modbus TCP на запись.");
            byte[] response = new byte[length - 1];
            await stream.ReadExactlyAsync(response, token).ConfigureAwait(false);
            if (length == 3 && response[0] == (WriteSingleRegister | 0x80))
                throw new ModbusRegisterException($"ПР205 отклонил запись регистра {register} (Modbus 0x{response[1]:X2}).");
            if (length != 6 || !response.AsSpan().SequenceEqual(request.AsSpan(7)))
                throw new IOException($"ПР205 вернул некорректное подтверждение записи регистра {register}.");
        }

        public async Task WriteRegisterAsync(ushort register, ushort value)
        {
            await io.WaitAsync(stop.Token).ConfigureAwait(false);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                await WriteCoreAsync(client, register, value, timeout.Token).ConfigureAwait(false);
                if (register == configuration.Registers.CaptureActiveRegister)
                    captureActive = value == 1;
            }
            catch (ModbusRegisterException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidOperationException)
            {
                Error = ex is OperationCanceledException ? "ПР205 не ответил за 2 секунды." : ex.Message;
                connected = false;
                lineStatus = new(LineEquipmentState.Unknown, LineEquipmentState.Unknown);
                client.Dispose();
                if (ex is OperationCanceledException && !stop.IsCancellationRequested)
                    throw new TimeoutException(Error, ex);
                throw;
            }
            finally
            {
                io.Release();
            }
        }

        private async Task PollAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    if (!connected)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), stop.Token).ConfigureAwait(false);
                        await ReconnectAsync().ConfigureAwait(false);
                        continue;
                    }

                    try { await TestAsync().ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidOperationException or TimeoutException)
                    {
                        if (stop.IsCancellationRequested)
                            break;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(1), stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            finally
            {
                client.Dispose();
            }
        }

        private async Task ReconnectAsync()
        {
            TcpClient? candidate = null;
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
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(2));
                    var snapshot = configuration;
                    var registers = snapshot.Registers;
                    await WriteCoreAsync(candidate, checked((ushort)registers.CaptureActiveRegister), 0, timeout.Token).ConfigureAwait(false);
                    await WriteCoreAsync(candidate, checked((ushort)registers.StartRecognizeProcessingRegister), 0, timeout.Token).ConfigureAwait(false);
                    if (snapshot.TestMode)
                    {
                        await WriteCoreAsync(candidate, checked((ushort)registers.BreakerAllowRegister), 0, timeout.Token).ConfigureAwait(false);
                        await WriteCoreAsync(candidate, checked((ushort)registers.TestModeRegister), 1, timeout.Token).ConfigureAwait(false);
                    }
                    if (!ReferenceEquals(snapshot, configuration)) return;
                    captureActive = false;
                    var previous = client;
                    client = candidate;
                    candidate = null;
                    previous.Dispose();
                    Error = null;
                    connected = true;
                }
                finally
                {
                    io.Release();
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidOperationException or TimeoutException)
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
            await stop.CancelAsync();
            await Poll;
            io.Dispose();
            stop.Dispose();
        }
    }
}
