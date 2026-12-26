using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace DocuMind.IntegrationTests;

internal static class ApiTestHelpers
{
    public static WebApplicationFactory<Program> CreateApi(this PostgresFixture fixture, string endpoint) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("ConnectionStrings:DefaultConnection", fixture.ConnectionString);
            host.UseSetting("ConnectionStrings:Redis", fixture.RedisConnection);
            host.UseSetting("StorageRoot", fixture.StorageRoot);
            host.UseSetting("AIProvider:Mode", "Ollama");
            host.UseSetting("AIProvider:ChatModel", "llama3.2");
            host.UseSetting("AIProvider:OllamaEndpoint", endpoint);
            host.UseSetting("AIProvider:EnableDiagrams", "false");
        });

    public static async Task<HttpResponseMessage> Upload(HttpClient client, string name, string type, byte[] bytes,
        string path = "/api/documents")
    {
        using var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        form.Add(content, "file", name);
        return await client.PostAsync(path, form);
    }
}
