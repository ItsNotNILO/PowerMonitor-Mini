using System.Globalization;
using System.Text.Json;

namespace PowerMonitor.Mini.Core;

/// <summary>
/// Leitura da série de energia que a Tapo guarda na própria memória (comando get_energy_data, o mesmo do
/// PowerMonitor de desktop). Valores em Wh por intervalo (60 = hora a hora, 1440 = por dia).
/// </summary>
public static class HistorySeries
{
    /// <summary>Parâmetros do pedido get_energy_data para o intervalo [start, end).</summary>
    public static Dictionary<string, object?> Parameters(DateTimeOffset start, DateTimeOffset end, int intervalMinutes) => new()
    {
        ["start_timestamp"] = start.ToUnixTimeSeconds(),
        ["end_timestamp"] = end.ToUnixTimeSeconds(),
        ["interval"] = intervalMinutes,
    };

    /// <summary>
    /// Lê a resposta da tomada: valores em Wh ou null com o motivo em <paramref name="problem"/>.
    /// Mesmas validações do desktop (PlugHistoryImporter): quantidade de valores dentro do
    /// esperado e relógio da tomada (local_time) perto do relógio do celular — sem isso uma
    /// série curta/deslocada vira gráfico e "hoje/mês" silenciosamente errados.
    /// </summary>
    public static double[]? Parse(string response, long expectedStart, int expectedInterval, out string? problem,
        int minValues = 1, int maxValues = int.MaxValue, DateTimeOffset? now = null)
    {
        problem = null;
        JsonDocument document;
        try { document = JsonDocument.Parse(response); }
        catch (JsonException) { problem = "a resposta da tomada não é JSON"; return null; }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { problem = "a resposta da tomada não é um objeto JSON"; return null; }
            var errorCode = 0;
            if (root.TryGetProperty("error_code", out var errorElement))
            {
                if (errorElement.ValueKind == JsonValueKind.Number)
                    errorElement.TryGetInt32(out errorCode);
                else if (errorElement.ValueKind == JsonValueKind.String)
                    int.TryParse(errorElement.GetString(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out errorCode);
            }
            if (errorCode != 0)
            {
                problem = "a tomada recusou o histórico (error_code " + errorCode.ToString(CultureInfo.InvariantCulture) + ")";
                return null;
            }
            if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                problem = "a tomada respondeu sem a lista de valores";
                return null;
            }
            if (result.TryGetProperty("start_timestamp", out var startElement) && startElement.ValueKind == JsonValueKind.Number
                && startElement.TryGetInt64(out var echoedStart) && echoedStart != expectedStart)
            {
                problem = "a tomada devolveu outro intervalo do que o pedido";
                return null;
            }
            if (result.TryGetProperty("interval", out var intervalElement) && intervalElement.ValueKind == JsonValueKind.Number
                && intervalElement.TryGetInt32(out var echoedInterval) && echoedInterval != expectedInterval)
            {
                problem = expectedInterval == 60
                    ? "a tomada devolveu valores que não são de hora em hora"
                    : "a tomada devolveu valores que não são por dia";
                return null;
            }
            // teto plausível por intervalo (P110: ~3,7 kW): 1e308 da tomada viraria custo astronômico
            var maxPlausibleWh = expectedInterval == 60 ? 10_000.0 : 250_000.0;
            var values = new List<double>();
            foreach (var element in data.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var value)
                    || !double.IsFinite(value) || value < 0 || value > maxPlausibleWh)
                {
                    problem = "a tomada devolveu um valor de consumo inválido";
                    return null;
                }
                values.Add(value);
            }
            if (values.Count < minValues || values.Count > maxValues)
            {
                problem = expectedInterval == 60
                    ? "a tomada devolveu " + values.Count.ToString(CultureInfo.InvariantCulture)
                        + " horas em vez de " + maxValues.ToString(CultureInfo.InvariantCulture)
                    : "a tomada devolveu " + values.Count.ToString(CultureInfo.InvariantCulture)
                        + " dias, fora do esperado para o trimestre";
                return null;
            }
            if (now is { } reference
                && result.TryGetProperty("local_time", out var timeElement) && timeElement.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(timeElement.GetString()))
            {
                // formato inesperado não pode desligar a checagem em silêncio: ou confere, ou recusa
                if (!DateTime.TryParseExact(timeElement.GetString(),
                        new[] { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss", "yyyy/MM/dd HH:mm:ss" },
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var plugClock))
                {
                    problem = "não consegui conferir o relógio da tomada (local_time em formato inesperado)";
                    return null;
                }
                var difference = Math.Abs((plugClock - reference.DateTime).TotalMinutes);
                if (difference > 10)
                {
                    problem = "o relógio da tomada difere do celular em "
                        + difference.ToString("0", CultureInfo.InvariantCulture)
                        + " minutos (histórico ficaria deslocado)";
                    return null;
                }
            }
            return values.ToArray();
        }
    }

    /// <summary>
    /// Projeção simples do mês: kWh do mês até agora dividido pela fração do mês já passada.
    /// Devolve null no comecinho do mês (projeção sem base) ou sem consumo.
    /// </summary>
    public static double? ProjectMonthKwh(double monthKwh, DateTimeOffset now)
    {
        if (monthKwh <= 0) return null;
        var daysInMonth = DateTime.DaysInMonth(now.Year, now.Month);
        var elapsedDays = now.Day - 1 + now.TimeOfDay.TotalDays;
        if (elapsedDays < 0.5) return null;
        return monthKwh / elapsedDays * daysInMonth;
    }
}
