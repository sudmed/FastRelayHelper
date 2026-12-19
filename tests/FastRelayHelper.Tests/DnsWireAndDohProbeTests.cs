using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using FastRelayHelper.Core.Services;
using Xunit;

namespace FastRelayHelper.Tests;

public sealed class DnsWireAndDohProbeTests
{
    [Fact]
    public void BuildTypeAQuery_ProducesValidRfc8484WireFormat()
    {
        var query = DnsWireProbeCodec.BuildTypeAQuery("check.ntgw-relay.site", queryId: 0);

        Assert.True(query.Length > 16);
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(0, 2)));
        Assert.Equal(0x0100, BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(2, 2)));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(4, 2)));

        Assert.Equal(5, query[12]);
        Assert.Equal((byte)'c', query[13]);

        var qtypeOffset = query.Length - 4;
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(qtypeOffset, 2)));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(qtypeOffset + 2, 2)));
    }

    [Fact]
    public void ValidateResponse_ChecksLengthQrBitAndRcode()
    {
        Assert.False(DnsWireProbeCodec.ValidateResponse([1, 2, 3]).IsValid);

        var requestPacket = DnsWireProbeCodec.BuildTypeAQuery("check.ntgw-relay.site", queryId: 0);
        Assert.False(DnsWireProbeCodec.ValidateResponse(requestPacket, expectedQueryId: 0).IsValid);

        var validResponse = (byte[])requestPacket.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(validResponse.AsSpan(2, 2), 0x8180);
        BinaryPrimitives.WriteUInt16BigEndian(validResponse.AsSpan(6, 2), 1);

        var ok = DnsWireProbeCodec.ValidateResponse(validResponse, expectedQueryId: 0);
        Assert.True(ok.IsValid);
        Assert.Equal(0, ok.Rcode);
        Assert.Equal(1, ok.AnswerCount);

        var servFail = (byte[])requestPacket.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(servFail.AsSpan(2, 2), 0x8182);
        var failResult = DnsWireProbeCodec.ValidateResponse(servFail, expectedQueryId: 0);
        Assert.False(failResult.IsValid);
        Assert.Equal(2, failResult.Rcode);
    }

    [Fact]
    public async Task DohHttpProbeClient_SendsPostWithDnsMessageHeadersAndValidatesReply()
    {
        string? capturedContentType = null;
        string? capturedAccept = null;
        HttpMethod? capturedMethod = null;

        var handler = new StubHttpMessageHandler(async request =>
        {
            capturedMethod = request.Method;
            capturedContentType = request.Content?.Headers.ContentType?.MediaType;
            capturedAccept = request.Headers.Accept.FirstOrDefault()?.MediaType;

            var reqBytes = await request.Content!.ReadAsByteArrayAsync();
            var replyBytes = (byte[])reqBytes.Clone();
            BinaryPrimitives.WriteUInt16BigEndian(replyBytes.AsSpan(2, 2), 0x8180);

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(replyBytes)
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
            return resp;
        });

        using var httpClient = new HttpClient(handler);
        using var probeClient = new DohHttpProbeClient(httpClient, timeoutSeconds: 5);

        var result = await probeClient.ProbeAsync("https://s2.ntgw-relay.site/dns-query/u123456", "check.ntgw-relay.site");

        Assert.True(result.IsSuccess);
        Assert.Equal(200, result.HttpStatusCode);
        Assert.Equal(0, result.DnsRcode);
        Assert.Equal(HttpMethod.Post, capturedMethod);
        Assert.Equal("application/dns-message", capturedContentType);
        Assert.Equal("application/dns-message", capturedAccept);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => responder(request);
    }
}
