using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EmqxMonitor.Tests;

public class EmqxAuditBridgeTests
{
    [Theory]
    [InlineData(false, "POST")]
    [InlineData(true, "PUT")]
    public async Task Setup_preserves_the_broker_rule_output_as_one_json_object(bool exists, string expectedMethod)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var api = builder.Build();
        string? bridgeMethod = null, bridgeJson = null;
        api.Run(async ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api/v5/bridges"))
            {
                if (HttpMethods.IsGet(ctx.Request.Method))
                    ctx.Response.StatusCode = exists ? 200 : 404;
                else
                {
                    bridgeMethod = ctx.Request.Method;
                    using var reader = new StreamReader(ctx.Request.Body);
                    bridgeJson = await reader.ReadToEndAsync();
                }
            }
            await ctx.Response.WriteAsync("""{"data":[]}""");
        });
        await api.StartAsync();

        var emqx = new EmqxClient();
        emqx.SetCredentials(api.Urls.Single(), "test:secret");
        var result = await emqx.SetupTopicRuleAsync("http://fas.example.invalid/api/ingest", "test-token", "FMO/RAW");

        Assert.Null(result.Failed);
        Assert.Equal(expectedMethod, bridgeMethod);
        using var configuration = JsonDocument.Parse(Assert.IsType<string>(bridgeJson));
        var root = configuration.RootElement;
        Assert.Equal("${.}", root.GetProperty("body").GetString());
        Assert.Equal("1", root.GetProperty("headers").GetProperty("x-fas-audit-attrs").GetString());
        Assert.Equal("test-token", root.GetProperty("headers").GetProperty("x-ingest-token").GetString());
    }
}
