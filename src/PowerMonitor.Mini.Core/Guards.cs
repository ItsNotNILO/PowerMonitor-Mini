using System.Net;
using System.Net.Sockets;

namespace PowerMonitor.Mini.Core;

/// <summary>
/// Reconhece recusa de credencial nas mensagens dos dois protocolos (biblioteca em inglês
/// e protocolo interno em português). Sem casar o português, o freio anti-2203 nunca ligava
/// quando quem recusava era o protocolo interno e o app repetia login a cada polling.
/// Na dúvida, parar de tentar sozinho é o lado seguro (o toque manual sempre retenta).
/// </summary>
public static class AuthError
{
    public static bool IsAuthError(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var lower = raw.ToLowerInvariant();
        return lower.Contains("2203") || lower.Contains("-1501") || lower.Contains("pake")
            || lower.Contains("auth") || lower.Contains("credential")
            || lower.Contains("password") || lower.Contains("login")
            || lower.Contains("403")
            || lower.Contains("não conferem") || lower.Contains("nao conferem")
            || lower.Contains("recusou o login") || lower.Contains("e-mail ou a senha")
            || lower.Contains("email ou a senha");
    }
}

/// <summary>
/// A tomada mora na rede de casa: só aceita endereço local/privado. Sem isto, um IP público
/// ou domínio digitado por engano (ou um IP reassinalado a outro aparelho) recebia o e-mail
/// e a senha da conta TP-Link — no protocolo antigo, em claro para quem respondesse.
/// </summary>
public static class PlugHost
{
    /// <summary>Null se o endereço é local aceitável; senão o motivo, pronto para a tela.</summary>
    public static string? ValidateLocal(string? input)
    {
        var text = (input ?? "").Trim();
        if (text.Length == 0) return "Informe o IP da tomada na rede de casa (ex.: 192.168.18.145).";
        if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return "Não use https:// — a tomada fala HTTP puro na rede de casa. Informe só o IP (ex.: 192.168.18.145).";
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) text = text[7..];
        var slash = text.IndexOf('/');
        if (slash >= 0) text = text[..slash];
        if (text.Contains('@')) return "Informe só o IP da tomada, sem usuário/senha no endereço.";
        if (text.StartsWith('[') || text.Count(c => c == ':') > 1)
            return "Use o IPv4 da tomada na rede de casa (ex.: 192.168.18.145), não IPv6.";
        var host = text;
        var colon = text.LastIndexOf(':');
        if (colon > 0)
        {
            if (!int.TryParse(text[(colon + 1)..], out var port) || port is <= 0 or >= 65536)
                return "Porta inválida no endereço da tomada.";
            host = text[..colon];
        }
        if (host.Length == 0) return "Informe o IP da tomada na rede de casa (ex.: 192.168.18.145).";
        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork)
                return "Use o IPv4 da tomada na rede de casa (ex.: 192.168.18.145), não IPv6.";
            var b = ip.GetAddressBytes();
            var local = b[0] == 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)          // link-local
                || (b[0] == 100 && b[1] is >= 64 and <= 127) // CGNAT/Tailscale
                || b[0] == 127;
            return local ? null
                : "Esse IP não é da rede de casa. Por segurança a senha da TP-Link só é enviada para endereço local (ex.: 192.168.x.x). Confira o IP no app Tapo.";
        }
        // nome de rede local: sem ponto (ex.: "tapo-pc") ou .local (mDNS). Domínio público, não.
        var lower = host.ToLowerInvariant();
        if (!lower.Contains('.') || lower.EndsWith(".local", StringComparison.Ordinal))
            return host.All(c => char.IsLetterOrDigit(c) || c is '-' or '.' or '_')
                ? null : "Endereço da tomada inválido. Use o IP da rede de casa (ex.: 192.168.18.145).";
        return "Use o IP da tomada na rede de casa (ex.: 192.168.18.145), não um endereço da internet — a senha da TP-Link não sai da rede local.";
    }
}

/// <summary>Faixas plausíveis da conta de luz: fora disso o custo em R$ mente em silêncio.</summary>
public static class BillingValidation
{
    /// <summary>Null se tarifa/impostos são plausíveis; senão o motivo, pronto para a tela.</summary>
    public static string? Validate(double tariffRsKwh, double icmsPercent, double pisCofinsPercent)
    {
        if (!double.IsFinite(tariffRsKwh) || tariffRsKwh <= 0 || tariffRsKwh > 10)
            return "Tarifa fora do plausível (R$ " + tariffRsKwh.ToString("0.######")
                + "/kWh). Confira: é a tarifa sem tributos, TUSD + TE, algo como R$ 0,85.";
        if (!double.IsFinite(icmsPercent) || icmsPercent < 0 || icmsPercent > 50)
            return "ICMS fora do plausível (" + icmsPercent.ToString("0.##") + "%). Na conta de luz fica entre 0% e uns 30%.";
        if (!double.IsFinite(pisCofinsPercent) || pisCofinsPercent < 0 || pisCofinsPercent > 30)
            return "PIS/COFINS fora do plausível (" + pisCofinsPercent.ToString("0.##") + "%). Na conta de luz fica abaixo de uns 15%.";
        if (icmsPercent + pisCofinsPercent >= 95)
            return "ICMS + PIS/COFINS somando quase 100% — confira os percentuais da conta.";
        return null;
    }
}

/// <summary>Janela do gráfico "últimas 24 horas" de verdade (não o dia civil com futuro zerado).</summary>
public static class HistoryWindow
{
    /// <summary>
    /// Recorta as 24 horas terminando na hora atual (parcial) da série de 7 dias que começa
    /// em <paramref name="seriesStart"/> (00h00 de 6 dias atrás). Devolve os valores e o
    /// instante da primeira barra; null se a série não cobre a janela.
    /// </summary>
    public static (double[] Values, DateTimeOffset Start)? Last24(
        double[] hourlyWh, DateTimeOffset seriesStart, DateTimeOffset now)
    {
        var currentIndex = (int)Math.Floor((now - seriesStart).TotalHours);
        if (currentIndex < 23 || currentIndex >= hourlyWh.Length) return null;
        var startIndex = currentIndex - 23;
        return (hourlyWh.Skip(startIndex).Take(24).ToArray(), seriesStart.AddHours(startIndex));
    }
}
