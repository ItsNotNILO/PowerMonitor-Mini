using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PowerMonitor.Core.Plugs;

/// <summary>Utilitários HTTP das tomadas inteligentes (leitura local, sem nuvem).</summary>
internal static class PlugHttp
{
    /// <summary>Teto de bytes de qualquer resposta de tomada: aparelho falso/quebrado
    /// no IP cadastrado não derruba o app com centenas de MB (auditoria 0.1.6).</summary>
    public const int MaxResponseBytes = 256 * 1024;

    // Redirect DESLIGADO em todos os clientes próprios (auditoria A2): quem responde
    // no IP local não pode mandar o app reenviar o pedido — inclusive login — para
    // um servidor na internet. A validação "só rede de casa" vale para o destino final.
    private static HttpClient NoRedirectClient(TimeSpan timeout) => new(
        new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = timeout,
        MaxResponseContentBufferSize = MaxResponseBytes,
    };

    public static readonly HttpClient Client = NoRedirectClient(TimeSpan.FromSeconds(4));
    public static readonly HttpClient ScanClient = NoRedirectClient(TimeSpan.FromMilliseconds(1200));

    public static string BaseUrl(string host)
    {
        var h = host.Trim().TrimEnd('/');
        return h.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || h.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? h : "http://" + h;
    }

    public static bool ValidWatts(double v) => !double.IsNaN(v) && !double.IsInfinity(v) && v >= 0 && v < 100000;

    /// <summary>Lê o corpo com teto de bytes DURANTE a leitura (antes de JSON/parse).
    /// Lança InvalidOperationException se passar do teto.</summary>
    public static async Task<byte[]> ReadCappedAsync(HttpResponseMessage response,
        int maxBytes, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
            throw new InvalidOperationException(
                "a tomada respondeu com dados demais (" + declared + " bytes) — não parece uma Tapo");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (memory.Length + read > maxBytes)
                throw new InvalidOperationException(
                    "a tomada respondeu com dados demais (mais de " + maxBytes + " bytes) — não parece uma Tapo");
            memory.Write(buffer, 0, read);
        }
        return memory.ToArray();
    }

    public static async Task<string> ReadCappedStringAsync(HttpResponseMessage response,
        int maxBytes, CancellationToken ct) =>
        Encoding.UTF8.GetString(await ReadCappedAsync(response, maxBytes, ct));

    public static double? Number(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Number => e.GetDouble(),
        JsonValueKind.String when double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => null
    };

    public static double? Find(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) ? Number(p) : null;

    /// <summary>GET que devolve um número extraído do JSON, ou null se a tomada não respondeu como esperado.</summary>
    public static async Task<double?> GetNumberAsync(
        HttpClient http, string url, Func<JsonElement, double?> pick, CancellationToken ct,
        Action<HttpRequestMessage>? configure = null)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.ConnectionClose = true; // conexão nova a cada leitura: uma tomada que caiu não fica presa numa conexão antiga
            configure?.Invoke(request);
            using var response = await http.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) return null;
            var text = await ReadCappedStringAsync(response, MaxResponseBytes, ct);
            using var doc = JsonDocument.Parse(text);
            return pick(doc.RootElement);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }
}
