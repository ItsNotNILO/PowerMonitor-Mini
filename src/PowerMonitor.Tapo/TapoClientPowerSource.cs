using System.Reflection;
using System.Text.Json;
using KasaTapoClient;
using PowerMonitor.Core.Abstractions;
using PowerMonitor.Core.Models;
using PowerMonitor.Core.Plugs;
using PowerMonitor.Mini.Core;

namespace PowerMonitor.Tapo;

/// <summary>Liga o suporte à Tapo (biblioteca KasaTapoClient) ao PowerMonitor. Chamado uma vez na abertura do programa.</summary>
public static class TapoSupport
{
    public static void Register() =>
        PlugFactory.TapoSourceFactory = (host, email, password) => new TapoClientPowerSource(host, email, password);
}

/// <summary>
/// Lê a potência de uma tomada TP-Link Tapo P110/P115 pela rede local usando a biblioteca KasaTapoClient, que fala o
/// protocolo TPAP (firmware 1.4 em diante, o que dava HTTP 403), sempre com transporte explícito:
/// sem descoberta UDP/broadcast e sem credenciais padrão. Se a biblioteca falhar por motivo que
/// não seja recusa de credencial, tenta o protocolo interno KLAP. O protocolo antigo
/// (securePassthrough) só entra com permissão explícita por tomada (auditoria 0.1.6, A1/A4).
/// A conexão fica aberta entre as leituras.
/// </summary>
public sealed class TapoClientPowerSource : IPowerSource, IPowerSourceDiagnostics, IRawQuerySource, IDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly string _email;
    private readonly string _password;
    private readonly TapoPowerSource _builtIn;
    private readonly bool _allowLegacyProtocol;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Task<KasaDevice>? _connecting;
    private volatile bool _disposed;

    public TapoClientPowerSource(string host, string email, string password,
        bool allowLegacyProtocol = false)
    {
        // defesa em profundidade: só IP privado literal, conferido de novo ao conectar,
        // mesmo se um cadastro antigo/importado tiver nome ou endereço público.
        // Cadastro antigo com ":80" é normalizado para o IP limpo.
        _host = PlugHost.NormalizeLocal(host)
            ?? throw new ArgumentException(PlugHost.ValidateLocal(host)
                ?? "Endereço da tomada inválido.");
        _port = 80;
        _email = email.Trim().ToLowerInvariant();
        _password = password;
        _allowLegacyProtocol = allowLegacyProtocol;
        _builtIn = new TapoPowerSource(_host, _email, password, allowLegacyProtocol);
    }

    /// <summary>Ação explícita do usuário destrava a trava interna de credencial
    /// (o orçamento persistido é conferido antes, na tela). Polling nunca chama isto.</summary>
    public void ResetAuthBlock()
    {
        DropDevice();
        _builtIn.ResetBadCredentials();
    }

    public string Name => "Tomada Tapo (" + _host + ")";
    public PowerOrigin Origin => PowerOrigin.Measured;
    public string? LastError { get; private set; }

    public async Task<PowerReading?> ReadAsync(CancellationToken ct = default)
    {
        if (_disposed) { LastError = "conexão encerrada"; return null; }
        await _gate.WaitAsync(ct);
        try
        {
            string libraryError;
            try
            {
                var device = await EnsureConnected().WaitAsync(ct);
                await device.UpdateAsync(ct);
                var watts = device.EnergyUsage?.CurrentPowerWatts;
                if (watts is { } w && double.IsFinite(w) && w is >= 0 and <= 4000)
                {
                    LastError = null;
                    return new PowerReading(DateTime.Now, w, PowerOrigin.Measured);
                }
                // conectou, mas a tomada não mede energia: não adianta tentar outro protocolo
                LastError = "a tomada não informou a potência (só a P110 e a P115 medem energia)";
                return null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                DropDevice();
                libraryError = ex.Message;
            }

            // Recusa de credencial: curto-circuito. Tentar outro protocolo na mesma
            // rodada multiplica tentativas contra a trava 2203 (auditoria A4).
            if (AuthError.IsAuthError(libraryError))
            {
                LastError = libraryError;
                return null;
            }
            // a biblioteca não conseguiu por outro motivo: tenta o protocolo interno (KLAP)
            var fallback = await _builtIn.ReadAsync(ct);
            if (fallback is not null)
            {
                LastError = null;
                return fallback;
            }
            LastError = libraryError + (string.IsNullOrEmpty(_builtIn.LastError) ? "" : " | protocolo interno: " + _builtIn.LastError);
            return null;
        }
        finally { ReleaseGate(); }
    }

    private const BindingFlags NonPublicInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    /// <summary>
    /// A biblioteca KasaTapoClient não tem uma chamada pública para o histórico de energia (get_energy_data), mas o transporte
    /// interno dela manda qualquer comando. Este método chega a ele pelo campo privado _transport do KasaDevice (versão 2.2.1).
    /// Devolve null se o campo e o método SendAsync(string, CancellationToken) existem, ou o motivo de não existirem
    /// (por exemplo, depois de uma atualização da biblioteca).
    /// </summary>
    public static string? CheckRawQuerySupport()
    {
        var field = typeof(KasaDevice).GetField("_transport", NonPublicInstance);
        if (field is null) return "o campo _transport não existe em KasaDevice";
        var send = field.FieldType.GetMethod("SendAsync", new[] { typeof(string), typeof(CancellationToken) });
        if (send is null) return "o método SendAsync(string, CancellationToken) não existe em " + field.FieldType.Name;
        if (send.ReturnType != typeof(Task<string>)) return "SendAsync não devolve Task<string> (devolve " + send.ReturnType.Name + ")";
        return null;
    }

    /// <summary>Manda um comando bruto à tomada (só o diagnóstico do histórico usa) e devolve a resposta JSON crua.</summary>
    public async Task<string> QueryAsync(string method, object? parameters, CancellationToken ct = default)
    {
        var unsupported = CheckRawQuerySupport();
        if (unsupported is not null) throw new InvalidOperationException("a biblioteca da Tapo mudou: " + unsupported);
        if (_disposed) throw new InvalidOperationException("conexão encerrada");

        await _gate.WaitAsync(ct);
        try
        {
            var device = await EnsureConnected().WaitAsync(ct);
            await device.UpdateAsync(ct); // garante a sessão aberta, como nas leituras

            var field = typeof(KasaDevice).GetField("_transport", NonPublicInstance)!;
            var transport = field.GetValue(device) ?? throw new InvalidOperationException("a conexão com a tomada ainda não foi aberta");
            var send = field.FieldType.GetMethod("SendAsync", new[] { typeof(string), typeof(CancellationToken) })!;

            var request = new Dictionary<string, object?> { ["method"] = method };
            if (parameters is not null) request["params"] = parameters;
            request["request_time_milis"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            request["terminal_uuid"] = Convert.ToBase64String(Guid.NewGuid().ToByteArray());

            var task = (Task<string>)send.Invoke(transport, new object[] { JsonSerializer.Serialize(request), ct })!;
            var response = await task;
            // A biblioteca já bufferizou a resposta (limite da API dela), mas nada
            // gigante segue para o parser/lista: teto antes de qualquer JSON.
            if (response.Length > 256 * 1024)
                throw new InvalidOperationException(
                    "a tomada respondeu com dados demais — não parece uma Tapo");
            return response;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            DropDevice();
            throw new InvalidOperationException(ex.InnerException.Message, ex.InnerException);
        }
        catch
        {
            DropDevice(); // a próxima leitura abre a conexão de novo
            throw;
        }
        finally { ReleaseGate(); }
    }

    // A conexão roda sozinha, sem o limite de tempo de cada leitura: o aperto de mãos do TPAP pode demorar mais que uma
    // leitura, e se cancelássemos junto a tomada nunca chegaria a conectar.
    private Task<KasaDevice> EnsureConnected() => _connecting ??= ConnectAsync();

    private async Task<KasaDevice> ConnectAsync()
    {
        var credentials = new DeviceCredentials(_email, _password);
        // Transporte explícito TPAP/HTTP na porta 80: é o que a P110 com firmware
        // novo usa, e a documentação da biblioteca confirma que o transporte
        // explícito impede a descoberta UDP. Sem descoberta automática: ela
        // automática (mesmo direcionada) podia escolher outro protocolo sozinha.
        // Credenciais padrão desligadas explicitamente. securePassthrough da
        // biblioteca só com a mesma permissão explícita do protocolo antigo.
        // Limite honesto: a API não expõe redirect/teto de resposta internos da
        // biblioteca (o redirect dela já é desligado, conferido na auditoria);
        // o que dá para fechar por aqui está fechado.
        var parameters = new DeviceConnectionParameters(
            deviceFamily: DeviceFamilyKind.SmartTapoPlug,
            encryptionKind: DeviceEncryptionKind.Tpap,
            loginVersion: null,
            useHttps: false,
            httpPort: _port);
        var options = new DeviceConnectionOptions(
            transportKind: DeviceTransportKind.HttpToken,
            connectionParameters: parameters,
            useSsl: false,
            useDefaultCredentials: false,
            defaultCredentialProfile: DefaultCredentialProfile.None,
            applicationPath: "/",
            useSecurePassthrough: _allowLegacyProtocol,
            tpapKeepAliveInterval: null);
        var configuration = new DeviceConfiguration(
            host: _host,
            port: _port,
            credentials: credentials,
            connectionOptions: options,
            timeout: TimeSpan.FromSeconds(10));
        return await Discover.ConnectAsync(configuration);
    }

    private void DropDevice()
    {
        var task = _connecting;
        _connecting = null;
        if (task is null) return;
        if (task.IsCompletedSuccessfully)
        {
            try { task.Result.Dispose(); } catch { /* já estava fechada */ }
        }
        else if (!task.IsCompleted)
        {
            // conexão ainda em voo (ex.: timeout do chamador): quando ela pousar, fecha —
            // antes vazava uma sessão paralela aberta na tomada, sem dono.
            _ = task.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully)
                    try { t.Result.Dispose(); } catch { /* já estava fechada */ }
            }, TaskScheduler.Default);
        }
    }

    private void ReleaseGate()
    {
        // Dispose() não dispõe o semáforo: operação em voo que termina depois do Dispose
        // chamava Release num semáforo disposto e derrubava com ObjectDisposedException,
        // mascarando o resultado. Sem WaitHandle acessado, não dispor é seguro.
        try { _gate.Release(); } catch (ObjectDisposedException) { }
        catch (SemaphoreFullException) { }
    }

    /// <summary>Estado completo da tomada para o PowerMonitor Mini: potência, tensão, corrente, ligada/desligada e kWh de hoje/mês.</summary>
    public sealed record TapoState(double? Watts, double? VoltageVolts, double? CurrentAmps, bool? IsOn,
        double? TodayKwh, double? MonthKwh);

    /// <summary>Lê o estado da tomada. Devolve null e preenche LastError quando não conseguiu falar com ela.</summary>
    /// <summary>Valor fora da faixa física da P110 vira null (não vira custo mentiroso).</summary>
    internal static double? Sane(double? value, double max) =>
        value is { } v && double.IsFinite(v) && v >= 0 && v <= max ? v : null;

    public async Task<TapoState?> ReadStateAsync(CancellationToken ct = default)
    {
        if (_disposed) { LastError = "conexão encerrada"; return null; }
        await _gate.WaitAsync(ct);
        try
        {
            try
            {
                var device = await EnsureConnected().WaitAsync(ct);
                await device.UpdateAsync(ct);
                var usage = device.EnergyUsage;
                if (Sane(usage?.CurrentPowerWatts, 4_000) is null)
                    throw new InvalidOperationException(
                        "a tomada não informou a potência (só a P110 e a P115 medem energia)");
                LastError = null;
                // tetos físicos da P110/P115 (16 A): hoje no máximo ~96 kWh, mês ~2.976
                return new TapoState(Sane(usage!.CurrentPowerWatts, 4_000), Sane(usage.VoltageVolts, 300),
                    Sane(usage.CurrentAmps, 20), device.IsOn,
                    Sane(usage.TodayKilowattHours, 96), Sane(usage.MonthKilowattHours, 2_976));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                DropDevice();
                if (AuthError.IsAuthError(ex.Message))
                {
                    // curto-circuito anti-2203: recusa num caminho não tenta o outro
                    LastError = ex.Message;
                    return null;
                }
                // protocolo interno só lê potência: devolve o que der, sem liga/desliga
                var fallback = await _builtIn.ReadAsync(ct);
                if (fallback is not null)
                {
                    LastError = null;
                    return new TapoState(fallback.Watts, null, null, null, null, null);
                }
                LastError = ex.Message + (string.IsNullOrEmpty(_builtIn.LastError) ? "" : " | protocolo interno: " + _builtIn.LastError);
                return null;
            }
        }
        finally { ReleaseGate(); }
    }

    /// <summary>Liga ou desliga a tomada e confirma lendo o estado de volta. True se a tomada confirmou o novo estado.</summary>
    public async Task<bool> SetPowerAsync(bool on, CancellationToken ct = default)
    {
        if (_disposed) { LastError = "conexão encerrada"; return false; }
        await _gate.WaitAsync(ct);
        try
        {
            var device = await EnsureConnected().WaitAsync(ct);
            if (on) await device.TurnOnAsync(ct); else await device.TurnOffAsync(ct);
            await device.UpdateAsync(ct);
            LastError = null;
            return device.IsOn == on;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DropDevice();
            LastError = ex.Message;
            return false;
        }
        finally { ReleaseGate(); }
    }

    public void Dispose()
    {
        _disposed = true;
        DropDevice();
        // _gate propositalmente não disposto (ver ReleaseGate): operação em voo termina
        // sem ObjectDisposedException e o chamador descarta o resultado pela geração.
    }
}
