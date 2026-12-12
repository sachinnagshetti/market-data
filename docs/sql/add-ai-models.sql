BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261212102810_AddAiModels'
)
BEGIN
    CREATE TABLE [ai_models] (
        [id] bigint NOT NULL IDENTITY,
        [provider] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [model_name] nvarchar(256) NOT NULL,
        [model_version] nvarchar(256) NULL,
        [model_id] nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [display_name] nvarchar(256) NOT NULL,
        [credential_profile_id] uniqueidentifier NOT NULL,
        [billing_route] varchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [raw_metadata_json] nvarchar(max) NOT NULL,
        [is_current] bit NOT NULL DEFAULT CAST(1 AS bit),
        [last_seen_at_utc] datetimeoffset(7) NOT NULL DEFAULT (TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')),
        CONSTRAINT [PK_ai_models] PRIMARY KEY ([id]),
        CONSTRAINT [CK_ai_models_billing_route] CHECK ([billing_route] IN ('chatgpt_allowance', 'api') AND DATALENGTH([billing_route]) = DATALENGTH(RTRIM([billing_route]))),
        CONSTRAINT [CK_ai_models_metadata_json] CHECK (ISJSON([raw_metadata_json], VALUE) = 1)
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261212102810_AddAiModels'
)
BEGIN
    CREATE UNIQUE INDEX [ai_models_scope_route_provider_model_idx] ON [ai_models] ([credential_profile_id], [billing_route], [provider], [model_id]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261212102810_AddAiModels'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261212102810_AddAiModels', N'10.0.15');
END;

COMMIT;
GO

