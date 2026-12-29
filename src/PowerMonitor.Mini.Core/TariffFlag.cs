namespace PowerMonitor.Mini.Core;

/// <summary>
/// Estado visual das bandeirinhas tarifárias da tela Agora: verde, amarela e
/// vermelha discretas no canto do cartão
/// de potência, só a vigente acesa; a vermelha carrega ¹ ou ² conforme o patamar.
/// A fonte única é a conta salva na tela Conta (PDF importado ou escolha manual) —
/// este mapeamento só traduz o id salvo para o que a tela acende, sem estado paralelo.
/// Sem conta configurada (tarifa zerada) ou id desconhecido, nada acende: inventar
/// bandeira verde faria o custo parecer menor do que é.
/// </summary>
public sealed record TariffFlagState(
    bool IsConfigured, string ActiveKey, int RedLevel, string DisplayName, double SurchargeRsKwh,
    bool IsUnknownFlag = false)
{
    // Acréscimos ANEEL em R$/kWh sem tributos — mesmos valores padrão do
    // AppSettings do PowerMonitor (YellowFlagRsKwh/RedFlag1RsKwh/RedFlag2RsKwh);
    // o teste confere a igualdade para os dois não divergirem em silêncio.
    public const double YellowSurchargeRsKwh = 0.01885; // R$ 1,885 a cada 100 kWh
    public const double Red1SurchargeRsKwh = 0.04463;   // R$ 4,463 a cada 100 kWh
    public const double Red2SurchargeRsKwh = 0.07877;   // R$ 7,877 a cada 100 kWh

    public static TariffFlagState FromBilling(string? flagId, double tariffRsKwh)
    {
        if (!double.IsFinite(tariffRsKwh) || tariffRsKwh <= 0)
            return new TariffFlagState(false, "", 1, "Não configurada", 0);
        return flagId switch
        {
            "green" => new TariffFlagState(true, "green", 1, "Verde", 0),
            "yellow" => new TariffFlagState(true, "yellow", 1, "Amarela", YellowSurchargeRsKwh),
            "red1" => new TariffFlagState(true, "red", 1, "Vermelha patamar 1", Red1SurchargeRsKwh),
            "red2" => new TariffFlagState(true, "red", 2, "Vermelha patamar 2", Red2SurchargeRsKwh),
            // bandeira desconhecida/corrompida com tarifa salva: NÃO é verde.
            // A tela avisa e não cobra custo como se fosse verde em silêncio.
            _ => new TariffFlagState(false, "", 1, "Desconhecida", 0, IsUnknownFlag: true),
        };
    }

    /// <summary>Esta bandeirinha ("green"/"yellow"/"red") é a vigente acesa?</summary>
    public bool IsLit(string key) => IsConfigured && ActiveKey == key;

    /// <summary>Texto para leitor de tela: qual bandeira está vigente (ou nenhuma).</summary>
    public string AccessibilityText => IsConfigured
        ? $"Bandeira tarifária vigente: {DisplayName.ToLowerInvariant()}. Toque para ver o acréscimo e abrir a tela Conta."
        : IsUnknownFlag
            ? "Bandeira tarifária desconhecida na conta salva. Toque para conferir na tela Conta."
            : "Bandeira tarifária não configurada. Toque para configurar na tela Conta.";
}
