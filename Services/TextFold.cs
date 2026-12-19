using System.Runtime.CompilerServices;

namespace Spotlight.Services;

/// <summary>
/// Arama karsilastirmalari icin metin "katlama" (folding).
///
/// Amac: kullanicinin Turkce karakter yazmak zorunda kalmamasi.
///   "gunluk"      -> "Günlük"
///   "yapiskan"    -> "Yapışkan"
///   "not defteri" -> "Not Defteri"
///
/// Tek karakterlik esleme oldugu icin milyonlarca kayitlik tarama dongusunde
/// ek ayirma (allocation) yapmadan kullanilabilir.
/// </summary>
public static class TextFold
{
    /// <summary>Karakteri kucuk harfe cevirir ve aksani/Turkce ozel harfi sadelestirir.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static char FoldChar(char c)
    {
        // ASCII hizli yolu
        if (c < 128)
            return c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;

        return c switch
        {
            // Turkce
            'ı' or 'İ' or 'I' => 'i',
            'ş' or 'Ş' => 's',
            'ğ' or 'Ğ' => 'g',
            'ü' or 'Ü' => 'u',
            'ö' or 'Ö' => 'o',
            'ç' or 'Ç' => 'c',

            // Sik gorulen diger Latin aksanlari
            'á' or 'à' or 'â' or 'ä' or 'ã' or 'å' or
            'Á' or 'À' or 'Â' or 'Ä' or 'Ã' or 'Å' => 'a',
            'é' or 'è' or 'ê' or 'ë' or
            'É' or 'È' or 'Ê' or 'Ë' => 'e',
            'í' or 'ì' or 'î' or 'ï' or
            'Í' or 'Ì' or 'Î' or 'Ï' => 'i',
            'ó' or 'ò' or 'ô' or 'õ' or
            'Ó' or 'Ò' or 'Ô' or 'Õ' => 'o',
            'ú' or 'ù' or 'û' or
            'Ú' or 'Ù' or 'Û' => 'u',
            'ñ' or 'Ñ' => 'n',

            _ => char.ToLowerInvariant(c)
        };
    }

    /// <summary>Tum metni katlar (katalog adlari ve sorgu terimleri icin).</summary>
    public static string Fold(string value)
    {
        if (value.Length == 0) return value;

        return string.Create(value.Length, value, static (span, source) =>
        {
            for (int i = 0; i < source.Length; i++)
                span[i] = FoldChar(source[i]);
        });
    }

    /// <summary>Katlanmis alt dizi aramasi. <paramref name="needle"/> katlanmis olmalidir.</summary>
    public static bool Contains(ReadOnlySpan<char> haystack, string needle)
    {
        int n = needle.Length;
        if (n == 0) return true;
        if (haystack.Length < n) return false;

        char first = needle[0];
        int last = haystack.Length - n;

        for (int i = 0; i <= last; i++)
        {
            if (FoldChar(haystack[i]) != first) continue;

            int j = 1;
            while (j < n && FoldChar(haystack[i + j]) == needle[j]) j++;

            if (j == n) return true;
        }

        return false;
    }

    /// <summary>Katlanmis onek karsilastirmasi.</summary>
    public static bool StartsWith(ReadOnlySpan<char> value, string prefix)
    {
        if (value.Length < prefix.Length) return false;

        for (int i = 0; i < prefix.Length; i++)
        {
            if (FoldChar(value[i]) != prefix[i]) return false;
        }

        return true;
    }

    /// <summary>Terim, bir kelimenin basinda mi geciyor? ("defteri" -> "Not Defteri")</summary>
    public static bool ContainsWordStart(ReadOnlySpan<char> value, string term)
    {
        for (int i = 0; i < value.Length; i++)
        {
            bool wordStart = i == 0 || value[i - 1] is ' ' or '-' or '_' or '.' or '(' or '[';
            if (!wordStart) continue;

            if (StartsWith(value[i..], term)) return true;
        }

        return false;
    }

    /// <summary>
    /// Alt dizi (subsequence) tabanli bulanik eslesme puanlamasi.
    /// <paramref name="foldedTerm"/> en az 2 karakter olmali ve katlanmis verilmelidir.
    /// Eslesmezse 0, eslesirse en az 1 dondurur.
    /// </summary>
    public static int FuzzyScore(ReadOnlySpan<char> haystack, string foldedTerm)
    {
        int m = foldedTerm.Length;
        if (m < 2 || haystack.Length < m)
            return 0;

        int termIdx = 0;
        int score = 10;
        int prevMatchIdx = -1;

        for (int i = 0; i < haystack.Length && termIdx < m; i++)
        {
            char raw = haystack[i];
            if (FoldChar(raw) != foldedTerm[termIdx])
                continue;

            bool isBoundary = i > 0 && (
                haystack[i - 1] is ' ' or '-' or '_' or '.' or '(' or '[' or '\\' or '/' ||
                (char.IsUpper(raw) && !char.IsUpper(haystack[i - 1])));

            if (termIdx == 0)
            {
                if (i == 0) score += 30;
                else if (isBoundary) score += 20;
            }
            else
            {
                int gap = i - prevMatchIdx - 1;
                if (gap == 0)
                {
                    score += 15;
                }
                else
                {
                    if (isBoundary) score += 5;
                    score -= Math.Min(gap, 20);
                }
            }

            prevMatchIdx = i;
            termIdx++;
        }

        if (termIdx < m)
            return 0;

        return Math.Max(1, score);
    }
}
