using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TsqlChatbot.Services;

public sealed record ChatTurn(string Role, string Text);

public interface ILanguageModel
{
    string ModelName { get; }
    /// <summary>Genera una respuesta. Si se da un esquema JSON, la respuesta es JSON que lo cumple.</summary>
    Task<string> GenerateAsync(string system, IReadOnlyList<ChatTurn> turns, JsonObject? jsonSchema, CancellationToken ct = default);
}

public sealed class ModelUnavailableException(string message) : Exception(message);

/// <summary>Cliente mínimo de la API REST de Gemini (generateContent).</summary>
public sealed class GeminiClient(HttpClient http, IConfiguration config, ILogger<GeminiClient> log) : ILanguageModel
{
    private readonly string _apiKey = config["GEMINI_API_KEY"] ?? "";
    private readonly string[] _models =
        (config["GEMINI_MODEL"] ?? "gemini-flash-lite-latest,gemini-3.1-flash-lite,gemini-flash-latest")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // Nivel de razonamiento bajo: para traducir a SQL basta y responde mucho más rápido.
    private readonly string _thinking = config["GEMINI_THINKING"] ?? "low";

    public string ModelName => _models[0];

    public async Task<string> GenerateAsync(string system, IReadOnlyList<ChatTurn> turns, JsonObject? jsonSchema, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new ModelUnavailableException("Falta la variable GEMINI_API_KEY.");

        var body = new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = system }) },
            ["contents"] = new JsonArray(turns.Select(t => (JsonNode)new JsonObject
            {
                ["role"] = t.Role == "model" ? "model" : "user",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = t.Text }),
            }).ToArray()),
            ["generationConfig"] = new JsonObject { ["temperature"] = 0.1 },
        };
        if (!string.IsNullOrWhiteSpace(_thinking))
            body["generationConfig"]!["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = _thinking };
        if (jsonSchema is not null)
        {
            body["generationConfig"]!["responseMimeType"] = "application/json";
            body["generationConfig"]!["responseSchema"] = jsonSchema.DeepClone();
        }

        Exception? last = null;
        foreach (var model in _models)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post,
                $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent")
            {
                Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
            };
            req.Headers.Add("x-goog-api-key", _apiKey);
            HttpResponseMessage res;
            string text;
            try
            {
                // Cada intento tiene 20 s; si el modelo está saturado se prueba el siguiente.
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(TimeSpan.FromSeconds(20));
                res = await http.SendAsync(req, attempt.Token);
                text = await res.Content.ReadAsStringAsync(attempt.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException && !ct.IsCancellationRequested)
            {
                log.LogWarning("Gemini {Model} no respondió a tiempo: {Error}", model, ex.Message);
                last = new ModelUnavailableException("Gemini no respondió a tiempo.");
                continue;
            }
            using var _ = res;
            if (res.IsSuccessStatusCode)
            {
                var root = JsonNode.Parse(text);
                var parts = root?["candidates"]?[0]?["content"]?["parts"]?.AsArray();
                var answer = parts is null ? null : string.Concat(parts.Select(p => p?["text"]?.GetValue<string>() ?? ""));
                if (!string.IsNullOrWhiteSpace(answer)) return answer;
                last = new ModelUnavailableException("El modelo no devolvió texto.");
                continue;
            }
            last = new ModelUnavailableException($"Gemini respondió {(int)res.StatusCode}.");
            log.LogWarning("Gemini {Model} respondió {Status}: {Body}", model, (int)res.StatusCode, text.Length > 300 ? text[..300] : text);
            // Con cuota agotada o servicio saturado se prueba el siguiente modelo.
            if (res.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.InternalServerError or HttpStatusCode.NotFound or HttpStatusCode.GatewayTimeout))
                break;
        }
        throw last ?? new ModelUnavailableException("No hay modelos configurados.");
    }
}
