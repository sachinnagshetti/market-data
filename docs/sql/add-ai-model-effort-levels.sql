BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261212131230_AddAiModelEffortLevels'
)
BEGIN
    CREATE TABLE [ai_model_effort_levels] (
        [id] bigint NOT NULL IDENTITY,
        [ai_model_id] bigint NOT NULL,
        [effort_code] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [display_name] nvarchar(128) NOT NULL,
        [sort_order] int NOT NULL,
        [is_default] bit NOT NULL DEFAULT CAST(0 AS bit),
        [is_current] bit NOT NULL DEFAULT CAST(1 AS bit),
        CONSTRAINT [PK_ai_model_effort_levels] PRIMARY KEY ([id]),
        CONSTRAINT [FK_ai_model_effort_levels_ai_models_ai_model_id] FOREIGN KEY ([ai_model_id]) REFERENCES [ai_models] ([id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261212131230_AddAiModelEffortLevels'
)
BEGIN
    EXEC(N'CREATE UNIQUE INDEX [ai_model_effort_levels_current_default_idx] ON [ai_model_effort_levels] ([ai_model_id]) WHERE [is_default] = 1 AND [is_current] = 1');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261212131230_AddAiModelEffortLevels'
)
BEGIN
    CREATE UNIQUE INDEX [ai_model_effort_levels_model_code_idx] ON [ai_model_effort_levels] ([ai_model_id], [effort_code]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261212131230_AddAiModelEffortLevels'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261212131230_AddAiModelEffortLevels', N'10.0.15');
END;

COMMIT;
GO

