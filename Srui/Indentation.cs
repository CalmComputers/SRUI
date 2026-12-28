namespace Srui;

/// <summary>What an indentation is counted in.</summary>
public enum IndentUnit
{
    Space,
    Tab,
}

/// <summary>How a multiline editor's indentation is reported when a
/// line is read whole and its indentation is not what the last one read
/// had.</summary>
public enum IndentReading
{
    /// <summary>Not at all. The default.</summary>
    Off,

    /// <summary>In words, before the line: "2 tab", "no space".</summary>
    Speech,

    /// <summary>As a short tone whose pitch rises with the
    /// indentation (<see cref="IndentTones"/>).</summary>
    Tones,

    /// <summary>Both.</summary>
    SpeechAndTones,
}

/// <summary>A line's leading whitespace: how many of what. Tabs count
/// as tabs only when there is nothing else; one space among them makes
/// it all spaces, a tab being worth <see cref="SpacesPerTab"/>. As news
/// (<see cref="AccessibilityEvent.TextNav.Indent"/> and its kin, and
/// <see cref="Fields.Indent"/>) a count of zero carries the unit that
/// was left, so a reader can say "no tab".</summary>
public readonly record struct Indentation(int Count, IndentUnit Unit)
{
    /// <summary>What a tab is worth where it is mixed with spaces, and
    /// in pitch.</summary>
    public const int SpacesPerTab = 4;

    /// <summary>The indentation as a width in spaces.</summary>
    public int Width => Unit == IndentUnit.Tab ? Count * SpacesPerTab : Count;

    /// <summary>The indentation of a line of text. An unindented line's
    /// is the default value.</summary>
    public static Indentation Of(ReadOnlySpan<char> line)
    {
        var spaces = 0;
        var tabs = 0;
        foreach (var c in line)
        {
            if (c == ' ')
                spaces++;
            else if (c == '\t')
                tabs++;
            else
                break;
        }
        return spaces == 0 && tabs > 0
            ? new Indentation(tabs, IndentUnit.Tab)
            : new Indentation(spaces + tabs * SpacesPerTab, IndentUnit.Space);
    }
}
