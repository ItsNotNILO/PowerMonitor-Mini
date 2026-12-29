namespace PowerMonitor.Mini.Core;

/// <summary>
/// Tomada FAKE de demonstração: dados
/// simulados realistas para testar o app sem a tomada real. Não gera tráfego de rede,
/// não pede senha e é sempre marcada como DEMONSTRAÇÃO na tela — nunca pode ser
/// confundida com medição real. O perfil imita um PC: madrugada quase parado, manhã
/// trabalhando, noite jogando. Tudo determinístico a partir do relógio, então hoje,
/// mês e histórico batem entre si (e com a tarifa da tela Conta, via custo = kWh × tarifa).
/// </summary>
public static class DemoPlug
{
    /// <summary>Prefixo do Id da tomada fake (é assim que o app reconhece a demonstração).</summary>
    public const string IdPrefix = "demo-";
    public const string DisplayName = "Tomada de demonstração";

    public static bool IsDemoId(string? id) =>
        id is not null && id.StartsWith(IdPrefix, StringComparison.Ordinal);

    // perfil médio em watts por hora do dia (PC de casa)
    private static readonly double[] ProfileWatts =
    {
        12, 10, 9, 9, 10, 18,      // 00–05 madrugada: standby
        45, 85, 110, 125, 135, 120, // 06–11 manhã: acordando e trabalhando
        95, 130, 145, 150, 140, 165, // 12–17 tarde
        210, 255, 275, 240, 150, 60, // 18–23 noite: jogo e desligando
    };

    /// <summary>Variação suave e determinística (senos combinados): oscila a cada leitura
    /// sem pular, igual a uma carga real.</summary>
    private static double Wobble(DateTimeOffset now)
    {
        var t = now.ToUnixTimeMilliseconds() / 1000.0;
        return 1 + 0.10 * Math.Sin(t / 47.0) + 0.06 * Math.Sin(t / 13.0 + 1.7)
                 + 0.03 * Math.Sin(t / 3.1 + 0.4);
    }

    /// <summary>Potência média simulada num instante (sem a oscilação fina).</summary>
    private static double MeanWatts(DateTimeOffset when)
    {
        var hour = when.Hour;
        var next = (hour + 1) % 24;
        var fraction = when.Minute / 60.0;
        var mean = ProfileWatts[hour] * (1 - fraction) + ProfileWatts[next] * fraction;
        // fim de semana joga mais à tarde; dia útil, menos
        if (when.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday && hour is >= 13 and <= 18)
            mean *= 1.35;
        return mean * DayFactor(when.Date);
    }

    /// <summary>Fator por dia (0,85–1,15), determinístico pela data: nem todo dia é igual.</summary>
    private static double DayFactor(DateTime date)
    {
        var hash = Math.Sin(date.DayOfYear * 12.9898 + date.Year * 78.233) * 43758.5453;
        var unit = hash - Math.Floor(hash);
        return 0.85 + unit * 0.30;
    }

    /// <summary>Potência ao vivo simulada. Desligada = 0 W, sempre.</summary>
    public static double WattsNow(DateTimeOffset now, bool isOn) =>
        isOn ? Math.Round(MeanWatts(now) * Wobble(now)) : 0;

    /// <summary>Tensão simulada da rede (127 V nominal, oscilando devagar).</summary>
    public static double VoltageNow(DateTimeOffset now) =>
        Math.Round(127 + 1.6 * Math.Sin(now.ToUnixTimeMilliseconds() / 240000.0), 1);

    /// <summary>Corrente coerente com potência e tensão (A = W ÷ V).</summary>
    public static double CurrentNow(DateTimeOffset now, bool isOn)
    {
        var volts = VoltageNow(now);
        return volts > 0 ? Math.Round(WattsNow(now, isOn) / volts, 2) : 0;
    }

    /// <summary>Energia simulada entre dois instantes, integrando o perfil minuto a minuto.
    /// Assume a tomada ligada no período (o histórico é do que "passou" por ela).</summary>
    public static double EnergyKwh(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from) return 0;
        var totalWh = 0.0;
        var cursor = from;
        while (cursor < to)
        {
            var stepEnd = cursor.AddMinutes(5);
            if (stepEnd > to) stepEnd = to;
            var mid = cursor + (stepEnd - cursor) / 2;
            totalWh += MeanWatts(mid) * (stepEnd - cursor).TotalHours;
            cursor = stepEnd;
        }
        return totalWh / 1000.0;
    }

    /// <summary>kWh de hoje até agora (desde 00h00). Desligada não soma:
    /// demonstração desligada mostrando consumo era incoerência interna.</summary>
    public static double TodayKwh(DateTimeOffset now, bool isOn = true) =>
        isOn ? EnergyKwh(new DateTimeOffset(now.Date, now.Offset), now) : 0;

    /// <summary>kWh do mês até agora (dias anteriores inteiros + hoje parcial).
    /// Desligada não soma.</summary>
    public static double MonthKwh(DateTimeOffset now, bool isOn = true) =>
        isOn ? EnergyKwh(new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, now.Offset), now) : 0;

    /// <summary>Série horária em Wh a partir de <paramref name="start"/> (horas futuras = 0),
    /// no mesmo formato que a Tapo entrega ao histórico.</summary>
    public static double[] HourlyWh(DateTimeOffset start, int hours, DateTimeOffset now,
        bool isOn = true)
    {
        var values = new double[hours];
        if (!isOn) return values; // desligada: histórico simulado zerado, não soma
        for (var i = 0; i < hours; i++)
        {
            var hourStart = start.AddHours(i);
            if (hourStart >= now) { values[i] = 0; continue; }
            var hourEnd = hourStart.AddHours(1);
            if (hourEnd > now) hourEnd = now;
            values[i] = Math.Round(EnergyKwh(hourStart, hourEnd) * 1000);
        }
        return values;
    }

    /// <summary>Série diária em Wh dos dias do mês até hoje (dia atual parcial).</summary>
    public static double[] DailyWh(DateTimeOffset now) =>
        DailyWhRange(new DateTime(now.Year, now.Month, 1), now);

    /// <summary>
    /// Série diária simulada do mês mais antigo navegável (atual − 3) até hoje, no
    /// mesmo formato da série real: a navegação de meses do Histórico tem que dar
    /// para ver na demonstração, sem a tomada de verdade (0.1.6).
    /// </summary>
    public static (DateTime Start, double[] Wh) DailyHistoryWh(DateTimeOffset now,
        bool isOn = true)
    {
        var start = DailyHistory.EarliestMonth(now);
        if (!isOn)
        {
            var days = (now.Date - start.Date).Days + 1;
            return (start, new double[days]);
        }
        return (start, DailyWhRange(start, now));
    }

    /// <summary>Wh por dia de <paramref name="firstDay"/> até hoje (dia atual parcial).</summary>
    private static double[] DailyWhRange(DateTime firstDay, DateTimeOffset now)
    {
        var days = (now.Date - firstDay.Date).Days + 1;
        var values = new double[days];
        for (var i = 0; i < days; i++)
        {
            var day = firstDay.Date.AddDays(i);
            var dayStart = new DateTimeOffset(day, now.Offset);
            var dayEnd = day == now.Date ? now : dayStart.AddDays(1);
            values[i] = Math.Round(EnergyKwh(dayStart, dayEnd) * 1000);
        }
        return values;
    }
}
