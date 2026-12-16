using ISTDocAi.Infrastructure.Data.DocAi;
using ISTDocAi.Infrastructure.Startup.DatabaseMigration.DocAi;
namespace ISTDocAi.Infrastructure.Startup.DatabaseMigration.DocAi;

public sealed class DatabaseInitializationException(string code, Exception? innerException) : Exception(code, innerException)
{
    public DatabaseInitializationException(string code) : this(code, null) { }
    public string Code { get; } = code;
}
