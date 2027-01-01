using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlOS.AuthServer.Models;
using SqlOS.AuthServer.Services;
using SqlOS.Fga.Models;
using SqlOS.IntegrationTests.Infrastructure;

namespace SqlOS.IntegrationTests;

public sealed partial class ScimProtocolIntegrationTests
{
    [TestMethod]
    public async Task WithFgaOn_DirectoryGroupAndFgaMirrorShareOneId_AndEventsNameSubjectsAndUsers()
    {
        await using var server = await ScimSqlServer.CreateAsync("ScimDirMirror");
        var ada = await server.CreateUserAsync("mirror-ada");
        var grace = await server.CreateUserAsync("mirror-grace");
        var groupId = await server.CreateGroupAsync("Mirror Group", ada.Id, grace.Id);

        await using (var scope = server.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<TestSqlOSDbContext>();
            var directoryGroup = await context.Set<SqlOSScimGroup>().SingleAsync();
            directoryGroup.Id.Should().Be(groupId);
            directoryGroup.DisplayName.Should().Be("Mirror Group");
            (await context.Set<SqlOSFgaUserGroup>().SingleAsync(x => x.GroupType == "scim")).Id.Should().Be(groupId);
            (await context.Set<SqlOSScimGroupMember>().Where(x => x.GroupId == groupId).Select(x => x.UserId).ToListAsync())
                .Should().BeEquivalentTo([ada.Id, grace.Id]);
            (await context.Set<SqlOSFgaUserGroupMembership>().CountAsync(x => x.UserGroupId == groupId)).Should().Be(2);

            var added = JsonNode.Parse((await context.Set<SqlOSScimSyncEvent>()
                .SingleAsync(x => x.Action == "scim.group.member_added")).DataJson!)!.AsObject();
            added["memberCount"]!.GetValue<int>().Should().Be(2);
            added["subjectIds"]!.AsArray().Should().HaveCount(2);
            added["userIds"]!.AsArray().Select(x => x!.GetValue<string>()).Should().BeEquivalentTo([ada.Id, grace.Id]);
        }

        // Deprovisioning leaves both the directory group and its FGA mirror.
        using var deactivate = await server.SendAsync(HttpMethod.Patch, $"/Users/{grace.Id}", new JsonObject
        {
            ["schemas"] = new JsonArray(PatchSchema),
            ["Operations"] = new JsonArray(new JsonObject
            {
                ["op"] = "replace",
                ["value"] = new JsonObject { ["active"] = false }
            })
        });
        deactivate.StatusCode.Should().Be(HttpStatusCode.OK);

        await using (var scope = server.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<TestSqlOSDbContext>();
            (await context.Set<SqlOSScimGroupMember>().Where(x => x.GroupId == groupId).Select(x => x.UserId).ToListAsync())
                .Should().Equal(ada.Id);
            (await context.Set<SqlOSFgaUserGroupMembership>().CountAsync(x => x.UserGroupId == groupId)).Should().Be(1);
        }

        using var delete = await server.Client.DeleteAsync($"{server.BasePath}/Groups/{groupId}");
        delete.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await using (var scope = server.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<TestSqlOSDbContext>();
            (await context.Set<SqlOSScimGroup>().AnyAsync()).Should().BeFalse();
            (await context.Set<SqlOSScimGroupMember>().AnyAsync()).Should().BeFalse();
            (await context.Set<SqlOSFgaUserGroupMembership>().AnyAsync(x => x.UserGroupId == groupId)).Should().BeFalse();
        }
    }

    [TestMethod]
    public async Task Upgrade_CopiesGroupsThatExistedOnlyInTheFgaMirror_AndLaterChangesReportOnlyTheDifference()
    {
        await using var server = await ScimSqlServer.CreateAsync("ScimDirUpgrade");
        var ada = await server.CreateUserAsync("upgrade-ada");
        var grace = await server.CreateUserAsync("upgrade-grace");
        var linus = await server.CreateUserAsync("upgrade-linus");
        var groupId = await server.CreateGroupAsync("Upgrade Group", ada.Id, grace.Id);

        await using (var scope = server.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<TestSqlOSDbContext>();
            // Put the database in the shape an earlier release left: the group and its members
            // exist as a SCIM link and an FGA mirror, and the directory tables are empty.
            await context.Set<SqlOSScimGroupMember>().ExecuteDeleteAsync();
            await context.Set<SqlOSScimGroup>().ExecuteDeleteAsync();
            await context.Set<SqlOSScimSyncEvent>().ExecuteDeleteAsync();

            var admin = scope.ServiceProvider.GetRequiredService<SqlOSAdminService>();
            await admin.BackfillScimDirectoryGroupsAsync();
            await admin.BackfillScimDirectoryGroupsAsync();
        }

        await using (var scope = server.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<TestSqlOSDbContext>();
            var group = await context.Set<SqlOSScimGroup>().SingleAsync();
            group.Id.Should().Be(groupId);
            group.ConnectionId.Should().Be(server.ConnectionId);
            group.OrganizationId.Should().Be(server.OrganizationId);
            group.DisplayName.Should().Be("Upgrade Group");
            (await context.Set<SqlOSScimGroupMember>().Where(x => x.GroupId == groupId).Select(x => x.UserId).ToListAsync())
                .Should().BeEquivalentTo([ada.Id, grace.Id]);
        }

        using var get = await server.Client.GetAsync($"{server.BasePath}/Groups/{groupId}");
        get.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadObjectAsync(get))["members"]!.AsArray().Select(x => x!["value"]!.GetValue<string>())
            .Should().BeEquivalentTo([ada.Id, grace.Id]);

        using var add = await server.SendAsync(HttpMethod.Patch, $"/Groups/{groupId}", new JsonObject
        {
            ["schemas"] = new JsonArray(PatchSchema),
            ["Operations"] = new JsonArray(new JsonObject
            {
                ["op"] = "add",
                ["path"] = "members",
                ["value"] = new JsonArray(new JsonObject { ["value"] = linus.Id })
            })
        });
        add.StatusCode.Should().Be(HttpStatusCode.NoContent, await add.Content.ReadAsStringAsync());

        await using (var scope = server.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<TestSqlOSDbContext>();
            var added = JsonNode.Parse((await context.Set<SqlOSScimSyncEvent>()
                .SingleAsync(x => x.Action == "scim.group.member_added")).DataJson!)!.AsObject();
            added["memberCount"]!.GetValue<int>().Should().Be(1);
            added["userIds"]!.AsArray().Select(x => x!.GetValue<string>()).Should().Equal(linus.Id);
            (await context.Set<SqlOSScimSyncEvent>().AnyAsync(x => x.Action == "scim.group.member_removed")).Should().BeFalse();
        }
    }

    [TestMethod]
    public async Task WithFgaOn_AMemberProvisionedWhileFgaWasOff_GetsAnFgaSubjectWhenAGroupNamesThem()
    {
        await using var server = await ScimSqlServer.CreateAsync("ScimDirFgaLater");
        var ada = await server.CreateUserAsync("later-ada");
        var grace = await server.CreateUserAsync("later-grace");

        // Grace as the directory would have left her with FGA off: a user link with no FGA subject.
        await using (var scope = server.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<TestSqlOSDbContext>();
            var link = await context.Set<SqlOSScimExternalId>().SingleAsync(x => x.ResourceType == "User" && x.EntityId == grace.Id);
            var subjectId = link.FgaSubjectId!;
            link.FgaSubjectId = null;
            context.Set<SqlOSFgaUser>().RemoveRange(await context.Set<SqlOSFgaUser>().Where(x => x.SubjectId == subjectId).ToListAsync());
            await context.SaveChangesAsync();
            context.Set<SqlOSFgaSubject>().RemoveRange(await context.Set<SqlOSFgaSubject>().Where(x => x.Id == subjectId).ToListAsync());
            await context.SaveChangesAsync();
        }

        var groupId = await server.CreateGroupAsync("Later Group", ada.Id, grace.Id);

        await using (var scope = server.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<TestSqlOSDbContext>();
            var link = await context.Set<SqlOSScimExternalId>().SingleAsync(x => x.ResourceType == "User" && x.EntityId == grace.Id);
            link.FgaSubjectId.Should().NotBeNull("the group write gives the member the subject FGA needs");
            (await context.Set<SqlOSFgaSubject>().SingleAsync(x => x.Id == link.FgaSubjectId)).ExternalRef.Should().Be(grace.Id);
            (await context.Set<SqlOSFgaUserGroupMembership>().Where(x => x.UserGroupId == groupId).Select(x => x.SubjectId).ToListAsync())
                .Should().Contain(link.FgaSubjectId!).And.HaveCount(2);
            (await context.Set<SqlOSScimGroupMember>().Where(x => x.GroupId == groupId).Select(x => x.UserId).ToListAsync())
                .Should().BeEquivalentTo([ada.Id, grace.Id]);
        }
    }
}
