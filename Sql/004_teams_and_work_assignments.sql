IF OBJECT_ID(N'dbo.Teams', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Teams (
        Id           INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Teams PRIMARY KEY CLUSTERED,
        Code         NVARCHAR(50)      NOT NULL,
        Name         NVARCHAR(150)     NOT NULL,
        TeamType     NVARCHAR(50)      NOT NULL CONSTRAINT DF_Teams_TeamType DEFAULT (N'FIELD_TECH'),
        Description  NVARCHAR(500)     NULL,
        Email        NVARCHAR(150)     NULL,
        LeaderUserId INT               NULL CONSTRAINT FK_Teams_LeaderUser FOREIGN KEY REFERENCES dbo.[User](id),
        Color        NVARCHAR(50)      NULL,
        IsActive     BIT               NOT NULL CONSTRAINT DF_Teams_IsActive DEFAULT (1),
        CreatedBy    NVARCHAR(100)     NULL,
        CreatedDate  DATETIME2(3)      NOT NULL CONSTRAINT DF_Teams_CreatedDate DEFAULT (SYSUTCDATETIME()),
        ModifiedBy   NVARCHAR(100)     NULL,
        ModifiedDate DATETIME2(3)      NULL
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.Teams') AND name = N'UX_Teams_Code'
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_Teams_Code
        ON dbo.Teams (Code ASC);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.Teams') AND name = N'IX_Teams_TeamType_IsActive'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_Teams_TeamType_IsActive
        ON dbo.Teams (TeamType ASC, IsActive ASC, Name ASC, Id ASC)
        INCLUDE (Code, Email, LeaderUserId, Color);
END;

IF OBJECT_ID(N'dbo.TeamMembers', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TeamMembers (
        Id          INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_TeamMembers PRIMARY KEY CLUSTERED,
        TeamId      INT               NOT NULL CONSTRAINT FK_TeamMembers_Team FOREIGN KEY REFERENCES dbo.Teams(Id),
        UserId      INT               NOT NULL CONSTRAINT FK_TeamMembers_User FOREIGN KEY REFERENCES dbo.[User](id),
        RoleInTeam  NVARCHAR(50)      NOT NULL CONSTRAINT DF_TeamMembers_RoleInTeam DEFAULT (N'MEMBER'),
        IsActive    BIT               NOT NULL CONSTRAINT DF_TeamMembers_IsActive DEFAULT (1),
        JoinedDate  DATETIME2(3)      NOT NULL CONSTRAINT DF_TeamMembers_JoinedDate DEFAULT (SYSUTCDATETIME()),
        RemovedDate DATETIME2(3)      NULL
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.TeamMembers') AND name = N'UX_TeamMembers_Team_User'
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_TeamMembers_Team_User
        ON dbo.TeamMembers (TeamId ASC, UserId ASC);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.TeamMembers') AND name = N'IX_TeamMembers_User_IsActive'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_TeamMembers_User_IsActive
        ON dbo.TeamMembers (UserId ASC, IsActive ASC)
        INCLUDE (TeamId, RoleInTeam);
END;

IF OBJECT_ID(N'dbo.WorkAssignments', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WorkAssignments (
        Id              BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_WorkAssignments PRIMARY KEY CLUSTERED,
        EntityType      VARCHAR(20)          NOT NULL CONSTRAINT CK_WorkAssignments_EntityType CHECK (EntityType IN ('JOB_ORDER', 'SERVICE_ORDER')),
        EntityId        INT                  NOT NULL,
        AssigneeType    VARCHAR(16)          NOT NULL CONSTRAINT CK_WorkAssignments_AssigneeType CHECK (AssigneeType IN ('USER', 'TEAM')),
        UserId          INT                  NULL CONSTRAINT FK_WorkAssignments_User FOREIGN KEY REFERENCES dbo.[User](id),
        TeamId          INT                  NULL CONSTRAINT FK_WorkAssignments_Team FOREIGN KEY REFERENCES dbo.Teams(Id),
        IsPrimary       BIT                  NOT NULL CONSTRAINT DF_WorkAssignments_IsPrimary DEFAULT (0),
        IsActive        BIT                  NOT NULL CONSTRAINT DF_WorkAssignments_IsActive DEFAULT (1),
        AssignedBy      NVARCHAR(150)        NULL,
        AssignedAtUtc   DATETIME2(3)         NOT NULL CONSTRAINT DF_WorkAssignments_AssignedAtUtc DEFAULT (SYSUTCDATETIME()),
        UnassignedBy    NVARCHAR(150)        NULL,
        UnassignedAtUtc DATETIME2(3)         NULL,
        CONSTRAINT CK_WorkAssignments_Target CHECK (
            (AssigneeType = 'USER' AND UserId IS NOT NULL AND TeamId IS NULL) OR
            (AssigneeType = 'TEAM' AND TeamId IS NOT NULL AND UserId IS NULL)
        )
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.WorkAssignments') AND name = N'IX_WorkAssignments_Entity_Active'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_WorkAssignments_Entity_Active
        ON dbo.WorkAssignments (EntityType ASC, EntityId ASC, IsActive ASC)
        INCLUDE (AssigneeType, UserId, TeamId, IsPrimary, AssignedBy, AssignedAtUtc);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.WorkAssignments') AND name = N'IX_WorkAssignments_User_Active'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_WorkAssignments_User_Active
        ON dbo.WorkAssignments (UserId ASC, EntityType ASC, IsActive ASC)
        INCLUDE (EntityId, IsPrimary)
        WHERE UserId IS NOT NULL;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.WorkAssignments') AND name = N'IX_WorkAssignments_Team_Active'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_WorkAssignments_Team_Active
        ON dbo.WorkAssignments (TeamId ASC, EntityType ASC, IsActive ASC)
        INCLUDE (EntityId, IsPrimary)
        WHERE TeamId IS NOT NULL;
END;

IF COL_LENGTH(N'dbo.JobOrder', N'AssignedTeamId') IS NULL
BEGIN
    ALTER TABLE dbo.JobOrder ADD AssignedTeamId INT NULL;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.JobOrder') AND name = N'IX_JobOrder_AssignedTeamId'
)
BEGIN
    EXEC(N'
        CREATE NONCLUSTERED INDEX IX_JobOrder_AssignedTeamId
            ON dbo.JobOrder (AssignedTeamId ASC, Id DESC)
            WHERE AssignedTeamId IS NOT NULL;
    ');
END;

IF COL_LENGTH(N'dbo.ServiceOrders', N'AssignedTeamId') IS NULL
BEGIN
    ALTER TABLE dbo.ServiceOrders ADD AssignedTeamId INT NULL;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.ServiceOrders') AND name = N'IX_ServiceOrders_AssignedTeamId'
)
BEGIN
    EXEC(N'
        CREATE NONCLUSTERED INDEX IX_ServiceOrders_AssignedTeamId
            ON dbo.ServiceOrders (AssignedTeamId ASC, id DESC)
            WHERE AssignedTeamId IS NOT NULL;
    ');
END;

;WITH SeedTeams (Code, Name, TeamType, Email, Color, Description) AS (
    SELECT N'TEAM_TECH1',    N'Tech Team 1',     N'FIELD_TECH', N'tech1@switchfiber.ph',        N'#3B82F6', N'Field installation and repair team 1' UNION ALL
    SELECT N'TEAM_TECH2',    N'Tech Team 2',     N'FIELD_TECH', N'tech2@switchfiber.ph',        N'#10B981', N'Field installation and repair team 2' UNION ALL
    SELECT N'TEAM_TECH3',    N'Tech Team 3',     N'FIELD_TECH', N'tech3@switchfiber.ph',        N'#F59E0B', N'Field installation and repair team 3' UNION ALL
    SELECT N'TEAM_TECH4',    N'Tech Team 4',     N'FIELD_TECH', N'tech4.switchfiber@gmail.com', N'#EF4444', N'Field installation and repair team 4' UNION ALL
    SELECT N'TEAM_TECH5',    N'Tech Team 5',     N'FIELD_TECH', N'tech5@switchfiber.ph',        N'#8B5CF6', N'Field installation and repair team 5' UNION ALL
    SELECT N'TEAM_TECH6',    N'Tech Team 6',     N'FIELD_TECH', N'tech6@switchfiber.ph',        N'#EC4899', N'Field installation and repair team 6' UNION ALL
    SELECT N'TEAM_TECH7',    N'Tech Team 7',     N'FIELD_TECH', N'tech7@switchfiber.ph',        N'#06B6D4', N'Field installation and repair team 7' UNION ALL
    SELECT N'TEAM_TECH8',    N'Tech Team 8',     N'FIELD_TECH', N'tech8@switchfiber.ph',        N'#84CC16', N'Field installation and repair team 8' UNION ALL
    SELECT N'TEAM_DISPATCH', N'Office Dispatch', N'DISPATCH',   N'office@switchfiber.ph',       N'#64748B', N'Office dispatch queue'
)
INSERT INTO dbo.Teams (Code, Name, TeamType, Description, Email, Color, IsActive, CreatedBy)
SELECT s.Code, s.Name, s.TeamType, s.Description, s.Email, s.Color, 1, N'migration'
FROM SeedTeams s
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.Teams t WHERE t.Code = s.Code
);
