using NUnit.Framework;
using Assert = ISTDocAi.UI.Server.Tests.PortAssert;
using ISTDocAi.Application.Common.Interfaces.DocAi.Persistence;
using ISTDocAi.Application.Common.Interfaces.DocAi.Analysis;
using ISTDocAi.Application.Common.Interfaces.DocAi.Intake;
using ISTDocAi.Application.Common.Interfaces.DocAi.Storage;
using ISTDocAi.Application.Common.Interfaces.DocAi;
using ISTDocAi.Application.Services.DocAi.Intake;
using ISTDocAi.Infrastructure.Configuration.DocAi;
using ISTDocAi.Infrastructure.Data.Repositories.DocAi;
using ISTDocAi.Infrastructure.Data.Sql.DocAi;
using ISTDocAi.Infrastructure.Services.DocAi.Mapping;
using ISTDocAi.Infrastructure.Services.DocAi.Secrets;
using ISTDocAi.Domain.Dtos.DocAi;
using ISTDocAi.Domain.Common.Shared.DocAi;
using ISTDocAi.Domain.Common.Shared.DocAi.Snapshots;
using ISTDocAi.Infrastructure;

using ISTDocAi.Infrastructure.Tests.DocAi.Runtime;
using ISTDocAi.Infrastructure.Tests.DocAi;
using ISTDocAi.Infrastructure.Startup.DatabaseMigration.DocAi;
using ISTDocAi.Infrastructure.BackgroundServices.DocAi;
using ISTDocAi.Application.Services.DocAi.DatabaseReadinessService;
using ISTDocAi.Domain.Common.Enums.DocAi;
using ISTDocAi.Domain.Common.Constants.DocAi;
using ISTDocAi.Application.Common.Interfaces.DocAi.Webhooks;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Data.SqlClient;
using System.Reflection;
namespace ISTDocAi.UI.Server.Tests.DocAi;
public sealed class DatabaseReadinessTests
{
    [TestCase(null, "runtime")]
    [TestCase("  ", "runtime")]
    [TestCase("migration", "migration")]
    public void Options_bind_defaults_and_connection_fallback(string? configured, string expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["ConnectionStrings:DefaultConnection"] = "runtime", ["DocAi:Database:MigrationConnectionString"] = configured
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddDocAiDatabase(configuration, false);
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<DatabaseOptions>>().Value;
        Assert.True(options.AllowDatabaseCreation);
        Assert.True(options.MigrateOnStartup);
        Assert.Equal(900, options.InitializationTimeoutSeconds);
        Assert.Equal(300, options.CommandTimeoutSeconds);
        Assert.Equal(expected, options.MigrationConnectionString);
    }

    [Test]
    public async Task Invalid_configuration_fails_once_without_faulting_the_hosted_service()
    {
        var gate = new DatabaseReadiness();
        var logger = new FailureLogger();
        using var service = new DeploymentInitializationHost(new DatabaseOptions(), gate, logger);
        await service.StartAsync(default);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DatabaseReadinessState.Failed, gate.Status.State);
        Assert.Equal("DATABASE_CONFIGURATION_INVALID", gate.Status.Code);
        Assert.Single(logger.Lines);
        Assert.Contains("database.initialization_failed", logger.Lines[0]);
        Assert.Equal("DatabaseInitializationException", logger.Fields["exceptionType"]);
        Assert.Null(logger.Fields["sqlError"]);
        Assert.Null(logger.Fields["sqlState"]);
    }

    [TestCase(18456, "DATABASE_INITIALIZATION_FAILED")]
    [TestCase(-2, "DATABASE_INITIALIZATION_TIMEOUT")]
    public async Task Wrapped_sql_failure_logs_only_the_exception_type_and_sql_numbers(int number, string code)
    {
        const string privateMessage = "PRIVATE_SQL_MESSAGE";
        var errors = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), true)!;
        var constructor = typeof(SqlError).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)
            .First(c => c.GetParameters().Length == 9);
        var sqlError = constructor.Invoke([number, (byte)7, (byte)14, "PRIVATE_SERVER", privateMessage, "PRIVATE_PROC", 1, 0, null]);
        typeof(SqlErrorCollection).GetMethod("Add", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(errors, [sqlError]);
        var sqlException = (SqlException)typeof(SqlException).GetMethod("CreateException", BindingFlags.NonPublic | BindingFlags.Static,
            null, [typeof(SqlErrorCollection), typeof(string)], null)!.Invoke(null, [errors, "1.0"])!;
        Exception failure = new InvalidOperationException("PRIVATE_WRAPPER_MESSAGE", new AggregateException(sqlException));
        if (number == -2) failure = new DatabaseInitializationException(code, failure);

        var gate = new DatabaseReadiness();
        var logger = new FailureLogger();
        using var services = new ServiceCollection().BuildServiceProvider();
        var initializer = new UnifiedDatabaseInitializer(new FailingOptions(failure), gate,
            services.GetRequiredService<IServiceScopeFactory>(), new ConfigurationBuilder().Build(), logger);
        Assert.False(await initializer.InitializeAsync());
        Assert.Equal(code, gate.Status.Code);
        Assert.Single(logger.Lines);
        Assert.Contains("database.initialization_failed", logger.Lines[0]);
        Assert.Contains($"exceptionType=SqlException sqlError={number} sqlState=7", logger.Lines[0]);
        Assert.DoesNotContain("PRIVATE_", logger.Lines[0]);
        Assert.Equal(number, logger.Fields["sqlError"]);
        Assert.Equal((byte)7, logger.Fields["sqlState"]);
    }

    private sealed class FailingOptions(Exception error) : IOptions<DatabaseOptions>
    {
        public DatabaseOptions Value => throw error;
    }

    private sealed class FailureLogger : Microsoft.Extensions.Logging.ILogger<UnifiedDatabaseInitializer>
    {
        public List<string> Lines { get; } = [];
        public Dictionary<string, object?> Fields { get; private set; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Assert.Null(exception);
            Fields = ((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary();
            Lines.Add(formatter(state, exception));
        }
    }

}
