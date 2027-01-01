using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlOS.AuthServer.Contracts;
using SqlOS.AuthServer.Models;
using SqlOS.AuthServer.Services;
using SqlOS.Extensions;
using SqlOS.Fga.Models;
using SqlOS.IntegrationTests.Infrastructure;
using SqlOS.Services;

namespace SqlOS.IntegrationTests;

/// <summary>
/// SCIM Group provisioning against a host that has SqlOS FGA turned off. The auth server keeps
/// directory groups and their members itself, and the host follows them from its own
/// <c>SaveChanges</c> to hand out its own roles.
/// </summary>
[TestClass]
public sealed class ScimDirectoryGroupIntegrationTests
{
    private const string UserSchema = "urn:ietf:params:scim:schemas:core:2.0:User";
    private const string GroupSchema = "urn:ietf:params:scim:schemas:core:2.0:Group";
    private const string PatchSchema = "urn:ietf:params:scim:api:messages:2.0:PatchOp";
    private const string AdminsExternalId = "entra-group-admins";

    [TestMethod]
    public async Task WithFgaOff_GroupLifecycleWorksEndToEnd()
    {
        await using var host = await DirectoryHost.CreateAsync("ScimDirGroups");
        var ada = await host.CreateUserAsync("ada");
        var grace = await host.CreateUserAsync("grace");

        using var create = await host.SendAsync(HttpMethod.Post, "/Groups", GroupPayload("Admins", AdminsExternalId, ada));
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        var groupId = (await ReadObjectAsync(create))["id"]!.GetValue<string>();

        (await host.ReadMembersAsync(groupId)).Should().Equal(ada);

        // The exact filters Microsoft Entra and Okta send before they create or update a group.
        foreach (var filter in new[]
                 {
                     $"externalId eq \"{AdminsExternalId}\"",
                     "displayName eq \"Admins\"",
                     $"id eq \"{groupId}\""
                 })
        {
            using var list = await host.Client.GetAsync($"{host.BasePath}/Groups?filter={Uri.EscapeDataString(filter)}");
            list.StatusCode.Should().Be(HttpStatusCode.OK);
            var page = await ReadObjectAsync(list);
            page["totalResults"]!.GetValue<int>().Should().Be(1, filter);
            page["Resources"]!.AsArray().Single()!["id"]!.GetValue<string>().Should().Be(groupId);
        }
        using (var miss = await host.Client.GetAsync($"{host.BasePath}/Groups?filter={Uri.EscapeDataString("displayName eq \"Nobody\"")}"))
        {
            (await ReadObjectAsync(miss))["totalResults"]!.GetValue<int>().Should().Be(0);
        }

        using (var add = await host.SendAsync(HttpMethod.Patch, $"/Groups/{groupId}", Patch(new JsonObject
               {
                   ["op"] = "add",
                   ["path"] = "members",
                   ["value"] = new JsonArray(new JsonObject { ["value"] = grace })
               })))
        {
            add.StatusCode.Should().Be(HttpStatusCode.NoContent, await add.Content.ReadAsStringAsync());
        }
        (await host.ReadMembersAsync(groupId)).Should().BeEquivalentTo([ada, grace]);

        using (var remove = await host.SendAsync(HttpMethod.Patch, $"/Groups/{groupId}", Patch(new JsonObject
               {
                   ["op"] = "remove",
                   ["path"] = $"members[value eq \"{ada}\"]"
               })))
        {
            remove.StatusCode.Should().Be(HttpStatusCode.NoContent, await remove.Content.ReadAsStringAsync());
        }
        (await host.ReadMembersAsync(groupId)).Should().Equal(grace);

        using (var rename = await host.SendAsync(HttpMethod.Patch, $"/Groups/{groupId}", Patch(new JsonObject
               {
                   ["op"] = "replace",
                   ["value"] = new JsonObject { ["displayName"] = "Administrators" }
               })))
        {
            rename.StatusCode.Should().Be(HttpStatusCode.NoContent, await rename.Content.ReadAsStringAsync());
        }

        // A user lists the directory groups they are in.
        using (var user = await host.Client.GetAsync($"{host.BasePath}/Users/{grace}"))
        {
            var groups = (await ReadObjectAsync(user))["groups"]!.AsArray();
            groups.Should().ContainSingle();
            groups[0]!["value"]!.GetValue<string>().Should().Be(groupId);
            groups[0]!["display"]!.GetValue<string>().Should().Be("Administrators");
        }
        using (var user = await host.Client.GetAsync($"{host.BasePath}/Users/{ada}"))
        {
            (await ReadObjectAsync(user))["groups"]!.AsArray().Should().BeEmpty();
        }

        using (var replace = await host.SendAsync(HttpMethod.Put, $"/Groups/{groupId}", GroupPayload("Administrators", AdminsExternalId, ada)))
        {
            replace.StatusCode.Should().Be(HttpStatusCode.OK, await replace.Content.ReadAsStringAsync());
        }
        (await host.ReadMembersAsync(groupId)).Should().Equal(ada);

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DirectoryHostDbContext>();
            context.Model.FindEntityType(typeof(SqlOSFgaUserGroup)).Should().BeNull("this host has FGA off");
            var group = await context.Set<SqlOSScimGroup>().SingleAsync();
            group.Id.Should().Be(groupId);
            group.ConnectionId.Should().Be(host.ConnectionId);
            group.OrganizationId.Should().Be(host.OrganizationId);
            group.DisplayName.Should().Be("Administrators");
            group.ExternalId.Should().Be(AdminsExternalId);

            // Membership events name the users. There are no FGA subjects to name.
            var added = await context.Set<SqlOSScimSyncEvent>()
                .Where(x => x.Action == "scim.group.member_added")
                .OrderBy(x => x.OccurredAt)
                .Select(x => x.DataJson)
                .ToListAsync();
            added.Should().HaveCount(3);
            var first = JsonNode.Parse(added[0]!)!.AsObject();
            first["userIds"]!.AsArray().Select(x => x!.GetValue<string>()).Should().Equal(ada);
            first["memberCount"]!.GetValue<int>().Should().Be(1);
            first.ContainsKey("subjectIds").Should().BeFalse();
        }

        using (var delete = await host.Client.DeleteAsync($"{host.BasePath}/Groups/{groupId}"))
        {
            delete.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
        using (var gone = await host.Client.GetAsync($"{host.BasePath}/Groups/{groupId}"))
        {
            gone.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        using (var list = await host.Client.GetAsync($"{host.BasePath}/Groups"))
        {
            (await ReadObjectAsync(list))["totalResults"]!.GetValue<int>().Should().Be(0);
        }

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DirectoryHostDbContext>();
            (await context.Set<SqlOSScimGroup>().AnyAsync()).Should().BeFalse();
            (await context.Set<SqlOSScimGroupMember>().AnyAsync()).Should().BeFalse();
        }

        // The identity provider creates the group again. It gets the id it had before.
        using var recreate = await host.SendAsync(HttpMethod.Post, "/Groups", GroupPayload("Administrators", AdminsExternalId, grace));
        recreate.StatusCode.Should().Be(HttpStatusCode.Created, await recreate.Content.ReadAsStringAsync());
        (await ReadObjectAsync(recreate))["id"]!.GetValue<string>().Should().Be(groupId);
        (await host.ReadMembersAsync(groupId)).Should().Equal(grace);
    }

    [TestMethod]
    public async Task HostFollowsDirectoryGroupMembers_InItsOwnSaveChanges_InTheSameTransaction()
    {
        await using var host = await DirectoryHost.CreateAsync("ScimDirFollow");
        var ada = await host.CreateUserAsync("ada");
        var grace = await host.CreateUserAsync("grace");

        // A group the host has no role for changes nothing in the host.
        using (var other = await host.SendAsync(HttpMethod.Post, "/Groups", GroupPayload("Engineers", "entra-group-engineers", ada)))
        {
            other.StatusCode.Should().Be(HttpStatusCode.Created);
        }
        (await host.ReadAdminsAsync()).Should().BeEmpty();

        using var create = await host.SendAsync(HttpMethod.Post, "/Groups", GroupPayload("Admins", AdminsExternalId, ada));
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        var groupId = (await ReadObjectAsync(create))["id"]!.GetValue<string>();
        (await host.ReadAdminsAsync()).Should().Equal(ada);

        using (var add = await host.SendAsync(HttpMethod.Patch, $"/Groups/{groupId}", Patch(new JsonObject
               {
                   ["op"] = "add",
                   ["path"] = "members",
                   ["value"] = new JsonArray(new JsonObject { ["value"] = grace })
               })))
        {
            add.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
        (await host.ReadAdminsAsync()).Should().BeEquivalentTo([ada, grace]);

        using (var remove = await host.SendAsync(HttpMethod.Patch, $"/Groups/{groupId}", Patch(new JsonObject
               {
                   ["op"] = "remove",
                   ["path"] = $"members[value eq \"{ada}\"]"
               })))
        {
            remove.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
        (await host.ReadAdminsAsync()).Should().Equal(grace);

        // A write that SqlOS refuses rolls back as a whole, so the host's roles do not move either.
        using (var refused = await host.SendAsync(HttpMethod.Patch, $"/Groups/{groupId}", Patch(
                   new JsonObject { ["op"] = "remove", ["path"] = $"members[value eq \"{grace}\"]" },
                   new JsonObject
                   {
                       ["op"] = "add",
                       ["path"] = "members",
                       ["value"] = new JsonArray(new JsonObject { ["value"] = "usr_missing" })
                   })))
        {
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        (await host.ReadAdminsAsync()).Should().Equal(grace);

        // Deprovisioning a person takes them out of the directory groups, and so out of the role.
        using (var deactivate = await host.SendAsync(HttpMethod.Patch, $"/Users/{grace}", Patch(new JsonObject
               {
                   ["op"] = "replace",
                   ["value"] = new JsonObject { ["active"] = false }
               })))
        {
            deactivate.StatusCode.Should().Be(HttpStatusCode.OK, await deactivate.Content.ReadAsStringAsync());
        }
        (await host.ReadAdminsAsync()).Should().BeEmpty();
        (await host.ReadMembersAsync(groupId)).Should().BeEmpty();

        // Deleting the group takes the role away from everyone who was in it.
        using (var add = await host.SendAsync(HttpMethod.Patch, $"/Groups/{groupId}", Patch(new JsonObject
               {
                   ["op"] = "add",
                   ["path"] = "members",
                   ["value"] = new JsonArray(new JsonObject { ["value"] = ada })
               })))
        {
            add.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
        (await host.ReadAdminsAsync()).Should().Equal(ada);
        using (var delete = await host.Client.DeleteAsync($"{host.BasePath}/Groups/{groupId}"))
        {
            delete.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
        (await host.ReadAdminsAsync()).Should().BeEmpty();

        // Deleting a person through SCIM does the same.
        using (var recreate = await host.SendAsync(HttpMethod.Post, "/Groups", GroupPayload("Admins", AdminsExternalId, ada)))
        {
            recreate.StatusCode.Should().Be(HttpStatusCode.Created);
        }
        (await host.ReadAdminsAsync()).Should().Equal(ada);
        using (var deleteUser = await host.Client.DeleteAsync($"{host.BasePath}/Users/{ada}"))
        {
            deleteUser.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
        (await host.ReadAdminsAsync()).Should().BeEmpty();
    }

    [TestMethod]
    public async Task WithFgaOff_AGroupFromBeforeDirectoryGroups_IsGoneUntilTheIdentityProviderSendsItAgain()
    {
        await using var host = await DirectoryHost.CreateAsync("ScimDirLegacy");
        var ada = await host.CreateUserAsync("ada");
        var grace = await host.CreateUserAsync("grace");

        // What an upgrade leaves behind when the group was pushed while FGA was on and FGA is now
        // off: the group's link, and no directory group, because its members were only in FGA.
        const string legacyId = "grp_legacy_admins";
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DirectoryHostDbContext>();
            var now = DateTime.UtcNow;
            context.Set<SqlOSScimExternalId>().Add(new SqlOSScimExternalId
            {
                Id = "scimx_legacy_admins",
                ConnectionId = host.ConnectionId,
                ResourceType = "Group",
                ExternalId = AdminsExternalId,
                EntityId = legacyId,
                FgaSubjectId = "subj_legacy_admins",
                DisplayName = "Admins",
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now,
                LastSyncedAt = now
            });
            await context.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<SqlOSAdminService>().BackfillScimDirectoryGroupsAsync();
            (await context.Set<SqlOSScimGroup>().AnyAsync()).Should().BeFalse("a group is never copied without its members");
        }

        // The group answers as a group that is gone, on every route.
        using (var get = await host.Client.GetAsync($"{host.BasePath}/Groups/{legacyId}"))
        {
            get.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        using (var list = await host.Client.GetAsync($"{host.BasePath}/Groups?filter={Uri.EscapeDataString($"externalId eq \"{AdminsExternalId}\"")}"))
        {
            var page = await ReadObjectAsync(list);
            page["totalResults"]!.GetValue<int>().Should().Be(0);
            page["Resources"]!.AsArray().Should().BeEmpty();
        }
        using (var patch = await host.SendAsync(HttpMethod.Patch, $"/Groups/{legacyId}", Patch(new JsonObject
               {
                   ["op"] = "add",
                   ["path"] = "members",
                   ["value"] = new JsonArray(new JsonObject { ["value"] = grace })
               })))
        {
            patch.StatusCode.Should().Be(HttpStatusCode.NotFound, "adding one member to a group with unknown members would record a wrong member list");
        }
        using (var delete = await host.Client.DeleteAsync($"{host.BasePath}/Groups/{legacyId}"))
        {
            delete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        (await host.ReadAdminsAsync()).Should().BeEmpty();

        // The identity provider creates the group again and sends its members. The group keeps
        // the id the link reserved, and the host sees the members arrive.
        using var create = await host.SendAsync(HttpMethod.Post, "/Groups", GroupPayload("Admins", AdminsExternalId, ada, grace));
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        (await ReadObjectAsync(create))["id"]!.GetValue<string>().Should().Be(legacyId);
        (await host.ReadMembersAsync(legacyId)).Should().BeEquivalentTo([ada, grace]);
        (await host.ReadAdminsAsync()).Should().BeEquivalentTo([ada, grace]);
    }

    private static JsonObject GroupPayload(string displayName, string externalId, params string[] members)
        => new()
        {
            ["schemas"] = new JsonArray(GroupSchema),
            ["externalId"] = externalId,
            ["displayName"] = displayName,
            ["members"] = new JsonArray(members.Select(x => (JsonNode)new JsonObject { ["value"] = x }).ToArray())
        };

    private static JsonObject Patch(params JsonObject[] operations)
        => new()
        {
            ["schemas"] = new JsonArray(PatchSchema),
            ["Operations"] = new JsonArray(operations.Select(x => (JsonNode)x).ToArray())
        };

    private static async Task<JsonObject> ReadObjectAsync(HttpResponseMessage response)
        => JsonNode.Parse(await response.Content.ReadAsStringAsync())?.AsObject()
            ?? throw new AssertFailedException("Expected a SCIM JSON object response.");

    /// <summary>
    /// A host that does its own authorization. It keeps one table of administrators and fills it
    /// from the directory group whose external id it was told about.
    /// </summary>
    public sealed class DirectoryHostDbContext(DbContextOptions<DirectoryHostDbContext> options)
        : SqlOSDbContext<DirectoryHostDbContext>(options)
    {
        public DbSet<HostAdministrator> Administrators => Set<HostAdministrator>();

        protected override void OnApplicationModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<HostAdministrator>(entity =>
            {
                entity.ToTable("HostAdministrators");
                entity.HasKey(x => x.UserId);
                entity.Property(x => x.UserId).HasMaxLength(64);
            });

        public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            foreach (var member in ChangeTracker.Entries<SqlOSScimGroupMember>().ToList())
            {
                if (member.State is not (EntityState.Added or EntityState.Deleted))
                {
                    continue;
                }

                var group = await Set<SqlOSScimGroup>().FindAsync([member.Entity.GroupId], cancellationToken);
                if (group?.ExternalId != AdminsExternalId)
                {
                    continue;
                }

                var administrator = await Administrators.FindAsync([member.Entity.UserId], cancellationToken);
                if (member.State == EntityState.Added && administrator == null)
                {
                    Administrators.Add(new HostAdministrator { UserId = member.Entity.UserId });
                }
                else if (member.State == EntityState.Deleted && administrator != null)
                {
                    Administrators.Remove(administrator);
                }
            }

            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
    }

    public sealed class HostAdministrator
    {
        public string UserId { get; set; } = string.Empty;
    }

    private sealed class DirectoryHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private DirectoryHost(WebApplication app, HttpClient client)
        {
            _app = app;
            Client = client;
        }

        public string BasePath { get; } = "/sqlos/scim/v2";
        public string ConnectionId { get; private set; } = string.Empty;
        public string OrganizationId { get; private set; } = string.Empty;
        public HttpClient Client { get; }
        public IServiceProvider Services => _app.Services;

        public static async Task<DirectoryHost> CreateAsync(string databasePrefix)
        {
            var databaseName = $"{databasePrefix}_{Guid.NewGuid():N}"[..30];
            await TestDatabase.CreateDatabaseAsync(AspireFixture.SqlConnectionString, databaseName);
            var connectionString = TestDatabase.CreateIsolatedConnectionString(AspireFixture.SqlConnectionString, databaseName);

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
            builder.WebHost.UseTestServer();
            builder.AddSqlOS<DirectoryHostDbContext>(
                db => db.UseTestProvider(connectionString),
                options =>
                {
                    options.Fga.Enabled = false;
                    options.UseSingleApplication("Directory Host", app =>
                    {
                        app.Origin = "https://directory.integration.test";
                        app.Api = "/api";
                    });
                    options.AuthServer.EnableScim = true;
                });
            builder.Services.AddSingleton<IDataProtectionProvider>(AspireFixture.DataProtectionProvider);
            builder.Services.RemoveAll<IHostedService>();
            var app = builder.Build();

            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<DirectoryHostDbContext>();
                await db.Database.EnsureCreatedAsync();
                await scope.ServiceProvider.GetRequiredService<SqlOSBootstrapper>().InitializeAsync();
            }
            await app.StartAsync();

            var client = app.GetTestClient();
            client.BaseAddress = new Uri("https://directory.integration.test");
            var host = new DirectoryHost(app, client);
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var admin = scope.ServiceProvider.GetRequiredService<SqlOSAdminService>();
                var context = scope.ServiceProvider.GetRequiredService<DirectoryHostDbContext>();
                var organization = await admin.CreateOrganizationAsync(new SqlOSCreateOrganizationRequest($"Directory {Guid.NewGuid():N}", null));
                // SCIM may only create people at a domain the organization has proven it owns.
                context.Set<SqlOSOrganizationDomain>().Add(new SqlOSOrganizationDomain
                {
                    Id = $"dom_{Guid.NewGuid():N}"[..28],
                    OrganizationId = organization.Id,
                    Domain = "example.test",
                    Status = SqlOSOrganizationDomainStatuses.Active,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                    VerifiedAt = DateTime.UtcNow
                });
                await context.SaveChangesAsync();
                var connection = await admin.CreateScimConnectionAsync(new SqlOSCreateScimConnectionRequest(
                    organization.Id,
                    "Directory",
                    Enabled: true));
                host.OrganizationId = organization.Id;
                host.ConnectionId = connection.ConnectionId;
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", connection.Token);
            }

            return host;
        }

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string relativePath, JsonObject body)
            => await Client.SendAsync(new HttpRequestMessage(method, $"{BasePath}{relativePath}")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/scim+json")
            });

        public async Task<string> CreateUserAsync(string key)
        {
            using var response = await SendAsync(HttpMethod.Post, "/Users", new JsonObject
            {
                ["schemas"] = new JsonArray(UserSchema),
                ["externalId"] = $"external-{key}",
                ["userName"] = $"{key}@example.test",
                ["displayName"] = key,
                ["active"] = true,
                ["emails"] = new JsonArray(new JsonObject { ["value"] = $"{key}@example.test", ["type"] = "work", ["primary"] = true })
            });
            response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
            return (await ReadObjectAsync(response))["id"]!.GetValue<string>();
        }

        public async Task<List<string>> ReadMembersAsync(string groupId)
        {
            using var response = await Client.GetAsync($"{BasePath}/Groups/{groupId}");
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            return (await ReadObjectAsync(response))["members"]!.AsArray().Select(x => x!["value"]!.GetValue<string>()).ToList();
        }

        public async Task<List<string>> ReadAdminsAsync()
        {
            await using var scope = _app.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<DirectoryHostDbContext>()
                .Administrators
                .Select(x => x.UserId)
                .ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
        }
    }
}
