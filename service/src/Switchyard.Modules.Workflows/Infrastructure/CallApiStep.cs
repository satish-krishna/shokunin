using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Steps;
using WorkflowCore.Interface;

namespace Switchyard.Modules.Workflows.Infrastructure;

/// <summary>The output DTO CallApiStep writes to the workflow document at its outputPath.</summary>
public sealed class ApiResult
{
    public string Payload { get; set; } = "";
}

/// <summary>DI-constructed (the library's primary path): injects a named HttpClient and the
/// configured URL, fetches it, and returns the body as ApiResult. Bound to Data via outputPath.</summary>
public sealed class CallApiStep : SchemaStep<JObject, ApiResult>
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly WorkflowsOptions _options;

    public CallApiStep(IHttpClientFactory httpClientFactory, IOptions<WorkflowsOptions> options)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
    }

    protected override async Task<ApiResult> Execute(JObject input, IStepExecutionContext ctx)
    {
        var client = _httpClientFactory.CreateClient("toy-api");
        var body = await client.GetStringAsync(_options.ApiUrl);
        return new ApiResult { Payload = body };
    }
}
