using System.Globalization;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using PowerMonitor.Core.Billing;
using PowerMonitor.Core.Settings;
using PowerMonitor.Mini.Core;
using PowerMonitor.Tapo;

namespace PowerMonitor.Mini.Android;

/// <summary>
/// PowerMonitor Mini 0.1.5: monitora tomadas Tapo direto do celular, pela rede Wi-Fi de casa,
/// com o PC desligado e sem internet/nuvem. Quatro telas: Agora, Histórico, Conta, Tomadas.
/// Esta é a ÚNICA declaração da activity (o AndroidManifest.xml não declara activity):
/// na 0.1.0 havia as duas e o launcher mostrava dois ícones, um para uma classe inexistente.
/// </summary>
[Activity(Label = "PowerMonitor Mini", MainLauncher = true, Exported = true,
    ConfigurationChanges = global::Android.Content.PM.ConfigChanges.Orientation
        | global::Android.Content.PM.ConfigChanges.ScreenSize
        | global::Android.Content.PM.ConfigChanges.KeyboardHidden
        | global::Android.Content.PM.ConfigChanges.UiMode)]
public sealed class MainActivity : Activity
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    private const int PdfRequestCode = 41;

    private Storage _storage = null!;
    private List<PlugEntry> _plugs = new();
    private BillingEntry _billing = BillingEntry.Empty;
    private string _tab = "agora";
    private TapoClientPowerSource? _source;
    private string? _sourcePlugId;
    private TapoClientPowerSource.TapoState? _lastState;
    private string? _lastStatePlugId;   // estado só vale para a tomada que o produziu
    private string? _lastError;
    private string? _historyError;      // erro do histórico não finge erro da leitura ao vivo
    private string? _historyPlugId;
    private DateTime _historyForDate = DateTime.MinValue;
    private int _generation;            // troca de tomada invalida leitura em voo da anterior
    private int _historyFailures;
    private DateTime _nextHistoryUtc = DateTime.MinValue;
    private int _lastUiMode = -1;
    private BillingEntry? _billDraft;   // edição da Conta não some ao trocar de aba
    private double[]? _hourlyWh;          // últimas 168 horas (7 dias), Wh por hora
    private DateTimeOffset _hourlyStart;
    private double[]? _dailyWh;           // dias do mês atual, Wh por dia
    private bool _historyByDay;
    private bool _busy;
    private bool _historyBusy;
    private readonly Handler _pollHandler = new(Looper.MainLooper!);
    private bool _polling;
    // freio do polling: falha seguida espaça as tentativas; senha recusada para de tentar
    // sozinho (login repetido pode travar a conta na tomada — erro 2203) até o toque manual.
    private int _pollFailures;
    private DateTime _nextPollUtc = DateTime.MinValue;
    private bool _authBlocked;

    private FrameLayout _content = null!;
    private TextView _demoBanner = null!;
    private readonly Dictionary<string, (LinearLayout Item, ImageView Icon, TextView Label)> _tabItems = new();

    // referências da tela Agora (atualizadas pelo polling sem reconstruir a tela)
    private TextView? _wattsView, _wattsSubView, _updatedView, _todayView, _todayMoneyView,
        _monthView, _monthMoneyView, _projectionView, _projectionMoneyView,
        _voltView, _ampView, _rateView, _powerTitleView, _powerSubView, _errorView;
    private GaugeView? _gaugeView;
    private SparkView? _sparkView;
    // bandeirinhas tarifárias no canto do cartão de potência (esboço aprovado 27/12/2026):
    // só a vigente acesa; a fonte é a conta salva, sem estado paralelo
    private LinearLayout? _flagsPill;
    private readonly List<(string Key, FrameLayout Cell, ImageView Icon, TextView? Sup)> _flagCells = new();
    private PowerSwitchView? _powerSwitch;
    private readonly List<double> _wattsHistory = new(); // só para a sparkline da tela Agora
    private DateTime? _lastUpdateAt;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _tab = savedInstanceState?.GetString("tab") ?? "agora";
        CrashLog.Install(this);
        try { BuildUi(); }
        catch (Exception ex) { CrashLog.Record(this, "abertura", ex); ShowFatalError(ex); }
    }

    private void BuildUi()
    {
        _storage = new Storage(this);
        _plugs = _storage.LoadPlugs();
        _billing = _storage.LoadBilling();

        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetBackgroundColor(Ui.Col(this, Resource.Color.pm_bg));

        // barra do app do protótipo: logo âmbar arredondado + nome + linha de estado
        var appbar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        appbar.SetGravity(GravityFlags.CenterVertical);
        appbar.SetPadding(Dp(18), Dp(14), Dp(18), Dp(8));
        var logo = new FrameLayout(this);
        logo.Background = Ui.AmberGradient(this, 12);
        logo.LayoutParameters = new LinearLayout.LayoutParams(Dp(38), Dp(38));
        var logoIcon = new ImageView(this);
        logoIcon.SetImageResource(Resource.Drawable.ic_logo_bolt);
        logoIcon.LayoutParameters = new FrameLayout.LayoutParams(Dp(21), Dp(21), GravityFlags.Center);
        logo.AddView(logoIcon);
        appbar.AddView(logo);
        var titles = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var titleLp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
        titleLp.SetMargins(Dp(10), 0, 0, 0);
        titles.AddView(Ui.Label(this, "PowerMonitor Mini", 16.5f, bold: true));
        titles.AddView(Ui.Label(this, "Direto na tomada, pelo Wi-Fi de casa — sem PC, sem nuvem.",
            12, bold: true, colorResource: Resource.Color.pm_muted));
        appbar.AddView(titles, titleLp);
        root.AddView(appbar);

        // selo de demonstração: aparece em TODAS as telas quando a tomada ativa é a fake,
        // para dado simulado nunca ser confundido com medição real
        _demoBanner = Ui.Label(this, "DEMONSTRAÇÃO — dados simulados, não é medição real",
            12, bold: true, colorResource: Resource.Color.pm_amber, letterSpacing: 0.04f);
        _demoBanner.Gravity = GravityFlags.Center;
        _demoBanner.SetBackgroundColor(Ui.Col(this, Resource.Color.pm_amber_soft));
        _demoBanner.SetPadding(Dp(12), Dp(7), Dp(12), Dp(7));
        _demoBanner.Visibility = ViewStates.Gone;
        root.AddView(_demoBanner);

        _content = new FrameLayout(this);
        root.AddView(_content, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, 0, 1f));

        // navegação inferior do protótipo: ícone + rótulo, aba ativa em âmbar sobre fundo suave
        var navWrap = new LinearLayout(this) { Orientation = Orientation.Vertical };
        navWrap.SetBackgroundColor(Ui.Col(this, Resource.Color.pm_nav));
        navWrap.AddView(new View(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Math.Max(1, Dp(1))),
        }.Also(v => v.SetBackgroundColor(Ui.Col(this, Resource.Color.pm_line))));
        var nav = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        nav.SetPadding(Dp(10), Dp(8), Dp(10), Dp(10));
        foreach (var (id, label, icon) in new[]
        {
            ("agora", "Agora", Resource.Drawable.ic_tab_bolt),
            ("historico", "Histórico", Resource.Drawable.ic_tab_chart),
            ("conta", "Conta", Resource.Drawable.ic_tab_file),
            ("tomadas", "Tomadas", Resource.Drawable.ic_tab_plug),
        })
        {
            var item = new LinearLayout(this) { Orientation = Orientation.Vertical };
            item.SetGravity(GravityFlags.Center);
            item.SetPadding(Dp(2), Dp(7), Dp(2), Dp(5));
            item.Clickable = true;
            item.Focusable = true;
            item.ContentDescription = label;
            var iconView = Ui.Icon(this, icon, 22, Ui.Col(this, Resource.Color.pm_faint));
            item.AddView(iconView);
            var labelView = Ui.Label(this, label, 11.5f, bold: true,
                colorResource: Resource.Color.pm_faint);
            labelView.Gravity = GravityFlags.Center;
            var labelLp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
            labelLp.SetMargins(0, Dp(3), 0, 0);
            item.AddView(labelView, labelLp);
            Ui.AddRipple(this, item, 14);
            var tabId = id;
            item.Click += (_, _) => ShowTab(tabId);
            _tabItems[id] = (item, iconView, labelView);
            nav.AddView(item, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        }
        navWrap.AddView(nav);
        root.AddView(navWrap);
        // targetSdk 36 desenha atrás das barras do sistema (edge-to-edge): sem isto o título
        // fica sob a barra de status e as abas sob a barra de gestos.
        root.SetOnApplyWindowInsetsListener(new InsetsPadding());
        SetContentView(root);
        _lastUiMode = (int)(Resources!.Configuration!.UiMode
            & global::Android.Content.Res.UiMode.NightMask);
        ShowTab(_tab);
        ShowPreviousCrashIfAny();
    }

    /// <summary>Se a abertura anterior morreu com exceção registrada, mostra o erro copiável.</summary>
    private void ShowPreviousCrashIfAny()
    {
        var crash = CrashLog.ReadAndClear(this);
        if (crash is null) return;
        ShowStyled(new AlertDialog.Builder(this)!
            .SetTitle("O app fechou com erro da última vez")!
            .SetMessage("Guardei o detalhe técnico. Toque em Copiar e mande para o Mimo analisar.\n\n"
                + (crash.Length > 1500 ? crash[..1500] + "…" : crash))!
            .SetNegativeButton("Fechar", (_, _) => { })!
            .SetPositiveButton("Copiar erro", (_, _) => CopyToClipboard(crash))!);
    }

    private void ShowFatalError(Exception ex)
    {
        var text = ex.ToString();
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical };
        page.SetBackgroundColor(Ui.Col(this, Resource.Color.pm_bg));
        page.SetPadding(Dp(18), Dp(40), Dp(18), Dp(18));
        page.AddView(Ui.Label(this, "O PowerMonitor Mini não conseguiu abrir.", 19, bold: true));
        Space(page, 8);
        var hint = Ui.Label(this, "Toque em Copiar erro e mande o texto para o Mimo. O erro também ficou guardado e aparece na próxima abertura.",
            13.5f, bold: true, colorResource: Resource.Color.pm_muted);
        hint.SetLineSpacing(0, 1.45f);
        page.AddView(hint);
        Space(page, 16);
        var copy = Ui.PrimaryButton(this, "Copiar erro");
        copy.Click += (_, _) => CopyToClipboard(text);
        page.AddView(copy);
        Space(page);
        var card = Ui.Card(this, 20, 16);
        var scroll = new ScrollView(this);
        scroll.AddView(Ui.Label(this, text, 12, colorResource: Resource.Color.pm_muted, mono: true));
        card.AddView(scroll);
        page.AddView(card, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, 0, 1f));
        SetContentView(page);
    }

    private void CopyToClipboard(string text)
    {
        var clipboard = (global::Android.Content.ClipboardManager?)GetSystemService(ClipboardService);
        clipboard?.PrimaryClip = global::Android.Content.ClipData.NewPlainText("erro PowerMonitor Mini", text);
        Toast("Erro copiado. Cole na conversa com o Mimo.");
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        outState.PutString("tab", _tab);
        base.OnSaveInstanceState(outState);
    }

    // UiMode está em ConfigurationChanges: sem reconstruir, trocar claro/escuro com o app
    // aberto misturava cores do tema velho com o novo. Reconstrói mantendo a aba.
    public override void OnConfigurationChanged(global::Android.Content.Res.Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        var uiMode = (int)((newConfig?.UiMode ?? 0)
            & global::Android.Content.Res.UiMode.NightMask);
        if (_lastUiMode >= 0 && uiMode != _lastUiMode && _content is not null)
        {
            CaptureBillDraft();
            BuildUi();
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        StartPolling();
    }

    protected override void OnPause()
    {
        StopPolling();
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        StopPolling();
        _source?.Dispose();
        base.OnDestroy();
    }

    // ---------- infraestrutura de tela ----------

    private int Dp(int value) => (int)(value * Resources!.DisplayMetrics!.Density);

    private TextView Text(string text, float sizeSp = 15, bool bold = false, bool muted = false) =>
        Ui.Label(this, text, sizeSp, bold,
            muted ? Resource.Color.pm_muted : Resource.Color.pm_text);

    private LinearLayout Page()
    {
        var scroll = new ScrollView(this);
        scroll.SetBackgroundColor(Ui.Col(this, Resource.Color.pm_bg));
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical };
        page.SetPadding(Dp(18), Dp(6), Dp(18), Dp(18));
        scroll.AddView(page);
        _content.RemoveAllViews();
        _content.AddView(scroll);
        return page;
    }

    private void Space(LinearLayout page, int dp = 12) =>
        page.AddView(new View(this), new LinearLayout.LayoutParams(1, Dp(dp)));

    /// <summary>Cartão do protótipo já pendurado na página, com respiro em cima.</summary>
    private LinearLayout Card(LinearLayout page, float radiusDp = 20, int paddingDp = 16)
    {
        var card = Ui.Card(this, radiusDp, paddingDp);
        var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        lp.SetMargins(0, Dp(12), 0, 0);
        page.AddView(card, lp);
        return card;
    }

    /// <summary>Título + subtítulo de tela do protótipo (Histórico, Conta, Tomadas).</summary>
    private void ScreenTitle(LinearLayout page, string title, string subtitle)
    {
        var titleView = Ui.Label(this, title, 21, bold: true);
        var titleLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        titleLp.SetMargins(Dp(2), Dp(8), Dp(2), Dp(4));
        page.AddView(titleView, titleLp);
        var subView = Ui.Label(this, subtitle, 13.5f, bold: true,
            colorResource: Resource.Color.pm_muted);
        subView.SetLineSpacing(0, 1.4f);
        var subLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        subLp.SetMargins(Dp(2), 0, Dp(2), Dp(2));
        page.AddView(subView, subLp);
    }

    /// <summary>Estado vazio bonito do protótipo: ícone em caixinha âmbar, texto e ação.</summary>
    private void EmptyState(LinearLayout page, string title, string text, string actionLabel, Action action,
        string? secondaryLabel = null, Action? secondaryAction = null)
    {
        var card = Card(page, radiusDp: 24, paddingDp: 22);
        card.SetGravity(GravityFlags.CenterHorizontal);
        var tile = Ui.IconTile(this, Resource.Drawable.ic_tab_plug, 56, 18,
            Ui.Col(this, Resource.Color.pm_amber_soft), Ui.Col(this, Resource.Color.pm_amber), 28);
        var tileLp = new LinearLayout.LayoutParams(Dp(56), Dp(56));
        tileLp.Gravity = GravityFlags.CenterHorizontal;
        tileLp.SetMargins(0, Dp(6), 0, Dp(14));
        card.AddView(tile, tileLp);
        var titleView = Ui.Label(this, title, 17, bold: true);
        titleView.Gravity = GravityFlags.Center;
        card.AddView(titleView);
        Space(card, 6);
        var textView = Ui.Label(this, text, 13.5f, bold: true,
            colorResource: Resource.Color.pm_muted);
        textView.Gravity = GravityFlags.Center;
        textView.SetLineSpacing(0, 1.45f);
        card.AddView(textView);
        Space(card, 16);
        var button = Ui.PrimaryButton(this, actionLabel);
        button.Click += (_, _) => action();
        card.AddView(button, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        if (secondaryLabel is not null && secondaryAction is not null)
        {
            var secondary = Ui.SecondaryButton(this, secondaryLabel);
            secondary.Click += (_, _) => secondaryAction();
            var secondaryLp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            secondaryLp.SetMargins(0, Dp(10), 0, 0);
            card.AddView(secondary, secondaryLp);
        }
    }

    /// <summary>Adiciona (ou seleciona) a tomada fake de demonstração: sem rede, sem senha,
    /// dados simulados pelo DemoPlug. Dá para excluir como qualquer tomada.</summary>
    private void AddDemoPlug()
    {
        var existing = _plugs.FirstOrDefault(p => p.IsDemo);
        if (existing is null)
        {
            existing = new PlugEntry(DemoPlug.IdPrefix + Guid.NewGuid().ToString("N"),
                DemoPlug.DisplayName, "demonstração (sem rede)", "");
            _plugs.Add(existing);
            _storage.SavePlugs(_plugs);
            _storage.DemoOn = true;
        }
        _storage.SelectedPlugId = existing.Id;
        ResetPlugState();
        Toast("Tomada de demonstração ativa: dados simulados, sem rede e sem senha.");
        ShowTab("agora");
    }

    /// <summary>Diálogo no visual do app: fundo cartão arredondado, botões em âmbar.</summary>
    private AlertDialog ShowStyled(AlertDialog.Builder builder)
    {
        var dialog = builder.Create()!;
        dialog.Window?.SetBackgroundDrawable(
            Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_card), 24,
                Ui.Col(this, Resource.Color.pm_line)));
        dialog.Show();
        StyleDialogButtons(dialog);
        return dialog;
    }

    private void StyleDialogButtons(AlertDialog dialog)
    {
        foreach (var type in new[] { DialogButtonType.Positive, DialogButtonType.Negative, DialogButtonType.Neutral })
        {
            var button = dialog.GetButton((int)type);
            if (button is null) continue;
            button.SetAllCaps(false);
            button.SetTextColor(Ui.Col(this,
                type == DialogButtonType.Positive ? Resource.Color.pm_amber : Resource.Color.pm_muted));
            button.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Bold), TypefaceStyle.Bold);
        }
    }

    private void CaptureBillDraft()
    {
        if (_tab != "conta" || _billFields is not { } f) return;
        _billDraft = new BillingEntry(f.Distributor.Text ?? "", ParseNumber(f.Tariff.Text ?? ""),
            f.FlagIds[f.Flag.SelectedItemPosition], ParseNumber(f.Icms.Text ?? ""),
            ParseNumber(f.PisCofins.Text ?? ""));
    }

    /// <summary>Limpa tudo que pertencia à tomada anterior e invalida leitura em voo dela:
    /// dado da tomada errada na tela (e interruptor agindo sobre estado velho) era o defeito.</summary>
    private void ResetPlugState()
    {
        _generation++;
        _source?.Dispose(); _source = null; _sourcePlugId = null;
        _lastState = null; _lastStatePlugId = null;
        _hourlyWh = null; _dailyWh = null; _historyPlugId = null;
        _historyForDate = DateTime.MinValue;
        _lastError = null; _historyError = null;
        _wattsHistory.Clear();
        _lastUpdateAt = null;
        _authBlocked = false; _pollFailures = 0; _nextPollUtc = DateTime.MinValue;
        _historyFailures = 0; _nextHistoryUtc = DateTime.MinValue;
    }

    private void SelectPlug(PlugEntry plug)
    {
        _storage.SelectedPlugId = plug.Id;
        ResetPlugState();
        ShowTab("agora");
    }

    private bool NeedsHistory(PlugEntry plug) =>
        _hourlyWh is null || _historyPlugId != plug.Id
        || _historyForDate != DateTimeOffset.Now.Date;

    private void ShowTab(string tab)
    {
        if (tab != _tab) CaptureBillDraft();
        _tab = tab;
        if (_demoBanner is not null)
            _demoBanner.Visibility = SelectedPlug?.IsDemo == true
                ? ViewStates.Visible : ViewStates.Gone;
        foreach (var (id, parts) in _tabItems)
        {
            var active = id == tab;
            var color = Ui.Col(this, active ? Resource.Color.pm_amber : Resource.Color.pm_faint);
            parts.Icon.SetColorFilter(color, PorterDuff.Mode.SrcIn);
            parts.Label.SetTextColor(color);
            parts.Item.Background = active
                ? Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_amber_soft), 14)
                : null;
        }
        switch (tab)
        {
            // trocar de aba não rearma login recusado: quem retenta é o toque em Atualizar
            case "agora": BuildNowTab(); _ = RefreshStateAsync(manual: false); break;
            case "historico":
                BuildHistoryTab();
                if (SelectedPlug is { } hp && NeedsHistory(hp)) _ = RefreshHistoryAsync();
                break;
            case "conta": BuildBillTab(); break;
            case "tomadas": BuildPlugsTab(); break;
        }
    }

    private PlugEntry? SelectedPlug =>
        _plugs.FirstOrDefault(p => p.Id == _storage.SelectedPlugId) ?? _plugs.FirstOrDefault();

    private TapoClientPowerSource? SourceFor(PlugEntry plug)
    {
        if (_source is not null && _sourcePlugId == plug.Id) return _source;
        var password = _storage.LoadPassword(plug.Id);
        if (password is null) return null;
        _source?.Dispose();
        _source = new TapoClientPowerSource(plug.Host, plug.Email, password);
        _sourcePlugId = plug.Id;
        if (_lastStatePlugId != plug.Id) { _lastState = null; _lastStatePlugId = null; }
        if (_historyPlugId != plug.Id) { _hourlyWh = null; _dailyWh = null; }
        return _source;
    }

    private double RateRsKwh => new AppSettings
    {
        TariffRsKwh = _billing.TariffRsKwh,
        IcmsPercent = _billing.IcmsPercent,
        PisCofinsPercent = _billing.PisCofinsPercent,
        ActiveFlag = _billing.Flag switch { "yellow" => "yellow", "red1" or "red2" => "red", _ => "green" },
        RedFlagLevel = _billing.Flag == "red2" ? 2 : 1,
    }.EffectiveRateRsKwh;

    private string Money(double kwh) => RateRsKwh > 0
        ? "R$ " + (kwh * RateRsKwh).ToString("N2", PtBr)
        : "R$ — (configure a conta)";

    private static string Kwh(double value) => value.ToString("N2", PtBr) + " kWh";

    private static string HumanError(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "A tomada não respondeu.";
        var lower = raw.ToLowerInvariant();
        if (AuthError.IsAuthError(raw))
            return "A tomada recusou o e-mail/senha da conta TP-Link. Confira os dados e se a compatibilidade com terceiros está ligada no app Tapo (Eu > Configurações > Compatibilidade com terceiros). Detalhe: " + raw;
        if (lower.Contains("timeout") || lower.Contains("timed out") || lower.Contains("unreachable") || lower.Contains("refused")
            || lower.Contains("no route") || lower.Contains("failed to connect") || lower.Contains("name resolution"))
            return "Não achei a tomada na rede. Confira se o celular está no mesmo Wi-Fi de casa, se o IP está certo e se a tomada está ligada na energia. Detalhe: " + raw;
        return "Não consegui falar com a tomada. Detalhe: " + raw;
    }

    private void Alert(string title, string message)
    {
        // resposta assíncrona pode chegar depois que a tela morreu: mostrar diálogo aí
        // derruba o app (BadTokenException) justamente ao avisar de um erro.
        if (IsDestroyed || IsFinishing) return;
        try
        {
            ShowStyled(new AlertDialog.Builder(this)!.SetTitle(title)!.SetMessage(message)!
                .SetPositiveButton("Entendi", (_, _) => { })!);
        }
        catch { /* janela já foi embora; o erro continua visível na tela Agora */ }
    }

    private static bool IsAuthError(string? raw) => AuthError.IsAuthError(raw);

    private void Toast(string message) => global::Android.Widget.Toast.MakeText(this, message, ToastLength.Long)!.Show();

    // ---------- tela Agora ----------

    private void BuildNowTab()
    {
        var page = Page();
        var plug = SelectedPlug;
        if (plug is null)
        {
            EmptyState(page, "Nenhuma tomada cadastrada ainda.",
                "Cadastre a sua Tapo P110/P115 para ver o consumo aqui, direto do celular — o PC pode estar desligado.",
                "Cadastrar tomada", () => { ShowTab("tomadas"); ShowPlugForm(null); },
                "Adicionar tomada de demonstração", AddDemoPlug);
            return;
        }

        // seletor de tomada do protótipo: ponto de estado, nome, endereço, chevron
        var picker = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        picker.SetGravity(GravityFlags.CenterVertical);
        picker.Background = Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_card), 18,
            Ui.Col(this, Resource.Color.pm_line));
        picker.SetPadding(Dp(14), Dp(12), Dp(14), Dp(12));
        picker.Clickable = true;
        picker.Focusable = true;
        Ui.AddRipple(this, picker, 18);
        var dot = new View(this);
        dot.Background = Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_green), 999);
        var dotLp = new LinearLayout.LayoutParams(Dp(10), Dp(10));
        dotLp.SetMargins(Dp(2), 0, Dp(12), 0);
        picker.AddView(dot, dotLp);
        var pickerTexts = new LinearLayout(this) { Orientation = Orientation.Vertical };
        pickerTexts.AddView(Ui.Label(this, plug.Name, 15.5f, bold: true));
        pickerTexts.AddView(Ui.Label(this, plug.IsDemo ? "Demonstração · dados simulados" : "Tapo · " + plug.Host, 12.5f, bold: true,
            colorResource: Resource.Color.pm_muted));
        picker.AddView(pickerTexts, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        picker.AddView(Ui.Label(this, "›", 20, bold: true,
            colorResource: Resource.Color.pm_faint));
        if (_plugs.Count > 1)
        {
            picker.Click += (_, _) =>
            {
                var names = _plugs.Select(p => p.Name).ToArray();
                ShowStyled(new AlertDialog.Builder(this)!
                    .SetTitle("Qual tomada?")!
                    .SetItems(names, (_, e) =>
                    {
                        var chosen = _plugs[e.Which];
                        if (chosen.Id == plug.Id) return;
                        SelectPlug(chosen);
                    })!);
            };
        }
        else picker.Click += (_, _) => ShowTab("tomadas");
        var pickerLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        pickerLp.SetMargins(0, Dp(6), 0, 0);
        page.AddView(picker, pickerLp);

        // cartão principal: medidor, número grande, sparkline, rodapé com Atualizar
        var hero = Card(page, radiusDp: 24, paddingDp: 18);
        // cabeçalho do cartão: título centrado e as 3 bandeirinhas discretas no canto
        // direito (esboço aprovado); a linha tem altura própria para a pílula nunca
        // cobrir o medidor, mesmo com fonte grande do sistema
        var heroHead = new FrameLayout(this);
        heroHead.SetMinimumHeight(Dp(34));
        var heroLabel = Ui.Kicker(this, "Potência agora");
        heroLabel.Gravity = GravityFlags.Center;
        heroHead.AddView(heroLabel, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Center));
        _flagsPill = BuildFlagsPill();
        heroHead.AddView(_flagsPill, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.CenterVertical | GravityFlags.End));
        hero.AddView(heroHead);
        var gaugeWrap = new FrameLayout(this);
        _gaugeView = new GaugeView(this);
        gaugeWrap.AddView(_gaugeView, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, Dp(128)));
        var gaugeTexts = new LinearLayout(this) { Orientation = Orientation.Vertical };
        gaugeTexts.SetGravity(GravityFlags.CenterHorizontal);
        var wattsRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        wattsRow.SetGravity(GravityFlags.CenterHorizontal | GravityFlags.Bottom);
        _wattsView = Ui.Label(this, "—", 52, mono: true);
        _wattsView.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
        wattsRow.AddView(_wattsView);
        var unit = Ui.Label(this, "W", 18, bold: true, colorResource: Resource.Color.pm_amber);
        var unitLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        unitLp.SetMargins(Dp(3), 0, 0, Dp(9));
        wattsRow.AddView(unit, unitLp);
        gaugeTexts.AddView(wattsRow);
        _wattsSubView = Ui.Label(this, "Procurando a tomada…", 12.5f, bold: true,
            colorResource: Resource.Color.pm_muted);
        _wattsSubView.Gravity = GravityFlags.Center;
        gaugeTexts.AddView(_wattsSubView);
        var gaugeTextsLp = new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Bottom | GravityFlags.CenterHorizontal);
        gaugeTextsLp.SetMargins(0, 0, 0, Dp(2));
        gaugeWrap.AddView(gaugeTexts, gaugeTextsLp);
        hero.AddView(gaugeWrap);
        _sparkView = new SparkView(this);
        var sparkLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, Dp(44));
        sparkLp.SetMargins(0, Dp(8), 0, 0);
        hero.AddView(_sparkView, sparkLp);
        var heroFoot = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        heroFoot.SetGravity(GravityFlags.CenterVertical);
        var footLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        footLp.SetMargins(0, Dp(10), 0, 0);
        _updatedView = Ui.Label(this, "", 12.5f, bold: true,
            colorResource: Resource.Color.pm_muted);
        heroFoot.AddView(_updatedView, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        var refresh = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        refresh.SetGravity(GravityFlags.CenterVertical);
        refresh.Background = Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_card2), 999,
            Ui.Col(this, Resource.Color.pm_line));
        refresh.SetPadding(Dp(12), Dp(7), Dp(12), Dp(7));
        refresh.Clickable = true;
        refresh.Focusable = true;
        Ui.AddRipple(this, refresh, 999);
        refresh.AddView(Ui.Icon(this, Resource.Drawable.ic_refresh, 14,
            Ui.Col(this, Resource.Color.pm_text)));
        var refreshLabel = Ui.Label(this, "Atualizar", 12.5f, bold: true);
        var refreshLabelLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        refreshLabelLp.SetMargins(Dp(6), 0, 0, 0);
        refresh.AddView(refreshLabel, refreshLabelLp);
        refresh.Click += async (_, _) => { await RefreshStateAsync(); await RefreshHistoryAsync(force: true); };
        heroFoot.AddView(refresh);
        hero.AddView(heroFoot, footLp);

        // hoje / este mês lado a lado
        var grid = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var gridLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        gridLp.SetMargins(0, Dp(12), 0, 0);
        (_todayView, _todayMoneyView) = StatCard(grid, "Hoje", "desde 00h00", first: true);
        (_monthView, _monthMoneyView) = StatCard(grid, "Este mês",
            "1 a " + DateTime.Now.Day + " de " + DateTime.Now.ToString("MMMM", PtBr), first: false);
        page.AddView(grid, gridLp);

        // projeção do mês (cartão largo teal do protótipo)
        var wide = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        wide.SetGravity(GravityFlags.CenterVertical);
        wide.Background = Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_teal_soft), 20,
            Ui.Col(this, Resource.Color.pm_line));
        wide.SetPadding(Dp(16), Dp(16), Dp(16), Dp(16));
        var wideTexts = new LinearLayout(this) { Orientation = Orientation.Vertical };
        wideTexts.AddView(Ui.Kicker(this, "Projeção do mês"));
        _projectionView = Ui.Label(this, "—", 24, mono: true);
        var projectionLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        projectionLp.SetMargins(0, Dp(4), 0, 0);
        wideTexts.AddView(_projectionView, projectionLp);
        wideTexts.AddView(Ui.Label(this, "no ritmo do mês até agora", 12, bold: true,
            colorResource: Resource.Color.pm_muted));
        wide.AddView(wideTexts, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        _projectionMoneyView = Ui.Label(this, "", 26, bold: true,
            colorResource: Resource.Color.pm_teal, mono: true);
        wide.AddView(_projectionMoneyView);
        var wideLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        wideLp.SetMargins(0, Dp(12), 0, 0);
        page.AddView(wide, wideLp);

        // tensão / corrente / tarifa
        var elec = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var elecLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        elecLp.SetMargins(0, Dp(12), 0, 0);
        _voltView = ElecCell(elec, "Tensão", first: true);
        _ampView = ElecCell(elec, "Corrente", first: false);
        _rateView = ElecCell(elec, "Tarifa", first: false);
        page.AddView(elec, elecLp);

        // liga/desliga com interruptor do protótipo (desligar continua pedindo confirmação)
        var powerRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        powerRow.SetGravity(GravityFlags.CenterVertical);
        powerRow.Background = Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_card), 20,
            Ui.Col(this, Resource.Color.pm_line));
        powerRow.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
        var powerTexts = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _powerTitleView = Ui.Label(this, "Tomada", 15, bold: true);
        powerTexts.AddView(_powerTitleView);
        _powerSubView = Ui.Label(this, plug.Name + " · " + plug.Host, 12.5f, bold: true,
            colorResource: Resource.Color.pm_muted);
        powerTexts.AddView(_powerSubView);
        powerRow.AddView(powerTexts, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        _powerSwitch = new PowerSwitchView(this);
        _powerSwitch.Click += (_, _) => OnPowerButton();
        powerRow.AddView(_powerSwitch);
        var powerLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        powerLp.SetMargins(0, Dp(12), 0, 0);
        page.AddView(powerRow, powerLp);

        _errorView = Ui.Label(this, "", 13.5f, bold: true,
            colorResource: Resource.Color.pm_red);
        _errorView.SetLineSpacing(0, 1.45f);
        _errorView.Background = Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_red_soft), 16);
        _errorView.SetPadding(Dp(14), Dp(12), Dp(14), Dp(12));
        _errorView.Visibility = ViewStates.Gone;
        var errorLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        errorLp.SetMargins(0, Dp(12), 0, 0);
        page.AddView(_errorView, errorLp);

        UpdateNowViews();
    }

    /// <summary>
    /// Pílula com as 3 bandeirinhas (verde, amarela, vermelha ¹/²) do esboço aprovado:
    /// 28dp por bandeirinha, ícone de 16dp, só a vigente acesa (cor cheia + fundo e
    /// anel na cor dela); as outras apagadas (cinza dessaturado, opacidade baixa).
    /// Toque NÃO troca a tarifa — no protótipo simulava, no app real mudaria o custo
    /// sem o usuário perceber; aqui o toque só informa e oferece a tela Conta.
    /// </summary>
    private LinearLayout BuildFlagsPill()
    {
        var pill = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        pill.SetGravity(GravityFlags.CenterVertical);
        var card2 = Ui.Col(this, Resource.Color.pm_card2);
        pill.Background = Ui.Rounded(this,
            Color.Argb(184, card2.R, card2.G, card2.B), 999,
            Ui.Col(this, Resource.Color.pm_line));
        pill.SetPadding(Dp(5), Dp(3), Dp(5), Dp(3));
        pill.Clickable = true;
        pill.Focusable = true;
        Ui.AddRipple(this, pill, 999);
        pill.Click += (_, _) => ShowFlagInfo();
        _flagCells.Clear();
        foreach (var key in new[] { "green", "yellow", "red" })
        {
            var cell = new FrameLayout(this);
            var icon = new ImageView(this);
            icon.SetImageResource(Resource.Drawable.ic_flag);
            cell.AddView(icon, new FrameLayout.LayoutParams(Dp(16), Dp(16), GravityFlags.Center));
            TextView? sup = null;
            if (key == "red")
            {
                // sobrescrito ¹/² do patamar vigente (¹ quando a vermelha não é a vigente)
                sup = Ui.Label(this, "1", 9, bold: true);
                var supLp = new FrameLayout.LayoutParams(
                    ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
                    GravityFlags.Top | GravityFlags.End);
                supLp.SetMargins(0, Dp(1), Dp(1), 0);
                cell.AddView(sup, supLp);
            }
            pill.AddView(cell, new LinearLayout.LayoutParams(Dp(28), Dp(28)));
            _flagCells.Add((key, cell, icon, sup));
        }
        UpdateFlagsPill();
        return pill;
    }

    /// <summary>Acende a bandeirinha da conta salva; sem conta, todas apagadas.</summary>
    private void UpdateFlagsPill()
    {
        if (_flagsPill is null) return;
        var state = TariffFlagState.FromBilling(_billing.Flag, _billing.TariffRsKwh);
        _flagsPill.ContentDescription = state.AccessibilityText;
        foreach (var (key, cell, icon, sup) in _flagCells)
        {
            var color = FlagColor(key, state.RedLevel);
            var lit = state.IsLit(key);
            icon.SetColorFilter(lit ? color : Desaturate(color), PorterDuff.Mode.SrcIn);
            icon.Alpha = lit ? 1f : 0.34f;
            cell.Background = lit
                ? Ui.Rounded(this, Color.Argb(46, color.R, color.G, color.B), 999,
                    Color.Argb(140, color.R, color.G, color.B))
                : null;
            if (sup is not null)
            {
                sup.Text = state.RedLevel.ToString(PtBr);
                sup.SetTextColor(lit ? color : Desaturate(color));
                sup.Alpha = lit ? 1f : 0.34f;
            }
        }
    }

    /// <summary>Cores do esboço aprovado (iguais nos temas claro e escuro).</summary>
    private static Color FlagColor(string key, int redLevel) => key switch
    {
        "green" => Color.ParseColor("#22C55E"),
        "yellow" => Color.ParseColor("#EAB308"),
        _ => Color.ParseColor(redLevel == 2 ? "#DC2626" : "#F87171"),
    };

    /// <summary>Cinza dessaturado da bandeirinha apagada (grayscale do protótipo).</summary>
    private static Color Desaturate(Color color)
    {
        var gray = (int)(0.299 * color.R + 0.587 * color.G + 0.114 * color.B);
        int Mix(int channel) => (int)(channel * 0.15 + gray * 0.85);
        return Color.Rgb(Mix(color.R), Mix(color.G), Mix(color.B));
    }

    /// <summary>Toque nas bandeirinhas: informa a vigente e oferece a tela Conta.
    /// Nunca altera a tarifa por aqui — quem muda bandeira é a conta salva.</summary>
    private void ShowFlagInfo()
    {
        var state = TariffFlagState.FromBilling(_billing.Flag, _billing.TariffRsKwh);
        var message = state.IsConfigured
            ? state.SurchargeRsKwh > 0
                ? $"Vigente: {state.DisplayName.ToLowerInvariant()}, com acréscimo de R$ {state.SurchargeRsKwh.ToString("N5", PtBr)} por kWh (antes dos impostos), conforme a conta salva na tela Conta."
                : "Vigente: verde, sem acréscimo por kWh, conforme a conta salva na tela Conta."
            : "Nenhuma conta configurada ainda, então nenhuma bandeira está acesa. Importe o PDF da conta ou digite os valores na tela Conta.";
        ShowStyled(new AlertDialog.Builder(this)!
            .SetTitle("Bandeira tarifária")!
            .SetMessage(message)!
            .SetPositiveButton("Abrir tela Conta", (_, _) => ShowTab("conta"))!
            .SetNegativeButton("Entendi", (_, _) => { })!);
    }

    /// <summary>Cartão de estatística do protótipo (Hoje / Este mês).</summary>
    private (TextView Value, TextView Money) StatCard(LinearLayout grid, string title, string note, bool first)
    {
        var card = Ui.Card(this, 20, 16);
        card.AddView(Ui.Kicker(this, title));
        var valueRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        valueRow.SetGravity(GravityFlags.Bottom);
        var value = Ui.Label(this, "—", 27, mono: true);
        valueRow.AddView(value);
        var unit = Ui.Label(this, "kWh", 14, bold: true,
            colorResource: Resource.Color.pm_muted);
        var unitLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        unitLp.SetMargins(Dp(4), 0, 0, Dp(4));
        valueRow.AddView(unit, unitLp);
        var valueLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        valueLp.SetMargins(0, Dp(6), 0, 0);
        card.AddView(valueRow, valueLp);
        var money = Ui.Label(this, "", 15, bold: true,
            colorResource: Resource.Color.pm_teal, mono: true);
        var moneyLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        moneyLp.SetMargins(0, Dp(3), 0, 0);
        card.AddView(money, moneyLp);
        var noteView = Ui.Label(this, note, 12, bold: true,
            colorResource: Resource.Color.pm_faint);
        var noteLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        noteLp.SetMargins(0, Dp(5), 0, 0);
        card.AddView(noteView, noteLp);
        var lp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1f);
        if (!first) lp.SetMargins(Dp(12), 0, 0, 0);
        grid.AddView(card, lp);
        return (value, money);
    }

    /// <summary>Célula elétrica do protótipo (Tensão / Corrente / Tarifa).</summary>
    private TextView ElecCell(LinearLayout row, string title, bool first)
    {
        var cell = new LinearLayout(this) { Orientation = Orientation.Vertical };
        cell.SetGravity(GravityFlags.CenterHorizontal);
        cell.Background = Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_card), 16,
            Ui.Col(this, Resource.Color.pm_line));
        cell.SetPadding(Dp(10), Dp(12), Dp(10), Dp(12));
        cell.AddView(Ui.Kicker(this, title, Resource.Color.pm_faint));
        var value = Ui.Label(this, "—", 17, mono: true);
        value.Gravity = GravityFlags.Center;
        var valueLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        valueLp.SetMargins(0, Dp(3), 0, 0);
        cell.AddView(value, valueLp);
        var lp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1f);
        if (!first) lp.SetMargins(Dp(12), 0, 0, 0);
        row.AddView(cell, lp);
        return value;
    }

    private void UpdateNowViews()
    {
        UpdateFlagsPill(); // bandeira segue a conta salva, mesmo salvando pela tela Conta
        if (_tab != "agora" || _wattsView is null) return;
        var state = _lastStatePlugId == SelectedPlug?.Id ? _lastState : null;
        if (state is null)
        {
            _wattsView.Text = "—";
            _gaugeView?.SetWatts(null);
            _wattsSubView!.Text = _lastError is null ? "Procurando a tomada…" : "Sem contato com a tomada";
            _voltView!.Text = "—";
            _ampView!.Text = "—";
            _powerTitleView!.Text = "Tomada";
            _powerSwitch?.SetState(null, enabled: false);
        }
        else
        {
            _wattsView.Text = state.Watts is { } w ? w.ToString("N0", PtBr) : "—";
            _gaugeView?.SetWatts(state.Watts);
            _wattsSubView!.Text = state.Watts is { } watts && RateRsKwh > 0
                ? "≈ R$ " + (watts / 1000.0 * RateRsKwh).ToString("N2", PtBr) + " por hora nesse ritmo"
                : state.IsOn switch
                {
                    true => "Tomada ligada",
                    false => "Tomada desligada",
                    null => "Estado liga/desliga indisponível neste protocolo",
                };
            _voltView!.Text = state.VoltageVolts is { } v ? v.ToString("N0", PtBr) + " V" : "—";
            _ampView!.Text = state.CurrentAmps is { } a ? a.ToString("N2", PtBr) + " A" : "—";
            _powerTitleView!.Text = state.IsOn switch
            {
                true => "Tomada ligada",
                false => "Tomada desligada",
                null => "Tomada",
            };
            _powerSubView!.Text = state.IsOn is null
                ? "Estado liga/desliga indisponível neste protocolo"
                : (SelectedPlug?.Name ?? "") + " · " + (SelectedPlug?.Host ?? "");
            _powerSwitch?.SetState(state.IsOn, enabled: state.IsOn is not null && !_busy);
        }
        _sparkView?.SetValues(_wattsHistory.ToArray());
        _updatedView!.Text = _lastUpdateAt is { } at
            ? "Atualizado às " + at.ToString("HH:mm:ss", PtBr)
            : "";
        _rateView!.Text = RateRsKwh > 0 ? "R$ " + RateRsKwh.ToString("N2", PtBr) : "—";

        var historyMine = _historyPlugId == SelectedPlug?.Id;
        var todayKwh = state?.TodayKwh ?? (historyMine ? TodayKwhFromHistory() : null);
        _todayView!.Text = todayKwh is { } t ? t.ToString("N2", PtBr) : "—";
        _todayMoneyView!.Text = todayKwh is { } tm ? Money(tm) : "";
        var monthKwh = state?.MonthKwh ?? (historyMine ? MonthKwhFromHistory() : null);
        _monthView!.Text = monthKwh is { } m ? m.ToString("N1", PtBr) : "—";
        _monthMoneyView!.Text = monthKwh is { } mm ? Money(mm) : "";
        var projected = monthKwh is { } mk
            ? HistorySeries.ProjectMonthKwh(mk, DateTimeOffset.Now) : null;
        _projectionView!.Text = projected is { } p ? "≈ " + p.ToString("N0", PtBr) + " kWh" : "—";
        _projectionMoneyView!.Text = projected is { } pm ? Money(pm) : "";
        _errorView!.Text = _lastError is null ? "" : HumanError(_lastError);
        _errorView.Visibility = _lastError is null ? ViewStates.Gone : ViewStates.Visible;
    }

    private double? TodayKwhFromHistory()
    {
        if (_hourlyWh is null) return null;
        var today = DateTimeOffset.Now.Date;
        double sum = 0;
        var found = false;
        for (var i = 0; i < _hourlyWh.Length; i++)
            if (_hourlyStart.AddHours(i).Date == today) { sum += _hourlyWh[i]; found = true; }
        return found ? sum / 1000.0 : null;
    }

    private double? MonthKwhFromHistory() =>
        _dailyWh is null ? null : _dailyWh.Sum() / 1000.0;

    private async Task RefreshStateAsync(bool manual = true)
    {
        if (_busy) return;
        if (!manual && _authBlocked) return; // só o toque manual retenta login recusado
        if (manual) { _authBlocked = false; _nextPollUtc = DateTime.MinValue; }
        _busy = true;
        var generation = _generation;
        try
        {
            var plug = SelectedPlug;
            if (plug is null) return;
            if (plug.IsDemo)
            {
                var now = DateTimeOffset.Now;
                var isOn = _storage.DemoOn;
                _lastState = new TapoClientPowerSource.TapoState(
                    DemoPlug.WattsNow(now, isOn), DemoPlug.VoltageNow(now),
                    DemoPlug.CurrentNow(now, isOn), isOn,
                    DemoPlug.TodayKwh(now), DemoPlug.MonthKwh(now));
                _lastStatePlugId = plug.Id;
                _lastError = null;
                _pollFailures = 0;
                _authBlocked = false;
                _lastUpdateAt = DateTime.Now;
                if (_lastState.Watts is { } demoWatts)
                {
                    _wattsHistory.Add(demoWatts);
                    if (_wattsHistory.Count > 40) _wattsHistory.RemoveAt(0);
                }
                if (NeedsHistory(plug)) _ = RefreshHistoryAsync();
                return;
            }
            var source = SourceFor(plug);
            if (source is null)
            {
                _lastError = "A senha desta tomada não está mais guardada neste celular. Edite a tomada e digite a senha de novo.";
                _authBlocked = true; // sem senha, polling só repetiria o mesmo aviso
                return;
            }
            // 35s: biblioteca pode gastar 10s (TPAP) + 10s (descoberta) e ainda sobra
            // tempo para o protocolo interno — com 20s o fallback era inalcançável.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var state = await source.ReadStateAsync(cts.Token);
            if (generation != _generation) return; // trocou de tomada no meio: descarta
            _lastState = state;
            _lastStatePlugId = state is null ? null : plug.Id;
            _lastError = state is null ? source.LastError : null;
            if (state is not null)
            {
                _pollFailures = 0;
                _authBlocked = false;
                _lastUpdateAt = DateTime.Now;
                if (state.Watts is { } wattsNow)
                {
                    _wattsHistory.Add(wattsNow);
                    if (_wattsHistory.Count > 40) _wattsHistory.RemoveAt(0);
                }
                if (NeedsHistory(plug)) _ = RefreshHistoryAsync();
            }
            else RegisterPollFailure(source.LastError);
        }
        catch (System.OperationCanceledException)
        {
            if (generation != _generation) return;
            _lastError = "timeout";
            RegisterPollFailure(null);
        }
        catch (Exception ex)
        {
            if (generation != _generation) return;
            _lastError = ex.Message;
            RegisterPollFailure(ex.Message);
        }
        finally
        {
            _busy = false;
            RunOnUiThread(UpdateNowViews);
        }
    }

    /// <summary>Espaça o polling após falha (3s → 6 → 12 → 24 → 48 → 60s) e para de vez
    /// quando a tomada recusa a senha: login repetido a cada 3s pode travar a conta (2203).
    /// Toque em Atualizar tenta de novo na hora; trocar de aba, não.</summary>
    private void RegisterPollFailure(string? error)
    {
        if (IsAuthError(error)) { _authBlocked = true; return; }
        _pollFailures++;
        var delaySeconds = Math.Min(60, 3 << Math.Min(_pollFailures - 1, 5));
        _nextPollUtc = DateTime.UtcNow.AddSeconds(delaySeconds);
    }

    /// <summary>Mesmo freio para o histórico: antes, histórico que falhava era repedido a
    /// cada polling de 3s (login novo a cada vez, risco de travar a conta — 2203).</summary>
    private void RegisterHistoryFailure(string? error)
    {
        _historyError = error;
        if (IsAuthError(error)) { _authBlocked = true; return; }
        _historyFailures++;
        var delaySeconds = Math.Min(300, 15 << Math.Min(_historyFailures - 1, 5));
        _nextHistoryUtc = DateTime.UtcNow.AddSeconds(delaySeconds);
    }

    private void StartPolling()
    {
        if (_polling) return;
        _polling = true;
        _pollHandler.PostDelayed(PollTick, 3000);
    }

    private void StopPolling()
    {
        _polling = false;
        _pollHandler.RemoveCallbacksAndMessages(null);
    }

    private void PollTick()
    {
        if (!_polling) return;
        if (_tab == "agora" && !_authBlocked && DateTime.UtcNow >= _nextPollUtc)
            _ = RefreshStateAsync(manual: false);
        _pollHandler.PostDelayed(PollTick, 3000);
    }

    private void OnPowerButton()
    {
        var plug = SelectedPlug;
        if (_busy) { Toast("Aguarde a leitura atual terminar…"); return; }
        if (plug is null || _lastStatePlugId != plug.Id
            || _lastState?.IsOn is not { } isOn) return;
        if (!isOn)
        {
            _ = SetPowerAsync(plug, on: true);
            return;
        }
        // Desligar pede confirmação: toque acidental não pode desligar PC/ventilador.
        ShowStyled(new AlertDialog.Builder(this)!
            .SetTitle("Desligar " + plug.Name + "?")!
            .SetMessage("O aparelho ligado nesta tomada vai desligar na hora.")!
            .SetNegativeButton("Cancelar", (_, _) => { })!
            .SetPositiveButton("Desligar", (_, _) => _ = SetPowerAsync(plug, on: false))!);
    }

    private async Task SetPowerAsync(PlugEntry plug, bool on)
    {
        if (plug.IsDemo)
        {
            _storage.DemoOn = on;
            if (!on) _wattsHistory.Clear();
            await RefreshStateAsync();
            return;
        }
        var source = SourceFor(plug);
        if (source is null || _busy) return;
        var generation = _generation;
        _busy = true;
        RunOnUiThread(UpdateNowViews);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var confirmed = await source.SetPowerAsync(on, cts.Token);
            if (generation != _generation) { _busy = false; return; }
            if (!confirmed)
                RunOnUiThread(() => Alert("Não confirmou",
                    "A tomada não confirmou o novo estado. " + HumanError(source.LastError)));
            _busy = false;
            await RefreshStateAsync();
        }
        catch (Exception ex)
        {
            _busy = false;
            if (generation != _generation) return;
            RunOnUiThread(() => Alert("Não consegui", HumanError(ex.Message)));
            await RefreshStateAsync(manual: false); // relê: pode ter desligado sem confirmar
        }
    }

    // ---------- tela Histórico ----------

    private void BuildHistoryTab()
    {
        var page = Page();
        var plug = SelectedPlug;
        if (plug is null)
        {
            EmptyState(page, "Nenhuma tomada cadastrada ainda.",
                "O histórico fica guardado na própria tomada; cadastre ela para ver aqui.",
                "Cadastrar tomada", () => { ShowTab("tomadas"); ShowPlugForm(null); },
                "Adicionar tomada de demonstração", AddDemoPlug);
            return;
        }

        ScreenTitle(page, "Histórico",
            "Histórico de " + plug.Name + ", puxado da memória da tomada ao abrir/atualizar. Nada roda em segundo plano.");

        // controle segmentado do protótipo
        var seg = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        seg.Background = Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_card), 14,
            Ui.Col(this, Resource.Color.pm_line));
        seg.SetPadding(Dp(4), Dp(4), Dp(4), Dp(4));
        Button SegButton(string text, bool active, Action onClick)
        {
            var button = new Button(this) { Text = text, TextSize = 14 };
            button.SetAllCaps(false);
            button.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Bold), TypefaceStyle.Bold);
            button.SetTextColor(Ui.Col(this,
                active ? Resource.Color.pm_on_amber : Resource.Color.pm_muted));
            button.Background = active
                ? Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_amber), 10)
                : null;
            button.SetPadding(Dp(8), Dp(8), Dp(8), Dp(8));
            button.StateListAnimator = null;
            Ui.AddRipple(this, button, 10, dark: active);
            button.Click += (_, _) => onClick();
            return button;
        }
        seg.AddView(SegButton("Por hora (24 h)", !_historyByDay,
            () => { _historyByDay = false; BuildHistoryTab(); }),
            new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        seg.AddView(SegButton("Por dia (mês)", _historyByDay,
            () => { _historyByDay = true; BuildHistoryTab(); }),
            new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        var segLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        segLp.SetMargins(0, Dp(12), 0, 0);
        page.AddView(seg, segLp);

        var chartCard = Card(page, radiusDp: 22, paddingDp: 16);
        var chartHead = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        chartHead.SetGravity(GravityFlags.Bottom);
        var headTexts = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var totalView = Ui.Label(this, "—", 24, mono: true);
        headTexts.AddView(totalView);
        var summary = Ui.Label(this, _hourlyWh is null ? "Buscando o histórico na tomada…" : "",
            12.5f, bold: true, colorResource: Resource.Color.pm_muted);
        var summaryLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        summaryLp.SetMargins(0, Dp(2), 0, 0);
        headTexts.AddView(summary, summaryLp);
        chartHead.AddView(headTexts, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        var moneyView = Ui.Label(this, "", 15, bold: true,
            colorResource: Resource.Color.pm_teal, mono: true);
        chartHead.AddView(moneyView);
        chartCard.AddView(chartHead);

        var chart = new ChartView(this);
        if (_historyByDay)
        {
            if (_dailyWh is not null && _historyPlugId == plug.Id)
            {
                var values = _dailyWh.Select(wh => wh / 1000.0).ToArray();
                var labels = values.Select((_, i) => (i + 1) % 5 == 1 || i == values.Length - 1
                    ? (i + 1).ToString(PtBr) : "").ToArray();
                chart.SetData(values, labels);
                totalView.Text = values.Sum().ToString("N2", PtBr) + " kWh";
                summary.Text = "Mês até agora";
                moneyView.Text = Money(values.Sum());
            }
        }
        else if (_hourlyWh is not null && _historyPlugId == plug.Id
            && HistoryWindow.Last24(_hourlyWh, _hourlyStart, DateTimeOffset.Now) is { } window)
        {
            var (last24, start) = window;
            var values = last24.Select(wh => wh / 1000.0).ToArray();
            var labels = values.Select((_, i) => i % 6 == 0
                ? start.AddHours(i).Hour.ToString("00", PtBr) + "h" : "").ToArray();
            chart.SetData(values, labels);
            totalView.Text = values.Sum().ToString("N2", PtBr) + " kWh";
            summary.Text = "Últimas 24 horas";
            moneyView.Text = Money(values.Sum());
        }
        var chartLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        chartLp.SetMargins(0, Dp(10), 0, 0);
        chartCard.AddView(chart, chartLp);
        if (_historyError is not null && _hourlyWh is null)
        {
            var error = Ui.Label(this, HumanError(_historyError), 13.5f, bold: true,
                colorResource: Resource.Color.pm_red);
            error.SetLineSpacing(0, 1.45f);
            var errorLp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
            errorLp.SetMargins(0, Dp(8), 0, 0);
            chartCard.AddView(error, errorLp);
        }

        var note = Ui.NoteCard(this, Resource.Drawable.ic_info,
            "A Tapo guarda 7 dias hora a hora e até 3 meses por dia. Ficou uma semana sem abrir o app? Ele recupera tudo ao conectar.");
        var noteLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        noteLp.SetMargins(0, Dp(12), 0, 0);
        page.AddView(note, noteLp);

        var refresh = Ui.SecondaryButton(this, "Atualizar histórico");
        refresh.Click += async (_, _) => await RefreshHistoryAsync(rebuild: true, force: true);
        var refreshLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        refreshLp.SetMargins(0, Dp(12), 0, 0);
        page.AddView(refresh, refreshLp);
    }

    private async Task RefreshHistoryAsync(bool rebuild = false, bool force = false)
    {
        if (_historyBusy) return; // polling e botão juntos não disparam duas leituras
        if (!force && (_authBlocked || DateTime.UtcNow < _nextHistoryUtc)) return;
        if (force) { _authBlocked = false; _nextHistoryUtc = DateTime.MinValue; }
        _historyBusy = true;
        var generation = _generation;
        try
        {
            var plug = SelectedPlug;
            if (plug is null) return;
            if (plug.IsDemo)
            {
                var demoNow = DateTimeOffset.Now;
                var demoToday = new DateTimeOffset(demoNow.Date, demoNow.Offset);
                _hourlyStart = demoToday.AddDays(-6);
                _hourlyWh = DemoPlug.HourlyWh(_hourlyStart, 7 * 24, demoNow);
                _dailyWh = DemoPlug.DailyWh(demoNow);
                _historyPlugId = plug.Id;
                _historyForDate = demoNow.Date;
                _historyError = null;
                return;
            }
            var source = SourceFor(plug);
            if (source is null)
            {
                RegisterHistoryFailure("A senha desta tomada não está mais guardada neste celular.");
                _authBlocked = true;
                return;
            }
            var now = DateTimeOffset.Now;
            var today = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, now.Offset);
            var hourlyStart = today.AddDays(-6);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));

            var hourlyJson = await source.QueryAsync("get_energy_data",
                HistorySeries.Parameters(hourlyStart, today.AddDays(1), 60), cts.Token);
            if (generation != _generation) return;
            var hourly = HistorySeries.Parse(hourlyJson, hourlyStart.ToUnixTimeSeconds(), 60, out var hourlyProblem,
                minValues: 7 * 24, maxValues: 7 * 24, now: now);
            if (hourly is not null)
            {
                _hourlyWh = hourly;
                _hourlyStart = hourlyStart;
                _historyPlugId = plug.Id;
                _historyForDate = now.Date;
            }

            var quarterStart = new DateTimeOffset(now.Year, (now.Month - 1) / 3 * 3 + 1, 1, 0, 0, 0, now.Offset);
            var dailyJson = await source.QueryAsync("get_energy_data",
                HistorySeries.Parameters(quarterStart, quarterStart.AddMonths(3), 1440), cts.Token);
            if (generation != _generation) return;
            var quarterDays = (quarterStart.AddMonths(3).Date - quarterStart.Date).Days;
            var daily = HistorySeries.Parse(dailyJson, quarterStart.ToUnixTimeSeconds(), 1440, out var dailyProblem,
                minValues: 1, maxValues: quarterDays, now: now);
            string? problem = hourlyProblem;
            if (daily is not null)
            {
                var monthStartIndex = (int)(new DateTime(now.Year, now.Month, 1) - quarterStart.Date).TotalDays;
                var monthSlice = daily.Skip(monthStartIndex).Take(now.Day).ToArray();
                // série diária curta demais para cobrir o mês: alinhar por suposição subcontava
                if (monthSlice.Length == now.Day) _dailyWh = monthSlice;
                else problem ??= "a tomada devolveu dias de menos para fechar o mês";
            }
            else problem ??= dailyProblem;

            if (problem is null)
            {
                _historyError = null;
                _historyFailures = 0;
                _nextHistoryUtc = DateTime.MinValue;
            }
            else RegisterHistoryFailure(problem);
        }
        catch (Exception ex)
        {
            if (generation != _generation) return;
            RegisterHistoryFailure(ex.Message);
        }
        finally
        {
            _historyBusy = false;
            RunOnUiThread(() =>
            {
                if (_tab == "historico") BuildHistoryTab();
                UpdateNowViews();
            });
        }
    }

    // ---------- tela Conta ----------

    /// <summary>Campo do protótipo: rótulo em caixa alta, caixa card2 arredondada,
    /// borda âmbar quando focado. Sem a linha de baixo do Android antigo.</summary>
    private EditText Field(LinearLayout page, string label, string value, bool number = false, bool password = false, bool email = false)
    {
        var labelView = Ui.Label(this, label.ToUpperInvariant(), 12, bold: true,
            colorResource: Resource.Color.pm_muted, letterSpacing: 0.05f);
        var labelLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        labelLp.SetMargins(0, Dp(12), 0, Dp(6));
        page.AddView(labelView, labelLp);
        var field = new EditText(this) { Text = value, TextSize = 15 };
        field.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Bold), TypefaceStyle.Bold);
        field.SetTextColor(Ui.Col(this, Resource.Color.pm_text));
        field.SetHintTextColor(Ui.Col(this, Resource.Color.pm_faint));
        field.Background = Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_card2), 12,
            Ui.Col(this, Resource.Color.pm_line));
        field.SetPadding(Dp(12), Dp(11), Dp(12), Dp(11));
        field.FocusChange += (_, e) =>
            field.Background = Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_card2), 12,
                Ui.Col(this, e.HasFocus ? Resource.Color.pm_amber : Resource.Color.pm_line),
                e.HasFocus ? 1.5f : 1f);
        field.InputType = password
            ? InputTypes.ClassText | InputTypes.TextVariationPassword
            : email ? InputTypes.ClassText | InputTypes.TextVariationEmailAddress
            : number ? InputTypes.ClassNumber | InputTypes.NumberFlagDecimal
            : InputTypes.ClassText;
        page.AddView(field, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        return field;
    }

    /// <summary>Spinner com a mesma caixa dos campos (fundo card2, raio 12, texto do tema).</summary>
    private Spinner StyledSpinner(string[] labels)
    {
        var spinner = new Spinner(this);
        spinner.Adapter = new StyledSpinnerAdapter(this, labels);
        spinner.Background = Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_card2), 12,
            Ui.Col(this, Resource.Color.pm_line));
        spinner.SetPadding(Dp(12), Dp(4), Dp(12), Dp(4));
        return spinner;
    }

    private sealed class StyledSpinnerAdapter : ArrayAdapter<string>
    {
        private readonly Context _context;
        public StyledSpinnerAdapter(Context context, string[] items) : base(context, 0, items) =>
            _context = context;

        private TextView Row(string? text, bool dropdown)
        {
            var view = Ui.Label(_context, text ?? "", 15, bold: true);
            view.SetPadding(Ui.Dp(_context, dropdown ? 16 : 0), Ui.Dp(_context, dropdown ? 14 : 8),
                Ui.Dp(_context, 8), Ui.Dp(_context, dropdown ? 14 : 8));
            if (dropdown)
                view.SetBackgroundColor(Ui.Col(_context, Resource.Color.pm_card));
            return view;
        }

        public override View GetView(int position, View? convertView, ViewGroup? parent) =>
            Row(GetItem(position), dropdown: false);

        public override View GetDropDownView(int position, View? convertView, ViewGroup? parent) =>
            Row(GetItem(position), dropdown: true);
    }

    // A leitura em si mora no Mini.Core (NumberParsing) para ter teste executável:
    // "0.85" colado tem que valer 0,85 — a versão antiga lia 85.
    private static double ParseNumber(string text) => NumberParsing.ParsePtBr(text);

    private static string Num(double value, int decimals = 4) =>
        value == 0 ? "" : value.ToString("N" + decimals, PtBr);

    private void BuildBillTab()
    {
        var page = Page();
        ScreenTitle(page, "Conta de luz",
            "Importe o PDF da conta ou digite os valores. É isso que transforma kWh em R$.");

        // cartão de importação tracejado do protótipo
        var importCard = new LinearLayout(this) { Orientation = Orientation.Vertical };
        importCard.SetGravity(GravityFlags.CenterHorizontal);
        var importBg = Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_amber_soft), 22,
            Ui.Col(this, Resource.Color.pm_amber), 1.5f);
        importBg.SetStroke(Dp(2), Ui.Col(this, Resource.Color.pm_amber), Dp(7), Dp(5));
        importCard.Background = importBg;
        importCard.SetPadding(Dp(18), Dp(20), Dp(18), Dp(20));
        var importTile = Ui.IconTile(this, Resource.Drawable.ic_file_upload, 52, 16,
            Ui.Col(this, Resource.Color.pm_card), Ui.Col(this, Resource.Color.pm_amber), 26);
        var tileLp = new LinearLayout.LayoutParams(Dp(52), Dp(52));
        tileLp.Gravity = GravityFlags.CenterHorizontal;
        tileLp.SetMargins(0, 0, 0, Dp(10));
        importCard.AddView(importTile, tileLp);
        var importTitle = Ui.Label(this, "Importar PDF da conta", 16, bold: true);
        importTitle.Gravity = GravityFlags.Center;
        importCard.AddView(importTitle);
        var importText = Ui.Label(this,
            "Mesmo importador do PowerMonitor do PC: reconhece a distribuidora e preenche tarifa, bandeira e impostos sozinho.",
            13.5f, bold: true, colorResource: Resource.Color.pm_muted);
        importText.Gravity = GravityFlags.Center;
        importText.SetLineSpacing(0, 1.45f);
        var importTextLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        importTextLp.SetMargins(0, Dp(6), 0, Dp(14));
        importCard.AddView(importText, importTextLp);
        var import = Ui.PrimaryButton(this, "Importar PDF da conta");
        import.Click += (_, _) =>
        {
            var intent = new Intent(Intent.ActionOpenDocument);
            intent.SetType("application/pdf");
            intent.AddCategory(Intent.CategoryOpenable);
            StartActivityForResult(intent, PdfRequestCode);
        };
        importCard.AddView(import, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        var importCardLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        importCardLp.SetMargins(0, Dp(12), 0, 0);
        page.AddView(importCard, importCardLp);

        var card = Card(page, radiusDp: 22, paddingDp: 16);
        card.AddView(Ui.Label(this, "Tarifa atual", 16, bold: true));
        var cardSub = Ui.Label(this, "Confira os valores e toque em Salvar conta.",
            13, bold: true, colorResource: Resource.Color.pm_muted);
        var cardSubLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        cardSubLp.SetMargins(0, Dp(4), 0, 0);
        card.AddView(cardSub, cardSubLp);
        var shown = _billDraft ?? _billing;
        var distributor = Field(card, "Distribuidora", shown.Distributor);
        var tariff = Field(card, "Tarifa sem tributos (R$/kWh, TUSD + TE)", Num(shown.TariffRsKwh, 6), number: true);
        var flagLabel = Ui.Label(this, "BANDEIRA TARIFÁRIA", 12, bold: true,
            colorResource: Resource.Color.pm_muted, letterSpacing: 0.05f);
        var flagLabelLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        flagLabelLp.SetMargins(0, Dp(12), 0, Dp(6));
        card.AddView(flagLabel, flagLabelLp);
        var flagLabels = new[] { "Verde", "Amarela", "Vermelha patamar 1", "Vermelha patamar 2" };
        var flagIds = new[] { "green", "yellow", "red1", "red2" };
        var flag = StyledSpinner(flagLabels);
        flag.SetSelection(Math.Max(0, Array.IndexOf(flagIds, shown.Flag)));
        card.AddView(flag, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        var taxRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var icmsCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var icms = Field(icmsCol, "ICMS (%)", Num(shown.IcmsPercent, 2), number: true);
        taxRow.AddView(icmsCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        var pisCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var pisCofins = Field(pisCol, "PIS + COFINS (%)", Num(shown.PisCofinsPercent, 2), number: true);
        var pisLp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
        pisLp.SetMargins(Dp(12), 0, 0, 0);
        taxRow.AddView(pisCol, pisLp);
        card.AddView(taxRow);

        // custo final do kWh em cartão teal, como no protótipo
        var totalCard = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        totalCard.SetGravity(GravityFlags.CenterVertical);
        totalCard.Background = Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_teal_soft), 16,
            Ui.Col(this, Resource.Color.pm_teal));
        totalCard.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
        var totalTexts = new LinearLayout(this) { Orientation = Orientation.Vertical };
        totalTexts.AddView(Ui.Label(this, "Custo final do kWh", 14, bold: true));
        totalTexts.AddView(Ui.Label(this, "com bandeira e impostos", 12, bold: true,
            colorResource: Resource.Color.pm_muted));
        totalCard.AddView(totalTexts, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        var finalRate = Ui.Label(this, "", 21, bold: true,
            colorResource: Resource.Color.pm_teal, mono: true);
        totalCard.AddView(finalRate);
        var totalLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        totalLp.SetMargins(0, Dp(16), 0, 0);
        card.AddView(totalCard, totalLp);

        void Recalc()
        {
            var candidate = new BillingEntry(distributor.Text ?? "", ParseNumber(tariff.Text ?? ""),
                flagIds[flag.SelectedItemPosition], ParseNumber(icms.Text ?? ""), ParseNumber(pisCofins.Text ?? ""));
            var rate = new AppSettings
            {
                TariffRsKwh = candidate.TariffRsKwh,
                IcmsPercent = candidate.IcmsPercent,
                PisCofinsPercent = candidate.PisCofinsPercent,
                ActiveFlag = candidate.Flag switch { "yellow" => "yellow", "red1" or "red2" => "red", _ => "green" },
                RedFlagLevel = candidate.Flag == "red2" ? 2 : 1,
            }.EffectiveRateRsKwh;
            var plausible = BillingValidation.Validate(candidate.TariffRsKwh,
                candidate.IcmsPercent, candidate.PisCofinsPercent) is null;
            finalRate.Text = plausible && rate > 0
                ? "R$ " + rate.ToString("N4", PtBr)
                : "R$ —";
        }
        foreach (var field in new[] { tariff, icms, pisCofins })
            field.TextChanged += (_, _) => Recalc();
        flag.ItemSelected += (_, _) => Recalc();
        Recalc();

        var save = Ui.PrimaryButton(this, "Salvar conta");
        save.Click += (_, _) =>
        {
            var candidate = new BillingEntry((distributor.Text ?? "").Trim(), ParseNumber(tariff.Text ?? ""),
                flagIds[flag.SelectedItemPosition], ParseNumber(icms.Text ?? ""), ParseNumber(pisCofins.Text ?? ""));
            if (BillingValidation.Validate(candidate.TariffRsKwh, candidate.IcmsPercent,
                    candidate.PisCofinsPercent) is { } problem)
            {
                Alert("Confira a conta", problem + " Não salvei — custo errado em silêncio é pior que nenhum custo.");
                return;
            }
            _billing = candidate;
            _billDraft = null;
            _storage.SaveBilling(_billing);
            Toast("Conta salva. Os valores em R$ já usam esta tarifa.");
            UpdateNowViews();
        };
        var saveLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        saveLp.SetMargins(0, Dp(12), 0, 0);
        page.AddView(save, saveLp);

        var note = Ui.NoteCard(this, Resource.Drawable.ic_lock,
            "O PDF é lido só no celular — nenhum dado da conta sai do aparelho.");
        var noteLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        noteLp.SetMargins(0, Dp(12), 0, 0);
        page.AddView(note, noteLp);

        // guarda referências para o retorno do seletor de PDF preencher os campos
        _billFields = (distributor, tariff, flag, flagIds, icms, pisCofins, Recalc);
    }

    private (EditText Distributor, EditText Tariff, Spinner Flag, string[] FlagIds, EditText Icms, EditText PisCofins, Action Recalc)? _billFields;

    protected override async void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != PdfRequestCode || resultCode != Result.Ok || data?.Data is null) return;
        try
        {
            byte[] pdfBytes;
            using (var stream = ContentResolver!.OpenInputStream(data.Data)
                ?? throw new InvalidOperationException("não consegui abrir o arquivo escolhido"))
            using (var memory = new MemoryStream())
            {
                // teto DURANTE a leitura: antes lia o arquivo inteiro para a memória e só
                // depois conferia os 20 MB (PDF gigante derrubava o app antes do aviso)
                var buffer = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(buffer)) > 0)
                {
                    if (memory.Length + read > 20 * 1024 * 1024)
                    {
                        Alert("PDF grande demais", "Este arquivo passa de 20 MB — conta de luz não é isso tudo. Confira se escolheu o PDF certo.");
                        return;
                    }
                    memory.Write(buffer, 0, read);
                }
                pdfBytes = memory.ToArray();
            }
            Toast("Lendo o PDF da conta…");
            // PdfPig + importador fora da thread da tela: PDF pesado travava o app (ANR).
            var parsed = await Task.Run(() => ParseBillPdf(pdfBytes));
            ApplyBillPdf(parsed);
        }
        catch (Exception ex)
        {
            Alert("Não consegui importar", ex.Message);
        }
    }

    private sealed record BillPdfParsed(string? Error, DistributorDetection? Detection, BillImportResult? Result);

    private static BillPdfParsed ParseBillPdf(byte[] pdfBytes)
    {
        if (!BillPdfReader.TryExtractText(pdfBytes, out var text, out var error))
            return new BillPdfParsed(error, null, null);
        var detection = DistributorRegistry.Detect(text);
        return new BillPdfParsed(null, detection,
            detection.Model is null ? null : detection.Model.Parse(text));
    }

    private void ApplyBillPdf(BillPdfParsed parsed)
    {
        if (parsed.Error is { } error)
        {
            Alert("Não consegui ler o PDF", error);
            return;
        }
        var detection = parsed.Detection!;
        if (detection.Model is null)
        {
            Alert("Distribuidora não reconhecida",
                (detection.Ambiguous
                    ? "O PDF parece ser de mais de uma distribuidora conhecida ("
                        + string.Join(", ", detection.Candidates.Select(c => c.DisplayName)) + "). "
                    : "Não reconheci a distribuidora neste PDF. ")
                + "Você pode digitar tarifa, bandeira e impostos na mão aqui na tela Conta — o cálculo é o mesmo.");
            return;
        }
        var result = parsed.Result!;
        // se o usuário trocou de aba enquanto o PDF lia, volta para a Conta e preenche
        // nos campos novos — antes retornava em silêncio e a leitura se perdia.
        if (_tab != "conta" || _billFields is null) ShowTab("conta");
        if (_billFields is not { } fields)
        {
            Alert("Conta lida: " + result.DistributorName,
                "Li o PDF, mas não consegui preencher a tela. Digite os valores na mão aqui na Conta.");
            return;
        }
        fields.Distributor.Text = result.DistributorName;
        if (result.TariffRsKwh is { } tariff && tariff is > 0 and <= 10) fields.Tariff.Text = Num(tariff, 6);
        if (result.IcmsPercent is { } icms && icms is >= 0 and <= 50) fields.Icms.Text = Num(icms, 2);
        if (result.PisCofinsPercent is { } pisCofins && pisCofins is >= 0 and <= 30) fields.PisCofins.Text = Num(pisCofins, 2);
        if (result.ActiveFlag is { } activeFlag)
        {
            var flagId = activeFlag == "red" ? (result.RedFlagLevel == 2 ? "red2" : "red1") : activeFlag;
            var index = Array.IndexOf(fields.FlagIds, flagId);
            if (index >= 0) fields.Flag.SetSelection(index);
        }
        fields.Recalc();
        var found = new List<string>();
        if (result.FoundTariff) found.Add("tarifa");
        if (result.FoundFlag) found.Add("bandeira");
        if (result.FoundIcms) found.Add("ICMS");
        if (result.FoundPisCofins) found.Add("PIS/COFINS");
        var missing = new List<string>();
        if (!result.FoundTariff) missing.Add("tarifa");
        if (!result.FoundFlag) missing.Add("bandeira");
        if (!result.FoundIcms) missing.Add("ICMS");
        if (!result.FoundPisCofins) missing.Add("PIS/COFINS");
        var notes = new List<string>();
        if (missing.Count > 0)
            notes.Add("ATENÇÃO: não li " + string.Join(", ", missing)
                + " neste PDF — o valor que já estava na tela foi mantido. Confira antes de salvar, senão o custo mistura conta nova com valor velho.");
        if (result.IsCombinedTariff)
            notes.Add("Nesta conta a tarifa vem combinada (TE+TUSD juntas) — preenchi o valor único.");
        if (!string.IsNullOrWhiteSpace(result.MixedFlagNote)) notes.Add(result.MixedFlagNote!);
        Alert("Conta lida: " + result.DistributorName,
            "Preenchi " + (found.Count > 0 ? string.Join(", ", found) : "nada além da distribuidora")
            + ". Confira os valores na tela e toque em Salvar conta."
            + (notes.Count > 0 ? "\n\n" + string.Join("\n", notes) : ""));
    }

    // ---------- tela Tomadas ----------

    private void BuildPlugsTab()
    {
        var page = Page();
        ScreenTitle(page, "Tomadas",
            "Tapo P110/P115 na rede Wi-Fi de casa. A senha fica cifrada no cofre do Android (Keystore).");

        if (_plugs.Count == 0)
        {
            EmptyState(page, "Nenhuma tomada cadastrada ainda.",
                "Cadastre a sua Tapo P110/P115 para ver o consumo direto do celular — o PC pode estar desligado.",
                "Adicionar tomada", () => ShowPlugForm(null),
                "Adicionar tomada de demonstração", AddDemoPlug);
            return;
        }

        foreach (var plug in _plugs)
        {
            var selected = SelectedPlug?.Id == plug.Id;
            var card = Card(page, radiusDp: 20, paddingDp: 16);
            var head = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            head.SetGravity(GravityFlags.CenterVertical);
            head.AddView(Ui.IconTile(this, Resource.Drawable.ic_tab_plug, 46, 15,
                Ui.Col(this, Resource.Color.pm_amber_soft), Ui.Col(this, Resource.Color.pm_amber), 23));
            var texts = new LinearLayout(this) { Orientation = Orientation.Vertical };
            texts.AddView(Ui.Label(this, plug.Name, 15.5f, bold: true));
            texts.AddView(Ui.Label(this, plug.IsDemo
                ? "Demonstração · dados simulados, sem rede"
                : "Tapo · " + plug.Host + "  ·  " + plug.Email,
                12.5f, bold: true, colorResource: Resource.Color.pm_muted));
            var textsLp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
            textsLp.SetMargins(Dp(13), 0, Dp(8), 0);
            head.AddView(texts, textsLp);
            if (plug.IsDemo)
            {
                var demoBadge = Ui.Label(this, "DEMONSTRAÇÃO", 10.5f, bold: true,
                    colorResource: Resource.Color.pm_amber, letterSpacing: 0.05f);
                demoBadge.Background = Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_amber_soft), 999);
                demoBadge.SetPadding(Dp(8), Dp(3), Dp(8), Dp(3));
                head.AddView(demoBadge);
            }
            else if (selected)
            {
                var badge = Ui.Label(this, "EM USO", 10.5f, bold: true,
                    colorResource: Resource.Color.pm_green, letterSpacing: 0.05f);
                badge.Background = Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_green_soft), 999);
                badge.SetPadding(Dp(8), Dp(3), Dp(8), Dp(3));
                head.AddView(badge);
            }
            card.AddView(head);

            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            var rowLp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            rowLp.SetMargins(0, Dp(14), 0, 0);
            var use = selected
                ? Ui.SecondaryButton(this, "Em uso")
                : Ui.PrimaryButton(this, "Usar");
            use.Enabled = !selected;
            if (selected) use.Alpha = 0.55f;
            use.Click += (_, _) => SelectPlug(plug);
            var edit = Ui.SecondaryButton(this, "Editar");
            edit.Click += (_, _) => ShowPlugForm(plug);
            if (plug.IsDemo) edit.Visibility = ViewStates.Gone;
            var delete = Ui.SecondaryButton(this, "Excluir",
                textColorResource: Resource.Color.pm_red);
            delete.Click += (_, _) => ShowStyled(new AlertDialog.Builder(this)!
                .SetTitle("Excluir " + plug.Name + "?")!
                .SetMessage(plug.IsDemo
                    ? "A tomada de demonstração sai deste celular. Dá para adicionar de novo quando quiser."
                    : "O cadastro e a senha guardada saem deste celular. A tomada continua funcionando no app Tapo.")!
                .SetNegativeButton("Cancelar", (_, _) => { })!
                .SetPositiveButton("Excluir", (_, _) =>
                {
                    var wasSelected = SelectedPlug?.Id == plug.Id;
                    _plugs.Remove(plug);
                    _storage.SavePlugs(_plugs);
                    _storage.DeletePassword(plug.Id);
                    if (wasSelected || _sourcePlugId == plug.Id)
                    {
                        // sem isto o dado da excluída aparecia como da próxima tomada
                        ResetPlugState();
                        _storage.SelectedPlugId = _plugs.FirstOrDefault()?.Id;
                    }
                    ShowTab("tomadas"); // atualiza também o selo de demonstração
                })!);
            var buttons = new[] { use, edit, delete };
            for (var i = 0; i < buttons.Length; i++)
            {
                var lp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
                if (i > 0) lp.SetMargins(Dp(8), 0, 0, 0);
                row.AddView(buttons[i], lp);
            }
            card.AddView(row, rowLp);
        }

        var add = Ui.PrimaryButton(this, "Adicionar tomada");
        add.Click += (_, _) => ShowPlugForm(null);
        var addLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        addLp.SetMargins(0, Dp(12), 0, 0);
        page.AddView(add, addLp);

        if (!_plugs.Any(p => p.IsDemo))
        {
            var addDemo = Ui.SecondaryButton(this, "Adicionar tomada de demonstração");
            addDemo.Click += (_, _) => AddDemoPlug();
            var addDemoLp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            addDemoLp.SetMargins(0, Dp(10), 0, 0);
            page.AddView(addDemo, addDemoLp);
        }

        var note = Ui.NoteCard(this, Resource.Drawable.ic_lock,
            "Cada tomada é lida direto pelo Wi-Fi de casa, sem passar pelo PC. Da rua não vê — esse é o preço de não ter nuvem.");
        var noteLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        noteLp.SetMargins(0, Dp(12), 0, 0);
        page.AddView(note, noteLp);
    }

    private void ShowPlugForm(PlugEntry? existing)
    {
        var form = new LinearLayout(this) { Orientation = Orientation.Vertical };
        form.SetPadding(Dp(22), Dp(4), Dp(22), Dp(8));
        var name = Field(form, "Nome (ex.: PC, Ventilador)", existing?.Name ?? "");
        var host = Field(form, "IP da tomada (ex.: 192.168.18.145)", existing?.Host ?? "");
        host.InputType = InputTypes.ClassText;
        var email = Field(form, "E-mail da conta TP-Link", existing?.Email ?? "", email: true);
        var password = Field(form, existing is null ? "Senha da conta TP-Link" : "Senha da conta TP-Link (em branco mantém a atual)",
            "", password: true);

        var scroll = new ScrollView(this);
        scroll.AddView(form);
        var dialog = new AlertDialog.Builder(this)!
            .SetTitle(existing is null ? "Nova tomada" : "Editar tomada")!
            .SetView(scroll)!
            .SetNegativeButton("Cancelar", (_, _) => { })!
            .SetPositiveButton("Salvar e testar", (EventHandler<DialogClickEventArgs>?)null!)!
            .Create()!;
        dialog.Window?.SetBackgroundDrawable(
            Ui.Rounded(this, Ui.Col(this, Resource.Color.pm_card), 24,
                Ui.Col(this, Resource.Color.pm_line)));
        dialog.Show();
        StyleDialogButtons(dialog);
        dialog.GetButton((int)DialogButtonType.Positive)!.Click += async (_, _) =>
        {
            var plugName = (name.Text ?? "").Trim();
            var plugHost = (host.Text ?? "").Trim();
            var plugEmail = (email.Text ?? "").Trim();
            var plugPassword = password.Text ?? "";
            if (plugPassword.Length == 0 && existing is not null)
                plugPassword = _storage.LoadPassword(existing.Id) ?? "";
            if (plugName.Length == 0 || plugHost.Length == 0 || plugEmail.Length == 0 || plugPassword.Length == 0)
            {
                Toast("Preencha nome, IP, e-mail e senha.");
                return;
            }
            if (PlugHost.ValidateLocal(plugHost) is { } hostProblem)
            {
                Alert("Endereço da tomada", hostProblem);
                return;
            }

            var button = dialog.GetButton((int)DialogButtonType.Positive)!;
            button.Enabled = false;
            button.Text = "Testando…";
            string? testError = null;
            var testSource = new TapoClientPowerSource(plugHost, plugEmail, plugPassword);
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                var state = await testSource.ReadStateAsync(cts.Token);
                if (state is null) testError = testSource.LastError;
            }
            catch (Exception ex) { testError = ex.Message; }
            finally { testSource.Dispose(); }

            void Save()
            {
                try
                {
                    var entry = existing is null
                        ? new PlugEntry(Guid.NewGuid().ToString("N"), plugName, plugHost, plugEmail)
                        : existing with { Name = plugName, Host = plugHost, Email = plugEmail };
                    if (existing is null) _plugs.Add(entry);
                    else
                    {
                        var index = _plugs.IndexOf(existing);
                        if (index >= 0) _plugs[index] = entry; else _plugs.Add(entry);
                    }
                    _storage.SavePlugs(_plugs);
                    var passwordSaved = _storage.SavePassword(entry.Id, plugPassword);
                    _storage.SelectedPlugId = entry.Id;
                    ResetPlugState();
                    dialog.Dismiss();
                    ShowTab("agora");
                    if (!passwordSaved)
                        Alert("Senha não guardada",
                            "O cofre de senhas do Android recusou guardar a senha desta tomada. "
                            + "O cadastro foi salvo, mas você vai precisar digitar a senha de novo em Tomadas > Editar. "
                            + "Se repetir, reinicie o celular e tente outra vez.");
                }
                catch (Exception ex)
                {
                    Alert("Não consegui salvar", "Algo falhou ao salvar a tomada: " + ex.Message);
                }
            }

            if (testError is null)
            {
                Save();
                Toast("Tomada respondeu. Cadastro salvo.");
            }
            else
            {
                button.Enabled = true;
                button.Text = "Salvar e testar";
                ShowStyled(new AlertDialog.Builder(this)!
                    .SetTitle("A tomada não respondeu ao teste")!
                    .SetMessage(HumanError(testError) + "\n\nSalvar mesmo assim? Dá para corrigir depois em Tomadas > Editar.")!
                    .SetNegativeButton("Corrigir", (_, _) => { })!
                    .SetPositiveButton("Salvar mesmo assim", (_, _) => Save())!);
            }
        };
    }
}

/// <summary>
/// Diagnóstico de abertura: qualquer exceção não tratada é gravada em arquivo na
/// pasta privada do app e mostrada, copiável, na próxima abertura. Na 0.1.0 o app "não
/// abria" sem deixar rastro nenhum no celular — agora deixa. Não muda o caminho feliz:
/// só registra e deixa o Android encerrar como antes.
/// </summary>
internal static class CrashLog
{
    private static bool _installed;

    private static string PathFor(Context context) =>
        System.IO.Path.Combine(context.FilesDir!.AbsolutePath, "ultimo-erro.txt");

    public static void Install(Context context)
    {
        if (_installed) return;
        _installed = true;
        var appContext = context.ApplicationContext!;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Record(appContext, "exceção não tratada", e.ExceptionObject as Exception);
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
            Record(appContext, "tarefa em segundo plano", e.Exception);
        global::Android.Runtime.AndroidEnvironment.UnhandledExceptionRaiser += (_, e) =>
            Record(appContext, "exceção não tratada (Android)", e.Exception);
    }

    public static void Record(Context context, string where, Exception? ex)
    {
        try
        {
            string version;
            try { version = context.PackageManager?.GetPackageInfo(context.PackageName!, 0)?.VersionName ?? "?"; }
            catch { version = "?"; }
            var text = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                + " [" + where + "] PowerMonitor Mini " + version + "\n"
                + (ex?.ToString() ?? "(sem detalhe)") + "\n\n";
            var path = PathFor(context);
            // teto simples: erro repetido não vira arquivo gigante
            if (File.Exists(path) && new FileInfo(path).Length > 64 * 1024) File.Delete(path);
            File.AppendAllText(path, text);
        }
        catch { /* diagnóstico nunca pode derrubar o app */ }
    }

    public static string? ReadAndClear(Context context)
    {
        try
        {
            var path = PathFor(context);
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path).Trim();
            File.Delete(path);
            return text.Length > 0 ? text : null;
        }
        catch { return null; }
    }
}

/// <summary>
/// Edge-to-edge (targetSdk 36): empurra o conteúdo para dentro das barras do sistema
/// (status, gestos, recorte da câmera) em vez de desenhar atrás delas.
/// </summary>
internal sealed class InsetsPadding : Java.Lang.Object, View.IOnApplyWindowInsetsListener
{
    public WindowInsets OnApplyWindowInsets(View view, WindowInsets insets)
    {
        if (view is not null && insets is not null) // defensivo: binding pode passar null
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
            {
                var bars = insets.GetInsets(
                    WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
                view.SetPadding(bars.Left, bars.Top, bars.Right, bars.Bottom);
            }
            else // Android 8-10 (minSdk 26): propriedades antigas, mesmo efeito
            {
                view.SetPadding(insets.SystemWindowInsetLeft, insets.SystemWindowInsetTop,
                    insets.SystemWindowInsetRight, insets.SystemWindowInsetBottom);
            }
        }
        return insets!;
    }
}

internal static class ViewExtensions
{
    public static T Also<T>(this T view, Action<T> action) where T : View
    {
        action(view);
        return view;
    }
}
