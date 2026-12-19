using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using Spotlight.Models;

namespace Spotlight.Services.Calc;

/// <summary>
/// Doviz ve kripto para birimlerini (TRY, USD, EUR, GBP, BTC, ETH vb.)
/// cevrimici API onbellegi veya cevrimdisi yedek kurlar ile donusturur.
/// </summary>
public static class CurrencyConverterService
{
    private const int MaxQueryLength = 120;

    private static readonly CultureInfo TurkishCulture = CultureInfo.GetCultureInfo("tr-TR");
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(1);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    private const string FiatApiUrl = "https://open.er-api.com/v6/latest/USD";
    private const string CryptoApiUrl =
        "https://api.coingecko.com/api/v3/simple/price?ids=bitcoin,ethereum,solana,tether&vs_currencies=usd";

    private static string CacheFilePath => Path.Combine(AppPaths.CacheDirectory, "rates.json");

    // 1 USD karsiligi birim miktari (or. 1 USD = 35.5 TRY, 1 USD = 1/95000 BTC)
    private static readonly Dictionary<string, double> FallbackUsdRates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["USD"] = 1.0,
        ["TRY"] = 35.5,
        ["EUR"] = 0.92,
        ["GBP"] = 0.79,
        ["CHF"] = 0.88,
        ["JPY"] = 152.0,
        ["CAD"] = 1.40,
        ["AUD"] = 1.53,
        ["BTC"] = 1.0 / 95000.0,
        ["ETH"] = 1.0 / 3300.0,
        ["SOL"] = 1.0 / 210.0,
        ["USDT"] = 1.0
    };

    private static readonly Dictionary<string, string> CurrencyAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["tl"] = "TRY",
        ["try"] = "TRY",
        ["₺"] = "TRY",

        ["usd"] = "USD",
        ["dolar"] = "USD",
        ["$"] = "USD",

        ["eur"] = "EUR",
        ["euro"] = "EUR",
        ["€"] = "EUR",

        ["gbp"] = "GBP",
        ["sterlin"] = "GBP",
        ["£"] = "GBP",

        ["chf"] = "CHF",

        ["jpy"] = "JPY",
        ["yen"] = "JPY",

        ["cad"] = "CAD",
        ["aud"] = "AUD",

        ["btc"] = "BTC",
        ["bitcoin"] = "BTC",

        ["eth"] = "ETH",
        ["ethereum"] = "ETH",

        ["sol"] = "SOL",
        ["solana"] = "SOL",

        ["usdt"] = "USDT",
        ["tether"] = "USDT"
    };

    private static readonly HashSet<string> CryptoCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "BTC", "ETH", "SOL"
    };

    private static readonly object StateLock = new();
    private static Dictionary<string, double> _currentRates = new(FallbackUsdRates, StringComparer.OrdinalIgnoreCase);
    private static DateTimeOffset _lastUpdatedUtc = DateTimeOffset.MinValue;
    private static bool _isFallback = true;
    private static bool _diskLoaded;
    private static int _refreshInFlight;

    /// <summary>
    /// Hizli ve bloklamayan doviz/kripto donusumu yapar; onbellek bayatsa arka planda gunceller.
    /// </summary>
    public static bool TryConvert(string query, out SearchResultItem? result)
    {
        EnsureDiskCacheLoaded();

        Dictionary<string, double> ratesSnapshot;
        bool isFallback;
        bool needsRefresh;

        lock (StateLock)
        {
            ratesSnapshot = _currentRates;
            isFallback = _isFallback;
            needsRefresh = DateTimeOffset.UtcNow - _lastUpdatedUtc > CacheTtl;
        }

        if (needsRefresh && Interlocked.CompareExchange(ref _refreshInFlight, 1, 0) == 0)
        {
            _ = RefreshRatesInBackgroundAsync();
        }

        return TryConvertWithRates(query, ratesSnapshot, isFallback, out result);
    }

    /// <summary>
    /// Verilen USD tabanli kurlarla deterministik donusum yapar (birim testleri icin uygundur).
    /// <paramref name="usdRates"/> sozlugu 1 USD karsiligi birim miktarini tutar.
    /// </summary>
    public static bool TryConvertWithRates(
        string query,
        IReadOnlyDictionary<string, double> usdRates,
        bool isFallback,
        out SearchResultItem? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(query) || usdRates is null)
            return false;

        string trimmed = query.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxQueryLength)
            return false;

        if (!TryParseQuery(trimmed, out double amount, out string fromCode, out string toCode))
            return false;

        if (!usdRates.TryGetValue(fromCode, out double fromRate) ||
            !usdRates.TryGetValue(toCode, out double toRate) ||
            fromRate <= 0 || toRate <= 0 ||
            double.IsNaN(fromRate) || double.IsInfinity(fromRate) ||
            double.IsNaN(toRate) || double.IsInfinity(toRate))
        {
            return false;
        }

        double targetAmount = amount / fromRate * toRate;
        if (double.IsNaN(targetAmount) || double.IsInfinity(targetAmount))
            return false;

        string displayNumber = FormatTargetAmount(targetAmount, toCode, grouping: true);
        string copyText = FormatTargetAmount(targetAmount, toCode, grouping: false);
        string amountStr = FormatInputAmount(amount);

        string display = $"{displayNumber} {toCode}";
        string expression = $"{amountStr} {fromCode} → {toCode}" +
                            (isFallback ? " (çevrimdışı kur)" : "");

        result = new SearchResultItem
        {
            FullPath = copyText,
            FileName = display,
            CalculationCopyText = copyText,
            CalculationExpression = expression,
            ActionGlyph = "\uE8EF",
            Category = "Döviz & Kripto",
            CustomMeta = "Döviz",
            Size = -1,
            Rank = int.MaxValue - 1
        };
        return true;
    }

    private static bool TryParseQuery(
        string trimmed,
        out double amount,
        out string fromCode,
        out string toCode)
    {
        amount = 0;
        fromCode = string.Empty;
        toCode = string.Empty;

        // Opsiyonel ondeki sembol destegi (or. "$100 tl", "€250 try")
        if (trimmed[0] is '$' or '€' or '£' or '₺' &&
            trimmed.Length > 1 &&
            char.IsAsciiDigit(trimmed[1]))
        {
            string prefixAlias = trimmed[0].ToString();
            if (!TryResolveCurrency(prefixAlias, out fromCode))
                return false;

            if (!TryExtractLeadingNumber(trimmed.AsSpan(1), out amount, out ReadOnlySpan<char> afterNum))
                return false;

            string targetRaw = ExtractTargetAfterOptionalConnector(afterNum);
            return TryResolveCurrency(targetRaw, out toCode);
        }

        if (!TryExtractLeadingNumber(trimmed.AsSpan(), out amount, out ReadOnlySpan<char> rest))
            return false;

        if (!TrySplitCurrencies(rest, out string fromRaw, out string toRaw))
            return false;

        return TryResolveCurrency(fromRaw, out fromCode) &&
               TryResolveCurrency(toRaw, out toCode);
    }

    private static string ExtractTargetAfterOptionalConnector(ReadOnlySpan<char> rest)
    {
        if (rest.StartsWith("->", StringComparison.Ordinal))
            return rest[2..].Trim().ToString();

        if (rest.StartsWith("=", StringComparison.Ordinal))
            return rest[1..].Trim().ToString();

        string[] parts = rest.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1)
            return parts[0];

        if (parts.Length == 2 &&
            (parts[0].Equals("to", StringComparison.OrdinalIgnoreCase) ||
             parts[0].Equals("in", StringComparison.OrdinalIgnoreCase)))
        {
            return parts[1];
        }

        return string.Empty;
    }

    private static bool TrySplitCurrencies(
        ReadOnlySpan<char> rest,
        out string fromRaw,
        out string toRaw)
    {
        fromRaw = string.Empty;
        toRaw = string.Empty;

        if (rest.IndexOf("->", StringComparison.Ordinal) > 0)
            return TrySplitAroundOperator(rest, "->", out fromRaw, out toRaw);

        if (rest.IndexOf('=') > 0)
            return TrySplitAroundOperator(rest, "=", out fromRaw, out toRaw);

        string[] parts = rest.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3 &&
            (parts[1].Equals("to", StringComparison.OrdinalIgnoreCase) ||
             parts[1].Equals("in", StringComparison.OrdinalIgnoreCase)))
        {
            fromRaw = parts[0];
            toRaw = parts[2];
            return true;
        }

        if (parts.Length == 2)
        {
            fromRaw = parts[0];
            toRaw = parts[1];
            return true;
        }

        return false;
    }

    private static bool TrySplitAroundOperator(
        ReadOnlySpan<char> rest,
        string op,
        out string leftOut,
        out string rightOut)
    {
        leftOut = string.Empty;
        rightOut = string.Empty;

        int idx = rest.IndexOf(op, StringComparison.Ordinal);
        if (idx <= 0) return false;

        ReadOnlySpan<char> left = rest[..idx].Trim();
        ReadOnlySpan<char> right = rest[(idx + op.Length)..].Trim();
        if (left.IsEmpty || right.IsEmpty || ContainsWhitespace(left) || ContainsWhitespace(right))
            return false;

        leftOut = left.ToString();
        rightOut = right.ToString();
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

    private static bool TryExtractLeadingNumber(
        ReadOnlySpan<char> text,
        out double value,
        out ReadOnlySpan<char> rest)
    {
        value = 0;
        rest = default;

        int i = 0;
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

    private static bool TryResolveCurrency(string raw, out string code)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            code = string.Empty;
            return false;
        }

        string normalized = raw.Trim().Replace('İ', 'i').ToLowerInvariant();
        return CurrencyAliases.TryGetValue(normalized, out code!);
    }

    private static string FormatTargetAmount(double value, string toCode, bool grouping)
    {
        bool isCrypto = CryptoCodes.Contains(toCode);
        if (isCrypto || (value != 0 && Math.Abs(value) < 0.01))
        {
            string pattern = grouping ? "#,##0.000000" : "0.000000";
            return value.ToString(pattern, TurkishCulture);
        }

        string fiatPattern = grouping ? "#,##0.00" : "0.00";
        return value.ToString(fiatPattern, TurkishCulture);
    }

    private static string FormatInputAmount(double amount)
    {
        if (amount == Math.Floor(amount))
            return amount.ToString("#,##0", TurkishCulture);

        return amount.ToString("#,##0.##########", TurkishCulture);
    }

    private static void EnsureDiskCacheLoaded()
    {
        if (Volatile.Read(ref _diskLoaded))
            return;

        lock (StateLock)
        {
            if (_diskLoaded)
                return;

            _diskLoaded = true;
            try
            {
                string path = CacheFilePath;
                if (!File.Exists(path))
                    return;

                string json = File.ReadAllText(path);
                CachedRatesPayload? payload = JsonSerializer.Deserialize<CachedRatesPayload>(json);
                if (payload?.Rates is null || payload.Rates.Count == 0)
                    return;

                var merged = new Dictionary<string, double>(FallbackUsdRates, StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, double> kv in payload.Rates)
                {
                    if (kv.Value > 0 && !double.IsNaN(kv.Value) && !double.IsInfinity(kv.Value))
                        merged[kv.Key] = kv.Value;
                }

                _currentRates = merged;
                _lastUpdatedUtc = payload.UpdatedUtc;
                _isFallback = false;
            }
            catch
            {
                // Bozuk veya erisilemeyen onbellek durumunda yedek kurlarla devam edilir.
            }
        }
    }

    private static async Task RefreshRatesInBackgroundAsync()
    {
        try
        {
            var updated = new Dictionary<string, double>(_currentRates, StringComparer.OrdinalIgnoreCase);
            bool anySuccess = false;

            try
            {
                string fiatJson = await Http.GetStringAsync(FiatApiUrl).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(fiatJson);
                if (doc.RootElement.TryGetProperty("rates", out JsonElement ratesEl) &&
                    ratesEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty prop in ratesEl.EnumerateObject())
                    {
                        if (prop.Value.TryGetDouble(out double rate) && rate > 0)
                        {
                            updated[prop.Name.ToUpperInvariant()] = rate;
                            anySuccess = true;
                        }
                    }
                }
            }
            catch
            {
                // Fiat API basarisiz olursa mevcut/yedek kurlar korunur.
            }

            try
            {
                string cryptoJson = await Http.GetStringAsync(CryptoApiUrl).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(cryptoJson);

                anySuccess |= TryReadCoinGeckoRate(doc.RootElement, "bitcoin", "BTC", updated);
                anySuccess |= TryReadCoinGeckoRate(doc.RootElement, "ethereum", "ETH", updated);
                anySuccess |= TryReadCoinGeckoRate(doc.RootElement, "solana", "SOL", updated);
                anySuccess |= TryReadCoinGeckoRate(doc.RootElement, "tether", "USDT", updated);
            }
            catch
            {
                // Kripto API basarisiz olursa mevcut/yedek kurlar korunur.
            }

            if (!anySuccess)
                return;

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            lock (StateLock)
            {
                _currentRates = updated;
                _lastUpdatedUtc = nowUtc;
                _isFallback = false;
            }

            SaveCacheAtomically(new CachedRatesPayload
            {
                UpdatedUtc = nowUtc,
                Rates = updated
            });
        }
        catch
        {
            // Arka plan yenileme hatalari arama akisini bozmaz.
        }
        finally
        {
            Interlocked.Exchange(ref _refreshInFlight, 0);
        }
    }

    private static bool TryReadCoinGeckoRate(
        JsonElement root,
        string coinId,
        string symbol,
        Dictionary<string, double> target)
    {
        if (!root.TryGetProperty(coinId, out JsonElement coinEl) ||
            !coinEl.TryGetProperty("usd", out JsonElement usdEl) ||
            !usdEl.TryGetDouble(out double usdPrice) ||
            usdPrice <= 0)
        {
            return false;
        }

        // CoinGecko 1 coin = X USD verir; biz 1 USD = 1/X coin sakliyoruz.
        target[symbol] = 1.0 / usdPrice;
        return true;
    }

    private static void SaveCacheAtomically(CachedRatesPayload payload)
    {
        try
        {
            AppPaths.EnsureCreated();
            string path = CacheFilePath;
            string tempPath = path + ".tmp";
            string json = JsonSerializer.Serialize(payload);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            // Diske yazilamazsa bellek ici kurlar kullanilmaya devam eder.
        }
    }

    private sealed class CachedRatesPayload
    {
        public DateTimeOffset UpdatedUtc { get; set; }
        public Dictionary<string, double>? Rates { get; set; }
    }
}
