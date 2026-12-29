using System.Text;
using PowerMonitor.Core.Billing;
using PowerMonitor.Core.Settings;
using PowerMonitor.Mini.Core;
using PowerMonitor.Tapo;

// Testes do PowerMonitor Mini (console, sem framework): cálculo do kWh, importador de conta
// reaproveitado do desktop e leitura da série de histórico da Tapo. Sai com código 1 se algo falhar.
var failures = 0;
void Check(string name, bool condition, string detail = "")
{
    Console.WriteLine((condition ? "OK   " : "FALHA") + " " + name + (detail.Length > 0 ? " — " + detail : ""));
    if (!condition) failures++;
}
bool Near(double a, double b, double tolerance = 0.0001) => Math.Abs(a - b) <= tolerance;

// 1) Custo final do kWh: (tarifa + bandeira) / [(1-ICMS)(1-PIS/COFINS)]
var settings = new AppSettings
{
    TariffRsKwh = 0.91111110, IcmsPercent = 18, PisCofinsPercent = 5.50, ActiveFlag = "green",
};
var expected = 0.91111110 / (0.82 * 0.945);
Check("custo final do kWh (bandeira verde)", Near(settings.EffectiveRateRsKwh, expected),
    settings.EffectiveRateRsKwh.ToString("F6") + " esperado " + expected.ToString("F6"));
var red = settings with { ActiveFlag = "red", RedFlagLevel = 1 };
Check("bandeira vermelha 1 soma o adicional", red.EffectiveRateRsKwh > settings.EffectiveRateRsKwh);

// 2) Importador de conta (texto fictício no formato EDP, o mesmo do autoteste do desktop)
const string edpText = """
    EDP SP DISTRIB DE ENERGIA SA
    DANF3E - DOCUMENTO AUXILIAR DA NOTA FISCAL DE ENERGIA ELETRICA ELETRONICA
    FULANO EXEMPLO
    04/10/2026 04/11/2026 31 05/12/2026
    0605 TUSD - Consumo kWh 187,0000 0,51234567 95,81 4,79 95,81 18,000 17,25 0,45667000
    0601 TE - Consumo kWh 187,0000 0,39876543 74,57 3,73 74,57 18,000 13,42 0,33003000
    PIS 170,38 0,98 1,67
    COFINS 170,38 4,52 7,70
    VERDE: 05/10/2026 a 04/11/2026-31 dias
    TOTAL 170,38
    """;
var detection = DistributorRegistry.Detect(edpText);
Check("detecção da distribuidora EDP", detection.Model?.Id == "edp-sp");
var bill = detection.Model!.Parse(edpText);
Check("tarifa TUSD+TE lida", bill.TariffRsKwh is { } t && Near(t, 0.51234567 + 0.39876543, 0.000001),
    bill.TariffRsKwh?.ToString("F8") ?? "null");
Check("ICMS lido", bill.IcmsPercent is { } icms && Near(icms, 18, 0.01), bill.IcmsPercent?.ToString() ?? "null");
Check("PIS/COFINS lido", bill.PisCofinsPercent is { } pc && Near(pc, 5.50, 0.01), bill.PisCofinsPercent?.ToString() ?? "null");
Check("bandeira verde lida", bill.ActiveFlag == "green", bill.ActiveFlag ?? "null");

// 3) PDF de verdade (gerado aqui, com o mesmo texto) -> extração -> importador
var pdf = MinimalPdf(edpText.Split('\n'));
Check("extração de texto do PDF", BillPdfReader.TryExtractText(pdf, out var extracted, out var pdfError), pdfError);
var fromPdf = DistributorRegistry.Detect(extracted);
Check("distribuidora detectada a partir do PDF", fromPdf.Model?.Id == "edp-sp");
Check("PDF inválido é recusado com mensagem", !BillPdfReader.TryExtractText(new byte[] { 1, 2, 3 }, out _, out var invalidError)
    && invalidError.Length > 0);

// 4) Série de histórico da Tapo (get_energy_data)
const string hourlyJson = """{"error_code":0,"result":{"start_timestamp":1766000000,"interval":60,"data":[120,0,85.5,200],"local_time":"2026-12-17 10:00:00"}}""";
var hourly = HistorySeries.Parse(hourlyJson, 1766000000, 60, out var hourlyProblem);
Check("série horária lida", hourly is { Length: 4 } && Near(hourly[2], 85.5), hourlyProblem ?? "");
Check("intervalo trocado é recusado",
    HistorySeries.Parse(hourlyJson, 1766000000, 1440, out var wrongInterval) is null && wrongInterval is not null);
Check("error_code da tomada vira problema claro",
    HistorySeries.Parse("""{"error_code":-1001}""", 0, 60, out var refused) is null && refused!.Contains("-1001"));
Check("JSON quebrado é recusado", HistorySeries.Parse("não é json", 0, 60, out _) is null);

// 5) Projeção do mês
var midMonth = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.FromHours(-3));
var projected = HistorySeries.ProjectMonthKwh(50, midMonth);
Check("projeção no meio do mês", projected is { } p && p > 95 && p < 105, projected?.ToString("F1") ?? "null");
Check("sem projeção no primeiro dia", HistorySeries.ProjectMonthKwh(1,
    new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.FromHours(-3))) is null);

// 6) Número digitado/colado na tela Conta (bug provado: "0.85" valia 85 na 0.1.0)
Check("ponto decimal colado vale decimal", Near(NumberParsing.ParsePtBr("0.85"), 0.85));
Check("tarifa com ponto não vira 911111", Near(NumberParsing.ParsePtBr("0.911111"), 0.911111, 0.0000001));
Check("vírgula decimal pt-BR", Near(NumberParsing.ParsePtBr("0,85"), 0.85));
Check("milhar com vírgula", Near(NumberParsing.ParsePtBr("1.234,56"), 1234.56));
Check("percentual com ponto", Near(NumberParsing.ParsePtBr("18.5"), 18.5));
Check("inteiro puro", Near(NumberParsing.ParsePtBr("18"), 18));
Check("texto inválido vira 0", NumberParsing.ParsePtBr("abc") == 0 && NumberParsing.ParsePtBr("") == 0);

// 7) Histórico: quantidade e relógio da tomada (mesmas validações do desktop)
var nowRef = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.FromHours(-3));
Check("série curta é recusada quando o esperado é 168",
    HistorySeries.Parse(hourlyJson, 1766000000, 60, out var shortProblem,
        minValues: 168, maxValues: 168, now: nowRef) is null && shortProblem is not null);
const string clockJson = """{"error_code":0,"result":{"start_timestamp":1766000000,"interval":60,"data":[1,2],"local_time":"2026-12-27 15:00:00"}}""";
Check("relógio da tomada 3h fora é recusado",
    HistorySeries.Parse(clockJson, 1766000000, 60, out var clockProblem,
        minValues: 1, maxValues: 168, now: nowRef) is null && clockProblem!.Contains("relógio"));
const string clockOkJson = """{"error_code":0,"result":{"start_timestamp":1766000000,"interval":60,"data":[1,2],"local_time":"2026-12-27 12:03:00"}}""";
Check("relógio perto passa",
    HistorySeries.Parse(clockOkJson, 1766000000, 60, out _, minValues: 1, maxValues: 168, now: nowRef) is { Length: 2 });

// 8) Tomada fake de demonstração: coerência dos dados simulados
var demoNow = new DateTimeOffset(2026, 12, 27, 20, 30, 0, TimeSpan.FromHours(-3));
Check("demonstração desligada = 0 W", DemoPlug.WattsNow(demoNow, isOn: false) == 0);
Check("demonstração ligada consome", DemoPlug.WattsNow(demoNow, isOn: true) > 50,
    DemoPlug.WattsNow(demoNow, true).ToString("F0") + " W às 20h30");
Check("demonstração determinística no mesmo instante",
    DemoPlug.WattsNow(demoNow, true) == DemoPlug.WattsNow(demoNow, true));
Check("corrente × tensão ≈ potência",
    Near(DemoPlug.CurrentNow(demoNow, true) * DemoPlug.VoltageNow(demoNow),
        DemoPlug.WattsNow(demoNow, true), 2));
var demoToday = DemoPlug.TodayKwh(demoNow);
var demoMonth = DemoPlug.MonthKwh(demoNow);
Check("hoje positivo e menor que o mês", demoToday > 0 && demoToday < demoMonth,
    demoToday.ToString("F2") + " de " + demoMonth.ToString("F2") + " kWh");
var demoDaily = DemoPlug.DailyWh(demoNow);
Check("série diária soma o mês", Near(demoDaily.Sum() / 1000.0, demoMonth, 0.05),
    (demoDaily.Sum() / 1000.0).ToString("F2") + " vs " + demoMonth.ToString("F2"));
var demoHourlyStart = new DateTimeOffset(demoNow.Date, demoNow.Offset).AddDays(-6);
var demoHourly = DemoPlug.HourlyWh(demoHourlyStart, 7 * 24, demoNow);
Check("série horária tem 168 valores", demoHourly.Length == 168);
Check("horas futuras zeradas", demoHourly.Skip(6 * 24 + 21).All(v => v == 0));
Check("horas de hoje somam o dia", Near(demoHourly.Skip(6 * 24).Sum() / 1000.0, demoToday, 0.05),
    (demoHourly.Skip(6 * 24).Sum() / 1000.0).ToString("F2") + " vs " + demoToday.ToString("F2"));
Check("custo da demonstração = kWh × tarifa da conta",
    Near(demoToday * settings.EffectiveRateRsKwh, demoToday * expected, 0.0001));
Check("id fake reconhecido e real não",
    DemoPlug.IsDemoId("demo-abc") && !DemoPlug.IsDemoId("abc123"));


// 9) Revisão cega 0.1.4 — freio anti-2203 reconhece recusa nos dois protocolos
Check("auth PT do protocolo interno reconhecida",
    AuthError.IsAuthError("o e-mail ou a senha da conta TP-Link não conferem com os da tomada"));
Check("auth -1501 reconhecida", AuthError.IsAuthError("login recusado (erro -1501)"));
Check("timeout não é auth", !AuthError.IsAuthError("a tomada não respondeu a tempo"));
Check("erro de rede não é auth", !AuthError.IsAuthError("Connection refused"));

// 10) Senha só para endereço local
Check("IP de casa aceito", PlugHost.ValidateLocal("192.168.1.50") is null);
Check("IP com porta aceito", PlugHost.ValidateLocal("10.0.0.5:80") is null);
Check("IP público recusado", PlugHost.ValidateLocal("8.8.8.8") is not null);
Check("domínio público recusado", PlugHost.ValidateLocal("evil.com") is not null);
Check("https recusado (downgrade)", PlugHost.ValidateLocal("https://192.168.1.5") is not null);
Check("IPv6 recusado com motivo", PlugHost.ValidateLocal("::1") is not null);
Check("nome .local recusado (0.1.7)", PlugHost.ValidateLocal("tapo-pc.local") is not null);
var publicHostThrew = false;
try { _ = new TapoClientPowerSource("8.8.8.8", "a@b.c", "x"); }
catch (ArgumentException) { publicHostThrew = true; }
Check("construtor Tapo recusa host público", publicHostThrew);

// 11) Dispose não derruba operação seguinte (ObjectDisposedException do semáforo)
var disposedSource = new TapoClientPowerSource("192.168.1.50", "a@b.c", "x");
disposedSource.Dispose();
disposedSource.Dispose();
var afterDispose = await disposedSource.ReadStateAsync();
Check("leitura após Dispose devolve null sem exceção", afterDispose is null);
Check("liga/desliga após Dispose devolve false", !await disposedSource.SetPowerAsync(true));

// 12) Conta plausível (custo não mente)
Check("conta normal passa", BillingValidation.Validate(0.911111, 18, 5.5) is null);
Check("ICMS 150 recusado", BillingValidation.Validate(0.9, 150, 150) is not null);
Check("tarifa zero recusada", BillingValidation.Validate(0, 18, 5.5) is not null);
Check("tarifa absurda recusada", BillingValidation.Validate(1887, 18, 5.5) is not null);
Check("número científico não vira tarifa", NumberParsing.ParsePtBr("1e3") == 0);
Check("r$ minúsculo aceito", Near(NumberParsing.ParsePtBr("r$ 0,85"), 0.85));
Check("formato US com milhar", Near(NumberParsing.ParsePtBr("1,234.56"), 1234.56));

// 13) Histórico endurecido
Check("error_code string recusado",
    HistorySeries.Parse("{\"error_code\":\"-1001\",\"result\":{\"start_timestamp\":1,\"interval\":60,\"data\":[5]}}",
        1, 60, out _) is null);
Check("valor astronômico recusado",
    HistorySeries.Parse("{\"error_code\":0,\"result\":{\"start_timestamp\":1,\"interval\":60,\"data\":[1e308]}}",
        1, 60, out _) is null);
Check("local_time com T conferido (3h fora recusa)",
    HistorySeries.Parse("{\"error_code\":0,\"result\":{\"start_timestamp\":1,\"interval\":60,\"data\":[5],\"local_time\":\"2026-12-27T15:00:00\"}}",
        1, 60, out _, now: nowRef) is null);
Check("local_time ilegível recusa em vez de ignorar",
    HistorySeries.Parse("{\"error_code\":0,\"result\":{\"start_timestamp\":1,\"interval\":60,\"data\":[5],\"local_time\":\"ontem\"}}",
        1, 60, out _, now: nowRef) is null);

// 14) Últimas 24h de verdade (termina na hora atual, não no dia civil)
var seriesStart = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.FromHours(-3));
var series = Enumerable.Range(0, 168).Select(i => (double)i).ToArray();
var window = HistoryWindow.Last24(series, seriesStart,
    new DateTimeOffset(2026, 12, 27, 12, 30, 0, TimeSpan.FromHours(-3)));
Check("janela 24h termina na hora atual",
    window is { } w && w.Values.Length == 24 && w.Values[^1] == 6 * 24 + 12
    && w.Start.Hour == 13 && w.Start.Day == 26,
    window?.Start.ToString() ?? "null");

// 15) CNPJ manda na detecção (adjetivo "ampla" não gera ambiguidade falsa)
var cnpjDetection = DistributorRegistry.Detect("EDP SP DISTRIB DE ENERGIA SA 02.302.100/0001-06 ampla cobertura");
Check("CNPJ vence sinal genérico", cnpjDetection.Model?.Id == "edp-sp" && !cnpjDetection.Ambiguous);

// 16) Bandeirinhas da tela Agora: mapeamento conta salva -> bandeira acesa (0.1.5)
var flagGreen = TariffFlagState.FromBilling("green", 0.911111);
Check("verde acende só a verde",
    flagGreen.IsConfigured && flagGreen.IsLit("green") && !flagGreen.IsLit("yellow") && !flagGreen.IsLit("red")
    && flagGreen.SurchargeRsKwh == 0 && flagGreen.DisplayName == "Verde");
var flagYellow = TariffFlagState.FromBilling("yellow", 0.911111);
Check("amarela acende só a amarela, com acréscimo ANEEL",
    flagYellow.IsLit("yellow") && !flagYellow.IsLit("green") && !flagYellow.IsLit("red")
    && Near(flagYellow.SurchargeRsKwh, 0.01885, 0.000001));
var flagRed1 = TariffFlagState.FromBilling("red1", 0.911111);
Check("vermelha 1 acende a vermelha com patamar 1",
    flagRed1.IsLit("red") && flagRed1.RedLevel == 1 && Near(flagRed1.SurchargeRsKwh, 0.04463, 0.000001)
    && flagRed1.DisplayName == "Vermelha patamar 1");
var flagRed2 = TariffFlagState.FromBilling("red2", 0.911111);
Check("vermelha 2 acende a vermelha com patamar 2",
    flagRed2.IsLit("red") && flagRed2.RedLevel == 2 && Near(flagRed2.SurchargeRsKwh, 0.07877, 0.000001)
    && flagRed2.DisplayName == "Vermelha patamar 2");
var flagNone = TariffFlagState.FromBilling("green", 0);
Check("sem conta configurada nenhuma acende (não inventa verde)",
    !flagNone.IsConfigured && !flagNone.IsLit("green") && !flagNone.IsLit("yellow") && !flagNone.IsLit("red"));
Check("id de bandeira desconhecido não acende nada",
    !TariffFlagState.FromBilling("roxa", 0.911111).IsConfigured
    && !TariffFlagState.FromBilling(null, 0.911111).IsConfigured
    && !TariffFlagState.FromBilling("red2", double.NaN).IsConfigured);
Check("acréscimos iguais aos do AppSettings (sem divergência silenciosa)",
    Near(TariffFlagState.YellowSurchargeRsKwh, new AppSettings().YellowFlagRsKwh, 0.0000001)
    && Near(TariffFlagState.Red1SurchargeRsKwh, new AppSettings().RedFlag1RsKwh, 0.0000001)
    && Near(TariffFlagState.Red2SurchargeRsKwh, new AppSettings().RedFlag2RsKwh, 0.0000001));
Check("texto de acessibilidade nomeia a vigente",
    flagRed2.AccessibilityText.Contains("vermelha patamar 2")
    && flagNone.AccessibilityText.Contains("não configurada"));

// 17) Meses anteriores no Histórico (0.1.6): trimestres, recorte, navegação, demo
var dec28 = new DateTimeOffset(2026, 12, 28, 19, 36, 0, TimeSpan.FromHours(-3));
var quartersDec = DailyHistory.QuarterStarts(dec28);
Check("dezembro pede Q3+Q4 (setembro a dezembro)",
    quartersDec.Count == 2 && quartersDec[0] == new DateTime(2026, 7, 1)
    && quartersDec[1] == new DateTime(2026, 10, 1));
var quartersJan = DailyHistory.QuarterStarts(new DateTimeOffset(2027, 1, 15, 10, 0, 0, TimeSpan.FromHours(-3)));
Check("janeiro pede Q4 do ano anterior + Q1",
    quartersJan.Count == 2 && quartersJan[0] == new DateTime(2026, 10, 1)
    && quartersJan[1] == new DateTime(2027, 1, 1));
Check("mês mais antigo navegável é o atual - 3",
    DailyHistory.EarliestMonth(dec28) == new DateTime(2026, 9, 1)
    && DailyHistory.EarliestMonth(new DateTimeOffset(2027, 2, 3, 0, 0, 0, TimeSpan.FromHours(-3)))
        == new DateTime(2026, 11, 1));
Check("navegação presa aos limites (0 = atual, -3 = mais antigo)",
    DailyHistory.ClampOffset(-9) == -3 && DailyHistory.ClampOffset(2) == 0
    && DailyHistory.ClampOffset(-2) == -2
    && DailyHistory.MonthForOffset(dec28, -3) == new DateTime(2026, 9, 1)
    && DailyHistory.MonthForOffset(dec28, -99) == new DateTime(2026, 9, 1)
    && DailyHistory.MonthForOffset(new DateTimeOffset(2027, 1, 15, 0, 0, 0, TimeSpan.FromHours(-3)), -1)
        == new DateTime(2026, 12, 1));
// Q3 (92 dias) + Q4 (92 dias) contínuos, 1000 Wh/dia
var q3 = Enumerable.Repeat(1000.0, 92).ToArray();
var q4 = Enumerable.Repeat(2000.0, 92).ToArray();
var combined = DailyHistory.Combine(new[] { (new DateTime(2026, 7, 1), q3), (new DateTime(2026, 10, 1), q4) });
Check("trimestres contínuos juntam numa série só",
    combined is { } c && c.Start == new DateTime(2026, 7, 1) && c.Wh.Length == 184);
var sepSlice = combined!.SliceForOffset(dec28, -3);
Check("setembro recortado inteiro (30 dias, mês fechado)",
    sepSlice is { IsComplete: true, IsCurrent: false } && sepSlice.DailyWh.Length == 30
    && Near(sepSlice.TotalKwh, 30));
var decSlice = combined.SliceForOffset(dec28, 0);
Check("dezembro recortado até hoje (28 dias, completo até hoje)",
    decSlice is { IsComplete: true, IsCurrent: true } && decSlice.DailyWh.Length == 28
    && Near(decSlice.TotalKwh, 56));
Check("mês fora da série e mês futuro devolvem null (vazio honesto)",
    combined.Slice(2026, 6, dec28) is null && combined.Slice(2027, 1, dec28) is null);
// trimestre anterior curto demais = buraco: descarta em vez de alinhar por suposição
var gapped = DailyHistory.Combine(new[]
    { (new DateTime(2026, 7, 1), Enumerable.Repeat(1000.0, 80).ToArray()), (new DateTime(2026, 10, 1), q4) });
Check("buraco entre trimestres descarta o trecho antigo",
    gapped is { } g && g.Start == new DateTime(2026, 10, 1)
    && g.SliceForOffset(dec28, -3) is null && g.SliceForOffset(dec28, 0) is not null);
Check("sem trimestre nenhum, sem série",
    DailyHistory.Combine(Array.Empty<(DateTime, double[])>()) is null);
// mês parcial: série começa no meio de outubro
var midStart = new DailyHistory(new DateTime(2026, 10, 15), Enumerable.Repeat(500.0, 75).ToArray());
var octSlice = midStart.Slice(2026, 10, dec28);
Check("mês que começa no meio sai parcial e com o dia certo",
    octSlice is { IsComplete: false, FirstDay: 15 } && octSlice.DailyWh.Length == 17);
// mês atual truncado: só até dia 10
var truncated = new DailyHistory(new DateTime(2026, 10, 1), Enumerable.Repeat(500.0, 61 + 10).ToArray());
var truncSlice = truncated.SliceForOffset(dec28, 0);
Check("mês atual truncado sai parcial (não finge fechado)",
    truncSlice is { IsComplete: false, IsCurrent: true } && truncSlice.DailyWh.Length == 10);
// zero em mês passado não é medição
var zeroHistory = new DailyHistory(new DateTime(2026, 9, 1),
    Enumerable.Repeat(0.0, 30).Concat(Enumerable.Repeat(900.0, 61 + 28)).ToArray());
Check("mês passado zerado é reconhecido como sem consumo",
    zeroHistory.SliceForOffset(dec28, -3) is { HasConsumption: false }
    && zeroHistory.SliceForOffset(dec28, -1) is { HasConsumption: true });
// demonstração acompanha: meses anteriores coerentes para navegar sem a tomada real
var (demoHistStart, demoHistWh) = DemoPlug.DailyHistoryWh(demoNow);
var demoHistory = new DailyHistory(demoHistStart, demoHistWh);
Check("demonstração gera do mês -3 até hoje",
    demoHistStart == new DateTime(2026, 9, 1) && demoHistWh.Length == 30 + 31 + 30 + 27);
Check("demonstração: novembro fechado e com consumo",
    demoHistory.SliceForOffset(demoNow, -1) is { IsComplete: true, HasConsumption: true } nov
    && nov.DailyWh.Length == 30 && nov.TotalKwh > 0);
Check("demonstração: recorte de dezembro bate com o mês da tela Agora",
    demoHistory.SliceForOffset(demoNow, 0) is { IsComplete: true } demoDec
    && Near(demoDec.TotalKwh, demoMonth, 0.05),
    demoHistory.SliceForOffset(demoNow, 0)?.TotalKwh.ToString("F2") + " vs " + demoMonth.ToString("F2"));

// 18) Auditoria 0.1.6 -> correções 0.1.7: endereço só IP privado literal (A3)
Check("cadastro antigo com :80 normaliza para o IP",
    PlugHost.NormalizeLocal("192.168.1.50:80") == "192.168.1.50"
    && PlugHost.ValidateLocal("192.168.1.50:80") is null);
Check("cadastro antigo com http:// normaliza",
    PlugHost.NormalizeLocal("http://192.168.1.50") == "192.168.1.50");
Check("nome sem ponto recusado", PlugHost.ValidateLocal("tapo") is not null);
Check("localhost recusado", PlugHost.ValidateLocal("localhost") is not null);
Check("loopback recusado com motivo",
    PlugHost.ValidateLocal("127.0.0.1") is { } loopback && loopback.Contains("loopback"));
Check("CGNAT recusado", PlugHost.ValidateLocal("100.64.1.5") is not null);
Check("link-local recusado", PlugHost.ValidateLocal("169.254.1.5") is not null);
Check("porta diferente recusada", PlugHost.ValidateLocal("192.168.1.50:8080") is not null);
Check("faixas privadas aceitas",
    PlugHost.ValidateLocal("10.0.0.5") is null
    && PlugHost.ValidateLocal("172.16.0.5") is null
    && PlugHost.ValidateLocal("172.31.255.5") is null
    && PlugHost.ValidateLocal("172.32.0.5") is not null);
Check("forma curta/hex/octal recusada",
    PlugHost.ValidateLocal("192.168.1") is not null
    && PlugHost.ValidateLocal("0xc0a80132") is not null
    && PlugHost.ValidateLocal("0300.0250.1.1") is not null
    && PlugHost.ValidateLocal("3232235826") is not null);
Check("IP mascarado não mostra o completo",
    PlugHost.Mask("192.168.1.50") == "192.168.*.*");
var localNameThrew = false;
try { _ = new TapoClientPowerSource("tapo-pc.local", "a@b.c", "x"); }
catch (ArgumentException) { localNameThrew = true; }
Check("construtor Tapo recusa nome .local ao conectar", localNameThrew);
var savedPortSource = new TapoClientPowerSource("192.168.1.50:80", "a@b.c", "x");
savedPortSource.Dispose();
Check("construtor Tapo aceita cadastro salvo com :80", true);

// 19) Freio anti-2203: reconhecimento + orçamento persistido (A4)
Check("401 reconhecido como recusa", AuthError.IsAuthError("HTTP 401 Unauthorized"));
Check("Forbidden reconhecido como recusa", AuthError.IsAuthError("403 Forbidden"));
Check("mensagem da biblioteca reconhecida",
    AuthError.IsAuthError("Authentication failed: invalid credentials"));
var budgetNow = new DateTimeOffset(2026, 12, 28, 20, 0, 0, TimeSpan.FromHours(-3));
var budget = LoginBudget.RecordAuthFailure(LoginBudgetState.Empty, budgetNow);
Check("automático não retenta após recusa",
    !LoginBudget.CanAttempt(budget, budgetNow, explicitAction: false, out _));
Check("explícito pode tentar após 1 recusa",
    LoginBudget.CanAttempt(budget, budgetNow, explicitAction: true, out _));
budget = LoginBudget.RecordAuthFailure(budget, budgetNow);
budget = LoginBudget.RecordAuthFailure(budget, budgetNow);
Check("3 recusas: nem explícito durante o resfriamento",
    !LoginBudget.CanAttempt(budget, budgetNow.AddMinutes(5), explicitAction: true, out var coolReason)
    && coolReason is not null && coolReason.Contains("2203"));
Check("após resfriamento, explícito tenta e automático não",
    LoginBudget.CanAttempt(budget, budgetNow.AddMinutes(31), explicitAction: true, out _)
    && !LoginBudget.CanAttempt(budget, budgetNow.AddMinutes(31), explicitAction: false, out _));
Check("sucesso zera o orçamento",
    LoginBudget.RecordSuccess().AuthFailures == 0
    && LoginBudget.CanAttempt(LoginBudget.RecordSuccess(), budgetNow, false, out _));
Check("editar credencial zera o orçamento",
    LoginBudget.ResetForCredentialEdit().AuthFailures == 0);

// 20) Tetos de resposta/histórico e relógio conferido
Check("resposta gigante recusada antes do JSON",
    HistorySeries.Parse(new string('x', HistorySeries.MaxResponseChars + 1),
        1, 60, out var bigProblem) is null && bigProblem is not null);
Check("lista gigante recusada antes de montar valores",
    HistorySeries.Parse(
        "{\"error_code\":0,\"result\":{\"start_timestamp\":1,\"interval\":60,\"data\":["
        + string.Join(",", Enumerable.Repeat("1", 500)) + "]}}",
        1, 60, out _, maxValues: 168) is null);
Check("sem start_timestamp não alinha por suposição",
    HistorySeries.Parse("{\"error_code\":0,\"result\":{\"interval\":60,\"data\":[5]}}",
        1, 60, out var noStart) is null && noStart is not null);
Check("sem interval não alinha por suposição",
    HistorySeries.Parse("{\"error_code\":0,\"result\":{\"start_timestamp\":1,\"data\":[5]}}",
        1, 60, out var noInterval) is null && noInterval is not null);
Check("sem local_time avisa em vez de pular a conferência",
    HistorySeries.Parse("{\"error_code\":0,\"result\":{\"start_timestamp\":1,\"interval\":60,\"data\":[5]}}",
        1, 60, out var noClock, now: nowRef) is null && noClock!.Contains("relógio"));
Check("hora acima do teto físico recusada (5 kWh numa hora)",
    HistorySeries.Parse("{\"error_code\":0,\"result\":{\"start_timestamp\":1,\"interval\":60,\"data\":[5000]}}",
        1, 60, out _) is null);
Check("dia acima do teto físico recusado (100 kWh num dia)",
    HistorySeries.Parse("{\"error_code\":0,\"result\":{\"start_timestamp\":1,\"interval\":1440,\"data\":[100000]}}",
        1, 1440, out _) is null);
var futureSeries = Enumerable.Repeat(1000.0, 168).ToArray();
var todayCapped = HistoryWindow.TodayKwh(futureSeries, seriesStart,
    new DateTimeOffset(2026, 12, 27, 12, 30, 0, TimeSpan.FromHours(-3)));
Check("horas futuras de hoje não somam no cartão Hoje",
    todayCapped is { } tc && Near(tc, 13.0), todayCapped?.ToString("F1") ?? "null");

// 21) Fila baixa: bandeira desconhecida, demo desligada, nome limitado
var flagUnknown = TariffFlagState.FromBilling("roxa", 0.911111);
Check("bandeira desconhecida marcada, não vira verde",
    flagUnknown.IsUnknownFlag && !flagUnknown.IsConfigured && !flagUnknown.IsLit("green"));
Check("sem conta não é bandeira desconhecida",
    !TariffFlagState.FromBilling("green", 0).IsUnknownFlag);
Check("demonstração desligada não soma hoje/mês",
    DemoPlug.TodayKwh(demoNow, isOn: false) == 0
    && DemoPlug.MonthKwh(demoNow, isOn: false) == 0);
Check("demonstração desligada zera histórico",
    DemoPlug.HourlyWh(demoHourlyStart, 168, demoNow, isOn: false).All(v => v == 0)
    && DemoPlug.DailyHistoryWh(demoNow, isOn: false).Wh.All(v => v == 0));
Check("nome com quebra de linha limpo e limitado",
    PlugInput.CleanName("Ventilador\nsala") == "Ventiladorsala"
    && PlugInput.CleanName(new string('a', 100))!.Length == PlugInput.MaxNameLength
    && PlugInput.CleanName("   ") is null);
Check("e-mail plausível conferido",
    PlugInput.LooksLikeEmail("a@b.com") && !PlugInput.LooksLikeEmail("sem-arroba")
    && !PlugInput.LooksLikeEmail(new string('a', 250) + "@b.com"));

// 22) PDF: tetos e trecho quadrático limitado
Check("PDF acima do teto de bytes recusado",
    !BillPdfReader.TryExtractText(new byte[BillPdfReader.MaxPdfBytes + 1], out _, out var bigPdf)
    && bigPdf.Contains("20 MB"));
var manyDates = string.Join(" ", Enumerable.Repeat("01/01/2026", 5000));
var dateWatch = System.Diagnostics.Stopwatch.StartNew();
var triple = EdpBillParser.Parse(manyDates).PreviousReadingDate;
Check("milhares de datas repetidas não congelam a leitura",
    dateWatch.Elapsed < TimeSpan.FromSeconds(5),
    dateWatch.ElapsedMilliseconds + " ms");
Check("tripla de datas repetidas não inventa ciclo", triple is null);
// Timeout de regex da importação é real (0.1.7): padrão catastrófico tem que
// lançar RegexMatchTimeoutException no teto configurado, não congelar — é
// essa exceção que o catch da tela de importação trata.
var regexWatch = System.Diagnostics.Stopwatch.StartNew();
TimeSpan? regexTimeoutSeen = null;
try { BillRegex.Match(new string('a', 40) + "!", @"(a+)+$"); }
catch (System.Text.RegularExpressions.RegexMatchTimeoutException ex) { regexTimeoutSeen = ex.MatchTimeout; }
Check("regex da importação estoura no timeout configurado (catch alcançável)",
    regexTimeoutSeen == BillRegex.MatchTimeout
    && BillRegex.MatchTimeout == TimeSpan.FromSeconds(2)
    && regexWatch.Elapsed < TimeSpan.FromSeconds(10),
    regexWatch.ElapsedMilliseconds + " ms, teto " + BillRegex.MatchTimeout);


Console.WriteLine(failures == 0 ? "\nTODOS OS TESTES PASSARAM" : $"\n{failures} TESTE(S) FALHARAM");
return failures == 0 ? 0 : 1;

// PDF mínimo de uma página com as linhas em Helvetica (só para provar a extração do PdfPig).
static byte[] MinimalPdf(string[] lines)
{
    var content = new StringBuilder("BT /F1 10 Tf 40 800 Td 14 TL\n");
    foreach (var line in lines)
    {
        var escaped = line.Trim().Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
        if (escaped.Length > 0) content.Append('(').Append(escaped).Append(") Tj T*\n");
    }
    content.Append("ET");
    var objects = new[]
    {
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 842] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
        $"<< /Length {Encoding.ASCII.GetByteCount(content.ToString())} >>\nstream\n{content}\nendstream",
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
    };
    var pdf = new StringBuilder("%PDF-1.4\n");
    var offsets = new List<int>();
    for (var i = 0; i < objects.Length; i++)
    {
        offsets.Add(Encoding.ASCII.GetByteCount(pdf.ToString()));
        pdf.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
    }
    var xref = Encoding.ASCII.GetByteCount(pdf.ToString());
    pdf.Append("xref\n0 ").Append(objects.Length + 1).Append("\n0000000000 65535 f \n");
    foreach (var offset in offsets) pdf.Append(offset.ToString("D10")).Append(" 00000 n \n");
    pdf.Append("trailer\n<< /Size ").Append(objects.Length + 1).Append(" /Root 1 0 R >>\nstartxref\n")
        .Append(xref).Append("\n%%EOF");
    return Encoding.ASCII.GetBytes(pdf.ToString());
}
