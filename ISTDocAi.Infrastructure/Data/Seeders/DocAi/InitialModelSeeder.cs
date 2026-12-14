using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using ISTDocAi.Infrastructure.Data.Interceptors;
using ISTDocAi.Infrastructure.Data.Sql.DocAi;
using ISTDocAi.Infrastructure.Startup.DatabaseMigration.DocAi;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ISTDocAi.Infrastructure.Data.Seeders.DocAi;

/// <summary>
/// Registers the current AI models when a database has no model at all, so a new server can extract at once.
/// It only writes names and field mappings; the models must already exist on the configured Azure resource.
/// Any registry row, in any status, makes it do nothing: later models are upgraded with OperatorTool.
/// </summary>
public sealed class InitialModelSeeder(IConfiguration configuration, ILogger<InitialModelSeeder> logger) : ISeeder
{
    public const string EnabledKey = "DocAi:InitialModels:Enabled";
    public int Order => SeederOrder.InitialModelSeeder;

    public async Task SeedAsync(IServiceProvider serviceProvider)
    {
        var ct = serviceProvider.GetRequiredService<StartupCancellationInterceptor>().Token;
        try
        {
            if (!configuration.GetValue(EnabledKey, true))
            {
                logger.LogInformation("{event}", "initial_models.disabled");
                return;
            }
            // The initializer already pointed this context at the migration connection.
            var database = serviceProvider.GetRequiredService<AppDbContext>().Database;
            var models = InitialModels.Load();
            if (await RegisterAsync(database.GetConnectionString()!, database.GetCommandTimeout(), models, ct))
                logger.LogInformation("{event} modelIds={modelIds}", "initial_models.registered", string.Join(",", models.Select(m => m.ModelId)));
            else
                logger.LogDebug("{event}", "initial_models.skipped");
        }
        // Missing models must not stop the service: ServerSetup check reports them. A cancelled startup still stops.
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogError("{event} errorCode={errorCode}", "initial_models.failed", error switch
            {
                DatabaseInitializationException known => known.Code,
                SqlException sql => "SQL_" + sql.Number,
                _ => "INITIAL_MODELS_FAILED"
            });
        }
    }

    /// <summary>All models or none. Returns false when the registry already has a row.</summary>
    internal static async Task<bool> RegisterAsync(string connectionString, int? commandTimeout, IReadOnlyList<InitialModel> models, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        CommandDefinition Command(string sql, object? values = null) => new(sql, values, transaction, commandTimeout, cancellationToken: ct);

        if (await connection.ExecuteScalarAsync<int?>(Command("SELECT TOP (1) 1 FROM dbo.ModelRegistry WITH (UPDLOCK, HOLDLOCK);")) is not null)
            return false;

        var activation = new SqlStatementCatalog()["S14"];
        foreach (var model in models)
        {
            await connection.ExecuteAsync(Command("""
                INSERT dbo.ModelRegistry(ModelId, DocumentTypeCode, ShippingLineCode, Kind, Version, Status, MinFieldConfidence, TestFieldAccuracy)
                VALUES(@ModelId, @DocumentType, NULL, @Kind, @Version, 'Testing', @MinFieldConfidence, @TestFieldAccuracy);
                """, model));
            if (model.Mapping is { } mapping)
                await connection.ExecuteAsync(Command("INSERT dbo.ModelMappingBindings(ModelId, ProfileId) VALUES(@ModelId, @profile);",
                    new { model.ModelId, profile = await ProfileAsync(connection, Command, model, mapping) }));
            if (model.Classes is { } classes)
                await connection.ExecuteAsync(Command("""
                    INSERT dbo.ClassifierClasses(ClassifierModelId, ClassName, TargetDocumentTypeCode, ShippingLineCode)
                    VALUES(@ModelId, @Key, @Value, NULL);
                    """, classes.Select(c => new { model.ModelId, c.Key, c.Value })));
            // The operator's own activation statement: it checks the binding, the class map and the class targets.
            await connection.ExecuteAsync(Command(activation, new { newModelId = model.ModelId, minimumAccuracy = model.TestFieldAccuracy }));
        }
        await transaction.CommitAsync(ct);
        return true;
    }

    // A profile is never overwritten. One that exists already (a removed test registration) must be identical.
    private static async Task<long> ProfileAsync(DbConnection connection, Func<string, object?, CommandDefinition> command, InitialModel model, InitialMapping mapping)
    {
        var header = new
        {
            model.ModelId, model.DocumentType, mapping.Shape, mapping.ContainersField, mapping.ContainerNumberField,
            mapping.SealNumberField, mapping.BillsOfLadingField, mapping.ChangeReference
        };
        var existing = await connection.ExecuteScalarAsync<long?>(command(
            "SELECT ProfileId FROM dbo.MappingProfiles WITH (UPDLOCK, HOLDLOCK) WHERE ProfileCode = @ModelId;", header));
        if (existing is not { } profile)
        {
            profile = await connection.ExecuteScalarAsync<long>(command("""
                INSERT dbo.MappingProfiles(ProfileCode, ProfileVersion, DocumentTypeCode, MappingShape, ContainersField,
                    ContainerNumberField, SealNumberField, BillsOfLadingField, ChangeReference)
                VALUES(@ModelId, 1, @DocumentType, @Shape, @ContainersField, @ContainerNumberField, @SealNumberField, @BillsOfLadingField, @ChangeReference);
                SELECT CONVERT(bigint, SCOPE_IDENTITY());
                """, header));
            await connection.ExecuteAsync(command(
                "INSERT dbo.MappingFields(ProfileId, MapKind, CanonicalKey, AzureName) VALUES(@profile, @Kind, @Key, @Azure);",
                mapping.Rows.Select(r => new { profile, r.Kind, r.Key, r.Azure })));
            return profile;
        }
        var same = await connection.ExecuteScalarAsync<int>(command("""
            SELECT COUNT(*) FROM dbo.MappingProfiles WHERE ProfileCode = @ModelId AND DocumentTypeCode = @DocumentType AND MappingShape = @Shape
              AND ContainersField = @ContainersField AND ContainerNumberField = @ContainerNumberField AND SealNumberField = @SealNumberField
              AND BillsOfLadingField = @BillsOfLadingField AND ChangeReference COLLATE Latin1_General_100_BIN2 = @ChangeReference;
            """, header)) == 1;
        var fields = await connection.QueryAsync<InitialField>(command(
            "SELECT MapKind AS Kind, CanonicalKey AS [Key], AzureName AS Azure FROM dbo.MappingFields WHERE ProfileId = @profile;", new { profile }));
        return same && fields.ToHashSet().SetEquals(mapping.Rows)
            ? profile
            : throw new DatabaseInitializationException("INITIAL_MODEL_PROFILE_CONFLICT");
    }
}

public sealed record InitialField(string Kind, string Key, string Azure);

public sealed record InitialMapping(string Shape, string ContainersField, string ContainerNumberField, string SealNumberField,
    string BillsOfLadingField, string ChangeReference, Dictionary<string, Dictionary<string, string>> Fields)
{
    [JsonIgnore]
    public IEnumerable<InitialField> Rows => Fields.SelectMany(kind => kind.Value.Select(f => new InitialField(kind.Key, f.Key, f.Value)));
}

/// <summary>An extraction model carries its field mapping; a classifier carries its classes (null target: rejected page).</summary>
public sealed record InitialModel(string ModelId, string DocumentType, string Kind, short Version, decimal MinFieldConfidence,
    decimal TestFieldAccuracy, InitialMapping? Mapping = null, Dictionary<string, string?>? Classes = null);

/// <summary>
/// The models of a new installation, from initial-models.json. To change them, edit that file only: extraction
/// models first, because a classifier can only point to registered document types.
/// </summary>
public static class InitialModels
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
    };

    public static IReadOnlyList<InitialModel> Load()
    {
        using var stream = typeof(InitialModels).Assembly.GetManifestResourceStream("DocAi.InitialModels.json")
            ?? throw new InvalidOperationException("The initial model file is missing.");
        return JsonSerializer.Deserialize<Dictionary<string, InitialModel[]>>(stream, Options)!["models"];
    }
}
