using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Spotlight.Services;

namespace Spotlight.Converters;

/// <summary>
/// TextBlock üzerinde arama sorgusu terimlerini (katlanmis alt dize veya bulanik alt dizi)
/// AccentBrush + SemiBold ile vurgular.
/// </summary>
public static class HighlightTextBehavior
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.RegisterAttached(
            "Text",
            typeof(string),
            typeof(HighlightTextBehavior),
            new PropertyMetadata(null, OnPropertyChanged));

    public static readonly DependencyProperty QueryProperty =
        DependencyProperty.RegisterAttached(
            "Query",
            typeof(string),
            typeof(HighlightTextBehavior),
            new PropertyMetadata(null, OnPropertyChanged));

    public static string? GetText(DependencyObject obj) => (string?)obj.GetValue(TextProperty);
    public static void SetText(DependencyObject obj, string? value) => obj.SetValue(TextProperty, value);

    public static string? GetQuery(DependencyObject obj) => (string?)obj.GetValue(QueryProperty);
    public static void SetQuery(DependencyObject obj, string? value) => obj.SetValue(QueryProperty, value);

    private static void OnPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock textBlock)
            return;

        string text = GetText(textBlock) ?? string.Empty;
        string? query = GetQuery(textBlock);

        textBlock.Inlines.Clear();

        if (text.Length == 0 || string.IsNullOrWhiteSpace(query))
        {
            textBlock.Text = text;
            return;
        }

        string[] terms = ExtractFoldedTerms(query);
        if (terms.Length == 0)
        {
            textBlock.Text = text;
            return;
        }

        string foldedText = TextFold.Fold(text);
        bool[] highlighted = new bool[text.Length];
        bool anyMatch = false;

        foreach (string term in terms)
        {
            if (MarkSubstringMatches(foldedText, term, highlighted))
            {
                anyMatch = true;
            }
            else if (term.Length >= 2 && MarkSubsequenceMatches(foldedText, term, highlighted))
            {
                anyMatch = true;
            }
        }

        if (!anyMatch)
        {
            textBlock.Text = text;
            return;
        }

        int i = 0;
        while (i < text.Length)
        {
            bool isHighlighted = highlighted[i];
            int start = i;
            while (i < text.Length && highlighted[i] == isHighlighted)
                i++;

            var run = new Run(text.Substring(start, i - start));
            if (isHighlighted)
            {
                run.FontWeight = FontWeights.SemiBold;
                run.SetResourceReference(TextElement.ForegroundProperty, "AccentBrush");
            }

            textBlock.Inlines.Add(run);
        }
    }

    private static string[] ExtractFoldedTerms(string query) =>
        query
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !part.StartsWith("ext:", StringComparison.OrdinalIgnoreCase)
                        && !(part.StartsWith("*.", StringComparison.Ordinal) && part.Length > 2))
            .Select(TextFold.Fold)
            .Where(t => t.Length > 0)
            .ToArray();

    private static bool MarkSubstringMatches(string foldedText, string term, bool[] highlighted)
    {
        bool found = false;
        int index = 0;

        while (index <= foldedText.Length - term.Length)
        {
            int match = foldedText.IndexOf(term, index, StringComparison.Ordinal);
            if (match < 0)
                break;

            for (int k = 0; k < term.Length; k++)
                highlighted[match + k] = true;

            found = true;
            index = match + term.Length;
        }

        return found;
    }

    private static bool MarkSubsequenceMatches(string foldedText, string term, bool[] highlighted)
    {
        int[] positions = new int[term.Length];
        int termIdx = 0;

        for (int i = 0; i < foldedText.Length && termIdx < term.Length; i++)
        {
            if (foldedText[i] == term[termIdx])
            {
                positions[termIdx++] = i;
            }
        }

        if (termIdx < term.Length)
            return false;

        foreach (int pos in positions)
            highlighted[pos] = true;

        return true;
    }
}
