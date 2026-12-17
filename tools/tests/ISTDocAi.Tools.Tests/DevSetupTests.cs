using NUnit.Framework;
using ISTDocAi.DevSetup;
using ISTDocAi.Provisioning;
using ISTDocAi.Infrastructure.Data.DocAi;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using System.Security.Cryptography;

namespace ISTDocAi.Tools.Tests;

public sealed class DevSetupPureTests
{
    [TestCase("--unknown")][TestCase("--repo")][TestCase("--yes --yes")]
    public void Invalid_options_are_refused(string input) => Assert.Throws<CliRefusal>(()=>SetupOptions.Parse(input.Split(' ')));
    [Test]
    public void Help_describes_main_options_and_advanced_overrides()
    {
        Assert.That(SetupOptions.Parse(["--help"]).Help,Is.True);
        Assert.That(DevSetupRunner.Help,Does.Contain("--rotate").And.Contain("Advanced"));
    }
    [TestCase("44324",44324)][TestCase("44500",44500)][TestCase("",44324)][TestCase("99999",44324)]
    public void Kit_port_is_read_without_modifying_xml(string text,int expected) =>
        Assert.That(DevSetupRunner.KitPort($"<Project><IISExpressSSLPort>{text}</IISExpressSSLPort></Project>"),Is.EqualTo(expected));
    [Test]
    public void Merge_preserves_other_configuration()
    {
        var json=JsonNode.Parse("{\"Other\":42,\"DocAi\":{\"Keep\":true}}")!.AsObject();
        DevSetupRunner.Merge(json,["DocAi","Identity"],new JsonObject { ["Mode"]="ClientCertificate" });
        Assert.That(json["Other"]!.GetValue<int>(),Is.EqualTo(42));
        Assert.That(json["DocAi"]!["Keep"]!.GetValue<bool>(),Is.True);
    }
    [Test]
    public void Embedded_kit_settings_preserve_agreed_bytes()
    {
        using var stream=DevSetupRunner.KitSettings();
        using var bytes=new MemoryStream(); stream.CopyTo(bytes);
        var source=Path.Combine(RepositoryPaths.ToolsRoot,"src","ISTDocAi.DevSetup","KitSettings.xml");
        Assert.That(bytes.ToArray(),Is.EqualTo(File.ReadAllBytes(source)));
        Assert.That(DevSetupRunner.KitPort(Encoding.UTF8.GetString(bytes.ToArray()).TrimStart('\uFEFF')),Is.EqualTo(44324));
    }
    [Test]
    public void Seed_passes_values_as_parameters_and_contains_no_raw_key()
    {
        using var connection=new SqlConnection();
        using var command=DevSetupRunner.SeedCommand(connection,new string('A',64),"webhook-test","https://localhost:44324/api/DocAi/Webhook",false);
        Assert.That(command.Parameters.Count,Is.EqualTo(4));
        Assert.That(command.CommandText,Does.Not.Contain(new string('A',64)).And.Not.Contain("webhook-test"));
    }
}

[Category("Sql")]
[NonParallelizable]
public sealed class DevSetupSqlTests : GuardedToolTests
{
    private string root="", master="", service="", company="", folder="";
    private string[] databases=[];
    [SetUp]
    public async Task Create()
    {
        root=RepositoryPaths.ISTDocAiRoot;
        // Under %TEMP%: the user owns the parent, so non-elevated test runs can replace files whose
        // private ACL grants the user Read only (real DevSetup runs elevated through its manifest).
        folder=Path.Combine(Path.GetTempPath(),"DevSetupTest_"+Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        var builder=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("DOCAI_TEST_SQL"));
        // Refuse accidental execution on another server or with SQL credentials.
        Assert.That(builder.DataSource,Is.EqualTo("localhost\\MSSQLSERVER01").IgnoreCase);
        Assert.That(builder.IntegratedSecurity,Is.True);
        builder.InitialCatalog="master"; master=builder.ConnectionString;
        databases=["DevSetupTest_"+Guid.NewGuid().ToString("N"),"DevSetupTest_"+Guid.NewGuid().ToString("N")];
        foreach(var name in databases) await Execute(master,$"CREATE DATABASE [{name}]");
        builder.InitialCatalog=databases[0]; service=builder.ConnectionString;
        builder.InitialCatalog=databases[1]; company=builder.ConnectionString;
        using var db=new DocAiDbContext(new DbContextOptionsBuilder<DocAiDbContext>().UseSqlServer(service,sql=>sql.CommandTimeout(300)).Options);
        await db.Database.MigrateAsync();
        // The kit tables the AI document install script requires (see tools/sql/kit/CreateAIDocumentTables.sql).
        await Execute(company,"CREATE TABLE dbo.Customers(ID int PRIMARY KEY); CREATE TABLE dbo.Ports(ID int PRIMARY KEY); CREATE TABLE dbo.ContainerTypes(ID int PRIMARY KEY); CREATE TABLE dbo.Users(ID int PRIMARY KEY); CREATE TABLE dbo.Operations(ID bigint PRIMARY KEY,MasterOperationID bigint NULL,BLType int NULL,HouseNumber nvarchar(50) NULL); CREATE TABLE dbo.Defaults(ID int PRIMARY KEY,CompanyName nvarchar(200),UnEditableCompanyName nvarchar(200)); INSERT dbo.Defaults VALUES(1,N'Disposable company',N'UNF');");
    }
    [TearDown]
    public async Task Cleanup()
    {
        try
        {
            SqlConnection.ClearAllPools();
            foreach(var name in databases)
            {
                if(!System.Text.RegularExpressions.Regex.IsMatch(name,"\\ADevSetupTest_[a-f0-9]{32}\\z")) throw new InvalidOperationException();
                await Execute(master,$"IF DB_ID(N'{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END");
            }
        }
        finally
        {
            if(folder.Length>0&&Path.GetFullPath(folder).StartsWith(Path.Combine(Path.GetTempPath(),"DevSetupTest_"),StringComparison.OrdinalIgnoreCase)) Directory.Delete(folder,true);
        }
    }
    private static async Task Execute(string cs,string sql)
    { using var c=new SqlConnection(cs); await c.OpenAsync(); using var cmd=new SqlCommand(sql,c){CommandTimeout=300}; await cmd.ExecuteNonQueryAsync(); }
    [Test]
    public async Task Kit_tables_replay_and_accept_cancelled_status()
    {
        var sql = KitDatabase.Sql("FWD", "UNF");
        await Execute(company, sql);
        await Execute(company, sql);
        await Execute(company, "INSERT dbo.AIDocumentExtractions(ID, ExtractionStatus, RequestedDocumentTypeCode, StoredFileName, OriginalFileName, FileSha256) VALUES(NEWID(), 'Cancelled', 'AUTO', 'fixture.pdf', N'fixture.pdf', CONVERT(binary(32), 1));");
        await Execute(company, sql);
        using var c = new SqlConnection(company); await c.OpenAsync();
        using var cmd = new SqlCommand("""
            SELECT COUNT(*) FROM dbo.AIDocumentExtractions WHERE ExtractionStatus = 'Cancelled';
            SELECT COUNT(*) FROM sys.check_constraints WHERE name = 'CK_AIDocumentExtractions_ExtractionStatus' AND is_disabled = 0 AND is_not_trusted = 0;
            SELECT OBJECT_ID(N'dbo.ContainerTypeAliases', N'U'),
                INDEXPROPERTY(OBJECT_ID(N'dbo.ContainerTypeAliases'), N'UX_ContainerTypeAliases_Type_Hash', 'IndexID'),
                INDEXPROPERTY(OBJECT_ID(N'dbo.ContainerTypeAliases'), N'IX_ContainerTypeAliases_Hash_Active', 'IndexID');
            """, c);
        using var reader = await cmd.ExecuteReaderAsync();
        Assert.That(await reader.ReadAsync(), Is.True); Assert.That(reader.GetInt32(0), Is.EqualTo(1));
        Assert.That(await reader.NextResultAsync(), Is.True); Assert.That(await reader.ReadAsync(), Is.True);
        Assert.That(reader.GetInt32(0), Is.EqualTo(1));
        Assert.That(await reader.NextResultAsync(), Is.True); Assert.That(await reader.ReadAsync(), Is.True);
        Assert.That(reader.IsDBNull(0), Is.False, "ContainerTypeAliases table");
        Assert.That(reader.IsDBNull(1), Is.False, "UX_ContainerTypeAliases_Type_Hash index");
        Assert.That(reader.IsDBNull(2), Is.False, "IX_ContainerTypeAliases_Hash_Active index");
    }
    [Test]
    public async Task Kit_tables_refuse_old_singular_table_without_changes()
    {
        await Execute(company, "CREATE TABLE dbo.AIDocumentExtraction(ID uniqueidentifier NOT NULL PRIMARY KEY);");
        var error = Assert.ThrowsAsync<SqlException>(() => Execute(company, KitDatabase.Sql("FWD", "UNF")))!;
        Assert.That(error.Number, Is.EqualTo(50003));
        Assert.That(error.Message, Does.StartWith("dbo.AIDocumentExtraction (the old singular table) exists."));
        using var c = new SqlConnection(company); await c.OpenAsync();
        using var cmd = new SqlCommand("SELECT COUNT(*) FROM sys.objects WHERE name IN ('DocAiIdentity','AIDocumentExtractions','AIDocumentBills','CustomerAliases','PortAliases','ContainerTypeAliases');", c);
        Assert.That((int)(await cmd.ExecuteScalarAsync())!, Is.EqualTo(0));
    }

    [Test]
    public async Task Kit_tables_refuse_missing_container_types_without_changes()
    {
        await Execute(company, "DROP TABLE dbo.ContainerTypes;");
        var error = Assert.ThrowsAsync<SqlException>(() => Execute(company, KitDatabase.Sql("FWD", "UNF")))!;
        Assert.That(error.Number, Is.EqualTo(50001));
        using var c = new SqlConnection(company); await c.OpenAsync();
        using var cmd = new SqlCommand("""
            SELECT COUNT(*)
                + CASE WHEN TYPE_ID(N'dbo.AIDocumentBillRows') IS NULL THEN 0 ELSE 1 END
                + CASE WHEN INDEXPROPERTY(OBJECT_ID(N'dbo.Operations'), N'IX_Operations_BillWorkflow_HouseNumber', 'IndexID') IS NULL THEN 0 ELSE 1 END
            FROM sys.tables
            WHERE schema_id = SCHEMA_ID(N'dbo')
                AND name IN ('DocAiIdentity','AIDocumentExtractions','AIDocumentBills','CustomerAliases','PortAliases','ContainerTypeAliases');
            """, c);
        Assert.That((int)(await cmd.ExecuteScalarAsync())!, Is.EqualTo(0));
    }

    // Demo mode was removed: IsDemo is gone from the table and from every index key.
    private static readonly (string Index, string Keys)[] DemoFreeIndexes =
    [
        ("IX_AIDocumentExtractions_RemoteRun", "RemoteJobId,RemoteRunNo"),
        ("IX_AIDocumentExtractions_File", "FileSha256,RequestedDocumentTypeCode,EntityID,CreatedAt DESC"),
        ("IX_AIDocumentExtractions_Due", "ExtractionStatus,NextSubmitAt"),
        ("IX_AIDocumentExtractions_Recent", "CreatedAt DESC,ID DESC")
    ];

    [Test]
    public async Task Kit_tables_have_no_demo_column_or_demo_index_keys()
    {
        await Execute(company, KitDatabase.Sql("FWD", "UNF"));
        Assert.That(await Scalar("SELECT COL_LENGTH('dbo.AIDocumentExtractions', 'IsDemo');"), Is.EqualTo(DBNull.Value));
        foreach (var (index, keys) in DemoFreeIndexes) Assert.That(await IndexKeys(index), Is.EqualTo(keys), index);
    }

    [Test]
    public async Task Kit_tables_remove_the_old_demo_column_and_keep_live_rows()
    {
        await Execute(company, KitDatabase.Sql("FWD", "UNF"));
        await MakeOldDemoShape(demoRow: false);
        Assert.That(await Scalar("SELECT COUNT(*) FROM sys.default_constraints WHERE name = 'DF_Legacy_Demo_Flag';"), Is.EqualTo(1));

        await Execute(company, KitDatabase.Sql("FWD", "UNF"));
        await Execute(company, KitDatabase.Sql("FWD", "UNF"));

        Assert.That(await Scalar("SELECT COL_LENGTH('dbo.AIDocumentExtractions', 'IsDemo');"), Is.EqualTo(DBNull.Value));
        Assert.That(await Scalar("SELECT COUNT(*) FROM sys.default_constraints WHERE name = 'DF_Legacy_Demo_Flag';"), Is.EqualTo(0));
        Assert.That(await Scalar("SELECT COUNT(*) FROM dbo.AIDocumentExtractions WHERE OriginalFileName = N'live.pdf';"), Is.EqualTo(1));
        foreach (var (index, keys) in DemoFreeIndexes) Assert.That(await IndexKeys(index), Is.EqualTo(keys), index);
    }

    [Test]
    public async Task Kit_tables_refuse_demo_rows_without_changes()
    {
        await Execute(company, KitDatabase.Sql("FWD", "UNF"));
        await MakeOldDemoShape(demoRow: true);

        var error = Assert.ThrowsAsync<SqlException>(() => Execute(company, KitDatabase.Sql("FWD", "UNF")))!;
        Assert.That(error.Number, Is.EqualTo(50003));
        Assert.That(error.Message, Does.StartWith("dbo.AIDocumentExtractions has Demo-mode rows (IsDemo = 1)."));
        Assert.That(await Scalar("SELECT COL_LENGTH('dbo.AIDocumentExtractions', 'IsDemo');"), Is.Not.EqualTo(DBNull.Value));
        Assert.That(await Scalar("SELECT COUNT(*) FROM sys.default_constraints WHERE name = 'DF_Legacy_Demo_Flag';"), Is.EqualTo(1));
        Assert.That(await Scalar("SELECT COUNT(*) FROM dbo.AIDocumentExtractions;"), Is.EqualTo(2));
        Assert.That(await IndexKeys("IX_AIDocumentExtractions_Recent"), Is.EqualTo("IsDemo,CreatedAt DESC,ID DESC"));
    }

    // The table as earlier versions of the kit script made it, with a default name that is not the script's.
    private async Task MakeOldDemoShape(bool demoRow)
    {
        await Execute(company, """
            DROP INDEX IX_AIDocumentExtractions_RemoteRun ON dbo.AIDocumentExtractions;
            DROP INDEX IX_AIDocumentExtractions_File ON dbo.AIDocumentExtractions;
            DROP INDEX IX_AIDocumentExtractions_Due ON dbo.AIDocumentExtractions;
            DROP INDEX IX_AIDocumentExtractions_Recent ON dbo.AIDocumentExtractions;
            ALTER TABLE dbo.AIDocumentExtractions ADD IsDemo bit NOT NULL CONSTRAINT DF_Legacy_Demo_Flag DEFAULT (0);
            """);
        await Execute(company, """
            CREATE INDEX IX_AIDocumentExtractions_RemoteRun ON dbo.AIDocumentExtractions(RemoteJobId, RemoteRunNo, IsDemo)
                INCLUDE (EntityName, EntityID, SupersededByExtractionID, ExtractionStatus, CreatedAt)
                WHERE RemoteJobId IS NOT NULL AND RemoteRunNo IS NOT NULL;
            CREATE INDEX IX_AIDocumentExtractions_File ON dbo.AIDocumentExtractions(FileSha256, RequestedDocumentTypeCode, IsDemo, EntityID, CreatedAt DESC)
                INCLUDE (RequestedShippingLineCode, EntityName, ExtractionStatus, RemoteJobId, RemoteRunNo, SupersededByExtractionID, ResultPurgedAt);
            CREATE INDEX IX_AIDocumentExtractions_Due ON dbo.AIDocumentExtractions(IsDemo, ExtractionStatus, NextSubmitAt)
                INCLUDE (LastCheckedAt, SubmittedAt);
            CREATE INDEX IX_AIDocumentExtractions_Recent ON dbo.AIDocumentExtractions(IsDemo, CreatedAt DESC, ID DESC);
            INSERT dbo.AIDocumentExtractions(ID, ExtractionStatus, RequestedDocumentTypeCode, StoredFileName, OriginalFileName, FileSha256, IsDemo)
            VALUES(NEWID(), 'Completed', 'AUTO', 'live.pdf', N'live.pdf', CONVERT(binary(32), 1), 0);
            """);
        if (demoRow)
            await Execute(company, """
                INSERT dbo.AIDocumentExtractions(ID, ExtractionStatus, RequestedDocumentTypeCode, StoredFileName, OriginalFileName, FileSha256, IsDemo)
                VALUES(NEWID(), 'Completed', 'AUTO', 'demo.pdf', N'demo.pdf', CONVERT(binary(32), 2), 1);
                """);
    }

    private async Task<object> Scalar(string sql)
    {
        using var c = new SqlConnection(company); await c.OpenAsync();
        using var cmd = new SqlCommand(sql, c);
        return (await cmd.ExecuteScalarAsync())!;
    }

    private async Task<string> IndexKeys(string index)
    {
        using var c = new SqlConnection(company); await c.OpenAsync();
        using var cmd = new SqlCommand("""
            SELECT STRING_AGG(CONVERT(nvarchar(max), col.name + CASE WHEN ic.is_descending_key = 1 THEN N' DESC' ELSE N'' END), N',')
                WITHIN GROUP (ORDER BY ic.key_ordinal)
            FROM sys.indexes i
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
            JOIN sys.columns col ON col.object_id = ic.object_id AND col.column_id = ic.column_id
            WHERE i.object_id = OBJECT_ID(N'dbo.AIDocumentExtractions') AND i.name = @index;
            """, c);
        cmd.Parameters.Add("@index", System.Data.SqlDbType.NVarChar, 128).Value = index;
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<Dictionary<string, string>> Snapshot()
    {
        using var c = new SqlConnection(service); await c.OpenAsync();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        (string Table, string OrderBy)[] tables =
        [
            ("Consumers", "ConsumerId"), ("ModelRegistry", "ModelId"),
            ("ClassifierClasses", "ClassifierModelId, ClassName"), ("ModelMappingBindings", "ModelId"),
            ("MappingProfiles", "ProfileId"), ("MappingFields", "ProfileId, MapKind, CanonicalKey"),
            ("PageAllowanceGrants", "GrantId"), ("PageQuotaOperatorRequests", "RequestId")
        ];
        foreach (var (table, orderBy) in tables)
        {
            using var cmd = new SqlCommand($"SELECT * FROM dbo.[{table}] ORDER BY {orderBy} FOR JSON PATH, INCLUDE_NULL_VALUES", c);
            using var reader = await cmd.ExecuteReaderAsync();
            var rows = new StringBuilder();
            while (await reader.ReadAsync()) rows.Append(reader.GetString(0));
            result.Add(table, rows.ToString());
        }
        return result;
    }
    private async Task<(bool Changed, bool OpeningAdded)> Seed(string hash, string name, bool rotate = false)
    {
        using var c = new SqlConnection(service); await c.OpenAsync();
        using var cmd = DevSetupRunner.SeedCommand(c, hash, name, "https://localhost:44324/api/DocAi/Webhook", rotate);
        using var reader = await cmd.ExecuteReaderAsync();
        Assert.That(await reader.ReadAsync(), Is.True);
        return (reader.GetBoolean(0), reader.GetBoolean(1));
    }

    // A development database that DevSetup prepared before ISTDocAi registered its own models.
    private async Task OldModels() => await Execute(service, """
        INSERT dbo.ModelRegistry(ModelId,DocumentTypeCode,Kind,Version,Status,TestFieldAccuracy,MinFieldConfidence) VALUES
        ('bl-v3','BL','extract',3,'Testing',0.959,0.8),('manifest-v3','MANIFEST','extract',3,'Testing',0.899,0.8),('IST-Classifier-v6','AUTO','classify',2,'Testing',0.94,0.5);
        INSERT dbo.ModelMappingBindings(ModelId,ProfileId) SELECT ProfileCode,ProfileId FROM dbo.MappingProfiles WHERE ProfileCode IN ('bl-v3','manifest-v3');
        INSERT dbo.ClassifierClasses(ClassifierModelId,ClassName,TargetDocumentTypeCode) VALUES
        ('IST-Classifier-v6','bill-of-lading','BL'),('IST-Classifier-v6','cargo-manifest','MANIFEST'),('IST-Classifier-v6','other',NULL);
        UPDATE dbo.ModelRegistry SET Status='Active',ActivatedAtUtc=SYSUTCDATETIME();
        """);
    private async Task UpgradeModels() =>
        await Execute(service, await File.ReadAllTextAsync(Path.Combine(root, "tools", "sql", "dev", "ISTDocAi-DevModelUpgrade-2026-11-29.sql")));

    private async Task AssertActiveModels(params string[] expected)
    {
        using var c = new SqlConnection(service); await c.OpenAsync();
        using var cmd = new SqlCommand("SELECT ModelId FROM dbo.ModelRegistry WHERE ShippingLineCode IS NULL AND Status='Active' ORDER BY DocumentTypeCode", c);
        using var reader = await cmd.ExecuteReaderAsync();
        var actual = new List<string>();
        while (await reader.ReadAsync()) actual.Add(reader.GetString(0));
        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public async Task Seed_result_reports_opening_pages_changes_and_replay()
    {
        async Task<string> Result(string hash, string name, bool rotate = false)
        {
            var (changed, openingAdded) = await Seed(hash, name, rotate);
            return DevSetupRunner.SeedMessage(changed, openingAdded);
        }
        Assert.That(await Result(new string('A',64), "webhook-test"), Is.EqualTo("DONE development seed (opening pages added)"));
        Assert.That(await Result(new string('A',64), "webhook-test"), Is.EqualTo("OK development seed already applied"));
        Assert.That(await Result(new string('B',64), "webhook-new", true), Is.EqualTo("DONE development seed"));
    }
    [Test]
    public async Task Seed_replays_without_row_changes_refuses_mismatch_and_rotates_without_topup()
    {
        await Seed(new string('A',64),"webhook-test"); var first=await Snapshot();
        await Seed(new string('A',64),"webhook-test"); Assert.That(await Snapshot(),Is.EqualTo(first));
        var error=Assert.ThrowsAsync<SqlException>(()=>Seed(new string('B',64),"webhook-rotated"))!;
        Assert.That(error.Number,Is.EqualTo(50018));
        Assert.That(error.Message,Does.Contain("Existing hash, secret name or callback differs"));
        Assert.That(await Snapshot(),Is.EqualTo(first));
        await Seed(new string('B',64),"webhook-rotated",true);
        using var c=new SqlConnection(service); await c.OpenAsync();
        using var cmd=new SqlCommand("SELECT COUNT(*) FROM dbo.PageAllowanceGrants",c);
        Assert.That(await cmd.ExecuteScalarAsync(),Is.EqualTo(1));
    }
    [Test]
    public async Task Seed_after_model_upgrade_changes_nothing()
    {
        await OldModels();
        await Seed(new string('A', 64), "webhook-test");
        await AssertActiveModels("IST-Classifier-v6", "bl-v3", "manifest-v3");
        await UpgradeModels();
        var before = await Snapshot();

        Assert.That(await Seed(new string('A', 64), "webhook-test"), Is.EqualTo((false, false)));
        Assert.That(await Snapshot(), Is.EqualTo(before));
        await AssertActiveModels("IST-Classifier-v8", "bl-v4", "manifest-v4");
    }

    [Test]
    public async Task Seed_after_model_upgrade_rotates_only_the_consumer_key()
    {
        await OldModels();
        await Seed(new string('A', 64), "webhook-test");
        await AssertActiveModels("IST-Classifier-v6", "bl-v3", "manifest-v3");
        await UpgradeModels();
        var before = await Snapshot();

        var newHash = new string('B', 64);
        Assert.That(await Seed(newHash, "webhook-test", true), Is.EqualTo((true, false)));
        var after = await Snapshot();
        Assert.That(after.Keys.Where(table => after[table] != before[table]), Is.EqualTo(new[] { "Consumers" }));
        using var c = new SqlConnection(service); await c.OpenAsync();
        using var cmd = new SqlCommand("SELECT CONVERT(varchar(64), ApiKeyHash1, 2) FROM dbo.Consumers WHERE Code='FWD-UNF'", c);
        Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo(newHash));
    }

    [Test]
    public async Task First_seed_with_newer_models_adds_consumer_and_opening_pages_only()
    {
        await Execute(service, """
            INSERT dbo.ModelRegistry(ModelId,DocumentTypeCode,Kind,Version,Status,TestFieldAccuracy) VALUES
            ('bl-v4','BL','extract',4,'Testing',0.971),
            ('manifest-v4','MANIFEST','extract',4,'Testing',0.877),
            ('IST-Classifier-v8','AUTO','classify',3,'Testing',1.0);
            INSERT dbo.ModelMappingBindings(ModelId,ProfileId)
            SELECT v.ModelId, p.ProfileId FROM (VALUES ('bl-v4','bl-v3'),('manifest-v4','manifest-v3')) v(ModelId,ProfileCode)
            JOIN dbo.MappingProfiles p ON p.ProfileCode=v.ProfileCode;
            INSERT dbo.ClassifierClasses(ClassifierModelId,ClassName,TargetDocumentTypeCode)
            VALUES('IST-Classifier-v8','bill-of-lading','BL'),('IST-Classifier-v8','cargo-manifest','MANIFEST'),('IST-Classifier-v8','other',NULL);
            UPDATE dbo.ModelRegistry SET Status='Active', ActivatedAtUtc=SYSUTCDATETIME()
            WHERE ModelId IN ('bl-v4','manifest-v4','IST-Classifier-v8');
            """);
        var before = await Snapshot();
        Assert.That(before["ModelRegistry"], Does.Not.Contain("\"bl-v3\"").And.Not.Contain("\"manifest-v3\"").And.Not.Contain("\"IST-Classifier-v6\""));

        Assert.That(await Seed(new string('A', 64), "webhook-test"), Is.EqualTo((true, true)));
        var after = await Snapshot();
        Assert.That(after.Keys.Where(table => after[table] != before[table]),
            Is.EquivalentTo(new[] { "Consumers", "PageAllowanceGrants", "PageQuotaOperatorRequests" }));
        await AssertActiveModels("IST-Classifier-v8", "bl-v4", "manifest-v4");
        using var c = new SqlConnection(service); await c.OpenAsync();
        using var cmd = new SqlCommand("""
            SELECT g.Pages FROM dbo.PageAllowanceGrants g JOIN dbo.Consumers c ON c.ConsumerId=g.ConsumerId
            WHERE c.Code='FWD-UNF' AND g.Kind='TopUp';
            """, c);
        using var reader = await cmd.ExecuteReaderAsync();
        Assert.That(await reader.ReadAsync(), Is.True);
        Assert.That(reader.GetInt64(0), Is.EqualTo(100));
        Assert.That(await reader.ReadAsync(), Is.False);
    }

    [Test]
    [Category("Machine")]
    public async Task DevSetup_twice_on_disposable_state_changes_nothing_after_model_upgrade()
    {
        var fakeRepo=Path.Combine(folder,"repo"); var kit=Path.Combine(folder,"kit","Forwarding.MvcApp");
        var server=Path.Combine(fakeRepo,"ISTDocAi.UI","ISTDocAi.UI.Server");
        Directory.CreateDirectory(Path.Combine(server,"Properties")); Directory.CreateDirectory(Path.Combine(kit,"DocAi","Sql"));
        File.WriteAllText(Path.Combine(fakeRepo,"ISTDocAi.sln"),"");
        File.WriteAllText(Path.Combine(server,"appsettings.Development.json"),new JsonObject { ["ConnectionStrings"]=new JsonObject{["DefaultConnection"]=service} }.ToJsonString());
        File.WriteAllText(Path.Combine(server,"appsettings.Local.json"),new JsonObject { ["Other"]="preserved",["DocAi"]=new JsonObject { ["Identity"]=new JsonObject { ["Mode"]="ClientCertificate",["StoreLocation"]="CurrentUser",["TenantId"]=Guid.NewGuid().ToString(),["ClientId"]=Guid.NewGuid().ToString(),["CertificateThumbprint"]=new string('A',40) } } }.ToJsonString());
        File.WriteAllText(Path.Combine(server,"Properties","launchSettings.json"),"{}");
        File.WriteAllText(Path.Combine(kit,".gitignore"),"App_Data/docai.secrets.config\n");
        File.WriteAllText(Path.Combine(kit,"Web.config"),new XDocument(new XElement("configuration",new XElement("appSettings",new XAttribute("file","App_Data\\docai.secrets.config")),new XElement("connectionStrings",new XElement("add",new XAttribute("name","ConnectionString"),new XAttribute("connectionString",company))))).ToString());
        var env=new FakeEnvironment(); var console=new FakeConsole();
        string[] args=["--istdocai",fakeRepo,"--kit",kit,"--yes","--protected-file",Path.Combine(folder,"protected","webhooks.json"),"--backup-directory",Path.Combine(folder,"backups")];
        var untouched=await Snapshot(); var initialFiles=Files();
        Assert.That(await DevSetupRunner.Execute(args,env,console),Is.EqualTo(2));
        Assert.That(string.Join('\n',console.Lines),Does.Contain("ACTION NEEDED: The ISTDocAi database has no AI models yet.").And.Contain("start ISTDocAi once from Visual Studio"));
        Assert.That(await Snapshot(),Is.EqualTo(untouched)); Assert.That(Files().Where(f=>!f.Contains("csproj.user")),Is.EqualTo(initialFiles));
        await OldModels();
        Assert.That(await DevSetupRunner.Execute(args,env,console),Is.Zero,string.Join('\n',console.Lines));
        await UpgradeModels();
        var before=await Snapshot(); var files=Files();
        Assert.That(await DevSetupRunner.Execute(args,env,console),Is.Zero,string.Join('\n',console.Lines));
        Assert.That(await Snapshot(),Is.EqualTo(before)); Assert.That(Files(),Is.EqualTo(files));
        Assert.That(console.Lines,Does.Contain("OK credentials unchanged"));
        Assert.That(console.Lines,Does.Contain("OK development seed already applied"));
        TestContext.Progress.WriteLine("DevSetup disposable run 1: exit 0; run 2 after model upgrade: exit 0; all file bytes and timestamps + database rows unchanged; one opening top-up.");
        string[] Files()=>Directory.GetFiles(folder,"*",SearchOption.AllDirectories).Order().Select(p=>p+"|"+File.GetLastWriteTimeUtc(p).Ticks+"|"+Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))).ToArray();
    }
    private sealed class FakeEnvironment:SetupEnvironment
    {
        public override bool Elevated=>true;
        public override bool PauseAtExit=>false;
        public override bool CertificateReady(string thumbprint)=>true;
        public override string ImportCertificate(string path,string password)=>throw new AssertionException("No store changes allowed");
        public override ProcessResult Process(string executable,params string[] arguments)
        {
            if(executable=="dotnet") return new(0,[]);
            if(arguments.Contains("check-ignore")) return new(128,[]);
            throw new AssertionException("Unexpected process");
        }
    }
    private sealed class FakeConsole:IProvisionConsole
    {
        public List<string> Lines {get;}=[];
        public string? ReadLine()=>"";
        public ConsoleKeyInfo ReadKey()=>throw new AssertionException("No secret prompt expected");
        public void Write(string text) { }
        public void WriteLine(string text)=>Lines.Add(text);
        public void ReplaceInput(int echoedLength, string replacement) => Lines.Add(replacement);
    }
}
