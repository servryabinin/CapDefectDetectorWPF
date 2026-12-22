using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using Inspection.Wpf.Logging;

namespace Inspection.Wpf.Equipment;

internal sealed class ModbusRegisterException(string message) : IOException(message);

// One request in flight per socket. The owner serializes requests on the control
// socket. The background reader owns a different connection and never writes.
internal sealed class Pr205Connection : IDisposable
{
    private const byte UnitId = 1;
    private const byte ReadHoldingRegisters = 3;
    private const byte WriteSingleRegister = 6;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(2);
    private readonly TcpClient client;
    private readonly IPEndPoint endpoint;
    private ushort transaction;

    private Pr205Connection(IPAddress address, int port)
    {
        client = new TcpClient(address.AddressFamily) { NoDelay = true };
        endpoint = new IPEndPoint(address, port);
    }

    public static async Task<Pr205Connection> OpenAsync(IPAddress address, int port, string source, CancellationToken token)
    {
        var connection = new Pr205Connection(address, port);
        long start = Stopwatch.GetTimestamp();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(RequestTimeout);
            await connection.client.ConnectAsync(address, port, timeout.Token).ConfigureAwait(false);
            return connection;
        }
        catch (Exception ex)
        {
            connection.Dispose();
            if (token.IsCancellationRequested) throw;
            connection.LogFailure(source, "Подключение TCP", start, ex);
            if (ex is OperationCanceledException)
                throw new TimeoutException($"Нет TCP-ответа от {address}:{port} за 2 секунды.", ex);
            if (ex is SocketException)
                throw new IOException($"Не удалось подключиться к {address}:{port}. {ex.Message}", ex);
            throw;
        }
    }

    // Only check with no outstanding transaction. FIN or RST must invalidate
    // the capture session even when the monitoring socket is still healthy.
    public bool PeerClosed => client.Client.Poll(0, SelectMode.SelectRead) && client.Available == 0;

    public async Task<ushort[]> ReadAsync(ushort register, int count, string source, CancellationToken token)
    {
        if (count is < 1 or > 125 || register + count > 65536)
            throw new ArgumentOutOfRangeException(nameof(count));
        var data = await ExchangeAsync(ReadHoldingRegisters, register, (ushort)count, source, token).ConfigureAwait(false);
        var values = new ushort[count];
        for (int i = 0; i < count; i++)
            values[i] = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2 + i * 2));
        return values;
    }

    public async Task<ushort> ReadWordAsync(int register, string source, CancellationToken token) =>
        (await ReadAsync(checked((ushort)register), 1, source, token).ConfigureAwait(false))[0];

    public Task WriteAsync(ushort register, ushort value, string source, CancellationToken token, TimeSpan? limit = null) =>
        ExchangeAsync(WriteSingleRegister, register, value, source, token, limit);

    private async Task<byte[]> ExchangeAsync(byte function, ushort register, ushort argument, string source, CancellationToken token, TimeSpan? limit = null)
    {
        var deadline = limit ?? RequestTimeout;
        bool read = function == ReadHoldingRegisters;
        long start = Stopwatch.GetTimestamp();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(deadline);
            byte[] request = [0, 0, 0, 0, 0, 6, UnitId, function, 0, 0, 0, 0];
            BinaryPrimitives.WriteUInt16BigEndian(request, unchecked(++transaction));
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(8), register);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(10), argument);
            var stream = client.GetStream();
            await stream.WriteAsync(request, timeout.Token).ConfigureAwait(false);
            byte[] header = new byte[7];
            await stream.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
            int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4, 2));
            int expected = read ? 3 + 2 * argument : 6;
            if (BinaryPrimitives.ReadUInt16BigEndian(header) != transaction
                || BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2, 2)) != 0
                || header[6] != UnitId || (length != 3 && length != expected))
                throw new IOException("Некорректный заголовок ответа Modbus TCP.");

            byte[] response = new byte[length - 1];
            await stream.ReadExactlyAsync(response, timeout.Token).ConfigureAwait(false);
            if (length == 3 && response[0] == (function | 0x80))
                throw new ModbusRegisterException($"ПР205 отклонил запрос регистра {register} (Modbus 0x{response[1]:X2}).");
            if (length != expected || response[0] != function ||
                (read ? response[1] != 2 * argument : !response.AsSpan().SequenceEqual(request.AsSpan(7))))
                throw new IOException($"Некорректное подтверждение Modbus TCP для регистра {register}.");
            return response;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            string operation = !read ? $"FC06, регистр {register}, значение {argument}"
                : argument == 1 ? $"FC03, регистр {register}"
                : $"FC03, регистры {register}–{register + argument - 1}";
            LogFailure(source, operation, start, ex, deadline);
            if (ex is OperationCanceledException)
                throw new TimeoutException($"ПР205 не ответил за {deadline.TotalMilliseconds} мс. {operation}.", ex);
            throw;
        }
    }

    private void LogFailure(string source, string operation, long start, Exception ex, TimeSpan? limit = null)
    {
        var socket = ex as SocketException ?? ex.GetBaseException() as SocketException;
        string reason = socket is not null ? $"{socket.SocketErrorCode} ({socket.NativeErrorCode})"
            : ex is OperationCanceledException ? $"таймаут {(limit ?? RequestTimeout).TotalMilliseconds} мс" : $"{ex.GetType().Name} (0x{ex.HResult:X8})";
        SystemLog.Warning(source, $"{endpoint}, {operation}, {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} мс. {reason}. {ex.Message}");
    }

    public void Dispose() => client.Dispose();
}
