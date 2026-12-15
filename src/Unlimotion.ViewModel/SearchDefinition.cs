using System;
using PropertyChanged;
using System.Text;
using Unlimotion.ViewModel.Search;

namespace Unlimotion.ViewModel;

[AddINotifyPropertyChangedInterface]
public class SearchDefinition
{
    public const int DefaultThrottleMs = 600;
    public static string NormalizeText(string s) => (s ?? string.Empty).ToLowerInvariant().Normalize(NormalizationForm.FormKC);
    internal static Func<string, bool>? CreateMatcher(string? text, bool fuzzy)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var words = NormalizeText(text.Trim()).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return null;
        return value =>
        {
            var source = NormalizeText(value);
            foreach (var word in words)
            {
                if (fuzzy ? !FuzzyMatcher.IsFuzzyMatch(source, word, FuzzyMatcher.GetMaxDistanceForWord(word))
                          : !source.Contains(word))
                    return false;
            }
            return true;
        };
    }

    public string? SearchText { get; set; } = "";
    public bool IsFuzzySearch { get; set; }
}
