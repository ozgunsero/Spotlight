using System.Globalization;
using Spotlight.Models;

namespace Spotlight.Services.Calc;

/// <summary>
/// Renk (#RGB / #RRGGBB), sayi tabani (0x, 0b, hex/bin/oct), tarih/Unix zaman
/// damgasi ve olcu birimi (uzunluk, kutle, sicaklik, veri, zaman, hiz) donusumlerini
/// tek adimda cozer.
/// </summary>
public static class UnitAndBaseConverter
{
    private const int MaxLength = 200;

    private static readonly CultureInfo TurkishCulture = CultureInfo.GetCultureInfo("tr-TR");

    private static readonly long MinUnixSeconds = DateTimeOffset.MinValue.ToUnixTimeSeconds();
    private static readonly long MaxUnixSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();
    private static readonly long MinUnixMilliseconds = DateTimeOffset.MinValue.ToUnixTimeMilliseconds();
    private static readonly long MaxUnixMilliseconds = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    private enum UnitCategory
    {
        Length,
        Mass,
        Temperature,
        Data,
        Time,
        Speed
    }

    private readonly record struct UnitDef(UnitCategory Category, double FactorToBase, string Symbol);

    private static readonly Dictionary<string, UnitDef> Units = new(StringComparer.Ordinal)
    {
        // Uzunluk (temel birim: metre)
        ["mm"] = new(UnitCategory.Length, 0.001, "mm"),
        ["cm"] = new(UnitCategory.Length, 0.01, "cm"),
        ["m"] = new(UnitCategory.Length, 1.0, "m"),
        ["km"] = new(UnitCategory.Length, 1000.0, "km"),
        ["in"] = new(UnitCategory.Length, 0.0254, "in"),
        ["inch"] = new(UnitCategory.Length, 0.0254, "in"),
        ["ft"] = new(UnitCategory.Length, 0.3048, "ft"),
        ["feet"] = new(UnitCategory.Length, 0.3048, "ft"),
        ["yd"] = new(UnitCategory.Length, 0.9144, "yd"),
        ["mi"] = new(UnitCategory.Length, 1609.344, "mi"),
        ["mil"] = new(UnitCategory.Length, 1609.344, "mi"),

        // Kutle (temel birim: gram)
        ["mg"] = new(UnitCategory.Mass, 0.001, "mg"),
        ["g"] = new(UnitCategory.Mass, 1.0, "g"),
        ["gr"] = new(UnitCategory.Mass, 1.0, "g"),
        ["kg"] = new(UnitCategory.Mass, 1000.0, "kg"),
        ["t"] = new(UnitCategory.Mass, 1_000_000.0, "t"),
        ["ton"] = new(UnitCategory.Mass, 1_000_000.0, "t"),
        ["oz"] = new(UnitCategory.Mass, 28.349523125, "oz"),
        ["lb"] = new(UnitCategory.Mass, 453.59237, "lb"),
        ["lbs"] = new(UnitCategory.Mass, 453.59237, "lb"),

        // Sicaklik (temel birim: Celsius; dogrusal olmayan donusum)
        ["c"] = new(UnitCategory.Temperature, 0, "°C"),
        ["°c"] = new(UnitCategory.Temperature, 0, "°C"),
        ["f"] = new(UnitCategory.Temperature, 1, "°F"),
        ["°f"] = new(UnitCategory.Temperature, 1, "°F"),
        ["k"] = new(UnitCategory.Temperature, 2, "K"),

        // Veri (temel birim: byte; SI 1000 vs IEC 1024)
        ["b"] = new(UnitCategory.Data, 1.0, "B"),
        ["kb"] = new(UnitCategory.Data, 1_000.0, "KB"),
        ["mb"] = new(UnitCategory.Data, 1_000_000.0, "MB"),
        ["gb"] = new(UnitCategory.Data, 1_000_000_000.0, "GB"),
        ["tb"] = new(UnitCategory.Data, 1_000_000_000_000.0, "TB"),
        ["kib"] = new(UnitCategory.Data, 1024.0, "KiB"),
        ["mib"] = new(UnitCategory.Data, 1_048_576.0, "MiB"),
        ["gib"] = new(UnitCategory.Data, 1_073_741_824.0, "GiB"),

        // Zaman (temel birim: saniye)
        ["ms"] = new(UnitCategory.Time, 0.001, "ms"),
        ["s"] = new(UnitCategory.Time, 1.0, "s"),
        ["sn"] = new(UnitCategory.Time, 1.0, "s"),
        ["min"] = new(UnitCategory.Time, 60.0, "min"),
        ["dk"] = new(UnitCategory.Time, 60.0, "dk"),
        ["h"] = new(UnitCategory.Time, 3600.0, "h"),
        ["saat"] = new(UnitCategory.Time, 3600.0, "saat"),
        ["d"] = new(UnitCategory.Time, 86400.0, "d"),
        ["gun"] = new(UnitCategory.Time, 86400.0, "gün"),
        ["gün"] = new(UnitCategory.Time, 86400.0, "gün"),
        ["w"] = new(UnitCategory.Time, 604800.0, "w"),
        ["hafta"] = new(UnitCategory.Time, 604800.0, "hafta"),

        // Hiz (temel birim: m/s)
        ["m/s"] = new(UnitCategory.Speed, 1.0, "m/s"),
        ["ms-1"] = new(UnitCategory.Speed, 1.0, "m/s"),
        ["kmh"] = new(UnitCategory.Speed, 1.0 / 3.6, "km/h"),
        ["km/h"] = new(UnitCategory.Speed, 1.0 / 3.6, "km/h"),
        ["mph"] = new(UnitCategory.Speed, 0.44704, "mph"),
    };

    public static bool TryConvert(string query, out SearchResultItem? item)
    {
        item = null;
        if (string.IsNullOrWhiteSpace(query)) return false;

        string trimmed = query.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxLength) return false;

        if (TryConvertHexColor(trimmed, out item)) return true;
        if (TryConvertBase(trimmed, out item)) return true;
        if (TryConvertDateOrTimestamp(trimmed, out item)) return true;
        if (TryConvertUnit(trimmed, out item)) return true;

        return false;
    }

    #region 1. Hex Color Inspector

    private static bool TryConvertHexColor(string trimmed, out SearchResultItem? item)
    {
        item = null;
        if (trimmed[0] != '#' || (trimmed.Length != 4 && trimmed.Length != 7))
            return false;

        ReadOnlySpan<char> hex = trimmed.AsSpan(1);
        foreach (char c in hex)
        {
            if (!char.IsAsciiHexDigit(c)) return false;
        }

        byte r, g, b;
        if (hex.Length == 3)
        {
            r = (byte)(HexNibble(hex[0]) * 17);
            g = (byte)(HexNibble(hex[1]) * 17);
            b = (byte)(HexNibble(hex[2]) * 17);
        }
        else
        {
            r = byte.Parse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            g = byte.Parse(hex.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            b = byte.Parse(hex.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        string normalizedHex = $"#{r:X2}{g:X2}{b:X2}";
        (int h, int s, int l) = RgbToHsl(r, g, b);

        item = new SearchResultItem
        {
            FullPath = normalizedHex,
            FileName = normalizedHex,
            CalculationCopyText = normalizedHex,
            CalculationExpression = trimmed,
            PreviewColorHex = normalizedHex,
            ActionGlyph = null,
            CustomSubtitle = $"rgb({r}, {g}, {b})  ·  hsl({h}°, {s}%, {l}%)  ·  Enter: kopyala",
            CustomMeta = "Renk",
            Size = -1,
            Rank = int.MaxValue
        };
        return true;
    }

    private static int HexNibble(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => 0
    };

    private static (int H, int S, int L) RgbToHsl(byte r, byte g, byte b)
    {
        double rf = r / 255.0;
        double gf = g / 255.0;
        double bf = b / 255.0;

        double max = Math.Max(rf, Math.Max(gf, bf));
        double min = Math.Min(rf, Math.Min(gf, bf));
        double delta = max - min;

        double l = (max + min) / 2.0;
        double h = 0;
        double s = 0;

        if (delta > 0)
        {
            s = l > 0.5 ? delta / (2.0 - max - min) : delta / (max + min);

            if (max == rf)
                h = (gf - bf) / delta + (gf < bf ? 6.0 : 0.0);
            else if (max == gf)
                h = (bf - rf) / delta + 2.0;
            else
                h = (rf - gf) / delta + 4.0;

            h *= 60.0;
        }

        int hInt = (int)Math.Round(h, MidpointRounding.AwayFromZero) % 360;
        int sInt = Math.Clamp((int)Math.Round(s * 100.0, MidpointRounding.AwayFromZero), 0, 100);
        int lInt = Math.Clamp((int)Math.Round(l * 100.0, MidpointRounding.AwayFromZero), 0, 100);
        return (hInt, sInt, lInt);
    }

    #endregion

    #region 2. Base Conversions

    private static bool TryConvertBase(string trimmed, out SearchResultItem? item)
    {
        item = null;

        // 0x<hex> (1-16 hane) -> onluk + ikili
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && trimmed.Length >= 3)
        {
            ReadOnlySpan<char> hex = trimmed.AsSpan(2);
            if (hex.Length <= 16 && AllAsciiHex(hex) &&
                ulong.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong value))
            {
                string decimalStr = value.ToString(CultureInfo.InvariantCulture);
                string binaryStr = Convert.ToString(unchecked((long)value), 2);
                string hexUpper = hex.ToString().ToUpperInvariant();

                item = new SearchResultItem
                {
                    FullPath = decimalStr,
                    FileName = $"0x{hexUpper} = {decimalStr}",
                    CalculationCopyText = decimalStr,
                    CalculationExpression = trimmed,
                    CustomSubtitle = $"İkili: {binaryStr}  ·  Enter: kopyala",
                    CustomMeta = "Taban",
                    ActionGlyph = "\uE8EF",
                    Size = -1,
                    Rank = int.MaxValue
                };
                return true;
            }
        }

        // 0b<bin> (1-64 hane) -> onluk + onaltilik
        if (trimmed.StartsWith("0b", StringComparison.OrdinalIgnoreCase) && trimmed.Length >= 3)
        {
            ReadOnlySpan<char> bin = trimmed.AsSpan(2);
            if (bin.Length <= 64 && TryParseBinary(bin, out ulong value))
            {
                string decimalStr = value.ToString(CultureInfo.InvariantCulture);
                string hexStr = $"0x{value:X}";

                item = new SearchResultItem
                {
                    FullPath = decimalStr,
                    FileName = $"0b{bin} = {decimalStr}",
                    CalculationCopyText = decimalStr,
                    CalculationExpression = trimmed,
                    CustomSubtitle = $"Onaltılık: {hexStr}  ·  Enter: kopyala",
                    CustomMeta = "Taban",
                    ActionGlyph = "\uE8EF",
                    Size = -1,
                    Rank = int.MaxValue
                };
                return true;
            }
        }

        // <long> to|in|->|= hex|bin|oct
        return TryConvertDecimalToBase(trimmed, out item);
    }

    private static bool TryConvertDecimalToBase(string trimmed, out SearchResultItem? item)
    {
        item = null;

        ReadOnlySpan<char> span = trimmed.AsSpan();
        int idx = 0;
        if (span[0] is '+' or '-') idx++;

        int digitStart = idx;
        while (idx < span.Length && char.IsAsciiDigit(span[idx])) idx++;
        if (idx == digitStart) return false;

        if (!long.TryParse(span[..idx], NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
            return false;

        ReadOnlySpan<char> rest = span[idx..].TrimStart();
        if (rest.IsEmpty) return false;

        ReadOnlySpan<char> target;
        if (rest.StartsWith("->", StringComparison.Ordinal))
        {
            target = rest[2..].TrimStart();
        }
        else if (rest[0] == '=')
        {
            target = rest[1..].TrimStart();
        }
        else if ((rest.StartsWith("to", StringComparison.OrdinalIgnoreCase) ||
                  rest.StartsWith("in", StringComparison.OrdinalIgnoreCase)) &&
                 rest.Length > 2 && char.IsWhiteSpace(rest[2]))
        {
            target = rest[3..].TrimStart();
        }
        else
        {
            return false;
        }

        string formatted;
        if (target.Equals("hex", StringComparison.OrdinalIgnoreCase))
            formatted = $"0x{Convert.ToString(value, 16).ToUpperInvariant()}";
        else if (target.Equals("bin", StringComparison.OrdinalIgnoreCase))
            formatted = $"0b{Convert.ToString(value, 2)}";
        else if (target.Equals("oct", StringComparison.OrdinalIgnoreCase))
            formatted = $"0o{Convert.ToString(value, 8)}";
        else
            return false;

        item = new SearchResultItem
        {
            FullPath = formatted,
            FileName = formatted,
            CalculationCopyText = formatted,
            CalculationExpression = trimmed,
            CustomSubtitle = $"{trimmed}  ·  Enter: panoya kopyala",
            CustomMeta = "Taban",
            ActionGlyph = "\uE8EF",
            Size = -1,
            Rank = int.MaxValue
        };
        return true;
    }

    private static bool AllAsciiHex(ReadOnlySpan<char> span)
    {
        foreach (char c in span)
        {
            if (!char.IsAsciiHexDigit(c)) return false;
        }
        return true;
    }

    private static bool TryParseBinary(ReadOnlySpan<char> span, out ulong value)
    {
        value = 0;
        foreach (char c in span)
        {
            if (c is not ('0' or '1')) return false;
            value = (value << 1) | (uint)(c - '0');
        }
        return true;
    }

    #endregion

    #region 3. Date / Unix Timestamp

    private static bool TryConvertDateOrTimestamp(string trimmed, out SearchResultItem? item)
    {
        item = null;

        if (EqualsKeyword(trimmed, "now") ||
            EqualsKeyword(trimmed, "simdi") ||
            EqualsKeyword(trimmed, "şimdi") ||
            EqualsKeyword(trimmed, "tarih"))
        {
            DateTimeOffset now = DateTimeOffset.Now;
            string formatted = now.LocalDateTime.ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture);
            long unixSeconds = now.ToUnixTimeSeconds();

            item = new SearchResultItem
            {
                FullPath = formatted,
                FileName = formatted,
                CalculationCopyText = formatted,
                CalculationExpression = trimmed,
                CustomSubtitle = $"Unix: {unixSeconds}  ·  Enter: panoya kopyala",
                CustomMeta = "Tarih",
                ActionGlyph = "\uE8EF",
                Size = -1,
                Rank = int.MaxValue
            };
            return true;
        }

        ReadOnlySpan<char> numSpan;
        if (trimmed.StartsWith("ts ", StringComparison.OrdinalIgnoreCase))
            numSpan = trimmed.AsSpan(3).Trim();
        else if (trimmed.StartsWith("timestamp ", StringComparison.OrdinalIgnoreCase))
            numSpan = trimmed.AsSpan(10).Trim();
        else
            return false;

        if (numSpan.IsEmpty ||
            !long.TryParse(numSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out long raw))
            return false;

        bool isMs = Math.Abs(raw) >= 10_000_000_000L;
        if (isMs)
        {
            if (raw < MinUnixMilliseconds || raw > MaxUnixMilliseconds) return false;
        }
        else
        {
            if (raw < MinUnixSeconds || raw > MaxUnixSeconds) return false;
        }

        DateTimeOffset dto = isMs
            ? DateTimeOffset.FromUnixTimeMilliseconds(raw)
            : DateTimeOffset.FromUnixTimeSeconds(raw);

        string localStr = dto.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture);
        string utcStr = dto.ToUniversalTime().ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture);

        item = new SearchResultItem
        {
            FullPath = localStr,
            FileName = localStr,
            CalculationCopyText = localStr,
            CalculationExpression = trimmed,
            CustomSubtitle = $"UTC: {utcStr}  ·  ({(isMs ? "ms" : "sn")})  ·  Enter: panoya kopyala",
            CustomMeta = "Tarih",
            ActionGlyph = "\uE8EF",
            Size = -1,
            Rank = int.MaxValue
        };
        return true;
    }

    private static bool EqualsKeyword(string input, string keyword) =>
        string.Equals(input, keyword, StringComparison.OrdinalIgnoreCase) ||
        TurkishCulture.CompareInfo.Compare(input, keyword, CompareOptions.IgnoreCase) == 0;

    #endregion

    #region 4. Unit Conversions

    private static bool TryConvertUnit(string trimmed, out SearchResultItem? item)
    {
        item = null;

        if (!TryExtractLeadingNumber(trimmed.AsSpan(), out double inputValue, out ReadOnlySpan<char> rest))
            return false;

        if (!TrySplitUnitExpression(rest, out string fromRaw, out string toRaw))
            return false;

        string fromKey = NormalizeUnitKey(fromRaw);
        string toKey = NormalizeUnitKey(toRaw);

        if (!Units.TryGetValue(fromKey, out UnitDef fromUnit) ||
            !Units.TryGetValue(toKey, out UnitDef toUnit) ||
            fromUnit.Category != toUnit.Category)
        {
            return false;
        }

        double resultValue = fromUnit.Category == UnitCategory.Temperature
            ? ConvertTemperature(inputValue, fromUnit.FactorToBase, toUnit.FactorToBase)
            : inputValue * fromUnit.FactorToBase / toUnit.FactorToBase;

        if (double.IsNaN(resultValue) || double.IsInfinity(resultValue))
            return false;

        CultureInfo culture = CultureInfo.CurrentCulture;
        string formattedResult = FormatNumber(resultValue, culture, grouping: true);
        string copyResult = FormatNumber(resultValue, culture, grouping: false);

        item = new SearchResultItem
        {
            FullPath = copyResult,
            FileName = $"{formattedResult} {toUnit.Symbol}",
            CalculationCopyText = copyResult,
            CalculationExpression = trimmed,
            CustomSubtitle = $"{trimmed}  ·  Enter: panoya kopyala",
            CustomMeta = "Birim",
            ActionGlyph = "\uE8EF",
            Size = -1,
            Rank = int.MaxValue
        };
        return true;
    }

    private static double ConvertTemperature(double value, double fromKind, double toKind)
    {
        double celsius = (int)fromKind switch
        {
            0 => value,
            1 => (value - 32.0) * 5.0 / 9.0,
            _ => value - 273.15
        };

        return (int)toKind switch
        {
            0 => celsius,
            1 => celsius * 9.0 / 5.0 + 32.0,
            _ => celsius + 273.15
        };
    }

    private static bool TryExtractLeadingNumber(
        ReadOnlySpan<char> text,
        out double value,
        out ReadOnlySpan<char> rest)
    {
        value = 0;
        rest = default;

        int i = 0;
        if (i < text.Length && text[i] is '+' or '-') i++;

        int digits = 0;
        bool hasDecimal = false;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsAsciiDigit(c))
            {
                digits++;
                i++;
            }
            else if ((c == '.' || c == ',') && !hasDecimal)
            {
                hasDecimal = true;
                i++;
            }
            else
            {
                break;
            }
        }

        if (digits == 0) return false;

        // Bilimsel gosterim (or. 1e6 m to km) sadece gecerli us varsa tuketilir
        if (i < text.Length && text[i] is 'e' or 'E')
        {
            int expIdx = i + 1;
            if (expIdx < text.Length && text[expIdx] is '+' or '-') expIdx++;
            int expDigits = 0;
            while (expIdx < text.Length && char.IsAsciiDigit(text[expIdx]))
            {
                expDigits++;
                expIdx++;
            }
            if (expDigits > 0) i = expIdx;
        }

        ReadOnlySpan<char> numSlice = text[..i];
        string normalized = numSlice.Contains(',')
            ? numSlice.ToString().Replace(',', '.')
            : numSlice.ToString();

        if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
            double.IsNaN(value) || double.IsInfinity(value))
            return false;

        rest = text[i..].TrimStart();
        return !rest.IsEmpty;
    }

    private static bool TrySplitUnitExpression(
        ReadOnlySpan<char> rest,
        out string fromUnit,
        out string toUnit)
    {
        fromUnit = string.Empty;
        toUnit = string.Empty;

        // "->" veya "=" bosluksuz da yazilabilir ("100km->m", "25c=f")
        if (rest.IndexOf("->", StringComparison.Ordinal) > 0)
            return TrySplitAroundOperator(rest, "->", out fromUnit, out toUnit);

        if (rest.IndexOf('=') > 0)
            return TrySplitAroundOperator(rest, "=", out fromUnit, out toUnit);

        // "to" veya "in" baglaclari icin tam 3 bosluklu parca beklenir ("10 in to cm" dahil)
        string[] parts = rest.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3 &&
            (parts[1].Equals("to", StringComparison.OrdinalIgnoreCase) ||
             parts[1].Equals("in", StringComparison.OrdinalIgnoreCase)))
        {
            fromUnit = parts[0];
            toUnit = parts[2];
            return true;
        }

        return false;
    }

    private static bool TrySplitAroundOperator(
        ReadOnlySpan<char> rest,
        string op,
        out string fromUnit,
        out string toUnit)
    {
        fromUnit = string.Empty;
        toUnit = string.Empty;

        int idx = rest.IndexOf(op, StringComparison.Ordinal);
        if (idx <= 0) return false;

        ReadOnlySpan<char> left = rest[..idx].Trim();
        ReadOnlySpan<char> right = rest[(idx + op.Length)..].Trim();
        if (left.IsEmpty || right.IsEmpty || ContainsWhitespace(left) || ContainsWhitespace(right))
            return false;

        fromUnit = left.ToString();
        toUnit = right.ToString();
        return true;
    }

    private static bool ContainsWhitespace(ReadOnlySpan<char> span)
    {
        foreach (char c in span)
        {
            if (char.IsWhiteSpace(c)) return true;
        }
        return false;
    }

    private static string NormalizeUnitKey(string unit) =>
        unit.Replace('İ', 'i').ToLowerInvariant();

    private static string FormatNumber(double value, CultureInfo culture, bool grouping)
    {
        if (value == 0) return "0";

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

    #endregion
}
