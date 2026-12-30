namespace Srui.Core;

/// <summary>Persistent state for a text editor widget: rope content,
/// cursor, selection, and the sticky column for vertical navigation.
/// Every mutation and movement returns its speech feedback. All positions
/// are UTF-16 code-unit indices.</summary>
internal sealed class EditorState
{
    public Rope Rope;
    /// <summary>Cursor position.</summary>
    public int Cursor;
    /// <summary>Selection as (anchor, cursor). Anchor is the fixed end.</summary>
    public (int Anchor, int Cursor)? Selection;
    private int? _preferredColumn;

    /// <summary>The column vertical movement aims for (offset from line
    /// start). Kept as it was across lines too short to have it. Null
    /// once anything but vertical movement has happened, and setting it
    /// at all forgets <see cref="_leftAt"/>.</summary>
    public int? PreferredColumn
    {
        get => _preferredColumn;
        set
        {
            _preferredColumn = value;
            _leftAt = null;
        }
    }

    /// <summary>When indentation is skipped: where the cursor was when
    /// this run of Up and Down began. The run lands there again if it
    /// comes back to that line.</summary>
    private int? _leftAt;

    public bool Multiline;
    public bool ReadOnly;

    /// <summary>A code box: lines are entered at their text rather than
    /// their indentation. See <see cref="EditBox.SkipIndentation"/>.</summary>
    public bool SkipIndentation;

    /// <summary>A password field: every spoken form of the text - the
    /// value, typing echo, navigation, selection, undo - is one star
    /// per character, and copy and cut are refused. The text itself is
    /// untouched; the program reads it as usual.</summary>
    public bool Masked;

    /// <summary>Text as the user hears it: itself, or one star per
    /// grapheme when <see cref="Masked"/>. Applied before speech
    /// expansion, so a single masked character still speaks as
    /// "star".</summary>
    public string Spoken(string text) =>
        Masked && text.Length != 0
            ? new string('*', new System.Globalization.StringInfo(text).LengthInTextElements)
            : text;

    /// <summary>Undo history. Recording rides <see cref="Splice"/>, so
    /// every mutation path participates; <see cref="SetText"/> clears it.</summary>
    public readonly UndoHistory History = new();

    /// <summary>Operation-scope nesting (a selection delete inside an
    /// insert); only the outermost scope reaches the history.</summary>
    private int _opDepth;

    public EditorState(string text, bool multiline)
    {
        Rope = new Rope(text);
        Multiline = multiline;
    }

    // ── The splice chokepoint ──

    private void BeginOp(bool bulk)
    {
        if (_opDepth++ == 0)
            History.BeginOp(Cursor, Selection, bulk);
    }

    private void EndOp()
    {
        if (--_opDepth == 0)
            History.EndOp(Cursor, Selection);
    }

    /// <summary>Replace [start, end) with text — the single rope
    /// mutation point for edits, recording into the history. Must run
    /// inside an operation scope (the history throws otherwise).
    /// Returns the removed text.</summary>
    private string Splice(int start, int end, string text)
    {
        if (start == end && text.Length == 0)
            return "";
        var removed = start == end ? "" : Rope.Substring(start, end);
        if (start != end)
            Rope.Remove(start, end);
        if (text.Length != 0)
            Rope.Insert(start, text);
        History.RecordSplice(start, removed, text);
        return removed;
    }

    /// <summary>Undo the most recent unit: reverse its splices and
    /// restore the cursor and selection from before it — a selection
    /// delete comes back selected. False with nothing to undo.</summary>
    public bool Undo()
    {
        if (History.PopUndo() is not UndoHistory.Unit unit)
            return false;
        for (var i = unit.Splices.Count - 1; i >= 0; i--)
        {
            var splice = unit.Splices[i];
            if (splice.Inserted.Length != 0)
                Rope.Remove(splice.Start, splice.Start + splice.Inserted.Length);
            if (splice.Removed.Length != 0)
                Rope.Insert(splice.Start, splice.Removed);
        }
        Cursor = unit.CursorBefore;
        Selection = unit.SelectionBefore;
        PreferredColumn = null;
        return true;
    }

    /// <summary>Reapply the most recently undone unit, restoring the
    /// cursor and selection from after it. False with nothing to redo.</summary>
    public bool Redo()
    {
        if (History.PopRedo() is not UndoHistory.Unit unit)
            return false;
        foreach (var splice in unit.Splices)
        {
            if (splice.Removed.Length != 0)
                Rope.Remove(splice.Start, splice.Start + splice.Removed.Length);
            if (splice.Inserted.Length != 0)
                Rope.Insert(splice.Start, splice.Inserted);
        }
        Cursor = unit.CursorAfter;
        Selection = unit.SelectionAfter;
        PreferredColumn = null;
        return true;
    }

    /// <summary>Current content as a string — O(n).</summary>
    public string Text() => Rope.ToString();

    public int Length => Rope.Length;

    public bool IsEmpty => Rope.Length == 0;

    /// <summary>Whether a selection is active (non-empty range).</summary>
    public bool HasSelection => Selection is (var a, var c) && a != c;

    /// <summary>Collapse an active selection directionally: backward
    /// collapses to the start, forward to the end. True if there was a
    /// selection to collapse.</summary>
    public bool CollapseSelectionDirectional(bool forward)
    {
        if (Selection is (var anchor, var cursor))
        {
            Selection = null;
            if (anchor != cursor)
            {
                Cursor = forward ? Math.Max(anchor, cursor) : Math.Min(anchor, cursor);
                PreferredColumn = null;
                return true;
            }
        }
        return false;
    }

    /// <summary>All text, or "blank" when empty.</summary>
    public string ReadAll() => IsEmpty ? "blank" : Spoken(Text());

    /// <summary>The line under the cursor, or "blank" — the spoken
    /// context of a move or an undo.</summary>
    public string CurrentLine()
    {
        var line = TextNav.CurrentLineText(Rope, Cursor);
        return ReadsBlank(line) ? "blank" : Spoken(line);
    }

    /// <summary>A line with nothing on it to read: an empty one, or in a
    /// code box one of whitespace alone, whose indentation is reported
    /// beside it. In prose the whitespace is the text.</summary>
    public bool ReadsBlank(string line) =>
        line.Length == 0
        || (Multiline && SkipIndentation && !Masked && string.IsNullOrWhiteSpace(line));

    /// <summary>The line under the cursor as a value: empty when it is,
    /// masked when the editor is; no words of its own.</summary>
    public string CurrentLineValue() => Spoken(TextNav.CurrentLineText(Rope, Cursor));

    // ── Indentation ──

    private Indentation _heardIndent;

    /// <summary>The indentation the user last heard a line to have,
    /// which is what the next line read is compared with. Unindented is
    /// the default value, whatever unit came with it.</summary>
    public Indentation HeardIndent
    {
        get => _heardIndent;
        set => _heardIndent = value.Count == 0 ? default : value;
    }

    /// <summary>The line at a position is about to be read whole: its
    /// indentation if that is news, null if it is what the last line
    /// had. A line with nothing on it says nothing either way and
    /// leaves the comparison alone, so a gap in an indented block is
    /// not a step out and back in.</summary>
    public Indentation? HearIndent(int pos)
    {
        if (!Multiline || Masked)
            return null;
        var line = TextNav.CurrentLineText(Rope, pos);
        if (line.Length == 0)
            return null;
        var now = Indentation.Of(line);
        var was = HeardIndent;
        HeardIndent = now;
        if (now == was)
            return null;
        return now.Count == 0 ? now with { Unit = was.Unit } : now;
    }

    // ── Editing operations ──

    /// <summary>Insert a character at the cursor. Returns speech feedback.</summary>
    public string InsertChar(char ch) => InsertRuneText(ch.ToString());

    /// <summary>Insert one character given as its UTF-16 form (one or two
    /// units — astral characters are two).</summary>
    public string InsertRuneText(string s)
    {
        if (ReadOnly)
            return "";
        BeginOp(bulk: HasSelection);
        try
        {
            var hadSelection = DeleteSelectionSilent();
            Splice(Cursor, Cursor, s);
            Cursor += s.Length;
            Selection = null;
            PreferredColumn = null;
            var charSpeech = SpeechRenderer.SpeakChar(Spoken(s));
            return hadSelection ? $"selection removed, {charSpeech}" : charSpeech;
        }
        finally
        {
            EndOp();
        }
    }

    /// <summary>Insert a newline at the cursor (multiline only).</summary>
    public string InsertNewline()
    {
        if (!Multiline || ReadOnly)
            return "";
        BeginOp(bulk: HasSelection);
        try
        {
            var hadSelection = DeleteSelectionSilent();
            Splice(Cursor, Cursor, "\n");
            Cursor += 1;
            Selection = null;
            PreferredColumn = null;
            var speech = SpeechRenderer.SpeakChar("\n");
            return hadSelection ? $"selection removed, {speech}" : speech;
        }
        finally
        {
            EndOp();
        }
    }

    /// <summary>Delete the grapheme before the cursor. Returns speech for
    /// the deleted character, or null when there was nothing to delete.</summary>
    public string? DeleteBackward()
    {
        if (ReadOnly)
            return null;
        BeginOp(bulk: HasSelection);
        try
        {
            if (DeleteSelectionSilent())
                return "deleted";
            if (Cursor == 0)
                return null;
            if (TextNav.PrevGrapheme(Rope, Cursor) is not int prev)
                return null;
            if (TextNav.GraphemeAt(Rope, prev) is not string deleted)
                return null;
            Splice(prev, Cursor, "");
            Cursor = prev;
            PreferredColumn = null;
            return SpeechRenderer.SpeakChar(Spoken(deleted));
        }
        finally
        {
            EndOp();
        }
    }

    /// <summary>Delete the grapheme after the cursor.</summary>
    public string? DeleteForward()
    {
        if (ReadOnly)
            return null;
        BeginOp(bulk: HasSelection);
        try
        {
            if (DeleteSelectionSilent())
                return "deleted";
            if (TextNav.NextGrapheme(Rope, Cursor) is not int next)
                return null;
            if (TextNav.GraphemeAt(Rope, Cursor) is not string deleted)
                return null;
            Splice(Cursor, next, "");
            PreferredColumn = null;
            return SpeechRenderer.SpeakChar(Spoken(deleted));
        }
        finally
        {
            EndOp();
        }
    }

    /// <summary>Delete the word before the cursor (Notepad-style: word +
    /// trailing delimiters). Returns the deleted text.</summary>
    public string? DeleteWordBackward()
    {
        if (ReadOnly)
            return null;
        BeginOp(bulk: true);
        try
        {
            if (DeleteSelectionSilent())
                return "deleted";
            if (Cursor == 0)
                return null;
            var target = TextNav.PrevWordExtent(Rope, Cursor);
            var deleted = Splice(target, Cursor, "");
            Cursor = target;
            PreferredColumn = null;
            return Spoken(deleted);
        }
        finally
        {
            EndOp();
        }
    }

    /// <summary>Delete the word after the cursor (Notepad-style).</summary>
    public string? DeleteWordForward()
    {
        if (ReadOnly)
            return null;
        BeginOp(bulk: true);
        try
        {
            if (DeleteSelectionSilent())
                return "deleted";
            if (Cursor >= Length)
                return null;
            var target = TextNav.NextWordExtent(Rope, Cursor);
            var deleted = Splice(Cursor, target, "");
            PreferredColumn = null;
            return Spoken(deleted);
        }
        finally
        {
            EndOp();
        }
    }

    // ── Movement operations ──

    private string GraphemeSpeechAt(int pos) =>
        TextNav.GraphemeAt(Rope, pos) is string g ? SpeechRenderer.SpeakChar(Spoken(g)) : "blank";

    /// <summary>Move left one grapheme. Returns the character at the new
    /// position or "blank".</summary>
    public string MoveLeft()
    {
        if (CollapseSelectionDirectional(false))
            return GraphemeSpeechAt(Cursor);
        if (TextNav.PrevGrapheme(Rope, Cursor) is int pos)
        {
            Cursor = pos;
            PreferredColumn = null;
            return GraphemeSpeechAt(pos);
        }
        return "blank";
    }

    /// <summary>Move right one grapheme.</summary>
    public string MoveRight()
    {
        if (CollapseSelectionDirectional(true))
            return GraphemeSpeechAt(Cursor);
        if (TextNav.NextGrapheme(Rope, Cursor) is int pos)
        {
            Cursor = pos;
            PreferredColumn = null;
            return GraphemeSpeechAt(pos);
        }
        return "blank";
    }

    /// <summary>Move left one word (Windows Ctrl+Left): land on the start
    /// of the current word, or of the previous one. Speaks the word.</summary>
    public string MoveWordLeft()
    {
        if (CollapseSelectionDirectional(false))
            return TextNav.WordAt(Rope, Cursor);
        var target = TextNav.PrevWordStart(Rope, Cursor);
        if (target == Cursor)
            return TextNav.WordAt(Rope, Cursor);
        Cursor = target;
        PreferredColumn = null;
        return TextNav.WordAt(Rope, Cursor);
    }

    /// <summary>Move right one word (Windows Ctrl+Right): land on the
    /// start of the next word. Speaks the word.</summary>
    public string MoveWordRight()
    {
        if (CollapseSelectionDirectional(true))
            return TextNav.WordAt(Rope, Cursor);
        var target = TextNav.NextWordStart(Rope, Cursor);
        if (target == Cursor)
            return TextNav.WordAt(Rope, Cursor);
        Cursor = target;
        PreferredColumn = null;
        return TextNav.WordAt(Rope, Cursor);
    }

    /// <summary>Move to the line start (Home). Skipping indentation, to
    /// the start of its text, and from there to the line start.</summary>
    public string MoveToLineStart()
    {
        Selection = null;
        var start = TextNav.LineStart(Rope, Cursor);
        if (Multiline && SkipIndentation && TextNav.TextStart(Rope, Cursor) is var text && text != Cursor)
            start = text;
        Cursor = start;
        PreferredColumn = null;
        return GraphemeSpeechAt(start);
    }

    /// <summary>Move to the line end (End).</summary>
    public string MoveToLineEnd()
    {
        Selection = null;
        var end = TextNav.LineEnd(Rope, Cursor);
        Cursor = end;
        PreferredColumn = null;
        var lineStart = TextNav.LineStart(Rope, end);
        if (end > lineStart)
        {
            return TextNav.GraphemeBefore(Rope, end) is string g && g != "\n"
                ? SpeechRenderer.SpeakChar(g)
                : "blank";
        }
        return "blank";
    }

    /// <summary>Move to the document start (Ctrl+Home). Speaks the
    /// first line, the way Up speaks the line it lands on.</summary>
    public string MoveToDocStart()
    {
        Selection = null;
        Cursor = 0;
        PreferredColumn = null;
        return CurrentLine();
    }

    /// <summary>Move to the document end (Ctrl+End). Speaks the last
    /// line.</summary>
    public string MoveToDocEnd()
    {
        Selection = null;
        Cursor = Length;
        PreferredColumn = null;
        return CurrentLine();
    }

    private int CurrentColumn() => Cursor - TextNav.LineStart(Rope, Cursor);

    /// <summary>The cursor is no further into its line than the start of
    /// the text, in a box that skips indentation.</summary>
    private bool AtTextStart() => SkipIndentation && Cursor <= TextNav.TextStart(Rope, Cursor);

    private int? NextLine(bool down, int column) =>
        down ? TextNav.LineDown(Rope, Cursor, column) : TextNav.LineUp(Rope, Cursor, column);

    /// <summary>Move one line. The cursor keeps its column, or when
    /// indentation is skipped lands at the start of the line's text,
    /// except on the line this run of moves began on, where it lands
    /// where it was. False at the edge.</summary>
    private bool MoveVertically(bool down)
    {
        Selection = null;
        var column = SkipIndentation ? 0 : PreferredColumn ?? CurrentColumn();
        if (NextLine(down, column) is not int pos)
            return false;
        if (!SkipIndentation)
        {
            Cursor = pos;
            PreferredColumn = column;
            return true;
        }
        if (_leftAt is null)
        {
            PreferredColumn = null;
            _leftAt = Cursor;
        }
        Cursor = _leftAt is int left && TextNav.LineStart(Rope, left) == pos
            ? left
            : TextNav.TextStart(Rope, pos);
        return true;
    }

    /// <summary>Where Shift+Up and Shift+Down select from, and the column
    /// they aim for. A selection begun at the start of the text, when
    /// indentation is skipped, is of whole lines, indentation
    /// included.</summary>
    private (int Anchor, int Column) VerticalSelectionStart() =>
        !HasSelection && AtTextStart()
            ? (TextNav.LineStart(Rope, Cursor), 0)
            : (SelectionAnchor(), PreferredColumn ?? CurrentColumn());

    /// <summary>Move up one line (multiline only). Speaks the landed line.</summary>
    public string MoveLineUp()
    {
        if (!Multiline)
            return ReadAll();
        return MoveVertically(down: false) ? CurrentLine() : "top";
    }

    /// <summary>Move down one line (multiline only).</summary>
    public string MoveLineDown()
    {
        if (!Multiline)
            return ReadAll();
        return MoveVertically(down: true) ? CurrentLine() : "bottom";
    }

    // ── Selection operations ──

    private int SelectionAnchor() => Selection is (var anchor, _) ? anchor : Cursor;

    public string SelectLeft()
    {
        var anchor = SelectionAnchor();
        if (TextNav.PrevGrapheme(Rope, Cursor) is int pos)
        {
            Cursor = pos;
            Selection = (anchor, Cursor);
            PreferredColumn = null;
            return DescribeSelection();
        }
        return "blank";
    }

    public string SelectRight()
    {
        var anchor = SelectionAnchor();
        if (TextNav.NextGrapheme(Rope, Cursor) is int pos)
        {
            Cursor = pos;
            Selection = (anchor, Cursor);
            PreferredColumn = null;
            return DescribeSelection();
        }
        return "blank";
    }

    public string SelectWordLeft()
    {
        var anchor = SelectionAnchor();
        var target = TextNav.PrevWordExtent(Rope, Cursor);
        if (target == Cursor)
            return "blank";
        Cursor = target;
        Selection = (anchor, Cursor);
        PreferredColumn = null;
        return DescribeSelection();
    }

    public string SelectWordRight()
    {
        var anchor = SelectionAnchor();
        var target = TextNav.NextWordExtent(Rope, Cursor);
        if (target == Cursor)
            return "blank";
        Cursor = target;
        Selection = (anchor, Cursor);
        PreferredColumn = null;
        return DescribeSelection();
    }

    public string SelectToLineStart()
    {
        var anchor = SelectionAnchor();
        Cursor = TextNav.LineStart(Rope, Cursor);
        Selection = (anchor, Cursor);
        PreferredColumn = null;
        return DescribeSelection();
    }

    public string SelectToLineEnd()
    {
        var anchor = SelectionAnchor();
        Cursor = TextNav.LineEnd(Rope, Cursor);
        Selection = (anchor, Cursor);
        PreferredColumn = null;
        return DescribeSelection();
    }

    public string SelectToDocStart()
    {
        var anchor = SelectionAnchor();
        Cursor = 0;
        Selection = (anchor, Cursor);
        PreferredColumn = null;
        return DescribeSelection();
    }

    public string SelectToDocEnd()
    {
        var anchor = SelectionAnchor();
        Cursor = Length;
        Selection = (anchor, Cursor);
        PreferredColumn = null;
        return DescribeSelection();
    }

    /// <summary>Select up one line, or on the first to its start.</summary>
    public string SelectLineUp() =>
        Multiline ? SelectVertically(down: false) : SelectToLineStart();

    /// <summary>Select down one line, or on the last to its end.</summary>
    public string SelectLineDown() =>
        Multiline ? SelectVertically(down: true) : SelectToLineEnd();

    /// <summary>Extend the selection by a line. With no line that way it
    /// goes to the edge of the text, and the next step back returns from
    /// there to the column it left, so each step undoes the other.</summary>
    private string SelectVertically(bool down)
    {
        var (anchor, column) = VerticalSelectionStart();
        var aim = TextNav.AtColumn(Rope, Cursor, column);
        int target;
        if (HasSelection && (down ? Cursor < aim : Cursor > aim))
            target = aim;
        else if (NextLine(down, column) is int pos)
            target = pos;
        else if (down)
            target = Length;
        else
        {
            // No line above to take whole: from the cursor, as Shift+Home.
            if (!HasSelection)
                (anchor, column) = (Cursor, CurrentColumn());
            target = 0;
        }
        Cursor = target;
        Selection = (anchor, target);
        PreferredColumn = column;
        return DescribeSelection();
    }

    public string SelectAll()
    {
        var length = Length;
        if (length == 0)
            return "blank";
        Selection = (0, length);
        Cursor = length;
        PreferredColumn = null;
        return length > SpeechRenderer.SpeakLimit
            ? $"{length} characters selected"
            : $"{Spoken(Text())} selected";
    }

    // ── Clipboard operations ──

    /// <summary>Copy selected text. Returns (clipboard content, speech).</summary>
    public (string Clip, string Speech) Copy() =>
        SelectedText() is string text ? (text, "copied") : ("", "");

    /// <summary>Cut selected text. Returns (clipboard content, speech).</summary>
    public (string Clip, string Speech) Cut()
    {
        if (ReadOnly)
            return ("", "");
        if (SelectedText() is not string text)
            return ("", "");
        DeleteSelectionSilent();
        return (text, "cut");
    }

    /// <summary>Paste text at the cursor. The buffer's newline is LF, so
    /// CRLF from the system clipboard (Windows) becomes LF; for
    /// single-line editors, newlines become spaces and CRs are removed.</summary>
    public string Paste(string text)
    {
        if (ReadOnly)
            return "";
        BeginOp(bulk: true);
        try
        {
            var hadSelection = DeleteSelectionSilent();
            text = Multiline
                ? text.Replace("\r\n", "\n")
                : text.Replace('\n', ' ').Replace("\r", "");
            // Whole lines go before this one's indentation, not between
            // it and its text.
            var at = !hadSelection && Multiline && text.EndsWith('\n') && AtTextStart()
                ? TextNav.LineStart(Rope, Cursor)
                : Cursor;
            Splice(at, at, text);
            Cursor += text.Length;
            Selection = null;
            PreferredColumn = null;
            return hadSelection ? "selection removed, pasted" : "pasted";
        }
        finally
        {
            EndOp();
        }
    }

    /// <summary>Programmatic insert at the cursor, replacing an active
    /// selection: one undo unit. Ignores ReadOnly, like the widget
    /// surface it backs. Returns whether a selection was replaced.</summary>
    public bool ProgrammaticInsert(string text)
    {
        BeginOp(bulk: true);
        try
        {
            var hadSelection = DeleteSelectionSilent();
            if (text.Length != 0)
            {
                Splice(Cursor, Cursor, text);
                Cursor += text.Length;
            }
            PreferredColumn = null;
            return hadSelection;
        }
        finally
        {
            EndOp();
        }
    }

    /// <summary>Programmatic range replacement (from ≤ to, both on
    /// grapheme boundaries): one undo unit, cursor and selection mapped
    /// through the edit. Ignores ReadOnly.</summary>
    public void ProgrammaticReplace(int from, int to, string text)
    {
        if (from == to && text.Length == 0)
            return;
        BeginOp(bulk: true);
        try
        {
            Splice(from, to, text);

            int Map(int position) => position <= from ? position
                : position >= to ? position + text.Length - (to - from)
                : from + text.Length;
            if (Selection is (var anchor, var cursor))
            {
                var mappedAnchor = Map(anchor);
                var mappedCursor = Map(cursor);
                Selection = mappedAnchor == mappedCursor ? null : (mappedAnchor, mappedCursor);
                Cursor = mappedCursor;
            }
            else
            {
                Cursor = Map(Cursor);
            }
            PreferredColumn = null;
        }
        finally
        {
            EndOp();
        }
    }

    // ── Internal helpers ──

    /// <summary>The selected text, if any.</summary>
    public string? SelectedText()
    {
        if (Selection is not (var anchor, var cursor))
            return null;
        var start = Math.Min(anchor, cursor);
        var end = Math.Max(anchor, cursor);
        return start == end ? null : Rope.Substring(start, end);
    }

    /// <summary>The number of selected code units, without materializing
    /// the text.</summary>
    public int SelectionCharCount() =>
        Selection is (var a, var c) ? Math.Abs(a - c) : 0;

    /// <summary>Delete the current selection (if any). True if something
    /// was deleted.</summary>
    public bool DeleteSelectionSilent()
    {
        if (Selection is not (var anchor, var cursor))
            return false;
        var start = Math.Min(anchor, cursor);
        var end = Math.Max(anchor, cursor);
        if (start >= end)
        {
            Selection = null;
            return false;
        }
        BeginOp(bulk: true);
        try
        {
            Selection = null;
            Splice(start, end, "");
            Cursor = start;
            PreferredColumn = null;
            return true;
        }
        finally
        {
            EndOp();
        }
    }

    private string DescribeSelection()
    {
        var count = SelectionCharCount();
        if (count == 0)
            return "blank";
        if (count > SpeechRenderer.SpeakLimit)
            return $"{count} characters selected";
        return SelectedText() is string text ? $"{Spoken(text)} selected" : "blank";
    }

    /// <summary>Replace the content (cursor clamped onto a grapheme
    /// boundary, selection cleared). No-op when the text already matches
    /// — chunk compare, no rope materialization. Clears the undo
    /// history: this is a different document, not an edit.</summary>
    public void SetText(string text)
    {
        if (!Rope.ContentEquals(text))
        {
            Rope = new Rope(text);
            Cursor = TextNav.SnapToGraphemeBoundary(Rope, Cursor);
            Selection = null;
            PreferredColumn = null;
            History.Clear();
        }
    }

    /// <summary>Extract a range as a string (clamped).</summary>
    public string SliceToString(int start, int end) => Rope.Substring(start, end);
}
