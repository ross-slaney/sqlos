-- PostgreSQL translation of the matching SQL Server script.
-- The auth server keeps directory groups and their members itself, so SCIM Group
-- provisioning works whether FGA is on or off. Startup copies groups that existed
-- only in the FGA mirror into these tables once.

CREATE TABLE IF NOT EXISTS "{Schema}"."SqlOSScimGroups" (
        "Id" varchar(128) NOT NULL CONSTRAINT "PK_SqlOSScimGroups" PRIMARY KEY,
        "ConnectionId" varchar(64) NOT NULL,
        "OrganizationId" varchar(64) NOT NULL,
        "DisplayName" varchar(300) NOT NULL,
        "ExternalId" varchar(450) NULL,
        "CreatedAt" timestamp NOT NULL,
        "UpdatedAt" timestamp NOT NULL,
        CONSTRAINT "FK_SqlOSScimGroups_Connections_ConnectionId"
            FOREIGN KEY ("ConnectionId") REFERENCES "{Schema}"."SqlOSScimConnections"("Id"),
        CONSTRAINT "FK_SqlOSScimGroups_Organizations_OrganizationId"
            FOREIGN KEY ("OrganizationId") REFERENCES "{Schema}"."SqlOSOrganizations"("Id")
    );

CREATE INDEX IF NOT EXISTS "IX_SqlOSScimGroups_ConnectionId"
    ON "{Schema}"."SqlOSScimGroups"("ConnectionId");

CREATE TABLE IF NOT EXISTS "{Schema}"."SqlOSScimGroupMembers" (
        "GroupId" varchar(128) NOT NULL,
        "UserId" varchar(64) NOT NULL,
        "CreatedAt" timestamp NOT NULL,
        CONSTRAINT "PK_SqlOSScimGroupMembers" PRIMARY KEY ("GroupId", "UserId"),
        CONSTRAINT "FK_SqlOSScimGroupMembers_Groups_GroupId"
            FOREIGN KEY ("GroupId") REFERENCES "{Schema}"."SqlOSScimGroups"("Id"),
        CONSTRAINT "FK_SqlOSScimGroupMembers_Users_UserId"
            FOREIGN KEY ("UserId") REFERENCES "{Schema}"."SqlOSUsers"("Id")
    );

CREATE INDEX IF NOT EXISTS "IX_SqlOSScimGroupMembers_UserId"
    ON "{Schema}"."SqlOSScimGroupMembers"("UserId");
