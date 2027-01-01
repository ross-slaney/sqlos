using SqlOS.AuthServer.Interfaces;
using SqlOS.AuthServer.Services;

namespace SqlOS.Tests.Infrastructure;

/// <summary>
/// DNS for tests. It holds only the TXT records a test publishes, so a domain claim becomes
/// verified in a test the same way it does in production: the record has to be there.
/// </summary>
internal sealed class FakeDomainDns : ISqlOSDomainDnsVerifier
{
    private readonly object _gate = new();
    private readonly HashSet<(string Name, string Value)> _records = [];

    /// <summary>When set, every lookup throws it, like a DNS outage.</summary>
    public Exception? Failure { get; set; }

    public void Publish(SqlOS.AuthServer.Contracts.SqlOSDomainOwnershipRecord record)
    {
        lock (_gate)
        {
            _records.Add((record.Name.ToLowerInvariant(), SqlOSDomainOwnershipVerification.NormalizeTxtValue(record.Value)));
        }
    }

    public Task<bool> HasTxtRecordValueAsync(string recordName, string expectedValue, CancellationToken cancellationToken = default)
    {
        if (Failure != null)
        {
            throw Failure;
        }

        lock (_gate)
        {
            return Task.FromResult(_records.Contains(
                (recordName.ToLowerInvariant(), SqlOSDomainOwnershipVerification.NormalizeTxtValue(expectedValue))));
        }
    }
}
