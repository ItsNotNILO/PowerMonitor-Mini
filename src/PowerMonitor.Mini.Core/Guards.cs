using System.Net;
using System.Net.Sockets;

namespace PowerMonitor.Mini.Core;

/// <summary>
/// Reconhece recusa de credencial nas mensagens dos dois protocolos (biblioteca em inglês
/// e protocolo interno em português). Sem casar o português, o freio anti-2203 nunca ligava
/// quando quem recusava era o protocolo interno e o app repetia login a cada polling.
/// Na dúvida, parar de tentar sozinho é o lado seguro (o toque manual sempre retenta,
/// dentro do orçamento de tentativas).
/// </summary>
public static class AuthError
{
    public static bool IsAuthError(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var lower = raw.ToLowerInvariant();
        return lower.Contains("2203") || lower.Contains("-1501") || lower.Contains("pake")
            || lower.Contains("401") || lower.Contains("403")
            || lower.Contains("unauthorized") || lower.Contains("forbidden")
            || lower.Contains("auth") || lower.Contains("credential")
            || lower.Contains("password") || lower.Contains("login")
            || lower.Contains("access denied") || lower.Contains("invalid user")
            || lower.Contains("não conferem") || lower.Contains("nao conferem")
            || lower.Contains("recusou o login") || lower.Contains("e-mail ou a senha")
            || lower.Contains("email ou a senha") || lower.Contains("senha incorreta")
            || lower.Contains("credencial");
    }
}

/// <summary>
/// A tomada mora na rede de casa: só aceita IP privado literal (RFC 1918).
/// Auditoria 0.1.6 (A3): nome sem ponto/.local era aceito sem conferir para onde
/// resolvia, e loopback/CGNAT/link-local/qualquer porta passavam — a credencial
/// podia ir para outro aparelho/app. Agora: nome, .local, loopback, CGNAT,
/// link-local e porta diferente de 80 são recusados com motivo claro.
/// Cadastro antigo com ":80" explícito (ou prefixo http://) continua valendo:
/// <see cref="NormalizeLocal"/> devolve só o IP, e a migração grava o IP limpo.
/// </summary>
public static class PlugHost
{
    private const string Example = "192.168.1.50";

    /// <summary>Null se o endereço é IP privado aceitável; senão o motivo, pronto para a tela.</summary>
    public static string? ValidateLocal(string? input) =>
        NormalizeLocal(input) is not null ? null : Problem(input);

    /// <summary>
    /// IP privado canônico ("192.168.1.50") ou null se não for IP privado literal.
    /// Aceita e normaliza as formas salvas por versões anteriores: "192.168.1.50:80"
    /// e "http://192.168.1.50" viram "192.168.1.50". Porta diferente de 80, não.
    /// </summary>
    public static string? NormalizeLocal(string? input)
    {
        var text = (input ?? "").Trim();
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) text = text[7..];
        if (text.EndsWith('/')) text = text[..^1];
        if (text.Length == 0 || text.Contains('/') || text.Contains('@')
            || text.Contains(' ') || text.Contains('[') || text.Contains(']'))
            return null;
        var host = text;
        var colon = text.LastIndexOf(':');
        if (colon >= 0)
        {
            // só a porta padrão da tomada, e só para normalizar cadastro antigo
            if (text[(colon + 1)..] != "80") return null;
            host = text[..colon];
            if (host.Contains(':')) return null;
        }
        if (!IsCanonicalIpv4(host, out var ip)) return null;
        var b = ip.GetAddressBytes();
        var isPrivate = b[0] == 10
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168);
        return isPrivate ? ip.ToString() : null;
    }

    /// <summary>Motivo da recusa, específico para o erro cometido (nome, loopback, porta...).</summary>
    private static string Problem(string? input)
    {
        var text = (input ?? "").Trim();
        if (text.Length == 0)
            return $"Informe só o IP da tomada na rede de casa (ex.: {Example}). Veja no app Tapo, em Informações do dispositivo.";
        if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return $"Não use https:// — informe só o IP da tomada (ex.: {Example}).";
        var host = text;
        if (host.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) host = host[7..];
        if (host.EndsWith('/')) host = host[..^1];
        if (host.Contains('@'))
            return "Informe só o IP da tomada, sem usuário/senha no endereço.";
        if (host.Contains('[') || host.Count(c => c == ':') > 1)
            return $"Use o IPv4 da tomada na rede de casa (ex.: {Example}), não IPv6.";
        var colon = host.LastIndexOf(':');
        if (colon >= 0)
        {
            var port = host[(colon + 1)..];
            if (port != "80")
                return "Não informe porta: a tomada responde na porta padrão. Informe só o IP (ex.: " + Example + ").";
            host = host[..colon];
        }
        if (IsCanonicalIpv4(host, out var ip))
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 127)
                return "Esse é o endereço do próprio celular (loopback), não o da tomada. Informe o IP dela na rede de casa (ex.: " + Example + ").";
            if (b[0] == 169 && b[1] == 254)
                return "Esse IP é link-local (aparelho sem endereço do roteador), não serve para a tomada. Confira o IP no app Tapo.";
            if (b[0] == 100 && b[1] is >= 64 and <= 127)
                return "Esse IP é da faixa da operadora (CGNAT), não da sua rede de casa. Confira o IP da tomada no app Tapo.";
            return "Esse IP não é da rede de casa. Por segurança, o login da TP-Link só é enviado para IP privado de casa (192.168.x.x, 10.x.x.x ou 172.16–31.x.x). Confira o IP no app Tapo.";
        }
        return "Informe só o IP da tomada, com números (ex.: " + Example + "). Nome de aparelho, endereço .local e domínio não são aceitos, porque podem apontar para outro aparelho.";
    }

    /// <summary>IPv4 decimal canônico: 4 partes 0–255, sem zero à esquerda (forma octal/hex/curta não entra).</summary>
    private static bool IsCanonicalIpv4(string host, out IPAddress ip)
    {
        ip = IPAddress.None;
        var parts = host.Split('.');
        if (parts.Length != 4) return false;
        var bytes = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            var part = parts[i];
            if (part.Length is 0 or > 3) return false;
            if (part.Length > 1 && part[0] == '0') return false;
            if (!part.All(char.IsAsciiDigit)) return false;
            if (!int.TryParse(part, out var value) || value > 255) return false;
            bytes[i] = (byte)value;
        }
        ip = new IPAddress(bytes);
        return ip.AddressFamily == AddressFamily.InterNetwork;
    }

    /// <summary>IP mascarado para diagnóstico compartilhável: "192.168.*.*". Nunca o IP completo.</summary>
    public static string Mask(string? input)
    {
        var normalized = NormalizeLocal(input);
        if (normalized is null) return "(endereço oculto)";
        var parts = normalized.Split('.');
        return parts[0] + "." + parts[1] + ".*.*";
    }
}

/// <summary>
/// Orçamento de tentativas de login por tomada (freio anti-2203, auditoria A4).
/// Estado persistido no aparelho: fechar/abrir o app, trocar de tomada ou de aba
/// NÃO rearma. Recusa de credencial bloqueia qualquer tentativa automática;
/// só ação explícita do usuário (Atualizar, Salvar e testar, liga/desliga)
/// pode tentar de novo, e após 3 recusas seguidas nem isso por 30 minutos
/// (editar a tomada com a senha corrigida zera o orçamento).
/// </summary>
public sealed record LoginBudgetState(int AuthFailures, DateTimeOffset? BlockedUntilUtc)
{
    public static readonly LoginBudgetState Empty = new(0, null);
}

public static class LoginBudget
{
    public const int MaxConsecutiveAuthFailures = 3;
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(30);

    /// <summary>Pode tentar login agora? Automático (polling/histórico sozinho) nunca
    /// tenta após recusa; explícito tenta, exceto durante o resfriamento.</summary>
    public static bool CanAttempt(LoginBudgetState state, DateTimeOffset now,
        bool explicitAction, out string? reason)
    {
        reason = null;
        if (state.BlockedUntilUtc is { } until && until > now)
        {
            var minutes = Math.Max(1, (int)Math.Ceiling((until - now).TotalMinutes));
            reason = "Login pausado para não travar a conta na tomada (erro 2203): "
                + state.AuthFailures + " recusas seguidas. Aguarde " + minutes
                + " min ou edite a tomada com e-mail/senha corrigidos.";
            return false;
        }
        if (state.AuthFailures > 0 && !explicitAction)
        {
            reason = "A tomada recusou o e-mail/senha e o app parou de tentar sozinho "
                + "para não travar a conta (erro 2203). Confira os dados e toque em Atualizar, "
                + "ou edite a tomada.";
            return false;
        }
        return true;
    }

    public static LoginBudgetState RecordAuthFailure(LoginBudgetState state, DateTimeOffset now)
    {
        var failures = state.AuthFailures + 1;
        return new LoginBudgetState(failures,
            failures >= MaxConsecutiveAuthFailures ? now + Cooldown : null);
    }

    public static LoginBudgetState RecordSuccess() => LoginBudgetState.Empty;

    /// <summary>Editar a tomada (credencial corrigida) é a ação explícita que zera o orçamento.</summary>
    public static LoginBudgetState ResetForCredentialEdit() => LoginBudgetState.Empty;
}

/// <summary>Limites dos campos do cadastro (nome gigante/quebra de linha deformava a tela).</summary>
public static class PlugInput
{
    public const int MaxNameLength = 40;
    public const int MaxEmailLength = 254;

    /// <summary>Nome limpo (sem quebra de linha/controle, até 40) ou null se vazio.</summary>
    public static string? CleanName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var cleaned = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0) return null;
        return cleaned.Length <= MaxNameLength ? cleaned : cleaned[..MaxNameLength].TrimEnd();
    }

    public static bool LooksLikeEmail(string? email)
    {
        var text = (email ?? "").Trim();
        return text.Length is >= 3 and <= MaxEmailLength
            && text.Count(c => c == '@') == 1
            && !text.Any(char.IsWhiteSpace)
            && text.IndexOf('@') > 0
            && text.IndexOf('@') < text.Length - 1;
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

    /// <summary>kWh de hoje da série horária, só até a hora atual — hora futura com
    /// valor (relógio/série estranha) não soma no cartão "Hoje".</summary>
    public static double? TodayKwh(double[]? hourlyWh, DateTimeOffset seriesStart, DateTimeOffset now)
    {
        if (hourlyWh is null) return null;
        double sum = 0;
        var found = false;
        for (var i = 0; i < hourlyWh.Length; i++)
        {
            var hourStart = seriesStart.AddHours(i);
            if (hourStart.Date == now.Date && hourStart <= now) { sum += hourlyWh[i]; found = true; }
        }
        return found ? sum / 1000.0 : null;
    }
}
