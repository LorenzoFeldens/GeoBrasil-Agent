using System.Text;
using System.Text.Json;
using GeoBrasil.Core;
using GeoBrasil.Core.Clients;
using GeoBrasil.Core.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

Console.OutputEncoding = Encoding.UTF8;
Console.InputEncoding = Encoding.UTF8;

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
http.DefaultRequestHeaders.UserAgent.ParseAdd("GeoBrasil/1.0 (+https://github.com)");

var cepClient = new CepClient(http);
var ibgeClient = new IbgeClient(http);

// --check <cep>: run the tool chain deterministically, no LLM involved. Handy for demos and for verifying the APIs.
if (args is ["--check", var checkCep])
{
    return await ToolCheck.RunAsync(cepClient, ibgeClient, checkCep);
}

ModelSetup model;
try
{
    model = ModelFactory.Create();
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine($"""
        {ex.Message}

        Claude (default):  $env:ANTHROPIC_API_KEY = "sk-ant-api03-..."   # optional: $env:ANTHROPIC_MODEL
        OpenAI:            $env:OPENAI_API_KEY = "sk-..."               # optional: $env:OPENAI_MODEL, $env:OPENAI_BASE_URL

        Or run the tools without a model:  dotnet run -- --check 01310-100
        """);
    return 1;
}

var tools = ToolFactory.FromEnvironment(http, onToolCall: (tool, input) =>
{
    var previous = Console.ForegroundColor;
    Console.ForegroundColor = ConsoleColor.DarkGray;
    Console.WriteLine($"\n  ↳ {tool}({input})");
    Console.ForegroundColor = previous;
});

AIAgent agent = ModelFactory.BuildAgent(model, tools);

var session = await agent.CreateSessionAsync();

// A question passed on the command line is answered once; otherwise start an interactive chat.
if (args.Length > 0)
{
    await AskAsync(string.Join(' ', args));
    return 0;
}

Console.WriteLine($"GeoBrasil Agent  ·  {model.Provider} {model.Model}  ·  type 'exit' to quit");
Console.WriteLine("Try: \"Qual a população e o perfil de renda em torno do CEP 01310-100?\"\n");

while (true)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.Write("você › ");
    Console.ResetColor();
    var input = Console.ReadLine();
    if (input is null || input.Trim() is "exit" or "sair") break;
    if (string.IsNullOrWhiteSpace(input)) continue;
    await AskAsync(input);
}

return 0;

async Task AskAsync(string question)
{
    Console.ForegroundColor = ConsoleColor.Green;
    Console.Write("agente › ");
    Console.ResetColor();
    try
    {
        await foreach (var update in agent.RunStreamingAsync(question, session))
            Console.Write(update.Text);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        // Provider errors (auth, rate limit, bad model id) differ per SDK; show them and keep the chat alive.
        Console.ForegroundColor = ConsoleColor.Red;
        Console.Write($"[{model.Provider} error] {ex.GetType().Name}: {ex.Message}");
        if (ex.GetType().Name.Contains("Unauthorized"))
            Console.Write("\nCheck your API key: ANTHROPIC_API_KEY (Claude) or OPENAI_API_KEY with LLM_PROVIDER=openai.");
        Console.ResetColor();
    }
    Console.WriteLine("\n");
}

static class ToolCheck
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<int> RunAsync(CepClient cep, IbgeClient ibge, string cepInput)
    {
        var tools = new TerritoryTools(cep, ibge, (tool, input) => Console.WriteLine($"\n## {tool}({input})"));

        var address = await tools.LookupCep(cepInput);
        Console.WriteLine(JsonSerializer.Serialize(address, Json));
        if (address is not CepAddress a) return 1;

        var profile = await tools.GetMunicipalityProfile(a.IbgeMunicipalityCode);
        Console.WriteLine(JsonSerializer.Serialize(profile, Json));
        if (profile is not Municipality m || m.ImmediateRegionId is not int regionId) return 1;

        var neighbors = await ibge.GetImmediateRegionMunicipalitiesAsync(regionId);
        await tools.ListImmediateRegionMunicipalities(regionId);
        Console.WriteLine(string.Join(", ", neighbors.Select(n => $"{n.Name} ({n.IbgeCode})")));

        var codes = new[] { m.IbgeCode }.Concat(neighbors.Select(n => n.IbgeCode).Where(c => c != m.IbgeCode).Take(2)).ToArray();
        var indicators = await tools.GetSocioeconomicIndicators(codes);
        Console.WriteLine(JsonSerializer.Serialize(indicators, Json));
        return 0;
    }
}
