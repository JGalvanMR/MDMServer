/*
  MDM - Alta de login, usuario y esquema en la base de datos.
  Idempotente: se puede ejecutar varias veces. NO borra ni modifica datos existentes.

  Ejecutar con un usuario administrador (sysadmin) UNA vez, desde sqlcmd:

    $env:MDM_APP_PASSWORD = '<contraseña nueva, no la pegues en el chat ni en archivos>'
    sqlcmd -S tcp:189.206.160.206,2352 -U <admin> -P <pass_admin> -i 01_mdm_setup.sql -v DbName=db_arti

  La contraseña se lee de la variable de entorno MDM_APP_PASSWORD (sqlcmd la expande como $(MDM_APP_PASSWORD)),
  asi no queda en el archivo ni en la linea de comandos. Evita comillas simples (') en la contraseña.

  Si db_arti es una base compartida: el script solo crea objetos con estos nombres
  (Devices, Commands, DeviceTelemetry, DeviceLogs, Geofences, GeofenceEvents y sp_*).
  Si alguno ya existe con otra forma, se omite su CREATE; revisa antes la seccion "PRECHECK".
*/
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;   -- requerido por los indices filtrados (sqlcmd lo trae OFF por defecto; tambien sirve ejecutar con -I)
GO

/* ───────────────────────── 1. LOGIN (nivel servidor) ───────────────────────── */
USE [master];
GO
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'mdm_app')
BEGIN
    CREATE LOGIN [mdm_app] WITH PASSWORD = N'$(MDM_APP_PASSWORD)',
        DEFAULT_DATABASE = [$(DbName)], CHECK_EXPIRATION = OFF, CHECK_POLICY = ON;
    PRINT 'Login mdm_app creado.';
END
ELSE
BEGIN
    ALTER LOGIN [mdm_app] WITH PASSWORD = N'$(MDM_APP_PASSWORD)', DEFAULT_DATABASE = [$(DbName)];
    ALTER LOGIN [mdm_app] ENABLE;
    PRINT 'Login mdm_app ya existia: contraseña restablecida y habilitado.';
END
GO

/* ───────────────────────── 2. USUARIO EN LA BD ───────────────────────── */
USE [$(DbName)];
GO
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'mdm_app')
    CREATE USER [mdm_app] FOR LOGIN [mdm_app] WITH DEFAULT_SCHEMA = [dbo];
ELSE
    ALTER USER [mdm_app] WITH LOGIN = [mdm_app];   -- re-enlaza un usuario huerfano
GO

/* ───────────────────────── PRECHECK (informativo) ───────────────────────── */
SELECT name AS ObjetoYaExistente, type_desc
FROM sys.objects
WHERE schema_id = SCHEMA_ID('dbo')
  AND name IN ('Devices','Commands','DeviceTelemetry','DeviceLogs','Geofences','GeofenceEvents',
               'sp_UpsertDevice','sp_GetAndMarkPendingCommands','sp_GetTelemetryHistory',
               'sp_GetLatestTelemetry','sp_CheckGeofenceStatus','sp_GetLastGeofenceEvent',
               'sp_ExpireOldCommands','sp_GetStats');
GO

/* ───────────────────────── 3. TABLAS ───────────────────────── */
IF OBJECT_ID('dbo.Devices','U') IS NULL
BEGIN
    CREATE TABLE dbo.Devices (
        Id                  INT IDENTITY(1,1) CONSTRAINT PK_Devices PRIMARY KEY,
        DeviceId            NVARCHAR(100) NOT NULL CONSTRAINT UQ_Devices_DeviceId UNIQUE,
        DeviceName          NVARCHAR(200) NULL,
        Model               NVARCHAR(200) NULL,
        Manufacturer        NVARCHAR(200) NULL,
        AndroidVersion      NVARCHAR(50)  NULL,
        ApiLevel            INT           NULL,
        Token               NVARCHAR(200) NOT NULL,
        TokenCreatedAt      DATETIME2(3)  NOT NULL CONSTRAINT DF_Devices_TokenCreatedAt DEFAULT SYSUTCDATETIME(),
        IsActive            BIT           NOT NULL CONSTRAINT DF_Devices_IsActive DEFAULT 1,
        LastSeen            DATETIME2(3)  NULL,
        RegisteredAt        DATETIME2(3)  NOT NULL CONSTRAINT DF_Devices_RegisteredAt DEFAULT SYSUTCDATETIME(),
        UpdatedAt           DATETIME2(3)  NOT NULL CONSTRAINT DF_Devices_UpdatedAt DEFAULT SYSUTCDATETIME(),
        KioskModeEnabled    BIT           NOT NULL CONSTRAINT DF_Devices_Kiosk DEFAULT 0,
        CameraDisabled      BIT           NOT NULL CONSTRAINT DF_Devices_Camera DEFAULT 0,
        BatteryLevel        INT           NULL,
        StorageAvailableMB  BIGINT        NULL,
        TotalStorageMB      BIGINT        NULL,
        IpAddress           NVARCHAR(64)  NULL,
        PollCount           BIGINT        NOT NULL CONSTRAINT DF_Devices_PollCount DEFAULT 0,
        Notes               NVARCHAR(MAX) NULL
    );
    CREATE UNIQUE INDEX UX_Devices_Token ON dbo.Devices(Token);
    PRINT 'Tabla Devices creada.';
END
GO

IF OBJECT_ID('dbo.Commands','U') IS NULL
BEGIN
    CREATE TABLE dbo.Commands (
        Id           INT IDENTITY(1,1) CONSTRAINT PK_Commands PRIMARY KEY,
        DeviceId     NVARCHAR(100) NOT NULL,
        CommandType  NVARCHAR(50)  NOT NULL,
        Parameters   NVARCHAR(MAX) NULL,
        Status       NVARCHAR(20)  NOT NULL CONSTRAINT DF_Commands_Status DEFAULT 'Pending',
        Priority     INT           NOT NULL CONSTRAINT DF_Commands_Priority DEFAULT 5,
        CreatedAt    DATETIME2(3)  NOT NULL CONSTRAINT DF_Commands_CreatedAt DEFAULT SYSUTCDATETIME(),
        UpdatedAt    DATETIME2(3)  NOT NULL CONSTRAINT DF_Commands_UpdatedAt DEFAULT SYSUTCDATETIME(),
        SentAt       DATETIME2(3)  NULL,
        ExecutedAt   DATETIME2(3)  NULL,
        ExpiresAt    DATETIME2(3)  NULL,
        Result       NVARCHAR(MAX) NULL,
        ErrorMessage NVARCHAR(MAX) NULL,
        CreatedByIp  NVARCHAR(64)  NULL,
        RetryCount   INT           NOT NULL CONSTRAINT DF_Commands_RetryCount DEFAULT 0,
        CONSTRAINT CK_Commands_Status CHECK (Status IN ('Pending','Sent','Executing','Executed','Failed','Cancelled','Expired')),
        CONSTRAINT FK_Commands_Devices FOREIGN KEY (DeviceId) REFERENCES dbo.Devices(DeviceId)
    );
    CREATE INDEX IX_Commands_Device_Status ON dbo.Commands(DeviceId, Status, Priority, CreatedAt);
    CREATE INDEX IX_Commands_Expires ON dbo.Commands(ExpiresAt) WHERE ExpiresAt IS NOT NULL;
    PRINT 'Tabla Commands creada.';
END
GO

IF OBJECT_ID('dbo.DeviceTelemetry','U') IS NULL
BEGIN
    CREATE TABLE dbo.DeviceTelemetry (
        Id                  BIGINT IDENTITY(1,1) CONSTRAINT PK_DeviceTelemetry PRIMARY KEY,
        DeviceId            NVARCHAR(100) NOT NULL,
        BatteryLevel        INT           NULL,
        BatteryCharging     BIT           NOT NULL CONSTRAINT DF_Tel_Charging DEFAULT 0,
        StorageAvailableMB  BIGINT        NULL,
        TotalStorageMB      BIGINT        NULL,
        Latitude            FLOAT         NULL,
        Longitude           FLOAT         NULL,
        LocationAccuracy    REAL          NULL,
        LocationAgeSeconds  BIGINT        NULL,
        ConnectionType      NVARCHAR(30)  NULL,
        Ssid                NVARCHAR(100) NULL,
        SignalStrength      INT           NULL,
        IpAddress           NVARCHAR(64)  NULL,
        KioskModeEnabled    BIT           NOT NULL CONSTRAINT DF_Tel_Kiosk DEFAULT 0,
        CameraDisabled      BIT           NOT NULL CONSTRAINT DF_Tel_Camera DEFAULT 0,
        ScreenOn            BIT           NOT NULL CONSTRAINT DF_Tel_Screen DEFAULT 0,
        UptimeHours         BIGINT        NOT NULL CONSTRAINT DF_Tel_Uptime DEFAULT 0,
        RamUsedMB           BIGINT        NULL,
        CpuTemp             REAL          NULL,
        RecordedAt          DATETIME2(3)  NOT NULL CONSTRAINT DF_Tel_RecordedAt DEFAULT SYSUTCDATETIME()
    );
    CREATE INDEX IX_Telemetry_Device_Time ON dbo.DeviceTelemetry(DeviceId, RecordedAt DESC);
    PRINT 'Tabla DeviceTelemetry creada.';
END
GO

IF OBJECT_ID('dbo.DeviceLogs','U') IS NULL
BEGIN
    CREATE TABLE dbo.DeviceLogs (
        Id        INT IDENTITY(1,1) CONSTRAINT PK_DeviceLogs PRIMARY KEY,
        DeviceId  NVARCHAR(100) NOT NULL,
        Level     NVARCHAR(20)  NOT NULL CONSTRAINT DF_Logs_Level DEFAULT 'INFO',
        Category  NVARCHAR(50)  NULL,
        Message   NVARCHAR(MAX) NULL,
        Metadata  NVARCHAR(MAX) NULL,
        CreatedAt DATETIME2(3)  NOT NULL CONSTRAINT DF_Logs_CreatedAt DEFAULT SYSUTCDATETIME()
    );
    CREATE INDEX IX_Logs_Device_Time ON dbo.DeviceLogs(DeviceId, CreatedAt DESC) INCLUDE (Category);
    PRINT 'Tabla DeviceLogs creada.';
END
GO

IF OBJECT_ID('dbo.Geofences','U') IS NULL
BEGIN
    CREATE TABLE dbo.Geofences (
        Id           INT IDENTITY(1,1) CONSTRAINT PK_Geofences PRIMARY KEY,
        DeviceId     NVARCHAR(100) NOT NULL,
        Name         NVARCHAR(200) NOT NULL,
        Latitude     DECIMAL(9,6)  NOT NULL,
        Longitude    DECIMAL(9,6)  NOT NULL,
        RadiusMeters INT           NOT NULL CONSTRAINT DF_Geo_Radius DEFAULT 100,
        IsEntry      BIT           NOT NULL CONSTRAINT DF_Geo_IsEntry DEFAULT 1,
        IsExit       BIT           NOT NULL CONSTRAINT DF_Geo_IsExit DEFAULT 0,
        IsActive     BIT           NOT NULL CONSTRAINT DF_Geo_IsActive DEFAULT 1,
        CreatedAt    DATETIME2(3)  NOT NULL CONSTRAINT DF_Geo_CreatedAt DEFAULT SYSUTCDATETIME(),
        UpdatedAt    DATETIME2(3)  NOT NULL CONSTRAINT DF_Geo_UpdatedAt DEFAULT SYSUTCDATETIME()
    );
    CREATE INDEX IX_Geofences_Device ON dbo.Geofences(DeviceId, IsActive);
    PRINT 'Tabla Geofences creada.';
END
GO

IF OBJECT_ID('dbo.GeofenceEvents','U') IS NULL
BEGIN
    CREATE TABLE dbo.GeofenceEvents (
        Id             INT IDENTITY(1,1) CONSTRAINT PK_GeofenceEvents PRIMARY KEY,
        GeofenceId     INT           NOT NULL
            CONSTRAINT FK_GeoEvents_Geofences REFERENCES dbo.Geofences(Id) ON DELETE CASCADE,
        DeviceId       NVARCHAR(100) NOT NULL,
        EventType      NVARCHAR(10)  NOT NULL CONSTRAINT CK_GeoEvents_Type CHECK (EventType IN ('ENTER','EXIT')),
        Latitude       DECIMAL(9,6)  NOT NULL,
        Longitude      DECIMAL(9,6)  NOT NULL,
        AccuracyMeters FLOAT         NULL,
        RecordedAt     DATETIME2(3)  NOT NULL CONSTRAINT DF_GeoEvents_RecordedAt DEFAULT SYSUTCDATETIME()
    );
    CREATE INDEX IX_GeoEvents_Device_Time ON dbo.GeofenceEvents(DeviceId, RecordedAt DESC);
    CREATE INDEX IX_GeoEvents_Geofence_Device ON dbo.GeofenceEvents(GeofenceId, DeviceId, RecordedAt DESC);
    PRINT 'Tabla GeofenceEvents creada.';
END
GO

/* ───────────────────────── 4. PROCEDIMIENTOS ALMACENADOS ───────────────────────── */

-- Registro / re-registro. Devuelve (DeviceId, Token, IsNew).
-- Nota: si el dispositivo existe se devuelve su token actual (comportamiento original del servidor;
-- es el hallazgo critico #2 de la revision y se corrige en la capa de aplicacion, no aqui).
-- Un dispositivo desactivado NO se reactiva.
CREATE OR ALTER PROCEDURE dbo.sp_UpsertDevice
    @DeviceId       NVARCHAR(100),
    @DeviceName     NVARCHAR(200) = NULL,
    @Model          NVARCHAR(200) = NULL,
    @Manufacturer   NVARCHAR(200) = NULL,
    @AndroidVersion NVARCHAR(50)  = NULL,
    @ApiLevel       INT           = NULL,
    @Token          NVARCHAR(200),
    @IpAddress      NVARCHAR(64)  = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    DECLARE @IsNew BIT = 0;

    BEGIN TRAN;
    IF EXISTS (SELECT 1 FROM dbo.Devices WITH (UPDLOCK, HOLDLOCK) WHERE DeviceId = @DeviceId)
    BEGIN
        UPDATE dbo.Devices SET
            DeviceName     = COALESCE(@DeviceName, DeviceName),
            Model          = COALESCE(@Model, Model),
            Manufacturer   = COALESCE(@Manufacturer, Manufacturer),
            AndroidVersion = COALESCE(@AndroidVersion, AndroidVersion),
            ApiLevel       = COALESCE(@ApiLevel, ApiLevel),
            IpAddress      = COALESCE(@IpAddress, IpAddress),
            UpdatedAt      = SYSUTCDATETIME()
        WHERE DeviceId = @DeviceId;
    END
    ELSE
    BEGIN
        INSERT INTO dbo.Devices (DeviceId, DeviceName, Model, Manufacturer, AndroidVersion, ApiLevel,
                                 Token, IpAddress)
        VALUES (@DeviceId, @DeviceName, @Model, @Manufacturer, @AndroidVersion, @ApiLevel,
                @Token, @IpAddress);
        SET @IsNew = 1;
    END
    COMMIT;

    SELECT DeviceId, Token, CAST(@IsNew AS BIT) AS IsNew
    FROM dbo.Devices WHERE DeviceId = @DeviceId;
END
GO

-- Toma atomicamente los comandos Pending vigentes y los marca como Sent. Prioridad 1 = mas urgente.
CREATE OR ALTER PROCEDURE dbo.sp_GetAndMarkPendingCommands
    @DeviceId    NVARCHAR(100),
    @MaxCommands INT = 10
AS
BEGIN
    SET NOCOUNT ON;
    ;WITH cte AS (
        SELECT TOP (@MaxCommands) *
        FROM dbo.Commands WITH (ROWLOCK, UPDLOCK, READPAST)
        WHERE DeviceId = @DeviceId
          AND Status = 'Pending'
          AND (ExpiresAt IS NULL OR ExpiresAt > SYSUTCDATETIME())
        ORDER BY Priority ASC, CreatedAt ASC
    )
    UPDATE cte SET Status = 'Sent', SentAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME()
    OUTPUT inserted.Id, inserted.DeviceId, inserted.CommandType, inserted.Parameters, inserted.Status,
           inserted.Priority, inserted.CreatedAt, inserted.UpdatedAt, inserted.SentAt, inserted.ExecutedAt,
           inserted.ExpiresAt, inserted.Result, inserted.ErrorMessage, inserted.CreatedByIp, inserted.RetryCount;
END
GO

CREATE OR ALTER PROCEDURE dbo.sp_GetTelemetryHistory
    @DeviceId  NVARCHAR(100),
    @HoursBack INT = 24,
    @MaxRows   INT = 200
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (@MaxRows) *
    FROM dbo.DeviceTelemetry
    WHERE DeviceId = @DeviceId
      AND RecordedAt >= DATEADD(HOUR, -@HoursBack, SYSUTCDATETIME())
    ORDER BY RecordedAt DESC;
END
GO

CREATE OR ALTER PROCEDURE dbo.sp_GetLatestTelemetry
    @DeviceId NVARCHAR(100)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (1) * FROM dbo.DeviceTelemetry
    WHERE DeviceId = @DeviceId
    ORDER BY RecordedAt DESC;
END
GO

-- Distancia Haversine (metros) a cada geocerca activa del dispositivo.
CREATE OR ALTER PROCEDURE dbo.sp_CheckGeofenceStatus
    @DeviceId       NVARCHAR(100),
    @Latitude       FLOAT,
    @Longitude      FLOAT,
    @AccuracyMeters FLOAT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    ;WITH d AS (
        SELECT g.Id, g.Name, g.RadiusMeters, g.IsEntry, g.IsExit,
               2 * 6371000.0 * ASIN(SQRT(
                   POWER(SIN(RADIANS(@Latitude - CAST(g.Latitude AS FLOAT)) / 2), 2) +
                   COS(RADIANS(CAST(g.Latitude AS FLOAT))) * COS(RADIANS(@Latitude)) *
                   POWER(SIN(RADIANS(@Longitude - CAST(g.Longitude AS FLOAT)) / 2), 2)
               )) AS DistanceMeters
        FROM dbo.Geofences g
        WHERE g.DeviceId = @DeviceId AND g.IsActive = 1
    )
    SELECT Id AS GeofenceId, Name, DistanceMeters,
           CAST(CASE WHEN DistanceMeters <= RadiusMeters THEN 1 ELSE 0 END AS BIT) AS IsInside,
           IsEntry, IsExit
    FROM d;
END
GO

CREATE OR ALTER PROCEDURE dbo.sp_GetLastGeofenceEvent
    @GeofenceId INT,
    @DeviceId   NVARCHAR(100)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (1) EventType
    FROM dbo.GeofenceEvents
    WHERE GeofenceId = @GeofenceId AND DeviceId = @DeviceId
    ORDER BY RecordedAt DESC, Id DESC;
END
GO

-- Marca como Expired los comandos vencidos. Devuelve cuantos.
CREATE OR ALTER PROCEDURE dbo.sp_ExpireOldCommands
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @n INT;
    UPDATE dbo.Commands
    SET Status = 'Expired', UpdatedAt = SYSUTCDATETIME(),
        ErrorMessage = COALESCE(ErrorMessage, 'Comando expirado')
    WHERE Status IN ('Pending','Sent') AND ExpiresAt IS NOT NULL AND ExpiresAt < SYSUTCDATETIME();
    SET @n = @@ROWCOUNT;
    SELECT @n AS Expired;
END
GO

CREATE OR ALTER PROCEDURE dbo.sp_GetStats
AS
BEGIN
    SET NOCOUNT ON;
    SELECT
        (SELECT COUNT(*) FROM dbo.Devices WHERE IsActive = 1)                                   AS TotalDevices,
        (SELECT COUNT(*) FROM dbo.Devices WHERE IsActive = 1
            AND LastSeen >= DATEADD(MINUTE, -2, SYSUTCDATETIME()))                              AS OnlineDevices,
        (SELECT COUNT(*) FROM dbo.Commands WHERE Status = 'Pending')                            AS PendingCommands,
        (SELECT COUNT(*) FROM dbo.Commands WHERE Status = 'Executed'
            AND ExecutedAt >= DATEADD(HOUR, -24, SYSUTCDATETIME()))                             AS ExecutedLast24h,
        (SELECT COUNT(*) FROM dbo.Commands WHERE Status = 'Failed'
            AND ExecutedAt >= DATEADD(HOUR, -24, SYSUTCDATETIME()))                             AS FailedLast24h,
        CAST(COALESCE((SELECT AVG(CAST(BatteryLevel AS FLOAT)) FROM dbo.Devices
                       WHERE IsActive = 1 AND BatteryLevel IS NOT NULL), 0) AS FLOAT)           AS AverageBatteryLevel,
        SYSUTCDATETIME()                                                                        AS ServerTime;
END
GO

/* ───────────────────────── 5. PERMISOS MINIMOS (sin db_owner / db_datareader) ───────────────────────── */
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.Devices         TO [mdm_app];
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.Commands        TO [mdm_app];
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.DeviceTelemetry TO [mdm_app];
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.DeviceLogs      TO [mdm_app];
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.Geofences       TO [mdm_app];
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.GeofenceEvents  TO [mdm_app];
GRANT EXECUTE ON dbo.sp_UpsertDevice               TO [mdm_app];
GRANT EXECUTE ON dbo.sp_GetAndMarkPendingCommands  TO [mdm_app];
GRANT EXECUTE ON dbo.sp_GetTelemetryHistory        TO [mdm_app];
GRANT EXECUTE ON dbo.sp_GetLatestTelemetry         TO [mdm_app];
GRANT EXECUTE ON dbo.sp_CheckGeofenceStatus        TO [mdm_app];
GRANT EXECUTE ON dbo.sp_GetLastGeofenceEvent       TO [mdm_app];
GRANT EXECUTE ON dbo.sp_ExpireOldCommands          TO [mdm_app];
GRANT EXECUTE ON dbo.sp_GetStats                   TO [mdm_app];
GO

PRINT 'MDM setup completado.';
GO
