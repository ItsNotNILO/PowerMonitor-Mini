using System.Text;
using System.Text.Json;
using Android.Content;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using PowerMonitor.Mini.Core;

namespace PowerMonitor.Mini.Android;

/// <summary>Tomada cadastrada. A senha NÃO fica aqui: vai cifrada com chave do Android Keystore.
/// A tomada fake de demonstração é reconhecida pelo prefixo do Id (sem senha, sem rede).
/// AllowLegacyProtocol: permissão explícita, por tomada, para o protocolo antigo
/// (securePassthrough) — padrão desligado; cadastro antigo sem o campo lê desligado.</summary>
public sealed record PlugEntry(string Id, string Name, string Host, string Email,
    bool AllowLegacyProtocol = false)
{
    public bool IsDemo => DemoPlug.IsDemoId(Id);
}

/// <summary>Dados da conta de luz (mesmos campos do PowerMonitor de desktop).</summary>
public sealed record BillingEntry(string Distributor, double TariffRsKwh, string Flag, double IcmsPercent, double PisCofinsPercent)
{
    public static readonly BillingEntry Empty = new("", 0, "green", 0, 0);
}

/// <summary>
/// Guardados do app: tomadas e conta em SharedPreferences (JSON); senhas cifradas com AES-GCM cuja chave
/// vive no Android Keystore e nunca sai do aparelho. Sem nuvem, sem backup (allowBackup=false).
/// Toda gravação devolve o resultado do Commit — retorno ignorado escondia falha de salvamento.
/// </summary>
public sealed class Storage
{
    private const string PrefsName = "powermonitor-mini";
    private const string KeyAlias = "powermonitor-mini-senhas";
    private readonly ISharedPreferences _prefs;

    public Storage(Context context) => _prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private)!;

    public List<PlugEntry> LoadPlugs()
    {
        var json = _prefs.GetString("plugs", null);
        if (string.IsNullOrEmpty(json)) return new List<PlugEntry>();
        try
        {
            var loaded = JsonSerializer.Deserialize<List<PlugEntry?>>(json) ?? new List<PlugEntry?>();
            // campo nulo/Id duplicado não pode derrubar a abertura nem compartilhar senha
            var seen = new HashSet<string>();
            var plugs = loaded.Where(p => p is not null && !string.IsNullOrEmpty(p.Id)
                    && p.Name is not null && p.Host is not null && p.Email is not null
                    && seen.Add(p.Id))
                .Select(p => p!).ToList();
            // Migração 0.1.7: cadastro antigo com ":80"/http:// vira só o IP, e o
            // nome é limpo/limitado. Endereço que não é IP privado fica como está
            // para a tela explicar ao editar — conectar é que recusa.
            var migrated = plugs.Select(p => p with
            {
                Host = PlugHost.NormalizeLocal(p.Host) ?? p.Host,
                Name = PlugInput.CleanName(p.Name) ?? p.Name,
            }).ToList();
            if (!migrated.SequenceEqual(plugs)) SavePlugs(migrated);
            return migrated;
        }
        catch
        {
            // preserva o JSON quebrado antes que um salvamento novo o sobrescreva em silêncio
            if (_prefs.GetString("plugs-corrompido", null) is null)
                _prefs.Edit()!.PutString("plugs-corrompido", json)!.Commit();
            return new List<PlugEntry>();
        }
    }

    public bool SavePlugs(List<PlugEntry> plugs) =>
        _prefs.Edit()!.PutString("plugs", JsonSerializer.Serialize(plugs))!.Commit();

    /// <summary>Estado liga/desliga da tomada de demonstração (simulação persiste entre aberturas).</summary>
    public bool DemoOn
    {
        get => _prefs.GetBoolean("demoOn", true);
        set => _prefs.Edit()!.PutBoolean("demoOn", value)!.Commit();
    }

    public string? SelectedPlugId
    {
        get => _prefs.GetString("selectedPlug", null);
        set => _prefs.Edit()!.PutString("selectedPlug", value)!.Commit();
    }

    public BillingEntry LoadBilling()
    {
        var json = _prefs.GetString("billing", null);
        if (string.IsNullOrEmpty(json)) return BillingEntry.Empty;
        try
        {
            var loaded = JsonSerializer.Deserialize<BillingEntry>(json);
            return loaded is not null && loaded.Distributor is not null && loaded.Flag is not null
                ? loaded : BillingEntry.Empty;
        }
        catch
        {
            if (_prefs.GetString("billing-corrompido", null) is null)
                _prefs.Edit()!.PutString("billing-corrompido", json)!.Commit();
            return BillingEntry.Empty;
        }
    }

    public bool SaveBilling(BillingEntry billing) =>
        _prefs.Edit()!.PutString("billing", JsonSerializer.Serialize(billing))!.Commit();

    // ---------- orçamento de tentativas de login por tomada (anti-2203) ----------
    // Persistido: fechar/abrir o app ou trocar de tomada não rearma o freio.

    private Dictionary<string, LoginBudgetState> LoadBudgets()
    {
        var json = _prefs.GetString("login-budgets", null);
        if (string.IsNullOrEmpty(json)) return new Dictionary<string, LoginBudgetState>();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, LoginBudgetState>>(json)
                ?? new Dictionary<string, LoginBudgetState>();
        }
        catch { return new Dictionary<string, LoginBudgetState>(); }
    }

    public LoginBudgetState LoadLoginBudget(string plugId) =>
        LoadBudgets().TryGetValue(plugId, out var state) ? state : LoginBudgetState.Empty;

    public bool SaveLoginBudget(string plugId, LoginBudgetState state)
    {
        var budgets = LoadBudgets();
        if (state.AuthFailures <= 0 && state.BlockedUntilUtc is null) budgets.Remove(plugId);
        else budgets[plugId] = state;
        return _prefs.Edit()!.PutString("login-budgets", JsonSerializer.Serialize(budgets))!.Commit();
    }

    /// <summary>Guarda a senha cifrada. False se o Keystore ou a gravação recusaram —
    /// quem chama avisa e não mantém a senha velha em silêncio.</summary>
    public bool SavePassword(string plugId, string password)
    {
        try
        {
            var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
            cipher.Init(CipherMode.EncryptMode, GetOrCreateKey());
            var iv = cipher.GetIV()!;
            var encrypted = cipher.DoFinal(Encoding.UTF8.GetBytes(password))!;
            var stored = Convert.ToBase64String(iv) + ":" + Convert.ToBase64String(encrypted);
            return _prefs.Edit()!.PutString("pwd:" + plugId, stored)!.Commit();
        }
        catch { return false; }
    }

    public string? LoadPassword(string plugId)
    {
        var stored = _prefs.GetString("pwd:" + plugId, null);
        if (string.IsNullOrEmpty(stored)) return null;
        try
        {
            var parts = stored.Split(':');
            var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
            cipher.Init(CipherMode.DecryptMode, GetOrCreateKey(), new GCMParameterSpec(128, Convert.FromBase64String(parts[0])));
            return Encoding.UTF8.GetString(cipher.DoFinal(Convert.FromBase64String(parts[1]))!);
        }
        catch { return null; } // chave trocou (ex.: restauração): pede a senha de novo ao editar
    }

    public bool DeletePassword(string plugId) =>
        _prefs.Edit()!.Remove("pwd:" + plugId)!.Commit();

    private static IKey GetOrCreateKey()
    {
        var keyStore = KeyStore.GetInstance("AndroidKeyStore")!;
        keyStore.Load(null);
        if (keyStore.GetKey(KeyAlias, null) is { } existing) return existing;
        var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, "AndroidKeyStore")!;
        var spec = new KeyGenParameterSpec.Builder(KeyAlias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)!
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)!
            .SetKeySize(256)!
            .Build();
        generator.Init(spec);
        return generator.GenerateKey()!;
    }
}
