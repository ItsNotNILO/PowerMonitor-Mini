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
    /// <summary>Teto da resposta de histórico antes de qualquer parse (bytes/caracteres).</summary>
    public const int MaxResponseChars = 256 * 1024;

    public static double[]? Parse(string response, long expectedStart, int expectedInterval, out string? problem,
        int minValues = 1, int maxValues = int.MaxValue, DateTimeOffset? now = null)
    {
        problem = null;
        if (response is null || response.Length > MaxResponseChars)
        {
            problem = "a tomada respondeu com dados demais — não parece uma Tapo";
            return null;
        }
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
            // Início/intervalo precisam vir conferidos: sem o eco, alinhar a série
            // por suposição rotula dia/hora errados (auditoria 0.1.6).
            if (!result.TryGetProperty("start_timestamp", out var startElement)
                || startElement.ValueKind != JsonValueKind.Number
                || !startElement.TryGetInt64(out var echoedStart))
            {
                problem = "a tomada não confirmou o início do histórico (start_timestamp ausente)";
                return null;
            }
            if (echoedStart != expectedStart)
            {
                problem = "a tomada devolveu outro intervalo do que o pedido";
                return null;
            }
            if (!result.TryGetProperty("interval", out var intervalElement)
                || intervalElement.ValueKind != JsonValueKind.Number
                || !intervalElement.TryGetInt32(out var echoedInterval))
            {
                problem = "a tomada não confirmou o intervalo do histórico (interval ausente)";
                return null;
            }
            if (echoedInterval != expectedInterval)
            {
                problem = expectedInterval == 60
                    ? "a tomada devolveu valores que não são de hora em hora"
                    : "a tomada devolveu valores que não são por dia";
                return null;
            }
            // teto da lista ANTES de montar os valores
            if (data.GetArrayLength() > maxValues)
            {
                problem = "a tomada devolveu valores demais para o histórico pedido";
                return null;
            }
            // teto físico por intervalo (P110/P115, 16 A: ~4 kW; dia cheio ~96 kWh):
            // valor acima disso é aparelho errado/quebrado, não consumo
            var maxPlausibleWh = expectedInterval == 60 ? 4_000.0 : 96_000.0;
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
            if (now is { } reference)
            {
                if (!result.TryGetProperty("local_time", out var timeElement)
                    || timeElement.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(timeElement.GetString()))
                {
                    problem = "não consegui conferir o relógio da tomada (local_time ausente)";
                    return null;
                }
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

/// <summary>
/// Recorte de um mês da série diária: valores em Wh por dia (dia 1 em diante) e se o
/// recorte cobre o mês inteiro (mês passado) ou até hoje (mês atual). Recorte parcial
/// nunca é apresentado como total do mês — a tela rotula como parcial.
/// </summary>
public sealed record MonthSlice(int Year, int Month, double[] DailyWh, bool IsComplete, bool IsCurrent,
    int FirstDay = 1)
{
    public double TotalKwh => DailyWh.Sum() / 1000.0;
    /// <summary>Zero num mês passado pode ser "antes da tomada existir" — não é medição.</summary>
    public bool HasConsumption => DailyWh.Any(wh => wh > 0);
}

/// <summary>
/// Série diária contínua (Wh por dia a partir de <see cref="Start"/>) montada dos
/// trimestres que a Tapo devolve, com navegação por mês: mês atual + até 3 meses
/// completos anteriores (o que a memória da tomada guarda).
/// </summary>
public sealed class DailyHistory
{
    /// <summary>Meses completos anteriores ao atual que a navegação alcança.</summary>
    public const int MonthsBack = 3;

    public DateTime Start { get; }
    public double[] Wh { get; }
    /// <summary>Último dia coberto pela série (inclusive).</summary>
    public DateTime End => Start.AddDays(Wh.Length - 1);

    public DailyHistory(DateTime start, double[] wh)
    {
        Start = start.Date;
        Wh = wh;
    }

    /// <summary>Primeiro dia do mês mais antigo navegável (atual − 3 meses).</summary>
    public static DateTime EarliestMonth(DateTimeOffset now) =>
        new DateTime(now.Year, now.Month, 1).AddMonths(-MonthsBack);

    /// <summary>
    /// Inícios de trimestre que cobrem do mês mais antigo navegável até o mês atual.
    /// São sempre dois trimestres (o atual e o anterior): 4 meses nunca cabem num
    /// trimestre só, e o mês atual nunca passa do trimestre dele.
    /// </summary>
    public static IReadOnlyList<DateTime> QuarterStarts(DateTimeOffset now)
    {
        var earliest = EarliestMonth(now);
        var first = new DateTime(earliest.Year, (earliest.Month - 1) / 3 * 3 + 1, 1);
        var current = new DateTime(now.Year, (now.Month - 1) / 3 * 3 + 1, 1);
        var starts = new List<DateTime>();
        for (var q = first; q <= current; q = q.AddMonths(3)) starts.Add(q);
        return starts;
    }

    /// <summary>Offset de navegação preso aos limites: 0 = mês atual, −3 = o mais antigo.</summary>
    public static int ClampOffset(int offset) => Math.Clamp(offset, -MonthsBack, 0);

    /// <summary>Mês (dia 1) de um offset de navegação, já preso aos limites.</summary>
    public static DateTime MonthForOffset(DateTimeOffset now, int offset) =>
        new DateTime(now.Year, now.Month, 1).AddMonths(ClampOffset(offset));

    /// <summary>
    /// Junta os trimestres devolvidos numa série só. Trimestre que não encosta no
    /// seguinte (série curta demais, buraco) é descartado em vez de alinhado por
    /// suposição: vale o trecho contínuo mais recente, e os meses fora dele aparecem
    /// como "a tomada não devolveu" na tela.
    /// </summary>
    public static DailyHistory? Combine(IEnumerable<(DateTime Start, double[] Wh)> quarters)
    {
        var ordered = quarters.Where(q => q.Wh.Length > 0).OrderBy(q => q.Start).ToList();
        if (ordered.Count == 0) return null;
        // anda de trás para frente mantendo só o que encosta sem buraco
        var kept = new List<(DateTime Start, double[] Wh)> { ordered[^1] };
        for (var i = ordered.Count - 2; i >= 0; i--)
        {
            var (start, wh) = ordered[i];
            if (start.Date.AddDays(wh.Length) != kept[0].Start.Date) break;
            kept.Insert(0, ordered[i]);
        }
        return new DailyHistory(kept[0].Start,
            kept.SelectMany(q => q.Wh).ToArray());
    }

    /// <summary>
    /// Recorte do mês pedido, ou null se a série não cobre nenhum dia dele (mês fora
    /// do que a tomada devolveu, ou mês futuro). Mês atual espera dias até hoje;
    /// mês passado espera o mês inteiro — menos que isso é parcial, nunca "fechado".
    /// </summary>
    public MonthSlice? Slice(int year, int month, DateTimeOffset now)
    {
        var monthStart = new DateTime(year, month, 1);
        if (monthStart > new DateTime(now.Year, now.Month, 1)) return null;
        var startIndex = (monthStart - Start).Days;
        var daysInMonth = DateTime.DaysInMonth(year, month);
        var isCurrent = year == now.Year && month == now.Month;
        var expectedDays = isCurrent ? now.Day : daysInMonth;
        // dias do mês que a série realmente cobre (pode começar no meio, se a série
        // começar depois do dia 1 — aí o recorte sai deslocado e parcial, rotulado)
        var from = Math.Max(startIndex, 0);
        var to = Math.Min(startIndex + expectedDays, Wh.Length);
        if (to <= from) return null;
        var values = Wh[from..to];
        var complete = startIndex >= 0 && values.Length == expectedDays;
        // primeiro dia do mês presente no recorte (rótulo do gráfico não pode mentir o dia)
        return new MonthSlice(year, month, values, complete, isCurrent, from - startIndex + 1);
    }

    /// <summary>Recorte pelo offset de navegação (0 = atual … −3).</summary>
    public MonthSlice? SliceForOffset(DateTimeOffset now, int offset)
    {
        var month = MonthForOffset(now, offset);
        return Slice(month.Year, month.Month, now);
    }
}
