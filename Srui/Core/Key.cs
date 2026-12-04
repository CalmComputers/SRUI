namespace Srui;

/// <summary>A physical key, independent of modifier state. Wraps the flat
/// encoding shared with the <see cref="Keys"/> constants: named keys are
/// small integers, characters are 0x1000_0000 | codepoint, F-keys are
/// 0x2000_0000 | n.</summary>
public readonly record struct Key(uint Code)
{
    private const uint CharBase = 0x1000_0000;
    private const uint FBase = 0x2000_0000;
    private const uint BaseMask = 0xF000_0000;

    public static readonly Key Enter = new(1);
    public static readonly Key Escape = new(2);
    public static readonly Key Tab = new(3);
    public static readonly Key Space = new(4);
    public static readonly Key Up = new(5);
    public static readonly Key Down = new(6);
    public static readonly Key Left = new(7);
    public static readonly Key Right = new(8);
    public static readonly Key Home = new(9);
    public static readonly Key End = new(10);
    public static readonly Key Delete = new(11);
    public static readonly Key Backspace = new(12);
    public static readonly Key PageUp = new(13);
    public static readonly Key PageDown = new(14);
    public static readonly Key MediaPlayPause = new(15);
    public static readonly Key MediaNextTrack = new(16);
    public static readonly Key MediaPreviousTrack = new(17);
    public static readonly Key MediaStop = new(18);

    /// <summary>The Applications key, the context-menu key beside the
    /// right Windows key. Shift+F10 is its conventional twin on keyboards
    /// without one; a host that binds the one usually binds both.</summary>
    public static readonly Key Applications = new(23);

    /// <summary>The modifier keys as physical keys, left and right
    /// folded into one. They appear in the physical key stream only —
    /// a press of Shift on its own is a gesture an app may bind
    /// (<see cref="Widget.BindKey"/>, <see cref="SruiApp.UnhandledKey"/>)
    /// — and never in the logical stream: a modifier keydown maps to no
    /// input, and no <see cref="KeyCombo"/> has one as its key.</summary>
    public static readonly Key Shift = new(19);
    public static readonly Key Ctrl = new(20);
    public static readonly Key Alt = new(21);
    public static readonly Key Win = new(22);

    /// <summary>A character key. Callers normalize to ASCII lowercase where
    /// the input map does (typing, shortcuts).</summary>
    public static Key Char(char c) => new(CharBase | c);

    /// <summary>A character key from a full Unicode codepoint (astral
    /// characters ride the flat encoding unchanged).</summary>
    public static Key CharCode(uint codepoint) => new(CharBase | codepoint);

    /// <summary>F1..F12.</summary>
    public static Key F(byte n) => new(FBase | n);

    public bool IsChar(out char c)
    {
        if ((Code & BaseMask) == CharBase)
        {
            c = (char)(Code & ~BaseMask);
            return true;
        }
        c = default;
        return false;
    }

    public bool IsF(out byte n)
    {
        if ((Code & BaseMask) == FBase)
        {
            n = (byte)(Code & ~BaseMask);
            return true;
        }
        n = default;
        return false;
    }

    /// <summary>Human-readable name for speech: "enter", "page up", "f4", "s".</summary>
    public string DisplayName()
    {
        if (IsChar(out var c))
            return SpeechRenderer.SpeakChar(char.ToLowerInvariant(c).ToString());
        if (IsF(out var n))
            return $"f{n}";
        return Code switch
        {
            1 => "enter",
            2 => "escape",
            3 => "tab",
            4 => "space",
            5 => "up",
            6 => "down",
            7 => "left",
            8 => "right",
            9 => "home",
            10 => "end",
            11 => "delete",
            12 => "backspace",
            13 => "page up",
            14 => "page down",
            15 => "play pause",
            16 => "next track",
            17 => "previous track",
            18 => "stop",
            19 => "shift",
            20 => "control",
            21 => "alt",
            22 => "windows",
            23 => "applications",
            _ => "?",
        };
    }

    /// <summary>Canonical config name: "pageup", "f4", "s". "?" for keys
    /// with no config form.</summary>
    public string ConfigName()
    {
        if (IsChar(out var c))
            return char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c).ToString()
                : PunctuationName(c) ?? "?";
        if (IsF(out var n))
            return n is >= 1 and <= 12 ? $"f{n}" : "f?";
        return Code switch
        {
            1 => "enter",
            2 => "escape",
            3 => "tab",
            4 => "space",
            5 => "up",
            6 => "down",
            7 => "left",
            8 => "right",
            9 => "home",
            10 => "end",
            11 => "delete",
            12 => "backspace",
            13 => "pageup",
            14 => "pagedown",
            15 => "playpause",
            16 => "nexttrack",
            17 => "previoustrack",
            18 => "mediastop",
            23 => "applications",
            _ => "?",
        };
    }

    /// <summary>Config name → key. Accepts canonical names and common
    /// aliases ("esc", "del", "pgup"). Null when unknown.</summary>
    public static Key? FromConfigName(string s)
    {
        if (s.Length == 1 && char.IsAsciiLetterOrDigit(s[0]))
            return Char(char.ToLowerInvariant(s[0]));
        if (s.Length == 1 && PunctuationName(s[0]) is not null)
            return Char(s[0]);
        if (PunctuationChar(s) is { } punctuation)
            return Char(punctuation);
        if (s.Length >= 2 && s[0] == 'f' && byte.TryParse(s.AsSpan(1), out var n) && n is >= 1 and <= 12)
            return F(n);
        return s switch
        {
            "enter" or "return" => Enter,
            "escape" or "esc" => Escape,
            "tab" => Tab,
            "space" => Space,
            "up" => Up,
            "down" => Down,
            "left" => Left,
            "right" => Right,
            "home" => Home,
            "end" => End,
            "delete" or "del" => Delete,
            "backspace" => Backspace,
            "pageup" or "pgup" => PageUp,
            "pagedown" or "pgdn" or "pgdown" => PageDown,
            "playpause" => MediaPlayPause,
            "nexttrack" => MediaNextTrack,
            "previoustrack" or "prevtrack" => MediaPreviousTrack,
            "mediastop" or "stop" => MediaStop,
            "applications" or "apps" or "menu" => Applications,
            _ => null,
        };
    }

    /// <summary>Config names for the printable keys that are neither
    /// letters nor digits, named rather than written as themselves
    /// because "+" is the combo separator and a lone quote mark in a
    /// document is easy to misread. Parsing accepts the character too.</summary>
    private static string? PunctuationName(char c) => c switch
    {
        '\'' => "apostrophe",
        ',' => "comma",
        '.' => "period",
        '/' => "slash",
        '\\' => "backslash",
        ';' => "semicolon",
        '-' => "minus",
        '=' => "equals",
        '`' => "grave",
        '[' => "leftbracket",
        ']' => "rightbracket",
        '+' => "plus",
        _ => null,
    };

    private static char? PunctuationChar(string name) => name switch
    {
        "apostrophe" or "quote" => '\'',
        "comma" => ',',
        "period" or "dot" => '.',
        "slash" => '/',
        "backslash" => '\\',
        "semicolon" => ';',
        "minus" or "hyphen" or "dash" => '-',
        "equals" or "equal" => '=',
        "grave" or "backtick" or "backquote" => '`',
        "leftbracket" => '[',
        "rightbracket" => ']',
        "plus" => '+',
        _ => null,
    };
}

/// <summary>Which platform's keyboard conventions a combo's modifiers
/// follow. Under <see cref="Windows"/> the modifiers are the keys they
/// name. Under <see cref="Mac"/> the combo's Ctrl is the Command key (the
/// modifier macOS programs act with, as Ctrl is on Windows), Win is the
/// Control key, and Alt is the Option key; so a binding written once as
/// "ctrl+s" answers Ctrl+S on Windows and Command+S on macOS, and
/// copy/paste/undo follow each platform's keys. The windowed host picks
/// the convention of the platform it runs on (<see cref="SdlHost.Convention"/>);
/// headless apps default to Windows, so a test means the same on any
/// machine.</summary>
public enum KeyboardConvention
{
    Windows,
    Mac,
}

/// <summary>A key combined with modifier state. Carries both string forms
/// (spoken and config) and the framework's reservation verdict, so a bind
/// dialog needs nothing else.</summary>
public readonly record struct KeyCombo(Key Key, bool Ctrl, bool Alt, bool Shift, bool Win = false)
{
    public static KeyCombo Plain(Key key) => new(key, false, false, false);
    public static KeyCombo WithCtrl(Key key) => new(key, true, false, false);
    public static KeyCombo WithAlt(Key key) => new(key, false, true, false);
    public static KeyCombo WithShift(Key key) => new(key, false, false, true);
    public static KeyCombo CtrlShift(Key key) => new(key, true, false, true);
    public static KeyCombo AltShift(Key key) => new(key, false, true, true);

    /// <summary>The Windows key plus a key. Inside a window the OS
    /// claims many of these before any program sees them (Win+letter
    /// is the Windows shortcut range); their home is a system-wide
    /// hotkey (<see cref="ISystemHotkeys"/>), where Win+Alt is the range
    /// the OS leaves almost empty.</summary>
    public static KeyCombo WithWin(Key key) => new(key, false, false, false, true);
    public static KeyCombo WinAlt(Key key) => new(key, false, true, false, true);

    /// <summary>Whether any modifier is held.</summary>
    public bool HasModifier => Ctrl || Alt || Shift || Win;

    /// <summary>The logical input this combo's keydown produces under
    /// the default map, carrying the combo as its physical provenance —
    /// the mapping the SDL host and the test harness share, for a host
    /// that pumps its own platform events into a headless app. Null
    /// when the keydown yields no logical input by itself: an
    /// unmodified printable arrives as the text input that follows it,
    /// which the host sends as a TypeChar carrying this combo.</summary>
    public InputEvent? ToInput(KeyboardConvention convention = KeyboardConvention.Windows) =>
        Core.InputMapper.MapCombo(this, convention);

    /// <summary>From the flat (key, mods) encoding used by RawKey inputs.</summary>
    public static KeyCombo FromFlat(uint key, Mods mods) => new(
        new Key(key),
        (mods & Mods.Ctrl) != 0,
        (mods & Mods.Alt) != 0,
        (mods & Mods.Shift) != 0,
        (mods & Mods.Win) != 0);

    public (uint Key, Mods Mods) ToFlat() => (
        Key.Code,
        (Ctrl ? Mods.Ctrl : Mods.None) | (Alt ? Mods.Alt : Mods.None)
        | (Shift ? Mods.Shift : Mods.None) | (Win ? Mods.Win : Mods.None));

    /// <summary>The combo behind a logical input. Inputs from a real
    /// keyboard carry their physical provenance (the host stamps the
    /// combo that actually produced them) and that is returned verbatim —
    /// shift+backspace stays shift+backspace even though ctrl+backspace
    /// maps to the same logical kind. Synthetic inputs (tests, host
    /// injection) carry none, and fall back to the canonical reverse map
    /// under the default layout. Null when neither exists (SpeakFocus).</summary>
    public static KeyCombo? FromInput(in InputEvent input)
    {
        if (input.Key != 0)
            return FromFlat(input.Key, input.Mods);
        var ch = (char)input.Ch;
        return input.Kind switch
        {
            InputKind.NavigateNext => Plain(Key.Tab),
            InputKind.NavigatePrev => WithShift(Key.Tab),
            InputKind.TreeUp => WithAlt(Key.Up),
            InputKind.TreeDown => WithAlt(Key.Down),
            InputKind.TreeLeft => WithAlt(Key.Left),
            InputKind.TreeRight => WithAlt(Key.Right),
            InputKind.Shortcut => WithAlt(Key.CharCode(ToAsciiLowerCode(input.Ch))),

            InputKind.Activate => Plain(Key.Enter),
            InputKind.SecondaryActivate => WithShift(Key.Enter),
            InputKind.MoveUp or InputKind.MoveLineUp => Plain(Key.Up),
            InputKind.MoveDown or InputKind.MoveLineDown => Plain(Key.Down),
            InputKind.MoveLeft => Plain(Key.Left),
            InputKind.MoveRight => Plain(Key.Right),
            InputKind.MoveWordLeft => WithCtrl(Key.Left),
            InputKind.MoveWordRight => WithCtrl(Key.Right),
            InputKind.MoveToLineStart => Plain(Key.Home),
            InputKind.MoveToLineEnd => Plain(Key.End),
            InputKind.MoveToDocStart => WithCtrl(Key.Home),
            InputKind.MoveToDocEnd => WithCtrl(Key.End),

            InputKind.SelectLeft => WithShift(Key.Left),
            InputKind.SelectRight => WithShift(Key.Right),
            InputKind.SelectWordLeft => CtrlShift(Key.Left),
            InputKind.SelectWordRight => CtrlShift(Key.Right),
            InputKind.SelectToLineStart => WithShift(Key.Home),
            InputKind.SelectToLineEnd => WithShift(Key.End),
            InputKind.SelectToDocStart => CtrlShift(Key.Home),
            InputKind.SelectToDocEnd => CtrlShift(Key.End),
            InputKind.SelectLineUp => WithShift(Key.Up),
            InputKind.SelectLineDown => WithShift(Key.Down),
            InputKind.SelectAll => WithCtrl(Key.Char('a')),

            InputKind.TypeChar when ch == ' ' => Plain(Key.Space),
            InputKind.TypeChar => Plain(Key.CharCode(ToAsciiLowerCode(input.Ch))),
            InputKind.DeleteBackward => Plain(Key.Backspace),
            InputKind.DeleteForward => Plain(Key.Delete),
            InputKind.DeleteWordBackward => WithCtrl(Key.Backspace),
            InputKind.DeleteWordForward => WithCtrl(Key.Delete),

            InputKind.Undo => WithCtrl(Key.Char('z')),
            InputKind.Redo => WithCtrl(Key.Char('y')),
            InputKind.Copy => WithCtrl(Key.Char('c')),
            InputKind.Cut => WithCtrl(Key.Char('x')),
            InputKind.Paste => WithCtrl(Key.Char('v')),

            InputKind.Dismiss => Plain(Key.Escape),

            InputKind.RawKey => FromFlat(input.Key, input.Mods),

            _ => null, // SpeakFocus — synthetic, no physical key
        };
    }

    private static uint ToAsciiLowerCode(uint c) => c is >= 'A' and <= 'Z' ? c + 32 : c;

    /// <summary>Whether this combo matches the given logical input.</summary>
    public bool MatchesInput(in InputEvent input) => FromInput(input) == this;

    /// <summary>Spoken form: "windows control alt shift s". Modifier
    /// order: windows, control, alt, shift, then the key. Space-separated,
    /// lowercase.</summary>
    public string DisplayName() => DisplayName(KeyboardConvention.Windows);

    /// <summary>Spoken form under a convention. Windows: "windows control
    /// alt shift s". Mac names the keys the modifiers are there, in the
    /// order macOS menus list them: "control option shift command s"
    /// (Win, Alt, Shift, Ctrl).</summary>
    public string DisplayName(KeyboardConvention convention)
    {
        var result = new System.Text.StringBuilder();
        if (convention == KeyboardConvention.Mac)
        {
            if (Win) result.Append("control ");
            if (Alt) result.Append("option ");
            if (Shift) result.Append("shift ");
            if (Ctrl) result.Append("command ");
        }
        else
        {
            if (Win) result.Append("windows ");
            if (Ctrl) result.Append("control ");
            if (Alt) result.Append("alt ");
            if (Shift) result.Append("shift ");
        }
        result.Append(Key.DisplayName());
        return result.ToString();
    }

    public override string ToString() => DisplayName();

    /// <summary>Compact config form: "win+ctrl+shift+s", "alt+f2",
    /// "enter". Modifier order: win, ctrl, alt, shift, then key.
    /// Plus-separated, lowercase.</summary>
    public string ToConfigString()
    {
        var result = new System.Text.StringBuilder();
        if (Win) result.Append("win+");
        if (Ctrl) result.Append("ctrl+");
        if (Alt) result.Append("alt+");
        if (Shift) result.Append("shift+");
        result.Append(Key.ConfigName());
        return result.ToString();
    }

    /// <summary>Parse a config string like "ctrl+shift+s". False on an
    /// empty string, an unknown key, or more than one key part.</summary>
    public static bool TryParseConfig(string s, out KeyCombo combo)
    {
        combo = default;
        bool ctrl = false, alt = false, shift = false, win = false;
        string? keyPart = null;

        foreach (var raw in s.Split('+'))
        {
            var part = raw.Trim().ToLowerInvariant();
            switch (part)
            {
                case "ctrl" or "control": ctrl = true; break;
                case "alt": alt = true; break;
                case "shift": shift = true; break;
                case "win" or "windows": win = true; break;
                default:
                    if (keyPart is not null)
                        return false; // multiple key parts
                    keyPart = part;
                    break;
            }
        }

        if (keyPart is null)
            return false;
        var key = Key.FromConfigName(keyPart);
        if (key is null)
            return false;
        combo = new KeyCombo(key.Value, ctrl, alt, shift, win);
        return true;
    }

    /// <summary>If the combo is categorically unbindable — the framework
    /// itself consumes it — the spoken reason why; otherwise null. Key
    /// bindings are host policy, and this is the engine's whole
    /// contribution to hard conflicts: everything else, including combos
    /// like Ctrl+Tab or Escape that merely might collide with a cancel
    /// widget, is at most a soft conflict for the host to warn about (see
    /// <see cref="CautionReason"/> and <see cref="Widget.ReservesKey"/>).</summary>
    public string? ReservedReason => ReservedReasonUnder(KeyboardConvention.Windows);

    /// <summary><see cref="ReservedReason"/> under a convention. The Mac
    /// convention moves tree navigation from Alt+arrows to Command+Option+arrows
    /// (Ctrl+Alt+arrows in combo terms), since Option+Left/Right moves by
    /// word there.</summary>
    public string? ReservedReasonUnder(KeyboardConvention convention)
    {
        // Plain Tab / Shift+Tab: the focus ring must always work.
        if (Key == Key.Tab && !Ctrl && !Alt && !Win)
            return "Tab is reserved for moving between widgets";
        var arrow = Key == Key.Up || Key == Key.Down || Key == Key.Left || Key == Key.Right;
        // The Windows key (Control under the Mac convention) takes a
        // combo out of tree navigation.
        if (convention == KeyboardConvention.Mac)
            return arrow && Alt && Ctrl && !Shift && !Win
                ? "Command Option plus arrows is reserved for tree navigation"
                : null;
        return arrow && Alt && !Ctrl && !Shift && !Win
            ? "Alt plus arrows is reserved for tree navigation"
            : null;
    }

    /// <summary>If the combo is bindable but shared with the framework, the
    /// spoken caution a bind dialog says as it binds; otherwise null.
    /// Alt+letter is the mnemonic range: a widget shortcut on the same
    /// combo is matched before any host binding, so a binding there works
    /// everywhere except where a widget in the active layer claims the
    /// letter, and does that widget's shortcut instead.</summary>
    public string? CautionReason => CautionReasonUnder(KeyboardConvention.Windows);

    /// <summary><see cref="CautionReason"/> under a convention, which
    /// names Alt as macOS does under the Mac one.</summary>
    public string? CautionReasonUnder(KeyboardConvention convention)
    {
        if (!(Alt && !Ctrl && !Shift && !Win && Key.IsChar(out var c) && char.IsAsciiLetter(c)))
            return null;
        var alt = convention == KeyboardConvention.Mac ? "option" : "alt";
        return $"where a widget has {alt} plus this letter as its shortcut, that comes first";
    }
}
