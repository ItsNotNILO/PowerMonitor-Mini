using System.Globalization;

namespace PowerMonitor.Mini.Core;

/// <summary>
/// Leitura de número digitado/colado nos campos da conta (tarifa, ICMS, PIS/COFINS).
/// Aceita vírgula decimal (pt-BR: "0,85", "1.234,56") E ponto decimal ("0.85", "0.911111"),
/// porque colar de planilha/site traz ponto. O ParseNumber antigo da tela tentava pt-BR
/// primeiro e lia "0.85" como 85 (ponto = milhar) — tarifa 100x maior, silencioso.
/// Regra: com vírgula, ponto é milhar; sem vírgula, um único ponto é decimal;
/// vários pontos sem vírgula são milhar ("1.234.567"). Texto inválido vira 0.
/// </summary>
public static class NumberParsing
{
    public static double ParsePtBr(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var clean = text.Trim().Replace("\u00A0", "").Replace(" ", "")
            .Replace("R$", "", StringComparison.OrdinalIgnoreCase).Replace("%", "").Trim();
        if (clean.Length == 0) return 0;
        // notação científica colada/digitada ("1e3") não é tarifa: vira 0 e a validação acusa,
        // em vez de virar 1000 em silêncio.
        if (clean.Contains('e') || clean.Contains('E')) return 0;

        string normalized;
        if (clean.Contains(',') && clean.Contains('.') && clean.LastIndexOf('.') > clean.LastIndexOf(','))
            normalized = clean.Replace(",", ""); // formato US "1,234.56": vírgula é milhar
        else if (clean.Contains(','))
            normalized = clean.Replace(".", "").Replace(',', '.');
        else if (clean.Count(c => c == '.') > 1)
            normalized = clean.Replace(".", "");
        else
            normalized = clean; // um ponto só (ou nenhum): decimal invariante

        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value) ? value : 0;
    }
}
