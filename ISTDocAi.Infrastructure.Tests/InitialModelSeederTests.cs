using System.Text.RegularExpressions;
using ISTDocAi.Infrastructure.Data.Interceptors;
using ISTDocAi.Infrastructure.Data.Seeders.DocAi;
using ISTDocAi.Infrastructure.Services.DocAi.Mapping;
using ISTDocAi.Infrastructure.Startup.DatabaseMigration.DocAi;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace ISTDocAi.Infrastructure.Tests.DocAi;

public sealed class InitialModelSeederTests
{
    // Volatile columns (times, row versions, identities) are left out.
    private const string Seeded = """
        SELECT (SELECT ModelId,DocumentTypeCode,ShippingLineCode,Kind,Version,Status,MinFieldConfidence,TestFieldAccuracy FROM dbo.ModelRegistry WHERE Status='Active' ORDER BY ModelId FOR JSON PATH,INCLUDE_NULL_VALUES) m,
         (SELECT ClassifierModelId,ClassName,TargetDocumentTypeCode,ShippingLineCode FROM dbo.ClassifierClasses WHERE ClassifierModelId='IST-Classifier-v8' ORDER BY ClassName FOR JSON PATH,INCLUDE_NULL_VALUES) c,
         (SELECT b.ModelId,p.ProfileCode,p.ProfileVersion,p.DocumentTypeCode,p.MappingShape,p.ContainersField,p.ContainerNumberField,p.SealNumberField,p.BillsOfLadingField,p.ChangeReference,
            CASE WHEN p.SealedAtUtc IS NULL THEN 0 ELSE 1 END Sealed,
            (SELECT f.MapKind,f.CanonicalKey,f.AzureName FROM dbo.MappingFields f WHERE f.ProfileId=p.ProfileId ORDER BY f.MapKind,f.CanonicalKey FOR JSON PATH) Fields
          FROM dbo.ModelMappingBindings b JOIN dbo.MappingProfiles p ON p.ProfileId=b.ProfileId WHERE b.ModelId IN ('bl-v4','manifest-v4') ORDER BY b.ModelId FOR JSON PATH) p
        FOR JSON PATH
        """;
    private const string Everything = """
        SELECT (SELECT * FROM dbo.ModelRegistry ORDER BY ModelId FOR JSON PATH,INCLUDE_NULL_VALUES) m,
         (SELECT * FROM dbo.ClassifierClasses ORDER BY ClassifierModelId,ClassName FOR JSON PATH) c,
         (SELECT * FROM dbo.ModelMappingBindings ORDER BY ModelId FOR JSON PATH) b,
         (SELECT * FROM dbo.MappingProfiles ORDER BY ProfileId FOR JSON PATH) p,
         (SELECT COUNT(*) FROM dbo.MappingFields) f
        FOR JSON PATH
        """;

    private static string UpgradeSql()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "ISTDocAi.sln"))) folder = folder.Parent;
        return File.ReadAllText(Path.Combine(folder!.FullName, "tools/sql/dev/ISTDocAi-DevModelUpgrade-2026-11-29.sql"));
    }

    private static Task<bool> Register(DisposableDatabase db) =>
        InitialModelSeeder.RegisterAsync(db.ConnectionString, 300, InitialModels.Load(), CancellationToken.None);

    private static async Task Migrate(DisposableDatabase db) =>
        await new DatabaseInitializer().InitializeAsync(new(), db.ConnectionString, _ => { }, CancellationToken.None);

    [Test]
    public void File_lists_extraction_models_before_the_classifier_and_meets_the_activation_gates()
    {
        var models = InitialModels.Load();
        Assert.That(models.Select(m => (m.ModelId, m.DocumentType, m.Kind, m.Version, m.MinFieldConfidence, m.TestFieldAccuracy)), Is.EqualTo(new[]
        {
            ("bl-v4", "BL", "extract", (short)4, .8m, .971m), ("manifest-v4", "MANIFEST", "extract", (short)4, .8m, .877m),
            ("IST-Classifier-v8", "AUTO", "classify", (short)4, .5m, 1m)
        }));
        Assert.That(models.All(m => m.TestFieldAccuracy >= (m.DocumentType == "BL" ? .95m : .6m)), Is.True);
        Assert.That(models[2].Classes, Is.EquivalentTo(new Dictionary<string, string?> { ["bill-of-lading"] = "BL", ["cargo-manifest"] = "MANIFEST", ["other"] = null }));
        Assert.That(models[2].Mapping, Is.Null);
        Assert.That(models.Take(2).Select(m => m.Mapping!.Rows.Count()), Is.EqualTo(new[] { 21, 29 }));
    }

    [TestCase("bl-v4")]
    [TestCase("manifest-v4")]
    public void Mapping_equals_the_reviewed_upgrade_script_and_the_service_can_read_it(string id)
    {
        var model = InitialModels.Load().Single(m => m.ModelId == id); var mapping = model.Mapping!;
        var sql = UpgradeSql().Split($"WHERE ModelId=''{id}'';")[1];
        var rows = Regex.Matches(sql.Split("INSERT @mappingRows VALUES ")[1].Split(';')[0], @"\(''(\w+)'',''(\w+)'',''([\w.-]+)''\)")
            .Select(m => new InitialField(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value));
        Assert.That(mapping.Rows, Is.EquivalentTo(rows));
        var reference = string.Concat(mapping.ChangeReference.Select(c => $"{(int)c & 255:X2}{c >> 8:X2}"));
        Assert.That(sql, Does.Contain($"VALUES(''{id}'',1,''{model.DocumentType}'',''{mapping.Shape}'',''{mapping.ContainersField}'',''{mapping.ContainerNumberField}'',''{mapping.SealNumberField}'',''{mapping.BillsOfLadingField}'',CONVERT(nvarchar(256),0x{reference})"));

        var (header, _) = SqlMappingProfileResolver.ReadProfile(mapping.Rows.Select(r => new SqlMappingProfileResolver.Row
        {
            ModelId = id, ExpectedDocumentTypeCode = model.DocumentType, DocumentTypeCode = model.DocumentType, MappingShape = mapping.Shape,
            ContainersField = mapping.ContainersField, ContainerNumberField = mapping.ContainerNumberField, SealNumberField = mapping.SealNumberField,
            BillsOfLadingField = mapping.BillsOfLadingField, MapKind = r.Kind, CanonicalKey = r.Key, AzureName = r.Azure
        }).ToArray());
        Assert.That(header.DocumentTypeCode, Is.EqualTo(model.DocumentType));
    }

    private sealed class EventLogger : ILogger<InitialModelSeeder>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        { Assert.That(exception, Is.Null); Lines.Add(logLevel + " " + formatter(state, null)); }
    }

    // No AppDbContext is registered: touching the database fails, which proves what each case does.
    [TestCase("false", "Information initial_models.disabled")]
    [TestCase(null, "Error initial_models.failed errorCode=INITIAL_MODELS_FAILED")]
    [TestCase("maybe", "Error initial_models.failed errorCode=INITIAL_MODELS_FAILED")]
    public async Task Disabled_never_touches_the_database_and_a_failure_never_stops_the_startup(string? enabled, string expected)
    {
        var logger = new EventLogger();
        await Seeder(enabled, logger).SeedAsync(Services(CancellationToken.None));
        Assert.That(logger.Lines, Is.EqualTo(new[] { expected }));
    }

    [Test]
    public void Cancelled_startup_is_not_reported_as_a_model_failure()
    {
        var logger = new EventLogger();
        Assert.That(async () => await Seeder(null, logger).SeedAsync(Services(new CancellationToken(true))), Throws.Exception);
        Assert.That(logger.Lines, Is.Empty);
    }
    private static InitialModelSeeder Seeder(string? enabled, EventLogger logger) => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { [InitialModelSeeder.EnabledKey] = enabled }).Build(), logger);
    private static ServiceProvider Services(CancellationToken token) =>
        new ServiceCollection().AddSingleton(new StartupCancellationInterceptor { Token = token }).BuildServiceProvider();

    [Test, Category("Sql")]
    public async Task First_start_registers_three_active_models_and_a_restart_changes_nothing()
    {
        SqlTestGuard.Require(); await using var db = new DisposableDatabase();
        using (var host = UnifiedInitializationTests.Host(db, true)) Assert.That(await UnifiedInitializationTests.Run(host), Is.True);
        Assert.That(await db.ScalarTarget("SELECT STRING_AGG(CONCAT(ModelId,':',DocumentTypeCode,':',Version,':',Status,':',IIF(ActivatedAtUtc IS NULL,'-','+')),' ') WITHIN GROUP(ORDER BY ModelId) FROM dbo.ModelRegistry", default),
            Is.EqualTo("bl-v4:BL:4:Active:+ IST-Classifier-v8:AUTO:4:Active:+ manifest-v4:MANIFEST:4:Active:+"));
        var before = await db.ScalarTarget(Everything, default);
        using (var restart = UnifiedInitializationTests.Host(db, true)) Assert.That(await UnifiedInitializationTests.Run(restart), Is.True);
        Assert.That(await db.ScalarTarget(Everything, default), Is.EqualTo(before));
    }

    [Test, Category("Sql")]
    public async Task Seeded_models_equal_the_reviewed_upgrade_of_a_development_database()
    {
        SqlTestGuard.Require(); await using var seeded = new DisposableDatabase(); await using var upgraded = new DisposableDatabase();
        await Migrate(seeded); await Migrate(upgraded);
        Assert.That(await Register(seeded), Is.True);
        await upgraded.Execute("""
            INSERT dbo.ModelRegistry(ModelId,DocumentTypeCode,Kind,Version,Status,TestFieldAccuracy,MinFieldConfidence) VALUES
            ('bl-v3','BL','extract',3,'Testing',0.959,0.8),('manifest-v3','MANIFEST','extract',3,'Testing',0.899,0.8),('IST-Classifier-v7','AUTO','classify',3,'Testing',0.94,0.5);
            INSERT dbo.ModelMappingBindings SELECT ProfileCode,ProfileId FROM dbo.MappingProfiles WHERE ProfileCode IN ('bl-v3','manifest-v3');
            UPDATE dbo.ModelRegistry SET Status='Active',ActivatedAtUtc=SYSUTCDATETIME();
            """, default);
        await upgraded.Execute(UpgradeSql(), default);
        Assert.That(await seeded.ScalarTarget(Seeded, default), Is.EqualTo(await upgraded.ScalarTarget(Seeded, default)));
    }

    [TestCase("'old','BL','extract',1,'Draft'")]
    [TestCase("'old','BL','extract',1,'Retired'")]
    [TestCase("'old','AUTO','classify',1,'Testing'")]
    [Category("Sql")]
    public async Task Any_registry_row_in_any_status_leaves_the_database_untouched(string row)
    {
        SqlTestGuard.Require(); await using var db = new DisposableDatabase(); await Migrate(db);
        await db.Execute($"INSERT dbo.ModelRegistry(ModelId,DocumentTypeCode,Kind,Version,Status) VALUES({row})", default);
        var before = await db.ScalarTarget(Everything, default);
        Assert.That(await Register(db), Is.False);
        using (var host = UnifiedInitializationTests.Host(db, true)) Assert.That(await UnifiedInitializationTests.Run(host), Is.True);
        Assert.That(await db.ScalarTarget(Everything, default), Is.EqualTo(before));
    }

    [Test, Category("Sql")]
    public async Task Conflicting_profile_rolls_everything_back_and_an_identical_one_is_reused()
    {
        SqlTestGuard.Require(); await using var db = new DisposableDatabase(); await Migrate(db);
        // manifest-v4 is registered second: bl-v4 must disappear with it.
        await db.Execute("INSERT dbo.MappingProfiles(ProfileCode,ProfileVersion,DocumentTypeCode,MappingShape,ContainersField,ContainerNumberField,SealNumberField,BillsOfLadingField,ChangeReference) VALUES('manifest-v4',1,'MANIFEST','ModelProfile','Containers','containerNumber','sealNumber','BillsOfLading','other text')", default);
        var before = await db.ScalarTarget(Everything, default);
        Assert.That(async () => await Register(db), Throws.TypeOf<DatabaseInitializationException>().With.Message.EqualTo("INITIAL_MODEL_PROFILE_CONFLICT"));
        Assert.That(await db.ScalarTarget(Everything, default), Is.EqualTo(before));
        using (var host = UnifiedInitializationTests.Host(db, true)) Assert.That(await UnifiedInitializationTests.Run(host), Is.True, "the service must still start");
        Assert.That(await db.ScalarTarget(Everything, default), Is.EqualTo(before));

        var manifest = InitialModels.Load().Single(m => m.ModelId == "manifest-v4").Mapping!;
        await db.Execute($"UPDATE dbo.MappingProfiles SET ChangeReference=N'{manifest.ChangeReference}' WHERE ProfileCode='manifest-v4'; " + string.Concat(manifest.Rows.Select(r =>
            $"INSERT dbo.MappingFields SELECT ProfileId,'{r.Kind}','{r.Key}','{r.Azure}' FROM dbo.MappingProfiles WHERE ProfileCode='manifest-v4'; ")), default);
        Assert.That(await Register(db), Is.True);
        Assert.That(await db.ScalarTarget("SELECT COUNT(*) FROM dbo.MappingProfiles WHERE ProfileCode='manifest-v4'", default), Is.EqualTo("1"));
    }

    [Test, Category("Sql")]
    public async Task Two_parallel_registrations_register_once()
    {
        SqlTestGuard.Require(); await using var db = new DisposableDatabase(); await Migrate(db);
        Assert.That(await Task.WhenAll(Register(db), Register(db)), Is.EquivalentTo(new[] { true, false }));
        Assert.That(await db.ScalarTarget("SELECT COUNT(*) FROM dbo.ModelRegistry", default), Is.EqualTo("3"));
    }
}
