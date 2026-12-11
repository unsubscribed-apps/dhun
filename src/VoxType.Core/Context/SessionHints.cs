using VoxType.Core.Learning;

namespace VoxType.Core.Context;

/// <summary>
/// What Dhun knows about where the words are going, gathered while the key goes down.
/// The engines use it as spelling help and style; none of it is ever pasted.
/// </summary>
public sealed record SessionHints
{
    public static readonly SessionHints None = new();

    public AppKind App { get; init; }

    public WritingStyle Style { get; init; }

    /// <summary>Names and terms seen near the cursor (<see cref="ScreenTerms"/>).</summary>
    public IReadOnlyList<string> ScreenTerms { get; init; } = [];

    /// <summary>The speaker's earlier fixes: what Gemini wrote and what they changed it to.</summary>
    public IReadOnlyList<LearnedCorrection> Corrections { get; init; } = [];

    /// <summary>The hints for a dictation into <paramref name="app"/>, with the text near the cursor reduced to names.</summary>
    /// <param name="privateField">A password field, a password manager or a private browser window: nothing on screen is used.</param>
    public static SessionHints For(Settings.AppSettings settings, AppKind app, string? textNearCursor, string? windowTitle, bool privateField = false) => new()
    {
        App = app,
        Style = settings.StyleFor(app),
        // A terminal shows command output, not names worth spelling.
        ScreenTerms = settings.ScreenHints && app != AppKind.Terminal && !privateField ? Context.ScreenTerms.Extract(textNearCursor, windowTitle) : [],
        // Off means off: past fixes stop going to Gemini too, not only the learning of new ones.
        Corrections = settings.LearnFromFixes ? settings.LearnedCorrections.OrderByDescending(fix => fix.Count).Take(20).ToList() : [],
    };
}
