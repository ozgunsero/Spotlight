using System.Globalization;

namespace Spotlight.Services.Indexing;

public enum SizeComparison
{
    Greater,
    GreaterOrEqual,
    Less,
    LessOrEqual
}

public sealed record SizeFilter(SizeComparison Op, long Bytes);

public enum DateFilterKind
{
    None,
    Today,
    Yesterday,
    ThisWeek,
    ThisMonth,
    ThisYear
}

public sealed record ParsedQuery(
    string[] IncludeTerms,
    string[] ExcludeTerms,
    string[] Extensions,
    bool OnlyFolders,
    bool OnlyFiles,
    SizeFilter? Size,
    DateFilterKind DateFilter)
{
    public bool HasMetadataFilters => Size is not null || DateFilter != DateFilterKind.None;

    public bool MatchesMetadata(long size, DateTime? modified, DateTime? now = null)
    {
        if (Size is not null)
        {
            bool sizeMatch = Size.Op switch
            {
                SizeComparison.Greater => size > Size.Bytes,
                SizeComparison.GreaterOrEqual => size >= Size.Bytes,
                SizeComparison.Less => size < Size.Bytes,
                SizeComparison.LessOrEqual => size <= Size.Bytes,
                _ => false
            };

            if (!sizeMatch)
                return false;
        }

        if (DateFilter != DateFilterKind.None)
        {
            if (modified is null)
                return false;

            DateTime reference = now ?? DateTime.Now;
            DateTime mod = modified.Value;

            if (mod.Kind == DateTimeKind.Utc && reference.Kind == DateTimeKind.Local)
                mod = mod.ToLocalTime();
            else if (mod.Kind == DateTimeKind.Local && reference.Kind == DateTimeKind.Utc)
                mod = mod.ToUniversalTime();

            bool dateMatch = DateFilter switch
            {
                DateFilterKind.Today => mod.Date == reference.Date,
                DateFilterKind.Yesterday => mod.Date == reference.Date.AddDays(-1),
                DateFilterKind.ThisWeek => mod.Date >= reference.Date.AddDays(-7) && mod.Date <= reference.Date,
                DateFilterKind.ThisMonth => mod.Year == reference.Year && mod.Month == reference.Month,
                DateFilterKind.ThisYear => mod.Year == reference.Year,
                _ => true
            };

            if (!dateMatch)
                return false;
        }

        return true;
    }
}

public static class QueryParser
{
    public static ParsedQuery Parse(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new ParsedQuery([], [], [], false, false, null, DateFilterKind.None);

        var includeTerms = new List<string>();
        var excludeTerms = new List<string>();
        var extensions = new List<string>();
        bool onlyFolders = false;
        bool onlyFiles = false;
        SizeFilter? sizeFilter = null;
        DateFilterKind dateFilter = DateFilterKind.None;

        foreach (string part in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith("ext:", StringComparison.OrdinalIgnoreCase))
            {
                string raw = part[4..];
                foreach (string item in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = item.Trim().TrimStart('.');
                    if (trimmed.Length > 0)
                        extensions.Add("." + TextFold.Fold(trimmed));
                }
                continue;
            }

            if (part.StartsWith("*.", StringComparison.Ordinal) && part.Length > 2)
            {
                string trimmed = part[2..].TrimStart('.');
                if (trimmed.Length > 0)
                    extensions.Add("." + TextFold.Fold(trimmed));
                continue;
            }

            if (part.StartsWith("size:", StringComparison.OrdinalIgnoreCase) &&
                TryParseSizeFilter(part[5..], out SizeFilter? parsedSize))
            {
                sizeFilter = parsedSize;
                continue;
            }

            if (part.StartsWith("dm:", StringComparison.OrdinalIgnoreCase) &&
                TryParseDateFilter(part[3..], out DateFilterKind parsedDate))
            {
                dateFilter = parsedDate;
                continue;
            }

            string foldedPart = TextFold.Fold(part);

            if (foldedPart is "folder:" or "type:folder" or "klasor:")
            {
                onlyFolders = true;
                continue;
            }

            if (foldedPart is "file:" or "type:file" or "dosya:")
            {
                onlyFiles = true;
                continue;
            }

            if (part.Length > 1 && part[0] == '-')
            {
                excludeTerms.Add(TextFold.Fold(part[1..]));
                continue;
            }

            includeTerms.Add(foldedPart);
        }

        return new ParsedQuery(
            includeTerms.ToArray(),
            excludeTerms.ToArray(),
            extensions.ToArray(),
            onlyFolders,
            onlyFiles,
            sizeFilter,
            dateFilter);
    }

    private static bool TryParseSizeFilter(string value, out SizeFilter? filter)
    {
        filter = null;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        SizeComparison op;
        ReadOnlySpan<char> rest;

        if (value.StartsWith(">=", StringComparison.Ordinal))
        {
            op = SizeComparison.GreaterOrEqual;
            rest = value.AsSpan(2);
        }
        else if (value.StartsWith("<=", StringComparison.Ordinal))
        {
            op = SizeComparison.LessOrEqual;
            rest = value.AsSpan(2);
        }
        else if (value.StartsWith('>'))
        {
            op = SizeComparison.Greater;
            rest = value.AsSpan(1);
        }
        else if (value.StartsWith('<'))
        {
            op = SizeComparison.Less;
            rest = value.AsSpan(1);
        }
        else
        {
            return false;
        }

        rest = rest.Trim();
        if (rest.IsEmpty)
            return false;

        int unitIndex = 0;
        while (unitIndex < rest.Length && (char.IsDigit(rest[unitIndex]) || rest[unitIndex] == '.'))
            unitIndex++;

        if (unitIndex == 0)
            return false;

        if (!double.TryParse(rest[..unitIndex], NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ||
            double.IsNaN(number) || double.IsInfinity(number) || number < 0)
        {
            return false;
        }

        string unit = rest[unitIndex..].Trim().ToString().ToLowerInvariant();
        long multiplier = unit switch
        {
            "" or "b" => 1L,
            "kb" => 1024L,
            "mb" => 1024L * 1024,
            "gb" => 1024L * 1024 * 1024,
            "tb" => 1024L * 1024 * 1024 * 1024,
            _ => -1L
        };

        if (multiplier < 0)
            return false;

        double total = number * multiplier;
        long bytes = total >= long.MaxValue ? long.MaxValue : (long)total;
        filter = new SizeFilter(op, bytes);
        return true;
    }

    private static bool TryParseDateFilter(string value, out DateFilterKind kind)
    {
        string folded = TextFold.Fold(value.Trim());
        kind = folded switch
        {
            "today" or "bugun" => DateFilterKind.Today,
            "yesterday" or "dun" => DateFilterKind.Yesterday,
            "thisweek" or "buhafta" => DateFilterKind.ThisWeek,
            "thismonth" or "buay" => DateFilterKind.ThisMonth,
            "thisyear" or "buyil" => DateFilterKind.ThisYear,
            _ => DateFilterKind.None
        };

        return kind != DateFilterKind.None;
    }
}
