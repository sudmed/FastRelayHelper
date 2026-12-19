using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FastRelayHelper.Core.Configuration;
using FastRelayHelper.Core.Models;

namespace FastRelayHelper.Telegram;

public sealed class FastRelayTcpConnector
{
    private const int MaxHttpHeaderBytes = 8192;

    private readonly ProxyConfig _proxy;

    public FastRelayTcpConnector(ProxyConfig proxy)
    {
        _proxy = proxy ?? throw new ArgumentNullException(nameof(proxy));
    }

    public Task<TcpClient> ConnectAsync(string targetHost, int targetPort) =>
        ConnectAsync(targetHost, targetPort, CancellationToken.None);

    public async Task<TcpClient> ConnectAsync(
        string targetHost,
        int targetPort,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetHost);
        if (targetPort is <= 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(targetPort), "Некорректный TCP-порт назначения.");
        }

        var timeoutSeconds = Math.Clamp(_proxy.ConnectTimeoutSeconds, 3, 120);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var token = timeoutCts.Token;

        var client = new TcpClient
        {
            NoDelay = true
        };

        try
        {
            if (!_proxy.IsEnabled)
            {
                await client.ConnectAsync(targetHost, targetPort, token).ConfigureAwait(false);
                return client;
            }

            await client.ConnectAsync(_proxy.Host.Trim(), _proxy.Port, token).ConfigureAwait(false);
            var stream = client.GetStream();

            switch (_proxy.Type)
            {
                case ProxyType.Socks5:
                    await NegotiateSocks5Async(stream, targetHost, targetPort, token).ConfigureAwait(false);
                    break;

                case ProxyType.HttpConnect:
                    await NegotiateHttpConnectAsync(stream, targetHost, targetPort, token).ConfigureAwait(false);
                    break;

                default:
                    throw new NotSupportedException($"Неподдерживаемый тип прокси: {_proxy.Type}.");
            }

            return client;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            client.Dispose();
            var endpointLabel = _proxy.IsEnabled
                ? $"прокси {_proxy.Type} ({_proxy.Host}:{_proxy.Port})"
                : $"{targetHost}:{targetPort}";
            throw new TimeoutException($"Превышен таймаут подключения ({timeoutSeconds} сек) через {endpointLabel}.");
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private async Task NegotiateSocks5Async(
        NetworkStream stream,
        string targetHost,
        int targetPort,
        CancellationToken ct)
    {
        var hasCredentials = !string.IsNullOrEmpty(_proxy.Username);
        byte[] greeting = hasCredentials
            ? [0x05, 0x02, 0x00, 0x02]
            : [0x05, 0x01, 0x00];

        await stream.WriteAsync(greeting, ct).ConfigureAwait(false);

        var methodReply = new byte[2];
        await ReadExactAsync(stream, methodReply, ct).ConfigureAwait(false);

        if (methodReply[0] != 0x05)
        {
            throw new InvalidOperationException($"Некорректная версия ответа SOCKS5: 0x{methodReply[0]:X2}.");
        }

        if (methodReply[1] == 0xFF)
        {
            throw new InvalidOperationException("SOCKS5-прокси отклонил предложенные методы авторизации.");
        }

        if (methodReply[1] == 0x02)
        {
            if (!hasCredentials)
            {
                throw new InvalidOperationException("SOCKS5-прокси требует логин/пароль, но учётные данные не заданы.");
            }

            var userBytes = Encoding.UTF8.GetBytes(_proxy.Username!);
            var passBytes = Encoding.UTF8.GetBytes(_proxy.Password ?? string.Empty);

            if (userBytes.Length > 255 || passBytes.Length > 255)
            {
                throw new InvalidOperationException("Длина логина или пароля SOCKS5 превышает 255 байт.");
            }

            var authPacket = new byte[3 + userBytes.Length + passBytes.Length];
            authPacket[0] = 0x01;
            authPacket[1] = (byte)userBytes.Length;
            userBytes.CopyTo(authPacket, 2);
            authPacket[2 + userBytes.Length] = (byte)passBytes.Length;
            passBytes.CopyTo(authPacket, 3 + userBytes.Length);

            await stream.WriteAsync(authPacket, ct).ConfigureAwait(false);

            var authReply = new byte[2];
            await ReadExactAsync(stream, authReply, ct).ConfigureAwait(false);

            if (authReply[1] != 0x00)
            {
                throw new InvalidOperationException("Ошибка авторизации на SOCKS5-прокси (проверьте учётные данные в secrets.json).");
            }
        }
        else if (methodReply[1] != 0x00)
        {
            throw new InvalidOperationException($"SOCKS5-прокси выбрал неподдерживаемый метод: 0x{methodReply[1]:X2}.");
        }

        var connectRequest = BuildSocks5ConnectPacket(targetHost, targetPort);
        await stream.WriteAsync(connectRequest, ct).ConfigureAwait(false);

        var replyHead = new byte[4];
        await ReadExactAsync(stream, replyHead, ct).ConfigureAwait(false);

        if (replyHead[0] != 0x05)
        {
            throw new InvalidOperationException($"Некорректный заголовок ответа SOCKS5 CONNECT: 0x{replyHead[0]:X2}.");
        }

        if (replyHead[1] != 0x00)
        {
            throw new InvalidOperationException($"SOCKS5 CONNECT завершился с кодом ошибки 0x{replyHead[1]:X2}.");
        }

        int trailingBytesLength;
        switch (replyHead[3])
        {
            case 0x01:
                trailingBytesLength = 4 + 2;
                break;

            case 0x04:
                trailingBytesLength = 16 + 2;
                break;

            case 0x03:
                var lenBuf = new byte[1];
                await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false);
                trailingBytesLength = lenBuf[0] + 2;
                break;

            default:
                throw new InvalidOperationException($"Неизвестный тип адреса ATYP=0x{replyHead[3]:X2} в ответе SOCKS5.");
        }

        var trailing = new byte[trailingBytesLength];
        await ReadExactAsync(stream, trailing, ct).ConfigureAwait(false);
    }

    private static byte[] BuildSocks5ConnectPacket(string host, int port)
    {
        if (IPAddress.TryParse(host, out var ipAddress))
        {
            var addrBytes = ipAddress.GetAddressBytes();
            var atyp = ipAddress.AddressFamily == AddressFamily.InterNetworkV6 ? (byte)0x04 : (byte)0x01;
            var packet = new byte[4 + addrBytes.Length + 2];
            packet[0] = 0x05;
            packet[1] = 0x01;
            packet[2] = 0x00;
            packet[3] = atyp;
            addrBytes.CopyTo(packet, 4);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4 + addrBytes.Length, 2), (ushort)port);
            return packet;
        }

        var hostBytes = Encoding.ASCII.GetBytes(host.Trim());
        if (hostBytes.Length is < 1 or > 255)
        {
            throw new InvalidOperationException($"Недопустимая длина имени хоста для SOCKS5: {hostBytes.Length}.");
        }

        var domainPacket = new byte[5 + hostBytes.Length + 2];
        domainPacket[0] = 0x05;
        domainPacket[1] = 0x01;
        domainPacket[2] = 0x00;
        domainPacket[3] = 0x03;
        domainPacket[4] = (byte)hostBytes.Length;
        hostBytes.CopyTo(domainPacket, 5);
        BinaryPrimitives.WriteUInt16BigEndian(domainPacket.AsSpan(5 + hostBytes.Length, 2), (ushort)port);
        return domainPacket;
    }

    private async Task NegotiateHttpConnectAsync(
        NetworkStream stream,
        string targetHost,
        int targetPort,
        CancellationToken ct)
    {
        var trimmedHost = targetHost.Trim();
        var authority = trimmedHost.Contains(':') && !trimmedHost.StartsWith('[')
            ? $"[{trimmedHost}]:{targetPort}"
            : $"{trimmedHost}:{targetPort}";

        var sb = new StringBuilder(256);
        sb.Append("CONNECT ").Append(authority).Append(" HTTP/1.1\r\n");
        sb.Append("Host: ").Append(authority).Append("\r\n");
        sb.Append("Proxy-Connection: Keep-Alive\r\n");

        if (!string.IsNullOrEmpty(_proxy.Username))
        {
            var rawCredentials = $"{_proxy.Username}:{_proxy.Password ?? string.Empty}";
            var base64Token = Convert.ToBase64String(Encoding.UTF8.GetBytes(rawCredentials));
            sb.Append("Proxy-Authorization: Basic ").Append(base64Token).Append("\r\n");
        }

        sb.Append("\r\n");

        var requestBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(requestBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        var headerBuffer = new byte[MaxHttpHeaderBytes];
        var singleByte = new byte[1];
        var totalRead = 0;
        var foundEndOfHeaders = false;

        while (totalRead < MaxHttpHeaderBytes)
        {
            var read = await stream.ReadAsync(singleByte.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("Прокси-сервер закрыл соединение во время рукопожатия HTTP CONNECT.");
            }

            headerBuffer[totalRead++] = singleByte[0];

            if (totalRead >= 4 &&
                headerBuffer[totalRead - 4] == (byte)'\r' &&
                headerBuffer[totalRead - 3] == (byte)'\n' &&
                headerBuffer[totalRead - 2] == (byte)'\r' &&
                headerBuffer[totalRead - 1] == (byte)'\n')
            {
                foundEndOfHeaders = true;
                break;
            }
        }

        if (!foundEndOfHeaders)
        {
            throw new InvalidOperationException("Слишком длинный или некорректный заголовок ответа HTTP CONNECT.");
        }

        var responseText = Encoding.ASCII.GetString(headerBuffer, 0, totalRead);
        var lineEndIndex = responseText.IndexOf("\r\n", StringComparison.Ordinal);
        var statusLine = lineEndIndex >= 0 ? responseText[..lineEndIndex] : responseText.Trim();

        var parts = statusLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 ||
            !parts[0].StartsWith("HTTP/1.", StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(parts[1], out var statusCode) ||
            statusCode != 200)
        {
            throw new InvalidOperationException($"Прокси отклонил запрос HTTP CONNECT ({statusLine}).");
        }
    }

    private static async Task ReadExactAsync(NetworkStream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("Соединение с прокси неожиданно разорвано при чтении ответа.");
            }

            offset += read;
        }
    }
}
