using VoxType.Core.Settings;

namespace VoxType.Core.Learning;

/// <summary>Turns fixes the speaker made into dictionary words and into examples for the next dictation.</summary>
public static class CorrectionMemory
{
    public const int MaxTerms = 100;
    public const int MaxCorrections = 50;

    /// <summary>Adds the fixes to <paramref name="settings"/>. Returns the words that are new to the dictionary.</summary>
    public static IReadOnlyList<string> Remember(AppSettings settings, IEnumerable<LearnedCorrection> fixes)
    {
        var added = new List<string>();
        foreach (var fix in fixes)
        {
            var known = settings.LearnedCorrections.FirstOrDefault(old =>
                old.Heard.Equals(fix.Heard, StringComparison.OrdinalIgnoreCase) && old.Meant.Equals(fix.Meant, StringComparison.Ordinal));
            if (known is not null) known.Count++;
            else settings.LearnedCorrections.Insert(0, new LearnedCorrection { Heard = fix.Heard, Meant = fix.Meant });

            if (settings.Vocabulary.Count < MaxTerms && !settings.Vocabulary.Contains(fix.Meant, StringComparer.Ordinal))
            {
                settings.Vocabulary.Add(fix.Meant);
                added.Add(fix.Meant);
            }
        }
        if (settings.LearnedCorrections.Count > MaxCorrections)
            settings.LearnedCorrections.RemoveRange(MaxCorrections, settings.LearnedCorrections.Count - MaxCorrections);
        return added;
    }
}
