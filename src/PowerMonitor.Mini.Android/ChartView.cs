using Android.Content;
using Android.Graphics;
using Android.Views;

namespace PowerMonitor.Mini.Android;

/// <summary>
/// Gráfico de barras do protótipo (kWh por hora ou por dia): barras âmbar em gradiente
/// (#FFC44D → #F59E0B), cantos arredondados 7/3, translúcidas com a maior em destaque,
/// rótulos pequenos embaixo. Desenhado à mão, sem biblioteca.
/// </summary>
public sealed class ChartView : View
{
    private readonly Paint _bar = new() { AntiAlias = true };
    private readonly Paint _label = new() { AntiAlias = true };
    private double[] _valuesKwh = Array.Empty<double>();
    private string[] _labels = Array.Empty<string>();

    public ChartView(Context context) : base(context)
    {
        _label.Color = Ui.Col(context, Resource.Color.pm_faint);
        _label.TextAlign = Paint.Align.Center;
        _label.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Bold));
        SetMinimumHeight(Ui.Dp(context, 178));
    }

    public void SetData(double[] valuesKwh, string[] labels)
    {
        _valuesKwh = valuesKwh;
        _labels = labels;
        Invalidate();
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (_valuesKwh.Length == 0) return;
        var density = Resources!.DisplayMetrics!.Density;
        var max = Math.Max(_valuesKwh.Max(), 0.001);
        var maxIndex = Array.IndexOf(_valuesKwh, _valuesKwh.Max());
        var labelSpace = 24 * density;
        var topSpace = 6 * density;
        var chartHeight = Height - labelSpace - topSpace;
        var slot = (float)Width / _valuesKwh.Length;
        var barWidth = Math.Min(slot * 0.72f, 26 * density);
        barWidth = Math.Max(barWidth, 3 * density);
        _label.TextSize = 10.5f * density;
        _bar.SetShader(new LinearGradient(0, topSpace, 0, topSpace + chartHeight,
            Color.ParseColor("#FFC44D"), Color.ParseColor("#F59E0B"),
            Shader.TileMode.Clamp!));
        var topRadius = 7 * density;
        var bottomRadius = 3 * density;
        var radii = new[]
        {
            topRadius, topRadius, topRadius, topRadius,
            bottomRadius, bottomRadius, bottomRadius, bottomRadius,
        };
        for (var i = 0; i < _valuesKwh.Length; i++)
        {
            // altura mínima visível: barra zerada vira um risquinho, como no protótipo
            var h = Math.Max((float)(_valuesKwh[i] / max * chartHeight), 4 * density);
            var x = i * slot + (slot - barWidth) / 2;
            var rect = new RectF(x, topSpace + chartHeight - h, x + barWidth, topSpace + chartHeight);
            var path = new global::Android.Graphics.Path();
            path.AddRoundRect(rect, radii, global::Android.Graphics.Path.Direction.Cw!);
            _bar.Alpha = i == maxIndex ? 255 : 115; // .45 do protótipo; maior barra cheia
            canvas.DrawPath(path, _bar);
            if (i < _labels.Length && !string.IsNullOrEmpty(_labels[i]))
                canvas.DrawText(_labels[i], i * slot + slot / 2, Height - 6 * density, _label);
        }
        _bar.Alpha = 255;
    }
}
