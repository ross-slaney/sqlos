using Microsoft.EntityFrameworkCore;
using SqlOS.AuthServer.Configuration;
using SqlOS.AuthServer.Models;

namespace SqlOS.AuthServer.Services;

public sealed partial class SqlOSAdminService
{
    internal const string OrganizationSeedLock = "SqlOS:OrganizationSeedReconciliation";

    /// <summary>
    /// Creates each organization declared with <c>SeedOrganization</c> when no organization has
    /// its slug yet. An organization that already exists is left as it is: the seed does not
    /// rename it or take it over, so an operator's later edits survive a restart.
    /// </summary>
    public async Task UpsertSeededOrganizationsAsync(CancellationToken cancellationToken = default)
    {
        if (_options.OrganizationSeeds.Count == 0)
        {
            return;
        }

        var seeds = new List<(string Slug, string Name)>();
        foreach (var seed in _options.OrganizationSeeds)
        {
            var slug = NormalizeSeededOrganizationSlug(seed.Slug);
            if (seeds.Any(x => x.Slug == slug))
            {
                throw new InvalidOperationException($"Organization seed '{slug}' is configured more than once.");
            }

            var name = string.IsNullOrWhiteSpace(seed.Name) ? slug : seed.Name.Trim();
            if (name.Length > 200)
            {
                throw new InvalidOperationException($"Organization seed '{slug}' has a name longer than 200 characters.");
            }

            seeds.Add((slug, name));
        }

        // Fail on a domain that can never be claimed before anything is written.
        NormalizeSeededOrganizationDomains(_options);

        await RunSeedAtomicAsync(
            OrganizationSeedLock,
            "Could not acquire the organization seed reconciliation lock.",
            async () =>
            {
                var created = new List<SqlOSOrganization>();
                foreach (var (slug, name) in seeds)
                {
                    var existing = await _context.Set<SqlOSOrganization>()
                        .FirstOrDefaultAsync(x => x.Slug == slug, cancellationToken);
                    if (existing != null)
                    {
                        if (existing.DeletedAt != null)
                        {
                            throw new InvalidOperationException(
                                $"Organization seed '{slug}' names an organization that was deleted. Remove the seed, or declare the organization under a new slug.");
                        }

                        continue;
                    }

                    var organization = new SqlOSOrganization
                    {
                        Id = _cryptoService.GenerateId("org"),
                        Name = name,
                        Slug = slug,
                        CreatedAt = DateTime.UtcNow,
                        IsActive = true
                    };
                    _context.Set<SqlOSOrganization>().Add(organization);
                    created.Add(organization);
                }

                await _context.SaveChangesAsync(cancellationToken);
                foreach (var organization in created)
                {
                    await RecordAuditAsync(
                        "configuration.reconciled",
                        "system",
                        "startup",
                        organizationId: organization.Id,
                        data: new
                        {
                            resourceType = "organization",
                            resourceId = organization.Id,
                            sourceKey = organization.Slug,
                            outcome = "created"
                        },
                        cancellationToken: cancellationToken);
                }
            },
            cancellationToken);
    }

    /// <summary>
    /// The domains declared on the organization seeds, normalized, each once. A domain that can
    /// never be claimed (a wildcard, an IP address) fails here with the seed and the domain named.
    /// </summary>
    internal static List<(string Slug, string Domain)> NormalizeSeededOrganizationDomains(SqlOSAuthServerOptions options)
    {
        var declared = new List<(string Slug, string Domain)>();
        foreach (var seed in options.OrganizationSeeds)
        {
            var slug = NormalizeSeededOrganizationSlug(seed.Slug);
            foreach (var domain in seed.Domains)
            {
                string normalized;
                try
                {
                    normalized = SqlOSDomainOwnershipVerification.NormalizeDomain(domain, options.SsoPortal);
                }
                catch (InvalidOperationException exception)
                {
                    throw new InvalidOperationException(
                        $"Organization seed '{slug}' cannot claim domain '{domain}': {exception.Message}",
                        exception);
                }

                if (!declared.Contains((slug, normalized)))
                {
                    declared.Add((slug, normalized));
                }
            }
        }

        return declared;
    }

    /// <summary>
    /// A seeded slug is stored exactly as written, so it must already be a slug. Otherwise the
    /// connection seeds that refer to it by <c>OrganizationSlug</c> would not find it.
    /// </summary>
    internal static string NormalizeSeededOrganizationSlug(string? value)
    {
        var slug = value?.Trim() ?? string.Empty;
        if (slug.Length == 0)
        {
            throw new InvalidOperationException("Organization seeds require a slug.");
        }

        if (slug.Length > 120 || !string.Equals(Slugify(slug), slug, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Organization seed slug '{slug}' must be at most 120 characters of lowercase letters, digits and hyphens.");
        }

        return slug;
    }
}
