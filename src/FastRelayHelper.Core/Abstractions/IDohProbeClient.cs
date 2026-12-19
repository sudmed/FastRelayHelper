using FastRelayHelper.Core.Models;

namespace FastRelayHelper.Core.Abstractions;

public interface IDohProbeClient
{
    Task<DohProbeResult> ProbeAsync(
        string dohUrl,
        string probeDomain,
        CancellationToken ct = default);
}
