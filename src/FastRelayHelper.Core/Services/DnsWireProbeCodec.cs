using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using FastRelayHelper.Core.Models;

namespace FastRelayHelper.Core.Services;

public static class DnsWireProbeCodec
{
    private const int HeaderLength = 12;
    private const ushort FlagRecursionDesired = 0x0100;
    private const ushort FlagQueryResponseBit = 0x8000;
    private const ushort TypeA = 1;
    private const ushort ClassIn = 1;

    private static readonly IdnMapping Idn = new();

    public static byte[] BuildTypeAQuery(string domain, ushort queryId = 0)
    {
        if (string.IsNullOrWhiteSpace(domain))
        {
            throw new ArgumentException("Имя домена для DoH-проверки не может быть пустым.", nameof(domain));
        }

        var trimmed = domain.Trim().TrimEnd('.');
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("Некорректное имя домена.", nameof(domain));
        }

        var asciiDomain = Idn.GetAscii(trimmed);
        var labels = asciiDomain.Split('.');
        if (labels.Length == 0 || labels.Any(string.IsNullOrEmpty))
        {
            throw new ArgumentException($"Некорректный формат домена '{domain}'.", nameof(domain));
        }

        var qnameByteCount = 1;
        foreach (var label in labels)
        {
            var byteLen = Encoding.ASCII.GetByteCount(label);
            if (byteLen is < 1 or > 63)
            {
                throw new ArgumentException($"Метка домена '{label}' выходит за пределы 1..63 байт.", nameof(domain));
            }

            qnameByteCount += 1 + byteLen;
        }

        if (qnameByteCount > 255)
        {
            throw new ArgumentException("Длина QNAME превышает лимит 255 байт.", nameof(domain));
        }

        var packet = new byte[HeaderLength + qnameByteCount + 4];
        var span = packet.AsSpan();

        BinaryPrimitives.WriteUInt16BigEndian(span[0..2], queryId);
        BinaryPrimitives.WriteUInt16BigEndian(span[2..4], FlagRecursionDesired);
        BinaryPrimitives.WriteUInt16BigEndian(span[4..6], 1);
        BinaryPrimitives.WriteUInt16BigEndian(span[6..8], 0);
        BinaryPrimitives.WriteUInt16BigEndian(span[8..10], 0);
        BinaryPrimitives.WriteUInt16BigEndian(span[10..12], 0);

        var offset = HeaderLength;
        foreach (var label in labels)
        {
            var written = Encoding.ASCII.GetBytes(label, span[(offset + 1)..]);
            packet[offset] = (byte)written;
            offset += 1 + written;
        }

        packet[offset++] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(span[offset..(offset + 2)], TypeA);
        BinaryPrimitives.WriteUInt16BigEndian(span[(offset + 2)..(offset + 4)], ClassIn);

        return packet;
    }

    public static DnsWireValidationResult ValidateResponse(
        ReadOnlySpan<byte> packet,
        ushort? expectedQueryId = null)
    {
        if (packet.Length < HeaderLength)
        {
            return new DnsWireValidationResult(
                IsValid: false,
                Rcode: -1,
                AnswerCount: 0,
                Error: $"Длина DNS-ответа ({packet.Length} байт) меньше заголовка 12 байт.");
        }

        var txId = BinaryPrimitives.ReadUInt16BigEndian(packet[0..2]);
        if (expectedQueryId.HasValue && txId != expectedQueryId.Value)
        {
            return new DnsWireValidationResult(
                IsValid: false,
                Rcode: -1,
                AnswerCount: 0,
                Error: $"Несовпадение Transaction ID: ожидался {expectedQueryId.Value}, получен {txId}.");
        }

        var flags = BinaryPrimitives.ReadUInt16BigEndian(packet[2..4]);
        var isResponse = (flags & FlagQueryResponseBit) != 0;
        var rcode = flags & 0x000F;
        var answerCount = BinaryPrimitives.ReadUInt16BigEndian(packet[6..8]);

        if (!isResponse)
        {
            return new DnsWireValidationResult(
                IsValid: false,
                Rcode: rcode,
                AnswerCount: answerCount,
                Error: "Бит QR равен 0 (пакет не является DNS-ответом).");
        }

        if (rcode != 0)
        {
            return new DnsWireValidationResult(
                IsValid: false,
                Rcode: rcode,
                AnswerCount: answerCount,
                Error: $"Сервер вернул код ошибки DNS RCODE={rcode}.");
        }

        return new DnsWireValidationResult(
            IsValid: true,
            Rcode: 0,
            AnswerCount: answerCount);
    }
}
