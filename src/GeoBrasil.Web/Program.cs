using System.Text.Json;
using GeoBrasil.Core;
using GeoBrasil.Core.Clients;
using GeoBrasil.Core.Tools;
using GeoBrasil.Core.Charts;
using GeoBrasil.Web;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Agents.AI;

var builder = WebApplication.CreateBuilder(args);

var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
http.DefaultRequestHeaders.UserAgent.ParseAdd("GeoBrasil/1.0");
// Google Maps and Portal da Transparência tools switch on when their keys are set (see ToolFactory).
var tools = ToolFactory.FromEnvironment(http);

// The model is configured from environment variables, same as the console app (see ModelFactory).
ModelSetup? model = null;
string? modelError = null;
try
{
    model = ModelFactory.Create();
}
catch (InvalidOperationException ex)
{
    modelError = ex.Message;
}

builder.Services.AddSingleton(http);
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<ConversationStore>();
if (model is not null)
{
    builder.Services.AddSingleton<AIAgent>(_ => ModelFactory.BuildAgent(model, tools, includeCharts: true));
    builder.Services.AddSingleton<ChatStreamer>();
}

var app = builder.Build();
app.UseDefaultFiles();
// Revalidate on every load (cheap, via ETag) so a new version of the page is never mixed with a cached one.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
});

var api = app.MapGroup("/api");

api.MapGet("/info", () => Results.Ok(new
{
    provider = model?.Provider,
    model = model?.Model,
    error = modelError,
    integrations = ToolFactory.EnabledIntegrations(tools),
}));

// Map images: the page asks for a map spec, the server calls the Maps Static API with the key, so the key never
// reaches the browser. Only specs that pass validation are fetched, and images are cached for a day.
api.MapGet("/maps/static", async (string spec, IMemoryCache cache, CancellationToken ct) =>
{
    if (tools.GoogleMaps is null) return Results.NotFound();

    MapSpec? map;
    try
    {
        map = JsonSerializer.Deserialize<MapSpec>(Convert.FromBase64String(spec.Replace('-', '+').Replace('_', '/').PadRight(spec.Length + (4 - spec.Length % 4) % 4, '=')), ChatStreamer.Json);
    }
    catch (Exception ex) when (ex is FormatException or JsonException)
    {
        return Results.BadRequest();
    }
    if (map is null || map.Validate().Count > 0) return Results.BadRequest();

    var key = "map:" + JsonSerializer.Serialize(map, ChatStreamer.Json);
    try
    {
        var (bytes, contentType) = (await cache.GetOrCreateAsync(key, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1);
            return await tools.GoogleMaps.GetStaticMapAsync(map, ct);
        }))!;
        return Results.File(bytes, contentType);
    }
    catch (GoogleMapsException ex)
    {
        cache.Remove(key);
        return Results.Problem(ex.Message, statusCode: 502);
    }
});

api.MapGet("/conversations/{id:guid}", (Guid id, ConversationStore store) =>
    Results.Json(new { messages = store.Find(id.ToString())?.Messages ?? [] }, ChatStreamer.Json));

api.MapDelete("/conversations/{id:guid}", (Guid id, ConversationStore store) =>
{
    store.Remove(id.ToString());
    return Results.NoContent();
});

// One user turn, answered as a stream of server-sent events (text deltas, tool calls, charts).
api.MapPost("/conversations/{id:guid}/messages", async (Guid id, ChatRequest request, HttpContext context, ConversationStore store) =>
{
    var text = request.Text?.Trim();
    if (string.IsNullOrEmpty(text) || text.Length > 4000)
        return Results.BadRequest(new { error = "A mensagem deve ter entre 1 e 4000 caracteres." });

    var streamer = context.RequestServices.GetService<ChatStreamer>();
    var agent = context.RequestServices.GetService<AIAgent>();
    if (streamer is null || agent is null)
        return Results.Problem(modelError ?? "Model not configured.", statusCode: 503);

    var ct = context.RequestAborted;
    var conversation = await store.GetOrCreateAsync(id.ToString(), agent, ct);
    if (!await conversation.Gate.WaitAsync(0, ct))
        return Results.Conflict(new { error = "Aguarde a resposta anterior terminar." });

    try
    {
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers["X-Accel-Buffering"] = "no";

        async Task Send(string eventName, object data)
        {
            await context.Response.WriteAsync($"event: {eventName}\ndata: {JsonSerializer.Serialize(data, ChatStreamer.Json)}\n\n", ct);
            await context.Response.Body.FlushAsync(ct);
        }

        await streamer.StreamAsync(conversation, text, Send, ct);
        if (!ct.IsCancellationRequested) await Send("done", new { });
    }
    finally
    {
        conversation.LastUsed = DateTimeOffset.UtcNow;
        conversation.Gate.Release();
    }
    return Results.Empty;
});

if (modelError is not null)
    app.Logger.LogWarning("Chat is disabled until a model is configured: {Error}", modelError);
else
    app.Logger.LogInformation("Model: {Provider} {Model}", model!.Provider, model.Model);
app.Logger.LogInformation("Data sources: {Sources}", string.Join(", ", ToolFactory.EnabledIntegrations(tools)));

app.Run();

internal sealed record ChatRequest(string? Text);
