using FastRelayHelper.Core.Models;

namespace FastRelayHelper.Core.Abstractions;

public interface IStateStore
{
    Task<RelayState> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(RelayState state, CancellationToken ct = default);
    Task<RelayState> UpdateAsync(Action<RelayState> mutator, CancellationToken ct = default);
}
