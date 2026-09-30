using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;

namespace MicroFarmManager.Api.Security;

/// <summary>
/// Short-lived, single-use tickets for opening the realtime SSE stream.
/// EventSource cannot send an Authorization header, so the browser trades its
/// access token for a ticket and puts only the ticket in the URL. The ticket
/// carries the caller's validated claims (including the token's exp, which
/// still closes the stream) pinned to the organization it was issued for.
/// Tickets live in process memory, which requires a single API instance.
/// </summary>
public sealed class RealtimeTicketStore(TimeProvider timeProvider)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    private const int MaxTickets = 10_000;

    private readonly ConcurrentDictionary<string, Entry> _tickets = new(StringComparer.Ordinal);

    /// <summary>Null when too many tickets are outstanding.</summary>
    public (string Ticket, DateTimeOffset ExpiresAt)? Issue(ClaimsPrincipal user, Guid organizationId)
    {
        var now = timeProvider.GetUtcNow();
        PurgeExpired(now);
        if (_tickets.Count >= MaxTickets)
        {
            return null;
        }

        var ticket = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var expiresAt = now + Lifetime;
        _tickets[ticket] = new Entry(PinOrganization(user, organizationId), expiresAt);
        return (ticket, expiresAt);
    }

    /// <summary>Consumes the ticket; a second redemption or an expired ticket yields null.</summary>
    public ClaimsPrincipal? Redeem(string? ticket)
    {
        if (string.IsNullOrEmpty(ticket) || !_tickets.TryRemove(ticket, out var entry))
        {
            return null;
        }

        return entry.ExpiresAt > timeProvider.GetUtcNow() ? entry.Principal : null;
    }

    private void PurgeExpired(DateTimeOffset now)
    {
        foreach (var (key, entry) in _tickets)
        {
            if (entry.ExpiresAt <= now)
            {
                _tickets.TryRemove(key, out _);
            }
        }
    }

    private static ClaimsPrincipal PinOrganization(ClaimsPrincipal user, Guid organizationId)
    {
        var source = user.Identity as ClaimsIdentity;
        var identity = new ClaimsIdentity(
            user.Claims.Where(c => c.Type != "farm_id"),
            source?.AuthenticationType ?? "RealtimeTicket",
            source?.NameClaimType ?? "sub",
            source?.RoleClaimType ?? "role");
        identity.AddClaim(new Claim("farm_id", organizationId.ToString()));
        return new ClaimsPrincipal(identity);
    }

    private sealed record Entry(ClaimsPrincipal Principal, DateTimeOffset ExpiresAt);
}
