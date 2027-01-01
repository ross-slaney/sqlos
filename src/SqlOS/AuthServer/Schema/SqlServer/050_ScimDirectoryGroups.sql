-- The auth server keeps directory groups and their members itself, so SCIM Group
-- provisioning works whether FGA is on or off. Startup copies groups that existed
-- only in the FGA mirror into these tables once.

IF OBJECT_ID(N'[{Schema}].[SqlOSScimGroups]', N'U') IS NULL
BEGIN
    CREATE TABLE [{Schema}].[SqlOSScimGroups] (
        [Id] NVARCHAR(128) NOT NULL CONSTRAINT [PK_SqlOSScimGroups] PRIMARY KEY,
        [ConnectionId] NVARCHAR(64) NOT NULL,
        [OrganizationId] NVARCHAR(64) NOT NULL,
        [DisplayName] NVARCHAR(300) NOT NULL,
        [ExternalId] NVARCHAR(450) NULL,
        [CreatedAt] DATETIME2 NOT NULL,
        [UpdatedAt] DATETIME2 NOT NULL,
        CONSTRAINT [FK_SqlOSScimGroups_Connections_ConnectionId]
            FOREIGN KEY ([ConnectionId]) REFERENCES [{Schema}].[SqlOSScimConnections]([Id]),
        CONSTRAINT [FK_SqlOSScimGroups_Organizations_OrganizationId]
            FOREIGN KEY ([OrganizationId]) REFERENCES [{Schema}].[SqlOSOrganizations]([Id])
    );

    CREATE INDEX [IX_SqlOSScimGroups_ConnectionId]
        ON [{Schema}].[SqlOSScimGroups]([ConnectionId]);
END

GO

IF OBJECT_ID(N'[{Schema}].[SqlOSScimGroupMembers]', N'U') IS NULL
BEGIN
    CREATE TABLE [{Schema}].[SqlOSScimGroupMembers] (
        [GroupId] NVARCHAR(128) NOT NULL,
        [UserId] NVARCHAR(64) NOT NULL,
        [CreatedAt] DATETIME2 NOT NULL,
        CONSTRAINT [PK_SqlOSScimGroupMembers] PRIMARY KEY ([GroupId], [UserId]),
        CONSTRAINT [FK_SqlOSScimGroupMembers_Groups_GroupId]
            FOREIGN KEY ([GroupId]) REFERENCES [{Schema}].[SqlOSScimGroups]([Id]),
        CONSTRAINT [FK_SqlOSScimGroupMembers_Users_UserId]
            FOREIGN KEY ([UserId]) REFERENCES [{Schema}].[SqlOSUsers]([Id])
    );

    CREATE INDEX [IX_SqlOSScimGroupMembers_UserId]
        ON [{Schema}].[SqlOSScimGroupMembers]([UserId]);
END
