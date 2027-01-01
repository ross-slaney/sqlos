using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlOS.AuthServer.Models;
using SqlOS.IntegrationTests.Infrastructure;

namespace SqlOS.IntegrationTests;

// Replays the requests Microsoft documents for the Entra provisioning service, in the order a
// provisioning job sends them. Microsoft Entra has two request forms:
//
//   default   - the Tenant URL is the plain SCIM base URL. Provision on demand always uses it.
//               Operation names are capitalised, "active" is the text "True" or "False", and a
//               member is removed with a value list.
//   compliant - the Tenant URL ends with ?aadOptscim062020. Operation names are lower case,
//               "active" is a JSON boolean, several attributes travel in one pathless replace,
//               and a member is removed with a path filter.
//
// Sources: "Develop and plan provisioning for a SCIM endpoint in Microsoft Entra ID" and "Known
// issues and resolutions with SCIM 2.0 protocol compliance of the Microsoft Entra user
// provisioning service". The bodies are Microsoft's, with ids and addresses changed to ones
// this test owns.
public sealed partial class ScimProtocolIntegrationTests
{
    [TestMethod]
    [DataRow(false, DisplayName = "default form (no Tenant URL flag, and Provision on demand)")]
    [DataRow(true, DisplayName = "compliant form (Tenant URL ends with ?aadOptscim062020)")]
    public async Task EntraDocumentedRequests_ProvisionAndDeprovisionAUserAndAGroup(bool compliant)
    {
        await using var server = await ScimSqlServer.CreateAsync(compliant ? "ScimEntraFlag" : "ScimEntraPlain");

        // Entra keeps the Tenant URL's query string on every request it sends.
        string Url(string path)
            => !compliant ? path
                : path.Contains('?') ? path.Replace("?", "?aadOptscim062020&", StringComparison.Ordinal)
                : $"{path}?aadOptscim062020";

        // Test Connection: a query for a user that does not exist.
        using var probe = await server.Client.GetAsync(Url(
            $"{server.BasePath}/Users?filter={Uri.EscapeDataString($"userName eq \"{Guid.NewGuid()}\"")}"));
        probe.StatusCode.Should().Be(HttpStatusCode.OK);
        var probeBody = await ReadObjectAsync(probe);
        probeBody["totalResults"]!.GetValue<int>().Should().Be(0);
        probeBody["Resources"]!.AsArray().Should().BeEmpty();

        // Create User. The same in both forms.
        const string userName = "Test_User_00aa00aa-bb11-cc22-dd33-44ee44ee44ee";
        using var createUser = await server.SendAsync(HttpMethod.Post, Url("/Users"), Json("""
            {
                "schemas": [
                    "urn:ietf:params:scim:schemas:core:2.0:User",
                    "urn:ietf:params:scim:schemas:extension:enterprise:2.0:User"],
                "externalId": "0a21f0f2-8d2a-4f8e-bf98-7363c4aed4ef",
                "userName": "Test_User_00aa00aa-bb11-cc22-dd33-44ee44ee44ee",
                "active": true,
                "emails": [{
                    "primary": true,
                    "type": "work",
                    "value": "Test_User_11bb11bb-cc22-dd33-ee44-55ff55ff55ff@mail.example.test"
                }],
                "meta": {
                    "resourceType": "User"
                },
                "name": {
                    "formatted": "givenName familyName",
                    "familyName": "familyName",
                    "givenName": "givenName"
                },
                "roles": []
            }
            """));
        createUser.StatusCode.Should().Be(HttpStatusCode.Created, await createUser.Content.ReadAsStringAsync());
        var createdUser = await ReadObjectAsync(createUser);
        var userId = createdUser["id"]!.GetValue<string>();
        createdUser["active"]!.GetValue<bool>().Should().BeTrue();

        // Get User by query, which is how Entra matches the user on every later cycle.
        using var match = await server.Client.GetAsync(Url(
            $"{server.BasePath}/Users?filter={Uri.EscapeDataString($"userName eq \"{userName}\"")}"));
        match.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadObjectAsync(match))["Resources"]![0]!["id"]!.GetValue<string>().Should().Be(userId);

        // Update User.
        using var updateUser = await server.SendAsync(HttpMethod.Patch, Url($"/Users/{userId}"), Json(compliant
            ? """
              {
                  "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
                  "Operations": [
                      {
                          "op": "replace",
                          "path": "emails[type eq \"work\"].value",
                          "value": "updatedEmail@mail.example.test"
                      },
                      {
                          "op": "replace",
                          "value": {
                              "displayName": "Bjfe",
                              "name.givenName": "Kkom",
                              "name.familyName": "updatedFamilyName"
                          }
                      }
                  ]
              }
              """
            : """
              {
                  "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
                  "Operations": [
                      {
                          "op": "Replace",
                          "path": "displayName",
                          "value": "Bjfe"
                      },
                      {
                          "op": "Replace",
                          "path": "emails[type eq \"work\"].value",
                          "value": "updatedEmail@mail.example.test"
                      },
                      {
                          "op": "Replace",
                          "path": "name.givenName",
                          "value": "Kkom"
                      },
                      {
                          "op": "Replace",
                          "path": "name.familyName",
                          "value": "updatedFamilyName"
                      }
                  ]
              }
              """));
        updateUser.StatusCode.Should().Be(HttpStatusCode.OK, await updateUser.Content.ReadAsStringAsync());
        var updatedUser = await ReadObjectAsync(updateUser);
        updatedUser["displayName"]!.GetValue<string>().Should().Be("Bjfe");
        updatedUser["name"]!["givenName"]!.GetValue<string>().Should().Be("Kkom");
        updatedUser["name"]!["familyName"]!.GetValue<string>().Should().Be("updatedFamilyName");
        updatedUser["emails"]![0]!["value"]!.GetValue<string>().Should().BeEquivalentTo("updatedEmail@mail.example.test");

        // Disable User.
        using var disable = await server.SendAsync(HttpMethod.Patch, Url($"/Users/{userId}"), Json(compliant
            ? """
              {
                  "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
                  "Operations": [
                      {
                          "op": "replace",
                          "path": "active",
                          "value": false
                      }
                  ]
              }
              """
            : """
              {
                  "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
                  "Operations": [
                      {
                          "op": "Replace",
                          "path": "active",
                          "value": "False"
                      }
                  ]
              }
              """));
        disable.StatusCode.Should().Be(HttpStatusCode.OK, await disable.Content.ReadAsStringAsync());
        (await ReadObjectAsync(disable))["active"]!.GetValue<bool>().Should().BeFalse();
        (await MembershipIsActiveAsync(server, userId)).Should().BeFalse("a disabled directory user loses the organization membership");

        // A disabled user is still returned, so that Entra can find and restore it.
        using var disabledMatch = await server.Client.GetAsync(Url(
            $"{server.BasePath}/Users?filter={Uri.EscapeDataString($"userName eq \"{userName}\"")}"));
        var disabledResource = (await ReadObjectAsync(disabledMatch))["Resources"]![0]!;
        disabledResource["id"]!.GetValue<string>().Should().Be(userId);
        disabledResource["active"]!.GetValue<bool>().Should().BeFalse();

        // Restore the user: the same request with the other value.
        using var restore = await server.SendAsync(HttpMethod.Patch, Url($"/Users/{userId}"), Json(compliant
            ? """
              {
                  "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
                  "Operations": [
                      {
                          "op": "replace",
                          "path": "active",
                          "value": true
                      }
                  ]
              }
              """
            : """
              {
                  "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
                  "Operations": [
                      {
                          "op": "Replace",
                          "path": "active",
                          "value": "True"
                      }
                  ]
              }
              """));
        restore.StatusCode.Should().Be(HttpStatusCode.OK, await restore.Content.ReadAsStringAsync());
        (await ReadObjectAsync(restore))["active"]!.GetValue<bool>().Should().BeTrue();
        (await MembershipIsActiveAsync(server, userId)).Should().BeTrue();

        // Create Group. The same in both forms; Entra creates a group with no members.
        using var createGroup = await server.SendAsync(HttpMethod.Post, Url("/Groups"), Json("""
            {
                "schemas": ["urn:ietf:params:scim:schemas:core:2.0:Group", "http://schemas.microsoft.com/2006/11/ResourceManagement/ADSCIM/2.0/Group"],
                "externalId": "8aa1a0c0-c4c3-4bc0-b4a5-2ef676900159",
                "displayName": "displayName",
                "meta": {
                    "resourceType": "Group"
                }
            }
            """));
        createGroup.StatusCode.Should().Be(HttpStatusCode.Created, await createGroup.Content.ReadAsStringAsync());
        var groupId = (await ReadObjectAsync(createGroup))["id"]!.GetValue<string>();

        // Get Group and Get Group by displayName, both without the member list.
        using var getGroup = await server.Client.GetAsync(Url($"{server.BasePath}/Groups/{groupId}?excludedAttributes=members"));
        getGroup.StatusCode.Should().Be(HttpStatusCode.OK);
        var fetchedGroup = await ReadObjectAsync(getGroup);
        fetchedGroup["externalId"]!.GetValue<string>().Should().Be("8aa1a0c0-c4c3-4bc0-b4a5-2ef676900159");
        fetchedGroup.ContainsKey("members").Should().BeFalse();

        using var findGroup = await server.Client.GetAsync(Url(
            $"{server.BasePath}/Groups?excludedAttributes=members&filter={Uri.EscapeDataString("displayName eq \"displayName\"")}"));
        findGroup.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadObjectAsync(findGroup))["Resources"]![0]!["id"]!.GetValue<string>().Should().Be(groupId);

        // Update Group [Non-member attributes].
        using var renameGroup = await server.SendAsync(HttpMethod.Patch, Url($"/Groups/{groupId}"), Json($$"""
            {
                "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
                "Operations": [{
                    "op": "{{(compliant ? "replace" : "Replace")}}",
                    "path": "displayName",
                    "value": "1879db59-3bdf-4490-ad68-ab880a269474updatedDisplayName"
                }]
            }
            """));
        renameGroup.StatusCode.Should().Be(HttpStatusCode.NoContent, await renameGroup.Content.ReadAsStringAsync());

        // Update Group [Add Members].
        using var addMember = await server.SendAsync(HttpMethod.Patch, Url($"/Groups/{groupId}"), Json($$"""
            {
                "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
                "Operations": [{
                    "op": "{{(compliant ? "add" : "Add")}}",
                    "path": "members",
                    "value": [{
                        "$ref": null,
                        "value": "{{userId}}"
                    }]
                }]
            }
            """));
        addMember.StatusCode.Should().Be(HttpStatusCode.NoContent, await addMember.Content.ReadAsStringAsync());
        (await DirectoryMembersAsync(server, groupId)).Should().Equal(userId);

        // Update Group [Remove Members].
        using var removeMember = await server.SendAsync(HttpMethod.Patch, Url($"/Groups/{groupId}"), Json(compliant
            ? $$"""
              {
                  "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
                  "Operations": [
                      {
                          "op": "remove",
                          "path": "members[value eq \"{{userId}}\"]"
                      }
                  ]
              }
              """
            : $$"""
              {
                  "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
                  "Operations": [
                      {
                          "op": "Remove",
                          "path": "members",
                          "value": [
                              {
                                  "value": "{{userId}}"
                              }
                          ]
                      }
                  ]
              }
              """));
        removeMember.StatusCode.Should().Be(HttpStatusCode.NoContent, await removeMember.Content.ReadAsStringAsync());
        (await DirectoryMembersAsync(server, groupId)).Should().BeEmpty();

        await using (var scope = server.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<TestSqlOSDbContext>();
            var group = await context.Set<SqlOSScimGroup>().SingleAsync(x => x.Id == groupId);
            group.DisplayName.Should().Be("1879db59-3bdf-4490-ad68-ab880a269474updatedDisplayName");
            group.ExternalId.Should().Be("8aa1a0c0-c4c3-4bc0-b4a5-2ef676900159");
        }

        // Delete Group.
        using var deleteGroup = await server.Client.DeleteAsync(Url($"{server.BasePath}/Groups/{groupId}"));
        deleteGroup.StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var deletedGroup = await server.Client.GetAsync(Url($"{server.BasePath}/Groups/{groupId}"));
        deletedGroup.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await using (var scope = server.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<TestSqlOSDbContext>();
            (await context.Set<SqlOSScimGroup>().AnyAsync(x => x.Id == groupId)).Should().BeFalse();
        }

        // Delete User.
        using var deleteUser = await server.Client.DeleteAsync(Url($"{server.BasePath}/Users/{userId}"));
        deleteUser.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await MembershipIsActiveAsync(server, userId)).Should().BeFalse();
    }

    [TestMethod]
    [DataRow("\"yes\"")]
    [DataRow("1")]
    [DataRow("\"\"")]
    [DataRow("null")]
    public async Task EntraDisableUser_WithAValueThatIsNotABoolean_IsRefusedAndTheMembershipStaysActive(string valueJson)
    {
        await using var server = await ScimSqlServer.CreateAsync("ScimEntraNotBool");
        var user = await server.CreateUserAsync("not-a-boolean");

        using var response = await server.SendAsync(HttpMethod.Patch, $"/Users/{user.Id}", Json($$"""
            {
                "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
                "Operations": [
                    {
                        "op": "Replace",
                        "path": "active",
                        "value": {{valueJson}}
                    }
                ]
            }
            """));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        (await ReadObjectAsync(response))["scimType"]!.GetValue<string>().Should().Be("invalidValue");
        (await MembershipIsActiveAsync(server, user.Id)).Should().BeTrue();
    }

    private static JsonObject Json(string body)
        => JsonNode.Parse(body)!.AsObject();

    private static async Task<bool> MembershipIsActiveAsync(ScimSqlServer server, string userId)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TestSqlOSDbContext>();
        return await context.Set<SqlOSMembership>()
            .Where(x => x.OrganizationId == server.OrganizationId && x.UserId == userId)
            .Select(x => x.IsActive)
            .SingleAsync();
    }

    private static async Task<List<string>> DirectoryMembersAsync(ScimSqlServer server, string groupId)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TestSqlOSDbContext>();
        return await context.Set<SqlOSScimGroupMember>()
            .Where(x => x.GroupId == groupId)
            .Select(x => x.UserId)
            .ToListAsync();
    }
}
