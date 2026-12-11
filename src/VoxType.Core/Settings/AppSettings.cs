using VoxType.Core.Context;
using VoxType.Core.Learning;
using VoxType.Core.Transcription;

namespace VoxType.Core.Settings;

public enum TriggerKey
{
    RightCtrl,

    /// <summary>Right Alt on Windows, Right Option on a Mac.</summary>
    RightAlt,
    CapsLock,

    /// <summary>Mac only.</summary>
    RightCommand,

    /// <summary>Fn (the globe key), Mac only.</summary>
    Function,
}

public enum ThemePreference
{
    System,
    Light,
    Dark,
}

/// <summary>How long the microphone stays open after a dictation, so the next one starts at once.</summary>
public enum MicrophoneReady
{
    /// <summary>Opened at the key press and closed a few seconds after. The first half second of speech may be lost.</summary>
    WhileDictating,

    /// <summary>Kept open for 10 minutes after each dictation.</summary>
    AfterUse,

    /// <summary>Always open while Dhun runs: no dictation ever waits for the microphone.</summary>
    Always,
}

public sealed class AppSettings
{
    /// <summary>2: microphones by endpoint ID (version 1 stored a WinMM device number, which changes when devices come and go).</summary>
    public const int CurrentVersion = 2;

    /// <summary>The settings format this file was written in, for migrations.</summary>
    public int Version { get; set; } = CurrentVersion;

    /// <summary>DPAPI-encrypted Gemini API key (base64). Read it with <see cref="SettingsStore.ResolveApiKey"/>.</summary>
    public string? ApiKeyProtected { get; set; }

    public TriggerKey Trigger { get; set; } = TriggerKey.RightCtrl;

    public bool SmartCleanup { get; set; } = true;

    public List<string> Vocabulary { get; set; } = [];

    /// <summary>BCP-47 hints. Empty means automatic detection.</summary>
    public List<string> LanguageCodes { get; set; } = [];

    /// <summary>The microphone's Windows endpoint ID, which survives reboots and replugging. Empty follows the Windows default.</summary>
    public string MicrophoneId { get; set; } = "";

    /// <summary>
    /// A cold microphone needs half a second or more before it sends sound (0.55 to 0.85 s on a Realtek array, 2026-10-17),
    /// so the first words of a dictation were lost. Keeping it open between dictations starts the next one at once.
    /// </summary>
    public MicrophoneReady MicrophoneReady { get; set; } = MicrophoneReady.AfterUse;

    /// <summary>A soft tick when a cold microphone starts sending sound, so you know when to talk.</summary>
    public bool ReadySound { get; set; } = true;

    public bool TerminalSingleLine { get; set; } = true;

    public bool TrailingSpace { get; set; } = true;

    public bool StartWithWindows { get; set; }

    /// <summary>Light or dark windows. System follows the Windows app theme.</summary>
    public ThemePreference Theme { get; set; } = ThemePreference.System;

    /// <summary>Editable in settings.json so a Google model rename is a config change, not a rebuild.</summary>
    public string Model { get; set; } = TranscriptionOptions.DefaultModel;

    /// <summary>Names near the cursor go to Gemini as spelling hints. Only the names, never the text around them.</summary>
    public bool ScreenHints { get; set; } = true;

    /// <summary>Fixes made right after a paste are added to the dictionary.</summary>
    public bool LearnFromFixes { get; set; } = true;

    /// <summary>"Scratch that", "change X to Y", "make it shorter" right after a paste edit that dictation.</summary>
    public bool VoiceEdits { get; set; } = true;

    /// <summary>The pill opens by the text cursor instead of at the bottom of the screen.</summary>
    public bool PillAtCursor { get; set; } = true;

    /// <summary>Keep the last 50 dictations, encrypted on this PC. Off until the user turns it on.</summary>
    public bool KeepHistory { get; set; }

    public WritingStyle ChatStyle { get; set; } = WritingStyle.Casual;

    public WritingStyle EmailStyle { get; set; } = WritingStyle.Formal;

    public WritingStyle AiChatStyle { get; set; } = WritingStyle.Prompt;

    public List<LearnedCorrection> LearnedCorrections { get; set; } = [];

    public WritingStyle StyleFor(AppKind app) => app switch
    {
        AppKind.Chat => ChatStyle,
        AppKind.Email => EmailStyle,
        AppKind.AiChat => AiChatStyle,
        _ => WritingStyle.Formal,
    };

    public AppSettings Clone()
    {
        var copy = (AppSettings)MemberwiseClone();
        copy.Vocabulary = [.. Vocabulary];
        copy.LanguageCodes = [.. LanguageCodes];
        copy.LearnedCorrections = LearnedCorrections.Select(fix => new LearnedCorrection { Heard = fix.Heard, Meant = fix.Meant, Count = fix.Count }).ToList();
        return copy;
    }
}
