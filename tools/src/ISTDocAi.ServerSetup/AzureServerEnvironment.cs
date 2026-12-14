using System.Net.Http.Headers;
using Azure.Core;
using Azure.Identity;
using ISTDocAi.OperatorTool;
using ISTDocAi.Provisioning;

/// <summary>Signs in the same way as the installed service: its own certificate and its own Azure identity.</summary>
internal sealed class AzureServerEnvironment : ServerEnvironment
{
    // The API version the service uses (DocumentIntelligenceRestClient.ApiVersion).
    private const string ApiVersion = "2024-11-30";
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
    private TokenCredential? credential;

    public override Task<int> AzureIdentity(string[] args, ServerInstall? installed, IProvisionConsole console)
        => AzureCli.Run(AzureIdentityQuestions.Server(args, installed, console), console);

    public override async Task<int> ModelOnAzure(ServerInstall install, string endpoint, ActiveModel model)
    {
        try
        {
            credential ??= new ClientCertificateCredential(install.TenantId, install.ClientId, Certificate(install.Thumbprint));
            var token = await credential.GetTokenAsync(new(["https://cognitiveservices.azure.com/.default"]), default);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(endpoint),
                $"documentintelligence/{(model.Classifier ? "documentClassifiers" : "documentModels")}/{Uri.EscapeDataString(model.Id)}?api-version={ApiVersion}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            using var response = await http.SendAsync(request);
            return (int)response.StatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return 0; }
        // Details could describe the identity or its certificate; the status is enough for the operator.
        catch (Exception) { return 401; }
    }
}
