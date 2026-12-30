using System.Text;

namespace Srui;

/// <summary>What typing speaks as it lands. Gates insertion only:
/// deletions always speak what they removed — that is confirmation of
/// a destruction, not typing chatter.</summary>
public enum TypingEcho
{
    /// <summary>Every character, and the word it completed on a
    /// separator: "hello space". The default.</summary>
    Both,

    /// <summary>Every character; no completed words.</summary>
    Characters,

    /// <summary>Only the completed word, on the separator or Enter
    /// that finished it.</summary>
    Words,

    /// <summary>Nothing.</summary>
    None,
}

/// <summary>What the widget under a closed dialog announces when focus
/// returns to it. The user never left the widget, so this is
/// re-orientation rather than news, and how much of it to speak is an
/// experience curve: the full announcement re-anchors a user who lost
/// the thread while the dialog was up, the delta serves one who trusts
/// that silence means nothing changed, and nothing serves the expert
/// whose hands already know where they are. Whatever the mode, a
/// result the dialog announced before closing still speaks, and a
/// restore whose widget is gone reads in full as the recovery it
/// is.</summary>
public enum RestoreAnnouncement
{
    /// <summary>The normal focus announcement, under the same
    /// verbosity as any other focus. The default.</summary>
    Full,

    /// <summary>Only what changed while the dialog was open — value
    /// and state; an unchanged widget restores in silence.</summary>
    Changes,

    /// <summary>Nothing.</summary>
    None,
}

/// <summary>What the reference rendering speaks beyond the essentials.
/// Everything on is the default. A reader holds one instance
/// (<see cref="SpeechReader.Verbosity"/>) and the app mutates its
/// fields live; the renderer consults it per tick. Name, value, and
/// the actionable states (unavailable, required, warning) are never
/// suppressible — those are information, not verbosity.
/// <see cref="Restore"/> is the one whole-utterance switch, and it may
/// trim information: the return from a closed dialog is a
/// re-orientation the user can opt out of wholesale, not a fact they
/// never chose to hear.</summary>
public sealed class SpeechVerbosity
{
    /// <summary>Speak widget roles ("button", "slider").</summary>
    public bool Roles = true;

    /// <summary>Speak the widget's shortcut suffix ("alt h").</summary>
    public bool Shortcuts = true;

    /// <summary>Speak descriptions and the "with help" hint.</summary>
    public bool Extras = true;

    /// <summary>What typing speaks as it lands.</summary>
    public TypingEcho Echo = TypingEcho.Both;

    /// <summary>What the widget under a closed dialog announces when
    /// focus returns to it. Consulted by the engine at the tick end:
    /// under <see cref="RestoreAnnouncement.Changes"/> an unchanged
    /// widget produces no state at all, and under
    /// <see cref="RestoreAnnouncement.None"/> none ever does.</summary>
    public RestoreAnnouncement Restore = RestoreAnnouncement.Full;

    /// <summary>How a multiline editor's indentation is reported as
    /// lines are read. The words are the renderer's, the tones
    /// <see cref="IndentTones"/>'s; off by default.</summary>
    public IndentReading Indent = IndentReading.Off;
}

/// <summary>What a field renderer sees besides the value: the widget
/// the readout describes, whether the readout is a focus or item
/// arrival (a full reading, where a false state says nothing) or a
/// delta (where it says "not checked"), the verbosity, and the other
/// fields of the readout — or, for one the tick did not carry, the
/// widget's live value.</summary>
public sealed class ReadoutContext
{
    internal ReadoutContext(Widget widget, SpeechVerbosity verbosity, bool arrival, IReadOnlyList<AccessibilityEvent.FieldValue> fields)
    {
        Widget = widget;
        Verbosity = verbosity;
        IsArrival = arrival;
        _fields = fields;
    }

    /// <summary>Where the field being rendered was read from: the
    /// widget itself, or the item under its cursor.</summary>
    public FieldScope Scope { get; internal set; }

    private readonly IReadOnlyList<AccessibilityEvent.FieldValue> _fields;

    public Widget Widget { get; }

    public SpeechVerbosity Verbosity { get; }

    /// <summary>Whether the field being rendered is part of a full
    /// reading — every field of a widget focus arrived on, or of an
    /// item the cursor landed on, with the position — as against a
    /// delta: a field that changed under the user, which is news even
    /// when false. A control field carried beside an item arrival is a
    /// delta.</summary>
    public bool IsArrival { get; internal set; }

    /// <summary>A field's value: from this readout when the tick
    /// carried it, else read live from the widget or the item under its
    /// cursor. Default for a field that is absent.</summary>
    public T? Get<T>(Field<T> field)
    {
        foreach (var f in _fields)
            if (ReferenceEquals(f.Field, field))
                return f.Value is null ? default : (T)f.Value;
        if (Widget.TryGet(field, out var own))
            return own;
        if (Widget.CurrentItem is { } item && item.TryGet(field, out var fromItem))
            return fromItem;
        return default;
    }
}

/// <summary>Speech rendering — the reference rendering of a tick's
/// events to utterances. A tick's announcements and action events each
/// become one utterance, in order; its state (a focus arrival, an item
/// arrival, and the field values) becomes one utterance composed from
/// the fields in this renderer's order, each field through its own
/// small rendering function. The self-voicing <see cref="SpeechReader"/>
/// uses the shared <see cref="Default"/>; a program registers its own
/// fields' renderings on it
/// (<see cref="Register{T}(Field{T}, Func{ReadoutContext, T, string}, Field)"/>),
/// and its own
/// roles' words (<see cref="SetRoleName"/>). Braille and platform
/// readers ignore all of this and read the structured payloads
/// directly; tests assert against the rendering.</summary>
public sealed class SpeechRenderer
{
    private static readonly SpeechVerbosity Full = new();

    /// <summary>Maximum characters to announce verbatim for selections;
    /// beyond this we say "N characters selected".</summary>
    public const int SpeakLimit = 500;

    /// <summary>The renderer the speech reader and the test harness
    /// share. Registrations on it reach both.</summary>
    public static SpeechRenderer Default { get; } = new();

    private delegate string? FieldRenderer(ReadoutContext ctx, object? value);

    // Copy-on-write: a registration replaces the tables outright, so a
    // tick rendering on another thread (a test suite running classes
    // in parallel against the shared Default) never sees a table
    // change under it.
    private List<Field> _order = new();
    private Dictionary<Field, FieldRenderer> _renderers = new(ReferenceEqualityComparer.Instance);
    private Dictionary<(Role, Field), FieldRenderer> _roleRenderers = new();
    private Dictionary<Role, string> _roleNames = new(ReferenceEqualityComparer.Instance);

    public SpeechRenderer()
    {
        // NVDA order: name, role, value, states, description, shortcut —
        // with the fields that qualify a role beside it, and the item's
        // own fields around the value.
        Register(Fields.Name, static (_, v) => v);
        // The fields that qualify a role ("multi select list", "edit
        // read only multi line") are role words, and go with the role
        // when the verbosity drops it.
        Register(Fields.MultiSelect, static (ctx, v) => ctx.Verbosity.Roles && v ? "multi select" : null);
        Register(Fields.Role, (ctx, v) => ctx.Verbosity.Roles ? RoleName(v) : null);
        // The shared tables are read without a lock: a rendering holds
        // the references it started with.
        Register(Fields.ReadOnly, static (ctx, v) =>
            !ctx.Verbosity.Roles ? null : v ? "read only" : ctx.IsArrival ? null : "editable");
        Register(Fields.Multiline, static (ctx, v) => ctx.Verbosity.Roles && v ? "multi line" : null);
        Register(Fields.Indent, static (ctx, v) => IndentWords(v, ctx.Verbosity));
        Register(Fields.Value, static (ctx, v) =>
        {
            if (ctx.Get(Fields.SelectedText) is not null)
                return null;
            // Whitespace alone, in a box of code.
            if (ctx.Scope == FieldScope.Control && v is not null
                && ctx.Widget is EditBox box && box.ReadsBlank(v))
                return "blank";
            // The indentation was just said: the line follows without
            // it, and a line of nothing else has been read.
            if (v is not null && IndentWords(ctx.Get(Fields.Indent), ctx.Verbosity) is not null)
                return v.TrimStart(' ', '\t');
            // An empty line on a control (an edit box, a shortcut field
            // with no combo) is "blank"; an item's empty line is nothing.
            if (v is null || v.Length == 0)
                return ctx.Scope == FieldScope.Control ? "blank" : null;
            return v;
        });
        // Null only ever arrives as a delta: the selection went.
        Register(Fields.SelectedText, static (_, v) => v is null ? "Selection removed" : $"selected {v}");
        Register(Fields.Expanded, static (ctx, v) =>
            ctx.Get(Fields.ChildCount) > 0 && ctx.Get(Fields.ExpansionHidden) != true
                ? (v ? "expanded" : "collapsed")
                : null);
        Register(Fields.Checked, static (ctx, v) => v switch
        {
            true => "checked",
            false when ReferenceEquals(ctx.Widget.Role, Role.CheckBox) || !ctx.IsArrival => "not checked",
            _ => null,
        });
        Register(Fields.Number, static (ctx, v) => $"{v}{ctx.Get(Fields.Unit)}");
        Register(Fields.Unit, static (_, _) => null);
        Register(Fields.Min, static (_, _) => null);
        Register(Fields.Max, static (_, _) => null);
        Register(Fields.Position, static (_, v) => v is { } p ? $"{p.Index + 1} of {p.Total}" : null);
        // A branch's count closes its line, in brackets: "Vanilla
        // expanded 2 of 5 (2)". A leaf says nothing.
        Register(Fields.ChildCount, static (_, v) => v > 0 ? $"({v})" : null);
        // The grid's own scheme named the cell; the name is the words,
        // unless the scheme's axes speak for themselves.
        Register(Fields.Coordinate, static (ctx, v) =>
            ctx.Get(Fields.Row) is null && ctx.Get(Fields.Column) is null ? v?.Name : null);
        Register(Fields.Row, static (_, v) => v);
        Register(Fields.Column, static (_, v) => v);
        // The mask is learned on arrival; switching it mid-session is
        // the program's prompt to explain, not the field's.
        Register(Fields.Password, static (ctx, v) => v && ctx.IsArrival ? "protected" : null);
        Register(Fields.Filter, static (_, v) => v is { Length: > 0 } ? $"filter {v}" : "no filter");
        Register(Fields.Count, static (ctx, v) =>
            v == 0 ? (ReferenceEquals(ctx.Widget.Role, Role.FilterList) ? "no results" : "empty") : null);
        Register(Fields.Level, static (_, _) => null);
        Register(Fields.Disabled, static (ctx, v) => v ? "unavailable" : ctx.IsArrival ? null : "available");
        Register(Fields.Required, static (ctx, v) => v ? "required" : ctx.IsArrival ? null : "not required");
        Register(Fields.Warning, static (ctx, v) => v ? "warning" : ctx.IsArrival ? null : "warning cleared");
        Register(Fields.WithHelp, static (ctx, v) =>
            !ctx.Verbosity.Extras ? null : v ? "with help" : ctx.IsArrival ? null : "help removed");
        Register(Fields.Description, static (ctx, v) =>
            ctx.Verbosity.Extras && v.Length != 0 ? v : null);
        Register(Fields.Shortcuts, static (ctx, v) =>
            ctx.Verbosity.Shortcuts && v.Count != 0 ? v[0].DisplayName(ctx.Widget.App.KeyboardConvention) : null);

        SetRoleName(Role.FilterList, "list");
    }

    /// <summary>Install (or replace) the rendering of a field: given the
    /// context and the value, the words, or null for nothing. The value
    /// is null only for a delta saying the field went absent. A field
    /// new to this reader takes its place after <paramref name="after"/>
    /// when given, else the place its declaration asked for
    /// (<see cref="Field.After"/>, <see cref="Field.Before"/>), else the
    /// end. A field with no registration speaks its value when that is
    /// a string, and nothing otherwise, at the declared place.</summary>
    public void Register<T>(Field<T> field, Func<ReadoutContext, T, string?> render, Field? after = null)
    {
        lock (_registration)
        {
            var renderers = new Dictionary<Field, FieldRenderer>(_renderers, ReferenceEqualityComparer.Instance)
            {
                [field] = Wrap(render),
            };
            var order = new List<Field>(_order);
            if (!order.Contains(field))
            {
                var at = after is null ? -1 : order.IndexOf(after);
                if (at >= 0)
                    order.Insert(at + 1, field);
                else if (!Place(order, field))
                    order.Add(field);
            }
            _renderers = renderers;
            _order = order;
        }
    }

    /// <summary>Install a role's own wording for a field, ahead of the
    /// field's general rendering on widgets of that role: a search
    /// box's empty query is "blank" where a filter list's is "no
    /// filter".</summary>
    public void Register<T>(Role role, Field<T> field, Func<ReadoutContext, T, string?> render)
    {
        lock (_registration)
            _roleRenderers = new Dictionary<(Role, Field), FieldRenderer>(_roleRenderers)
            {
                [(role, field)] = Wrap(render),
            };
    }

    private static FieldRenderer Wrap<T>(Func<ReadoutContext, T, string?> render) =>
        (ctx, v) => render(ctx, v is null ? default! : (T)v);

    /// <summary>Put a field into an order at its declared place. False
    /// when it declares none, or its anchor is not there yet.</summary>
    private static bool Place(List<Field> order, Field field)
    {
        if (field.After is { } after && order.IndexOf(after) is var a and >= 0)
        {
            order.Insert(a + 1, field);
            return true;
        }
        if (field.Before is { } before && order.IndexOf(before) is var b and >= 0)
        {
            order.Insert(b, field);
            return true;
        }
        return false;
    }

    private readonly object _registration = new();

    /// <summary>What a role is called; unset roles speak their name.</summary>
    public void SetRoleName(Role role, string name)
    {
        lock (_registration)
            _roleNames = new Dictionary<Role, string>(_roleNames, ReferenceEqualityComparer.Instance) { [role] = name };
    }

    private string? RoleName(Role role)
    {
        var name = _roleNames.TryGetValue(role, out var custom) ? custom : role.Name;
        return name.Length == 0 ? null : name;
    }

    // ── A tick ──

    /// <summary>Render a tick's events to utterances: announcements and
    /// action events one each, in order, and the state as one readout
    /// composed from its fields.</summary>
    public List<string> RenderTick(IReadOnlyList<AccessibilityEvent> events, SpeechVerbosity? verbosity = null)
    {
        verbosity ??= Full;
        var result = new List<string>();
        AccessibilityEvent.FocusArrived? focus = null;
        AccessibilityEvent.ItemArrived? item = null;
        Boundary? boundary = null;
        List<AccessibilityEvent.FieldValue>? fields = null;
        Widget? widget = null;

        void Flush()
        {
            if (widget is null)
                return;
            var text = RenderReadout(widget, focus, item, boundary, fields ?? [], verbosity);
            if (text is not null)
                result.Add(text);
            focus = null;
            item = null;
            boundary = null;
            fields = null;
            widget = null;
        }

        foreach (var e in events)
        {
            switch (e)
            {
                case AccessibilityEvent.FocusArrived f:
                    Flush();
                    widget = f.Widget;
                    focus = f;
                    break;
                case AccessibilityEvent.ItemArrived i:
                    widget ??= i.Widget;
                    item = i;
                    break;
                case AccessibilityEvent.BoundaryHit b:
                    widget ??= b.Widget;
                    boundary = b.Edge;
                    break;
                case AccessibilityEvent.FieldValue v:
                    widget ??= v.Widget;
                    (fields ??= []).Add(v);
                    break;
                default:
                    Flush();
                    if (RenderAction(e, verbosity) is { } text)
                        result.Add(text);
                    break;
            }
        }
        Flush();
        return result;
    }

    /// <summary>One readout: context, the edge, then the fields in the
    /// renderer's order.</summary>
    private string? RenderReadout(
        Widget widget, AccessibilityEvent.FocusArrived? focus, AccessibilityEvent.ItemArrived? item,
        Boundary? boundary, List<AccessibilityEvent.FieldValue> fields, SpeechVerbosity verbosity)
    {
        var sb = new StringBuilder(64);
        void Append(string? part)
        {
            if (string.IsNullOrEmpty(part))
                return;
            if (sb.Length != 0)
                sb.Append(' ');
            sb.Append(part);
        }

        if (focus is not null)
            foreach (var entry in focus.Context)
            {
                if (ReferenceEquals(entry.Role, Role.Label))
                    Append(entry.Name);
                else if (entry.Name is null)
                    Append(RoleName(entry.Role));
                else
                    Append($"{entry.Name} {RoleName(entry.Role)}".TrimEnd());
            }
        Append(boundary switch
        {
            Boundary.Top => "top,",
            Boundary.Bottom => "bottom,",
            Boundary.Left => "left,",
            Boundary.Right => "right,",
            _ => null,
        });

        var ctx = new ReadoutContext(widget, verbosity, focus is not null, fields);
        var renderers = _renderers;
        var roleRenderers = _roleRenderers;
        var implied = widget.Role.Implies;
        foreach (var field in OrderFor(fields))
        {
            foreach (var f in fields)
            {
                if (!ReferenceEquals(f.Field, field))
                    continue;
                // A field the role's word already states is not said
                // again.
                if (implied.Count != 0 && f.Scope == FieldScope.Control && implied.Contains(field))
                    continue;
                ctx.IsArrival = focus is not null
                    || (item is not null && (f.Scope == FieldScope.Item || Fields.IsPlace(f.Field)));
                ctx.Scope = f.Scope;
                if (roleRenderers.Count != 0 && roleRenderers.TryGetValue((widget.Role, field), out var own))
                    Append(own(ctx, f.Value));
                else if (renderers.TryGetValue(field, out var render))
                    Append(render(ctx, f.Value));
                // A field with no rendering registered: a string speaks
                // as it is (a program's composed line), anything else is
                // silent until the program says how it sounds.
                else if (f.Value is string text)
                    Append(text);
            }
        }
        return sb.Length == 0 ? null : sb.ToString();
    }

    /// <summary>The reader's order, with the tick's unregistered fields
    /// placed by their declarations — after or before the field they
    /// name, anchors resolved in any order — and the rest at the end.</summary>
    private IReadOnlyList<Field> OrderFor(List<AccessibilityEvent.FieldValue> fields)
    {
        var order = _order;
        List<Field>? extra = null;
        foreach (var f in fields)
            if (!order.Contains(f.Field) && (extra is null || !extra.Contains(f.Field)))
                (extra ??= []).Add(f.Field);
        if (extra is null)
            return order;
        var placed = new List<Field>(order);
        for (var progress = true; progress && extra.Count != 0;)
        {
            progress = false;
            for (var i = extra.Count - 1; i >= 0; i--)
                if (Place(placed, extra[i]))
                {
                    extra.RemoveAt(i);
                    progress = true;
                }
        }
        placed.AddRange(extra);
        return placed;
    }

    /// <summary>Render one announcement or action event to an
    /// utterance. Null when there is nothing to say.</summary>
    public string? RenderAction(AccessibilityEvent ev, SpeechVerbosity? verbosity = null)
    {
        verbosity ??= Full;
        switch (ev)
        {
            case AccessibilityEvent.Typing(_, var grapheme, var lastWord, var kind):
            {
                // On a word boundary the just-completed word is echoed
                // before the separator: "hello space". Echo gates
                // insertion only; deletions always speak. For deletes,
                // grapheme is already in spoken form (SpeakChar passes
                // multi-char strings through unchanged).
                var chars = verbosity.Echo is TypingEcho.Both or TypingEcho.Characters;
                var words = verbosity.Echo is TypingEcho.Both or TypingEcho.Words;
                return kind switch
                {
                    TypingKind.Insert when words && lastWord is not null && chars =>
                        $"{lastWord} {SpeakChar(grapheme)}",
                    TypingKind.Insert when words && lastWord is not null => lastWord,
                    TypingKind.Insert when chars && grapheme.Length != 0 => SpeakChar(grapheme),
                    TypingKind.Insert => null,
                    TypingKind.Delete when grapheme.Length != 0 => SpeakChar(grapheme),
                    TypingKind.Delete => null,
                    TypingKind.DeleteWord => lastWord,
                    _ => null,
                };
            }

            case AccessibilityEvent.TextNav(_, _, var context, _, var boundary) nav:
                context = Indented(nav.Indent, context, verbosity);
                return boundary switch
                {
                    Boundary.Top => $"Top, {context}",
                    Boundary.Bottom => $"Bottom, {context}",
                    _ => context,
                };

            case AccessibilityEvent.Selection(_, var delta, var kind) selection:
                delta = Indented(selection.Indent, delta, verbosity);
                return kind switch
                {
                    SelectionKind.Selected or SelectionKind.All => $"{delta} selected",
                    SelectionKind.Unselected => $"{delta} unselected",
                    _ => "Selection removed",
                };

            case AccessibilityEvent.Clipboard(_, var op):
                return op switch
                {
                    ClipboardOp.Copy => "Copy",
                    ClipboardOp.Cut => "Cut",
                    _ => "Paste",
                };

            case AccessibilityEvent.EditNoop(_, var kind, var context) noop:
                context = Indented(noop.Indent, context ?? "", verbosity);
                return kind switch
                {
                    EditNoopKind.NoText => "No text",
                    EditNoopKind.NothingToSelect => "Nothing to select",
                    EditNoopKind.NothingToDelete => "Nothing to delete",
                    EditNoopKind.NothingToUndo => "Nothing to undo",
                    EditNoopKind.NothingToRedo => "Nothing to redo",
                    EditNoopKind.SelectedToTop => $"Already selected to top, {context}",
                    _ => $"Already selected to bottom, {context}",
                };

            // Where the user now stands — the selection that came back,
            // or the line as it now reads.
            case AccessibilityEvent.UndoRedo(_, var context, var selected, _) undo:
                return selected ? $"selected {context}" : Indented(undo.Indent, context, verbosity);

            case AccessibilityEvent.Announce(var text, _):
                return text;

            default:
                return null;
        }
    }

    /// <summary>An indentation in words: "tab", "2 tab", "no tab". Null
    /// when there is none to report or the verbosity keeps it out of
    /// speech.</summary>
    private static string? IndentWords(Indentation? indent, SpeechVerbosity verbosity)
    {
        if (indent is not (var count, var unit)
            || verbosity.Indent is not (IndentReading.Speech or IndentReading.SpeechAndTones))
            return null;
        var name = unit == IndentUnit.Tab ? "tab" : "space";
        return count switch
        {
            0 => $"no {name}",
            1 => name,
            _ => $"{count} {name}",
        };
    }

    /// <summary>A line with its indentation said before it in place of
    /// the whitespace itself, or as it is when there is nothing to
    /// say.</summary>
    private static string Indented(Indentation? indent, string line, SpeechVerbosity verbosity)
    {
        if (IndentWords(indent, verbosity) is not { } words)
            return line;
        var rest = line.TrimStart(' ', '\t');
        return rest.Length == 0 ? words : $"{words} {rest}";
    }

    /// <summary>Speak a character with punctuation expansion and case
    /// handling: "a" → "a", "A" → "cap A", " " → "space", "." → "dot",
    /// "\n" → "new line". Multi-char graphemes pass through unchanged.</summary>
    public static string SpeakChar(string ch) =>
        ch.Length == 1 ? SpeakSingleChar(ch[0]) : ch;

    private static string SpeakSingleChar(char c) => c switch
    {
        ' ' => "space",
        '\n' => "new line",
        '\t' => "tab",
        '\r' => "return",

        '.' => "dot",
        ',' => "comma",
        ';' => "semicolon",
        ':' => "colon",
        '!' => "bang",
        '?' => "question",
        '\'' => "tick",
        '"' => "quote",
        '(' => "left paren",
        ')' => "right paren",
        '[' => "left bracket",
        ']' => "right bracket",
        '{' => "left brace",
        '}' => "right brace",
        '<' => "less",
        '>' => "greater",
        '/' => "slash",
        '\\' => "backslash",
        '|' => "bar",
        '@' => "at",
        '#' => "number",
        '$' => "dollar",
        '%' => "percent",
        '^' => "caret",
        '&' => "and",
        '*' => "star",
        '-' => "dash",
        '_' => "line",
        '+' => "plus",
        '=' => "equals",
        '~' => "tilde",
        '`' => "graav",

        >= 'A' and <= 'Z' => $"cap {c}",

        _ => c.ToString(),
    };
}
