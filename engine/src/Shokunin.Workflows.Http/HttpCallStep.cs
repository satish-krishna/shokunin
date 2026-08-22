using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using Flurl.Http;
using Flurl.Http.Content;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;

namespace Shokunin.Workflows.Http;

/// <summary>The input DTO <see cref="HttpCallStep"/> binds from the workflow document at its
/// inputPath: a generic HTTP request spec.</summary>
public sealed class HttpCallIn
{
    [JsonProperty("url")]
    public string Url { get; set; } = "";

    [JsonProperty("method")]
    public string Method { get; set; } = "GET";

    [JsonProperty("body")]
    public JToken? Body { get; set; }

    [JsonProperty("headers")]
    public Dictionary<string, string>? Headers { get; set; }
}

/// <summary>The output DTO <see cref="HttpCallStep"/> writes to Data at its outputPath. The
/// <see cref="JsonProperty"/> attributes are REQUIRED: <c>SchemaStep</c> writes output via
/// <c>JToken.FromObject</c> (PascalCase by default), but downstream JSON reads camelCase paths
/// (e.g. an <c>outcomeFrom</c> of <c>"response.body.status"</c>). Without these attributes the
/// keys land PascalCase and every downstream path silently misses -- the exact
/// <c>KataLaunchOut</c> footgun documented in
/// <c>service/src/Shokunin.Modules.Workflows/Infrastructure/Kata/KataLaunchStep.cs</c>.</summary>
public sealed class HttpCallOut
{
    [JsonProperty("status")]
    public int Status { get; set; }

    [JsonProperty("body")]
    public JToken Body { get; set; } = JValue.CreateNull();
}

/// <summary>
/// Generic HTTP-call primitive so a statechart (or any) domain can call an HTTP API as data --
/// no domain-specific step body, just a workflow declaring <c>http-call</c> with a request spec at
/// its inputPath. DI-constructed (the library's primary path, mirroring <c>KataLaunchStep</c>):
/// injects an <see cref="IFlurlClient"/> rather than using Flurl's static/ambient extensions, so the
/// client (and its underlying <see cref="System.Net.Http.HttpClient"/>) is owned by the host's DI
/// container like any other dependency.
/// </summary>
/// <remarks>
/// Always calls <c>AllowAnyHttpStatus()</c>: a generic <c>http-call</c> step has no domain knowledge
/// of which statuses are "errors" for the caller's use case, so a 4xx/5xx must surface as
/// <see cref="HttpCallOut"/> data (<c>{status, body}</c>) for the workflow to branch on, never as a
/// thrown <see cref="FlurlHttpException"/> that would fault the step.
/// </remarks>
public sealed class HttpCallStep : SchemaStep<HttpCallIn, HttpCallOut>
{
    private readonly IFlurlClient _client;

    public HttpCallStep(IFlurlClient client)
    {
        _client = client;
    }

    protected override async Task<HttpCallOut> Execute(HttpCallIn input, IStepExecutionContext ctx)
    {
        var request = _client.Request(input.Url).AllowAnyHttpStatus();
        if (input.Headers is not null)
        {
            request = request.WithHeaders(input.Headers);
        }

        var method = new HttpMethod(input.Method);

        // CapturedStringContent (not the plain System.Net.Http.StringContent) matters beyond
        // production behavior: Flurl's own HttpTest assertion helpers (FlurlCall.RequestBody) only
        // recognize this type -- a plain StringContent's stream has already been consumed by the
        // time an assertion inspects it, so WithRequestBody(...) silently sees no body at all.
        HttpContent? content = input.Body is null
            ? null
            : new CapturedStringContent(input.Body.ToString(Formatting.None), "application/json");

        var response = await request.SendAsync(method, content).ConfigureAwait(false);
        var raw = await response.GetStringAsync().ConfigureAwait(false);
        var body = string.IsNullOrEmpty(raw) ? JValue.CreateNull() : SafeParse(raw);

        return new HttpCallOut { Status = response.StatusCode, Body = body };
    }

    private static JToken SafeParse(string raw)
    {
        try
        {
            return JToken.Parse(raw);
        }
        catch (JsonReaderException)
        {
            return new JValue(raw);
        }
    }
}
