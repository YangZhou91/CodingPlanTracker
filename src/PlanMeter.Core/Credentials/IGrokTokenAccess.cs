using System.Threading;
using System.Threading.Tasks;

namespace PlanMeter.Core.Credentials;

/// <summary>
/// Token-lifecycle seam the Grok adapter uses to read a valid access token
/// and to force one refresh on auth failure. Production backing is
/// <see cref="GrokTokenManager"/>.
/// </summary>
internal interface IGrokTokenAccess
{
    bool ReAuthRequired { get; }

    // Safe, fixed diagnostics only. Never include response text, token or header data.
    string? RefreshFailure { get; }

    Task<string?> GetValidTokenAsync(CancellationToken ct = default);

    Task<string?> ForceRefreshAsync(CancellationToken ct = default);
}
