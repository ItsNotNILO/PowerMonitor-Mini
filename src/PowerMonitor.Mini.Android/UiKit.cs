using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;

namespace PowerMonitor.Mini.Android;

/// <summary>
/// Camada visual do Mini, fiel ao protótipo aprovado: cartões arredondados com
/// borda fina, âmbar #FFB224/#D98A00 como destaque, teal para dinheiro, navegação
/// inferior com ícones. Sem AndroidX/Material: GradientDrawable + views desenhadas,
/// para não arriscar pacote novo num app que já funciona.
/// </summary>
internal static class Ui
{
    public static int Dp(Context context, float value) =>
        (int)(value * context.Resources!.DisplayMetrics!.Density);

    public static Color Col(Context context, int resource) => new(context.GetColor(resource));

    /// <summary>Retângulo arredondado com fundo, borda opcional e raio em dp.</summary>
    public static GradientDrawable Rounded(Context context, Color fill, float radiusDp,
        Color? stroke = null, float strokeDp = 1f)
    {
        var drawable = new GradientDrawable();
        drawable.SetShape(ShapeType.Rectangle);
        drawable.SetColor(fill);
        drawable.SetCornerRadius(Dp(context, radiusDp));
        if (stroke is { } color) drawable.SetStroke(Dp(context, strokeDp), color);
        return drawable;
    }

    /// <summary>Gradiente âmbar do protótipo (botão primário, logo): #FFC44D → #F59E0B.</summary>
    public static GradientDrawable AmberGradient(Context context, float radiusDp)
    {
        var drawable = new GradientDrawable(GradientDrawable.Orientation.TlBr,
            new[] { Color.ParseColor("#FFC44D").ToArgb(), Color.ParseColor("#F59E0B").ToArgb() });
        drawable.SetShape(ShapeType.Rectangle);
        drawable.SetCornerRadius(Dp(context, radiusDp));
        return drawable;
    }

    /// <summary>Ripple de toque recortado no mesmo raio do fundo (API 23+, minSdk é 26).</summary>
    public static void AddRipple(Context context, View view, float radiusDp, bool dark = false)
    {
        var mask = Rounded(context, Color.White, radiusDp);
        var rippleColor = dark ? Color.Argb(46, 35, 22, 0) : Color.Argb(36, 128, 128, 128);
        view.Foreground = new RippleDrawable(
            global::Android.Content.Res.ColorStateList.ValueOf(rippleColor), null, mask);
    }

    public static TextView Label(Context context, string text, float sizeSp = 15,
        bool bold = false, int colorResource = Resource.Color.pm_text,
        bool mono = false, float letterSpacing = 0f)
    {
        var view = new TextView(context) { Text = text, TextSize = sizeSp };
        view.SetTextColor(Col(context, colorResource));
        if (mono) view.SetTypeface(Typeface.Monospace, bold ? TypefaceStyle.Bold : TypefaceStyle.Normal);
        else if (bold) view.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Bold), TypefaceStyle.Bold);
        if (letterSpacing != 0f) view.LetterSpacing = letterSpacing;
        return view;
    }

    /// <summary>Rótulo pequeno em caixa alta do protótipo (HOJE, POTÊNCIA AGORA…).</summary>
    public static TextView Kicker(Context context, string text, int colorResource = Resource.Color.pm_muted) =>
        Label(context, text.ToUpperInvariant(), 11.5f, bold: true,
            colorResource: colorResource, letterSpacing: 0.07f);

    /// <summary>Botão primário âmbar do protótipo: gradiente, raio 14, texto escuro, sem caixa alta.</summary>
    public static Button PrimaryButton(Context context, string text)
    {
        var button = new Button(context) { Text = text, TextSize = 15 };
        button.SetAllCaps(false);
        button.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Bold), TypefaceStyle.Bold);
        button.SetTextColor(Col(context, Resource.Color.pm_on_amber));
        button.Background = AmberGradient(context, 14);
        button.SetPadding(Dp(context, 16), Dp(context, 13), Dp(context, 16), Dp(context, 13));
        button.StateListAnimator = null; // sem a sombra/elevacão padrão do Material
        AddRipple(context, button, 14, dark: true);
        return button;
    }

    /// <summary>Botão secundário: fundo card2, borda fina, raio 14 (ou pílula com radius 999).</summary>
    public static Button SecondaryButton(Context context, string text, float radiusDp = 14,
        int textColorResource = Resource.Color.pm_text, float sizeSp = 14)
    {
        var button = new Button(context) { Text = text, TextSize = sizeSp };
        button.SetAllCaps(false);
        button.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Bold), TypefaceStyle.Bold);
        button.SetTextColor(Col(context, textColorResource));
        button.Background = Rounded(context, Col(context, Resource.Color.pm_card2), radiusDp,
            Col(context, Resource.Color.pm_line));
        button.SetPadding(Dp(context, 14), Dp(context, 10), Dp(context, 14), Dp(context, 10));
        button.StateListAnimator = null;
        AddRipple(context, button, radiusDp);
        return button;
    }

    /// <summary>Cartão do protótipo: fundo card, borda line 1dp, cantos arredondados.</summary>
    public static LinearLayout Card(Context context, float radiusDp = 20,
        int paddingDp = 16, Color? fill = null)
    {
        var card = new LinearLayout(context) { Orientation = Orientation.Vertical };
        card.Background = Rounded(context, fill ?? Col(context, Resource.Color.pm_card),
            radiusDp, Col(context, Resource.Color.pm_line));
        card.SetPadding(Dp(context, paddingDp), Dp(context, paddingDp),
            Dp(context, paddingDp), Dp(context, paddingDp));
        card.ClipToOutline = true;
        return card;
    }

    /// <summary>Ícone vetorial tingido, no tamanho pedido.</summary>
    public static ImageView Icon(Context context, int drawableResource, int sizeDp, Color tint)
    {
        var icon = new ImageView(context);
        icon.SetImageResource(drawableResource);
        icon.SetColorFilter(tint, PorterDuff.Mode.SrcIn);
        icon.LayoutParameters = new LinearLayout.LayoutParams(Dp(context, sizeDp), Dp(context, sizeDp));
        return icon;
    }

    /// <summary>Caixinha de ícone do protótipo (fundo suave, raio, ícone no centro).</summary>
    public static FrameLayout IconTile(Context context, int drawableResource, int tileDp,
        float radiusDp, Color tileFill, Color iconTint, int iconDp)
    {
        var tile = new FrameLayout(context);
        tile.Background = Rounded(context, tileFill, radiusDp);
        tile.LayoutParameters = new LinearLayout.LayoutParams(Dp(context, tileDp), Dp(context, tileDp));
        var icon = Icon(context, drawableResource, iconDp, iconTint);
        icon.LayoutParameters = new FrameLayout.LayoutParams(
            Dp(context, iconDp), Dp(context, iconDp), GravityFlags.Center);
        tile.AddView(icon);
        return tile;
    }

    public static View Spacer(Context context, int dp) =>
        new(context) { LayoutParameters = new LinearLayout.LayoutParams(1, Dp(context, dp)) };

    public static View HSpacer(Context context, int dp) =>
        new(context) { LayoutParameters = new LinearLayout.LayoutParams(Dp(context, dp), 1) };

    /// <summary>Nota informativa do protótipo: ícone teal + texto muted com negritos simples.</summary>
    public static LinearLayout NoteCard(Context context, int iconResource, string text)
    {
        var card = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        card.Background = Rounded(context, Col(context, Resource.Color.pm_card), 18,
            Col(context, Resource.Color.pm_line));
        card.SetPadding(Dp(context, 16), Dp(context, 14), Dp(context, 16), Dp(context, 14));
        var icon = Icon(context, iconResource, 19, Col(context, Resource.Color.pm_teal));
        var iconLp = new LinearLayout.LayoutParams(Dp(context, 19), Dp(context, 19));
        iconLp.SetMargins(0, Dp(context, 1), Dp(context, 11), 0);
        card.AddView(icon, iconLp);
        var label = Label(context, text, 13, colorResource: Resource.Color.pm_muted);
        label.SetLineSpacing(0, 1.45f);
        card.AddView(label, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        return card;
    }
}

/// <summary>
/// Medidor semicircular da tela Agora (protótipo: arco de 230×128, traço 13, âmbar
/// sobre a trilha line). Escala visual 0–1000 W; acima disso o arco satura.
/// </summary>
internal sealed class GaugeView : View
{
    private readonly Paint _track = new() { AntiAlias = true, StrokeCap = Paint.Cap.Round };
    private readonly Paint _arc = new() { AntiAlias = true, StrokeCap = Paint.Cap.Round };
    private float _fraction;

    public GaugeView(Context context) : base(context)
    {
        _track.SetStyle(Paint.Style.Stroke);
        _track.Color = Ui.Col(context, Resource.Color.pm_line);
        _arc.SetStyle(Paint.Style.Stroke);
        _arc.Color = Color.ParseColor("#F59E0B");
        SetMinimumHeight(Ui.Dp(context, 128));
    }

    public void SetWatts(double? watts)
    {
        var fraction = watts is { } w ? (float)Math.Clamp(w / 1000.0, 0, 1) : 0f;
        if (Math.Abs(fraction - _fraction) < 0.001f) return;
        _fraction = fraction;
        Invalidate();
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        var stroke = Ui.Dp(Context!, 13);
        _track.StrokeWidth = stroke;
        _arc.StrokeWidth = stroke;
        // arco de 180°: caixa centrada, raio limitado pela largura e pela altura
        var radius = Math.Min(Width / 2f, Height - stroke) - stroke / 2f;
        if (radius <= 0) return;
        var cx = Width / 2f;
        var cy = Height - stroke / 2f - Ui.Dp(Context!, 4);
        var oval = new RectF(cx - radius, cy - radius, cx + radius, cy + radius);
        canvas.DrawArc(oval, 180, 180, false, _track);
        if (_fraction > 0.004f)
            canvas.DrawArc(oval, 180, 180 * _fraction, false, _arc);
    }
}

/// <summary>Linha dos últimos watts lidos (sparkline do protótipo), só apresentação.</summary>
internal sealed class SparkView : View
{
    private readonly Paint _line = new() { AntiAlias = true, StrokeCap = Paint.Cap.Round, StrokeJoin = Paint.Join.Round };
    private readonly Paint _fill = new() { AntiAlias = true };
    private double[] _values = Array.Empty<double>();

    public SparkView(Context context) : base(context)
    {
        _line.SetStyle(Paint.Style.Stroke);
        _line.Color = Color.ParseColor("#F59E0B");
        _line.StrokeWidth = Ui.Dp(context, 2);
        _fill.SetStyle(Paint.Style.Fill);
        _fill.Color = Ui.Col(context, Resource.Color.pm_amber_soft);
        SetMinimumHeight(Ui.Dp(context, 44));
    }

    public void SetValues(double[] values)
    {
        _values = values;
        Invalidate();
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (_values.Length < 2) return;
        var max = Math.Max(_values.Max(), 1);
        var min = Math.Min(_values.Min(), max * 0.6);
        var pad = Ui.Dp(Context!, 3);
        float X(int i) => pad + i * (Width - 2f * pad) / (_values.Length - 1);
        float Y(double v) => Height - pad - (float)((v - min) / Math.Max(max - min, 1)) * (Height - 2f * pad);
        var path = new global::Android.Graphics.Path();
        path.MoveTo(X(0), Y(_values[0]));
        for (var i = 1; i < _values.Length; i++) path.LineTo(X(i), Y(_values[i]));
        var fillPath = new global::Android.Graphics.Path(path);
        fillPath.LineTo(X(_values.Length - 1), Height);
        fillPath.LineTo(X(0), Height);
        fillPath.Close();
        canvas.DrawPath(fillPath, _fill);
        canvas.DrawPath(path, _line);
    }
}

/// <summary>
/// Interruptor liga/desliga do protótipo: pílula 56×36, âmbar quando ligado, bolinha
/// branca; desligado, fundo card2 e bolinha muted. O toque chama o mesmo fluxo de
/// sempre (desligar pede confirmação no MainActivity).
/// </summary>
internal sealed class PowerSwitchView : View
{
    private readonly Paint _pill = new() { AntiAlias = true };
    private readonly Paint _thumb = new() { AntiAlias = true };
    private bool? _on;

    public PowerSwitchView(Context context) : base(context)
    {
        Clickable = true;
        Focusable = true;
        ContentDescription = "Ligar ou desligar a tomada";
        LayoutParameters = new LinearLayout.LayoutParams(Ui.Dp(context, 56), Ui.Dp(context, 36));
    }

    public void SetState(bool? on, bool enabled)
    {
        _on = on;
        ContentDescription = on switch
        {
            true => "Tomada ligada. Toque para desligar.",
            false => "Tomada desligada. Toque para ligar.",
            null => "Estado da tomada desconhecido.",
        };
        Enabled = enabled;
        Alpha = enabled ? 1f : 0.4f;
        Invalidate();
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        var ctx = Context!;
        _pill.Color = _on == true
            ? Color.ParseColor("#F59E0B")
            : Ui.Col(ctx, Resource.Color.pm_card2);
        canvas.DrawRoundRect(new RectF(0, 0, Width, Height), Height / 2f, Height / 2f, _pill);
        if (_on != true)
        {
            _pill.SetStyle(Paint.Style.Stroke);
            _pill.StrokeWidth = Ui.Dp(ctx, 1);
            _pill.Color = Ui.Col(ctx, Resource.Color.pm_line);
            var inset = _pill.StrokeWidth / 2f;
            canvas.DrawRoundRect(new RectF(inset, inset, Width - inset, Height - inset),
                Height / 2f, Height / 2f, _pill);
            _pill.SetStyle(Paint.Style.Fill);
        }
        var thumbRadius = Ui.Dp(ctx, 14);
        var cy = Height / 2f;
        var cx = _on == true ? Width - Ui.Dp(ctx, 3) - thumbRadius : Ui.Dp(ctx, 3) + thumbRadius;
        _thumb.Color = _on == true ? Color.White : Ui.Col(ctx, Resource.Color.pm_muted);
        canvas.DrawCircle(cx, cy, thumbRadius, _thumb);
    }
}
