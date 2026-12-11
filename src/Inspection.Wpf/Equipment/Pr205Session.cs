using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace Inspection.Wpf.Equipment;

internal sealed class Pr205Session : IAsyncDisposable
{
    private Link? link;
    public bool IsConnected => link is { Poll.IsCompleted: false, Error: null };
    public string? Error => link?.Error;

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

    private static async Task<TcpClient> OpenAsync(IPAddress address, int port, ushort connectTestRegister)
    {
        var client = new TcpClient(address.AddressFamily) { NoDelay = true };
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await client.ConnectAsync(address, port, timeout.Token);
            await ReadStatusAsync(client, 1, connectTestRegister, timeout.Token);
            return client;
        }
        catch (OperationCanceledException)
        {
            client.Dispose();
            throw new TimeoutException("ПР205 не ответил за 2 секунды.");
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

    private static async Task ReadStatusAsync(TcpClient client, ushort transaction, ushort statusRegister, CancellationToken token)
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
            throw new IOException($"ПР205 отклонил чтение регистра {statusRegister} (Modbus 0x{response[1]:X2}).");
        if (length != 5 || response[0] != ReadHoldingRegisters || response[1] != 2)
            throw new IOException("Некорректный ответ Modbus TCP на чтение регистра.");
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
        private readonly TcpClient client;
        private readonly CancellationTokenSource stop = new();
        private readonly SemaphoreSlim io = new(1, 1);
        private ushort transaction = 1;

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
        public string? Error { get; private set; }

        public async Task TestAsync()
        {
            await io.WaitAsync(stop.Token).ConfigureAwait(false);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                await ReadStatusAsync(client, unchecked(++transaction), ConnectTestRegister, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidOperationException)
            {
                Error ??= ex is OperationCanceledException ? "ПР205 не ответил за 2 секунды." : ex.Message;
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

        public async Task WriteRegisterAsync(ushort register, ushort value)
        {
            await io.WaitAsync(stop.Token).ConfigureAwait(false);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                byte[] request = [0, 0, 0, 0, 0, 6, UnitId, WriteSingleRegister, 0, 0, 0, 0];
                BinaryPrimitives.WriteUInt16BigEndian(request, unchecked(++transaction));
                BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(8), register);
                BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(10), value);
                var stream = client.GetStream();
                await stream.WriteAsync(request, timeout.Token).ConfigureAwait(false);
                byte[] response = new byte[12];
                await stream.ReadExactlyAsync(response, timeout.Token).ConfigureAwait(false);
                if (!response.AsSpan().SequenceEqual(request))
                    throw new IOException($"ПР205 вернул некорректное подтверждение записи регистра {register}.");
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidOperationException)
            {
                Error ??= ex is OperationCanceledException ? "ПР205 не ответил за 2 секунды." : ex.Message;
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
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
                    await TestAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidOperationException or TimeoutException)
            {
                if (!stop.IsCancellationRequested)
                    Error = ex is OperationCanceledException ? "ПР205 не ответил за 2 секунды." : ex.Message;
            }
            finally
            {
                client.Dispose();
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
