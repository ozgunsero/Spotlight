using System.Globalization;

namespace Spotlight.Services.Calc;

/// <summary>
/// Arama kutusuna yazilan matematik ifadelerini cozen kucuk bir ozyinelemeli
/// inis (recursive descent) ayristiricisi.
///
/// Dilbilgisi:
///   ifade   := terim (('+' | '-') terim)*
///   terim   := us (('*' | '/' | 'mod') us)*
///   us      := birli ('^' us)?            -> sagdan birlesir: 2^3^2 = 2^9
///   birli   := ('-' | '+') birli | sonek
///   sonek   := birincil '%'?              -> yuzde son ek olarak islenir
///   birincil:= sayi | sabit | fonk '(' ifade (',' ifade)* ')' | '(' ifade ')'
///
/// Yuzde, hesap makinesi mantigiyla baglama duyarlidir:
///   50%          -> 0,5
///   200 + 10%    -> 220      (200 + 200*0,10)
///   200 - 10%    -> 180
///   200 * 10%    -> 20
///
/// Kultur notu: hem "." hem "," ondalik ayirici sayilir; binlik ayirici
/// DESTEKLENMEZ (1,000 ifadesi 1 olarak okunur).
/// </summary>
internal sealed class ExpressionParser
{
    /// <summary>Bir islenen: sayisal degeri ve "%" ile bitip bitmedigi.</summary>
    private readonly record struct Operand(double Number, bool IsPercent)
    {
        /// <summary>Yuzde ise oran (0,10), degilse sayinin kendisi.</summary>
        public double Ratio => IsPercent ? Number / 100.0 : Number;
    }

    private readonly string _text;
    private int _position;

    /// <summary>
    /// En az bir islec veya fonksiyon goruldu mu? Yalnizca sayi yazilmissa
    /// (ornegin "2024") hesap sonucu gostermeyiz; bu bir arama terimidir.
    /// </summary>
    private bool _sawOperation;

    /// <summary>
    /// Kac fonksiyon cagrisinin arguman listesi icindeyiz?
    /// Icerideyken virgul ARGUMAN AYIRACI, disaridayken ONDALIK AYIRACIDIR:
    ///   1200*1,18   -> 1416      (disarida: ondalik)
    ///   pow(2,8)    -> 256       (iceride: ayirac)
    /// </summary>
    private int _functionDepth;

    private ExpressionParser(string text)
    {
        _text = text;
        _position = 0;
    }

    /// <summary>
    /// Ifadeyi cozer. Gecerli bir hesaplama degilse false doner.
    /// </summary>
    public static bool TryEvaluate(string input, out double result)
    {
        result = 0;

        if (string.IsNullOrWhiteSpace(input)) return false;

        string text = Normalize(input, out bool forced);
        if (text.Length == 0) return false;

        try
        {
            var parser = new ExpressionParser(text);
            Operand value = parser.ParseExpression();

            parser.SkipWhitespace();
            if (parser._position != text.Length) return false;      // artik karakter kaldi
            if (!forced && !parser._sawOperation) return false;      // duz sayi: hesap degil

            double number = value.Ratio;
            if (double.IsNaN(number) || double.IsInfinity(number)) return false;

            result = number;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException or OverflowException)
        {
            return false;
        }
    }

    /// <summary>
    /// Bas taraftaki "=" isaretini ayiklar. "=" yazilmissa tek basina sayi bile
    /// sonuc olarak gosterilir.
    ///
    /// Virgul BURADA noktaya cevrilmez: fonksiyon cagrilarinda arguman ayiraci
    /// olarak gerekiyor. Ondalik/ayirac ayrimi <see cref="ParseNumber"/> icinde
    /// parantez derinligine gore yapilir.
    /// </summary>
    private static string Normalize(string input, out bool forced)
    {
        string text = input.Trim();

        forced = text.StartsWith('=');
        if (forced) text = text[1..].Trim();

        return text;
    }

    // =====================================================================
    //  Dilbilgisi
    // =====================================================================

    private Operand ParseExpression()
    {
        Operand left = ParseTerm();

        while (true)
        {
            SkipWhitespace();
            if (_position >= _text.Length) return left;

            char op = _text[_position];
            if (op is not ('+' or '-')) return left;

            _position++;
            _sawOperation = true;

            Operand right = ParseTerm();

            // "200 + %10" -> 200 + 200*0,10
            double leftVal = left.Ratio;
            double delta = right.IsPercent ? leftVal * right.Ratio : right.Number;
            double value = op == '+' ? leftVal + delta : leftVal - delta;

            left = new Operand(value, IsPercent: false);
        }
    }

    private Operand ParseTerm()
    {
        Operand left = ParsePower();

        while (true)
        {
            SkipWhitespace();
            if (_position >= _text.Length) return left;

            char op = _text[_position];

            if (op is '*' or '/')
            {
                _position++;
                _sawOperation = true;

                Operand right = ParsePower();
                double leftVal = left.Ratio;
                double rightVal = right.Ratio;

                if (op == '/' && rightVal == 0) throw new FormatException("sifira bolme");

                left = new Operand(op == '*' ? leftVal * rightVal : leftVal / rightVal, false);
                continue;
            }

            // "mod" anahtar sozcugu: '%' yuzde icin ayrildigindan modulus ayri yazilir.
            if (MatchKeyword("mod"))
            {
                _sawOperation = true;

                Operand right = ParsePower();
                double leftVal = left.Ratio;
                double rightVal = right.Ratio;

                if (rightVal == 0) throw new FormatException("sifira bolme");

                left = new Operand(leftVal % rightVal, false);
                continue;
            }

            return left;
        }
    }

    private Operand ParsePower()
    {
        Operand baseValue = ParseUnary();

        SkipWhitespace();
        if (_position < _text.Length && _text[_position] == '^')
        {
            _position++;
            _sawOperation = true;

            Operand exponent = ParsePower();   // sagdan birlesir
            return new Operand(Math.Pow(baseValue.Ratio, exponent.Ratio), false);
        }

        return baseValue;
    }

    private Operand ParseUnary()
    {
        SkipWhitespace();
        if (_position >= _text.Length) throw new FormatException("beklenmedik son");

        char c = _text[_position];
        if (c is '-' or '+')
        {
            _position++;
            Operand inner = ParseUnary();
            return new Operand(c == '-' ? -inner.Number : inner.Number, inner.IsPercent);
        }

        return ParsePostfix();
    }

    private Operand ParsePostfix()
    {
        Operand value = ParsePrimary();

        SkipWhitespace();
        if (_position < _text.Length && _text[_position] == '%')
        {
            _position++;
            _sawOperation = true;
            return new Operand(value.Number, IsPercent: true);
        }

        return value;
    }

    private Operand ParsePrimary()
    {
        SkipWhitespace();
        if (_position >= _text.Length) throw new FormatException("beklenmedik son");

        char c = _text[_position];

        if (c == '(')
        {
            _position++;
            Operand inner = ParseExpression();

            SkipWhitespace();
            Expect(')');

            return new Operand(inner.Ratio, false);
        }

        // Turkce klavyede "%50" gibi onek yuzde de yaygin.
        if (c == '%')
        {
            _position++;
            _sawOperation = true;

            Operand inner = ParsePrimary();
            return new Operand(inner.Number, IsPercent: true);
        }

        if (char.IsAsciiDigit(c) || c == '.' || (c == ',' && _functionDepth == 0)) return ParseNumber();
        if (char.IsAsciiLetter(c)) return ParseIdentifier();

        throw new FormatException("cozulemeyen karakter: " + c);
    }

    private Operand ParseNumber()
    {
        int start = _position;
        bool seenDot = false;

        // Fonksiyon argumani icindeysek virgul ayirac; degilse ondalik nokta.
        bool commaIsDecimal = _functionDepth == 0;

        while (_position < _text.Length)
        {
            char c = _text[_position];

            if (char.IsAsciiDigit(c)) { _position++; continue; }

            if (c == '.' && !seenDot) { seenDot = true; _position++; continue; }

            if (c == ',' && commaIsDecimal && !seenDot) { seenDot = true; _position++; continue; }

            // Bilimsel gosterim: 1e6, 2.5e-3
            if ((c is 'e' or 'E') && _position + 1 < _text.Length)
            {
                int peek = _position + 1;
                if (_text[peek] is '+' or '-') peek++;

                if (peek < _text.Length && char.IsAsciiDigit(_text[peek]))
                {
                    _position = peek;
                    while (_position < _text.Length && char.IsAsciiDigit(_text[_position])) _position++;
                    break;
                }
            }

            break;
        }

        string slice = _text[start.._position].Replace(',', '.');
        if (!double.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
            throw new FormatException("sayi cozulemedi: " + slice);

        return new Operand(number, false);
    }

    private Operand ParseIdentifier()
    {
        int start = _position;
        while (_position < _text.Length && char.IsAsciiLetterOrDigit(_text[_position])) _position++;

        string name = _text[start.._position].ToLowerInvariant();

        // Sabitler
        switch (name)
        {
            case "pi": return new Operand(Math.PI, false);
            case "tau": return new Operand(Math.Tau, false);
            case "e": return new Operand(Math.E, false);
        }

        // "mod" burada islenmez; terim dongusune birakilir.
        if (name == "mod")
        {
            _position = start;
            throw new FormatException("beklenmedik mod");
        }

        SkipWhitespace();
        Expect('(');

        var args = new List<double>();

        // Arguman listesi boyunca virgul ayirac anlamina gelir.
        _functionDepth++;
        try
        {
            SkipWhitespace();

            if (_position < _text.Length && _text[_position] == ')')
            {
                _position++;
            }
            else
            {
                while (true)
                {
                    args.Add(ParseExpression().Ratio);
                    SkipWhitespace();

                    if (_position < _text.Length && _text[_position] == ',')
                    {
                        _position++;
                        continue;
                    }

                    Expect(')');
                    break;
                }
            }
        }
        finally
        {
            _functionDepth--;
        }

        _sawOperation = true;
        return new Operand(Apply(name, args), false);
    }

    private static double Apply(string name, List<double> a)
    {
        double One() => a.Count == 1 ? a[0] : throw new FormatException(name + ": 1 arguman bekleniyor");
        double Two(int i) => a.Count == 2 ? a[i] : throw new FormatException(name + ": 2 arguman bekleniyor");

        return name switch
        {
            "sqrt" => Math.Sqrt(One()),
            "cbrt" => Math.Cbrt(One()),
            "abs" => Math.Abs(One()),
            "round" => RoundValue(a),
            "floor" => Math.Floor(One()),
            "ceil" or "ceiling" => Math.Ceiling(One()),
            "trunc" => Math.Truncate(One()),
            "sign" => Math.Sign(One()),
            "sin" => Math.Sin(One()),
            "cos" => Math.Cos(One()),
            "tan" => Math.Tan(One()),
            "asin" => Math.Asin(One()),
            "acos" => Math.Acos(One()),
            "atan" => Math.Atan(One()),
            "ln" => Math.Log(One()),
            "log" => a.Count == 2 ? Math.Log(a[0], a[1]) : Math.Log10(One()),
            "log2" => Math.Log2(One()),
            "log10" => Math.Log10(One()),
            "exp" => Math.Exp(One()),
            "pow" => Math.Pow(Two(0), Two(1)),
            "min" => a.Count >= 1 ? a.Min() : throw new FormatException("min: arguman yok"),
            "max" => a.Count >= 1 ? a.Max() : throw new FormatException("max: arguman yok"),
            "sum" => a.Sum(),
            "avg" or "ort" => a.Count >= 1 ? a.Average() : throw new FormatException("avg: arguman yok"),
            _ => throw new FormatException("bilinmeyen fonksiyon: " + name)
        };
    }

    private static double RoundValue(List<double> a)
    {
        if (a.Count == 1) return Math.Round(a[0], MidpointRounding.AwayFromZero);

        if (a.Count == 2)
        {
            if (!double.IsFinite(a[1]) || a[1] < 0 || a[1] > 15 || a[1] != Math.Truncate(a[1]))
                throw new FormatException("round: basamak 0-15 arasi tam sayi olmali");

            return Math.Round(a[0], (int)a[1], MidpointRounding.AwayFromZero);
        }

        throw new FormatException("round: 1 veya 2 arguman bekleniyor");
    }

    // =====================================================================
    //  Yardimcilar
    // =====================================================================

    private void SkipWhitespace()
    {
        while (_position < _text.Length && char.IsWhiteSpace(_text[_position])) _position++;
    }

    private void Expect(char expected)
    {
        if (_position >= _text.Length || _text[_position] != expected)
            throw new FormatException($"'{expected}' bekleniyordu");

        _position++;
    }

    /// <summary>Konumda verilen anahtar sozcuk varsa tuketir.</summary>
    private bool MatchKeyword(string keyword)
    {
        SkipWhitespace();

        if (_position + keyword.Length > _text.Length) return false;
        if (!_text.AsSpan(_position, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase)) return false;

        // Sonrasinda harf veya rakam gelmemeli ("modem" yakalanmasin).
        int after = _position + keyword.Length;
        if (after < _text.Length && char.IsAsciiLetterOrDigit(_text[after])) return false;

        _position = after;
        return true;
    }
}
