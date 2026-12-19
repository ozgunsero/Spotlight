using System.Globalization;

namespace Spotlight.Services.Calc;

/// <summary>Basarili bir hesaplamanin sonucu.</summary>
public readonly record struct CalculationResult(double Value, string Display, string CopyText);

/// <summary>
/// Arama kutusunu bir hesap makinesine cevirir.
///
/// Sorgu bir matematik ifadesi gibi gorunuyorsa sonuc listenin en ustunde
/// gosterilir; Enter sonucu panoya kopyalar. Ifade cozulemezse hicbir sey
/// eklenmez ve sorgu normal dosya/uygulama aramasi olarak devam eder.
/// </summary>
public static class CalculatorService
{
    /// <summary>
    /// Cok uzun metinlerde ayristirmaya hic girmeyelim; sorgu her tusta
    /// calistigi icin ucuz bir on eleme.
    /// </summary>
    private const int MaxLength = 200;

    public static bool TryCalculate(string query, out CalculationResult result)
    {
        result = default;

        if (string.IsNullOrWhiteSpace(query) || query.Length > MaxLength) return false;
        if (!LooksLikeMath(query)) return false;
        if (!ExpressionParser.TryEvaluate(query, out double value)) return false;

        result = new CalculationResult(value, Format(value, CultureInfo.CurrentCulture), Format(value, CultureInfo.CurrentCulture, grouping: false));
        return true;
    }

    /// <summary>
    /// Ucuz on eleme: ifadede matematik disi karakter olmamali ve en az bir rakam
    /// ya da fonksiyon cagrisi bulunmali. Boylece "notepad" gibi sorgular
    /// ayristiriciya hic ugramaz; "ln(e)" gibi rakamsiz ifadeler ise gecer.
    /// </summary>
    private static bool LooksLikeMath(string query)
    {
        ReadOnlySpan<char> text = query.AsSpan().Trim();
        if (text.Length == 0) return false;

        if (text[0] == '=') return true;    // kullanici acikca hesap istedi

        bool hasDigit = false;
        bool hasCall = false;

        foreach (char c in text)
        {
            if (char.IsAsciiDigit(c)) { hasDigit = true; continue; }
            if (c == '(') { hasCall = true; continue; }

            if (char.IsAsciiLetter(c)) continue;                 // fonksiyon/sabit adi olabilir
            if (char.IsWhiteSpace(c)) continue;

            if (c is '+' or '-' or '*' or '/' or '^' or '%' or ')' or '.' or ',') continue;

            return false;   // matematikte yeri olmayan karakter
        }

        return hasDigit || hasCall;
    }

    /// <summary>
    /// Sonucu okunakli bicimlendirir: tam sayilar binlik ayiricili, ondalikli
    /// sonuclar gereksiz sifirlar atilarak (en fazla 10 basamak).
    /// </summary>
    private static string Format(double value, CultureInfo culture, bool grouping = true)
    {
        if (value == 0) return "0";

        // Cok buyuk/kucuk degerlerde bilimsel gosterim daha okunakli;
        // kucuk sifir-disi sayilarin yuvarlama ile "0e+0" olmasini onlemek icin once kontrol edilir.
        double rawMagnitude = Math.Abs(value);
        if (rawMagnitude >= 1e15 || rawMagnitude < 1e-9)
            return value.ToString("0.##########e+0", culture);

        double rounded = Math.Round(value, 10, MidpointRounding.AwayFromZero);
        if (rounded == 0) return "0";
        if (Math.Abs(rounded) >= 1e15)
            return rounded.ToString("0.##########e+0", culture);

        if (rounded == Math.Floor(rounded))
            return rounded.ToString(grouping ? "#,##0" : "0", culture);

        return rounded.ToString(grouping ? "#,##0.##########" : "0.##########", culture);
    }
}
