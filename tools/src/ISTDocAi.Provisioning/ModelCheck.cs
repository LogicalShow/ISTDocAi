using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace ISTDocAi.Provisioning;

public sealed record ActiveModel(string Id, string DocumentType, bool Classifier);

/// <summary>Are the active models really on this server's Document Intelligence resource? Free, read-only lookups; nothing is analyzed.</summary>
internal static class ModelCheck
{
    /// <summary>False only when extraction cannot work: no active model, or one that is missing on Azure.</summary>
    public static async Task<bool> Run(ServerInstall install, ServerEnvironment env, IProvisionConsole console, string? adminConnection)
    {
        IReadOnlyList<ActiveModel> models; string endpoint;
        var configPath = Path.Combine(install.Folder, "appsettings.Production.json");
        JsonNode? settings = null;
        try
        {
            var connection = adminConnection;
            if (connection is null)
            {
                env.Plain(configPath);
                settings = JsonNode.Parse(env.Read(configPath));
                connection = settings?["ConnectionStrings"]?["DefaultConnection"]?.GetValue<string>();
                if (string.IsNullOrEmpty(connection)) throw new CliEnvironment("Installed connection string is missing.");
            }
            models = env.ActiveModels(connection);
        }
        catch (SqlException e) when (adminConnection is not null && e.Number == 18456)
        {
            throw new CliRefusal(ServerSetupRunner.SetupLoginRefused);
        }
        catch (Exception)
        {
            console.WriteLine(adminConnection is not null && new SqlConnectionStringBuilder(adminConnection).IntegratedSecurity
                ? "AI models: not checked: your Windows login cannot read the DocAi database."
                : "AI models: not checked: cannot read the DocAi database.");
            return true;
        }
        if (models.Count == 0)
        {
            console.WriteLine("No active AI model. Extraction cannot work.");
            console.WriteLine("Look for initial_models in the service log, then use OperatorTool > Models.");
            return false;
        }
        try
        {
            settings ??= JsonNode.Parse(env.Read(configPath));
            endpoint = ServerSetupModel.Endpoint(settings?["DocAi"]?["DocumentIntelligence"]?["Endpoint"]?.GetValue<string>() ?? "");
        }
        catch (Exception) { console.WriteLine("AI models: not checked: no valid Document Intelligence endpoint in appsettings.Production.json."); return true; }

        console.WriteLine("AI models:");
        var missing = false;
        foreach (var model in models)
        {
            var status = await env.ModelOnAzure(install, endpoint, model);
            missing |= status == 404;
            console.WriteLine($"  {model.Id} ({model.DocumentType}): " + status switch
            {
                200 => "found on Azure",
                404 => "MISSING on Azure",
                401 => "not checked: the service identity could not sign in to Azure",
                403 => "not checked: the service identity needs the Cognitive Services User role",
                0 => "not checked: Azure did not answer",
                _ => $"not checked: Azure answered HTTP {status}"
            });
        }
        if (missing) console.WriteLine("Copy each missing model to this Document Intelligence resource. Its documents fail until then.");
        return !missing;
    }
}
