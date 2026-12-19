using System.Diagnostics;
using System.Net.Http.Headers;
using FastRelayHelper.Core.Abstractions;
using FastRelayHelper.Core.Models;

namespace FastRelayHelper.Core.Services;

public sealed class DohHttpProbeClient : IDohProbeClient, IDisposable
{
    private const string DnsMessageMediaType = "application/dns-message";

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly TimeSpan _timeout;

    public DohHttpProbeClient(HttpClient? httpClient = null, int timeoutSeconds = 10)
    {
        _timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 2, 60));

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                UseCookies = false,
                AutomaticDecompression = System.Net.DecompressionMethods.None
            };

            _httpClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _ownsHttpClient = true;
        }
    }

    public async Task<DohProbeResult> ProbeAsync(
        string dohUrl,
        string probeDomain,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(dohUrl) ||
            !Uri.TryCreate(dohUrl.Trim(), UriKind.Absolute, out var endpointUri))
        {
            return new DohProbeResult(
                IsSuccess: false,
                HttpStatusCode: null,
                DnsRcode: null,
                Elapsed: sw.Elapsed,
                ErrorMessage: "Некорректный URL DoH-эндпоинта.");
        }

        byte[] queryPayload;
        try
        {
            queryPayload = DnsWireProbeCodec.BuildTypeAQuery(probeDomain, queryId: 0);
        }
        catch (Exception ex)
        {
            return new DohProbeResult(
                IsSuccess: false,
                HttpStatusCode: null,
                DnsRcode: null,
                Elapsed: sw.Elapsed,
                ErrorMessage: ex.Message);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeout);
        var token = timeoutCts.Token;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpointUri)
            {
                Content = new ByteArrayContent(queryPayload)
            };

            request.Content.Headers.ContentType = new MediaTypeHeaderValue(DnsMessageMediaType);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(DnsMessageMediaType));

            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, token)
                .ConfigureAwait(false);

            var statusCode = (int)response.StatusCode;
            if (statusCode != 200)
            {
                return new DohProbeResult(
                    IsSuccess: false,
                    HttpStatusCode: statusCode,
                    DnsRcode: null,
                    Elapsed: sw.Elapsed,
                    ErrorMessage: $"HTTP {statusCode} ({response.ReasonPhrase})");
            }

            var responseBytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            var validation = DnsWireProbeCodec.ValidateResponse(responseBytes, expectedQueryId: 0);

            if (!validation.IsValid)
            {
                return new DohProbeResult(
                    IsSuccess: false,
                    HttpStatusCode: statusCode,
                    DnsRcode: validation.Rcode >= 0 ? validation.Rcode : null,
                    Elapsed: sw.Elapsed,
                    ErrorMessage: validation.Error);
            }

            return new DohProbeResult(
                IsSuccess: true,
                HttpStatusCode: 200,
                DnsRcode: 0,
                Elapsed: sw.Elapsed);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            return new DohProbeResult(
                IsSuccess: false,
                HttpStatusCode: null,
                DnsRcode: null,
                Elapsed: sw.Elapsed,
                ErrorMessage: $"Превышен таймаут DoH-запроса ({_timeout.TotalSeconds:0} сек).");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new DohProbeResult(
                IsSuccess: false,
                HttpStatusCode: null,
                DnsRcode: null,
                Elapsed: sw.Elapsed,
                ErrorMessage: ex.Message);
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
