using System.Text;

namespace Srui.Core;

/// <summary>EditBox input handling — single/multi-line text editing with
/// full cursor navigation, selection, clipboard, and accessible event
/// emission. <see cref="Handle"/> is a pure function over
/// <see cref="EditorState"/>; the public EditBox widget wraps it.</summary>
internal static class EditBoxCore
{
    /// <summary>Result of <see cref="Handle"/>: events to dispatch, plus
    /// whether the input was consumed (for navigation fallthrough) and
    /// whether text was mutated.</summary>
    public sealed class Result
    {
        public readonly List<AccessibilityEvent> Events = new();
        public bool Consumed;
        public bool Changed;

        /// <summary>Not handled — let framework navigation take it.</summary>
        public static Result Ignored() => new();

        public static Result JustConsumed() => new() { Consumed = true };

        /// <summary>Consumed, but there was nothing to act on — a
        /// structured EditNoop the renderer turns into "No text",
        /// "Nothing to delete", and kin.</summary>
        public static Result Noop(
            Widget widget, EditNoopKind kind, string? context = null, Indentation? indent = null)
        {
            var result = JustConsumed();
            result.Events.Add(new AccessibilityEvent.EditNoop(widget, kind, context) { Indent = indent });
            return result;
        }
    }

    private enum NavKind { Char, Word, LineEdge, TextEdge, LineUp, LineDown }

    private static NavGranularity ToGranularity(NavKind kind) => kind switch
    {
        NavKind.Char => NavGranularity.Char,
        NavKind.Word => NavGranularity.Word,
        NavKind.LineEdge => NavGranularity.LineEdge,
        NavKind.TextEdge => NavGranularity.TextEdge,
        NavKind.LineUp => NavGranularity.LineUp,
        _ => NavGranularity.LineDown,
    };

    /// <summary>Character to speak at the cursor. Falls back to the
    /// character before the cursor when the cursor is past the text end.</summary>
    private static string CursorSpeakChar(EditorState editor, bool skipNewline)
    {
        var at = TextNav.GraphemeAt(editor.Rope, editor.Cursor);
        if (at is string g && (!skipNewline || (g != "\n" && g != "\r")))
            return SpeechRenderer.SpeakChar(editor.Spoken(g));
        if (editor.Cursor > 0)
        {
            return TextNav.GraphemeBefore(editor.Rope, editor.Cursor) is string before
                ? SpeechRenderer.SpeakChar(editor.Spoken(before))
                : "blank";
        }
        return "blank";
    }

    /// <summary>The event a plain char-granularity cursor landing emits —
    /// shared between user-driven moves and the programmatic
    /// CursorPosition setter.</summary>
    public static AccessibilityEvent.TextNav CharNavEvent(Widget widget, EditorState editor) =>
        new(widget, RawGraphemeAtCursor(editor), CursorSpeakChar(editor, false),
            NavGranularity.Char, null);

    /// <summary>Raw grapheme at the cursor (no speech expansion) for the
    /// structural TextNav payload - masked like everything else a
    /// password field lets out.</summary>
    private static string RawGraphemeAtCursor(EditorState editor) =>
        editor.Spoken(TextNav.GraphemeAt(editor.Rope, editor.Cursor)
            ?? TextNav.GraphemeBefore(editor.Rope, editor.Cursor)
            ?? "");

    /// <summary>Speak a WordAt result — a single non-alphanumeric rune
    /// goes through character expansion.</summary>
    private static string SpeakWord(string word)
    {
        if (word.Length != 0)
        {
            var rune = Rune.GetRuneAt(word, 0);
            if (rune.Utf16SequenceLength == word.Length
                && !(Rune.IsLetter(rune) || Rune.IsNumber(rune)))
                return SpeechRenderer.SpeakChar(word);
        }
        return word;
    }

    /// <summary>The word at the cursor for speech, skipping whitespace to
    /// find the nearest word.</summary>
    private static string WordContext(EditorState editor)
    {
        var pos = TextNav.SkipWhitespaceForward(editor.Rope, editor.Cursor);
        var word = TextNav.WordAt(editor.Rope, pos);
        if (word.Length == 0 && editor.Cursor > 0)
        {
            if (TextNav.GraphemeBefore(editor.Rope, editor.Cursor) is "\n" or "\r\n")
                return "new line";
            var prev = TextNav.PrevWordBoundary(editor.Rope, editor.Cursor);
            var prevPos = TextNav.SkipWhitespaceForward(editor.Rope, prev);
            return SpeakWord(editor.Spoken(TextNav.WordAt(editor.Rope, prevPos)));
        }
        return SpeakWord(editor.Spoken(word));
    }

    /// <summary>Speech context for the cursor position at a navigation
    /// granularity: the character for Home and End, the line for a
    /// text edge - Ctrl+Home and Ctrl+End land on a line, and its text
    /// is what says where the user is.</summary>
    private static string NavContext(EditorState editor, NavKind kind) => kind switch
    {
        NavKind.Char => CursorSpeakChar(editor, false),
        NavKind.Word => WordContext(editor),
        NavKind.LineEdge => CursorSpeakChar(editor, true),
        _ => editor.CurrentLine(),
    };

    /// <summary>The indentation to report with <see cref="NavContext"/>:
    /// only where that is a line.</summary>
    private static Indentation? NavIndent(EditorState editor, NavKind kind) =>
        kind is NavKind.LineUp or NavKind.LineDown or NavKind.TextEdge
            ? editor.HearIndent(editor.Cursor)
            : null;

    /// <summary>The indentation to report with a stretch of text read
    /// out as a selection: its first line's, when it holds the whole of
    /// that line and is short enough to be read at all.</summary>
    private static Indentation? SelectionIndent(EditorState editor, int start, int end) =>
        end - start <= SpeechRenderer.SpeakLimit
        && start == TextNav.LineStart(editor.Rope, start)
        && end >= TextNav.LineEnd(editor.Rope, start)
            ? editor.HearIndent(start)
            : null;

    /// <summary>Word-echo separator: whitespace or ASCII punctuation.</summary>
    private static bool IsWordSeparator(char c) =>
        char.IsWhiteSpace(c) || (c is >= '!' and <= '~' && !char.IsAsciiLetterOrDigit(c));

    /// <summary>Should a separator typed at the cursor trigger a word
    /// echo? Only when it is the first separator in a run — the char
    /// immediately before it is a non-separator. Without this guard,
    /// "hello..." would re-announce "hello" for every trailing dot.</summary>
    private static bool FirstSeparatorInRun(Rope rope, int cursor) =>
        cursor >= 2 && !IsWordSeparator(rope.CharAt(cursor - 2));

    /// <summary>The word just completed before the cursor (after the
    /// separator was typed), or null when there is no word to speak.</summary>
    private static string? CompletedWord(Rope rope, int cursor)
    {
        if (cursor < 2)
            return null;
        // The cursor is right after the separator; the word ends before it.
        var wordEnd = cursor - 1;
        var wordStart = TextNav.PrevWordBoundary(rope, wordEnd);
        if (wordStart >= wordEnd)
            return null;
        var word = rope.Substring(wordStart, wordEnd).Trim();
        return word.Length == 0 ? null : word;
    }

    private static (NavKind Kind, bool Forward)? ClassifyNav(InputKind kind) => kind switch
    {
        InputKind.MoveLeft => (NavKind.Char, false),
        InputKind.MoveRight => (NavKind.Char, true),
        InputKind.MoveWordLeft => (NavKind.Word, false),
        InputKind.MoveWordRight => (NavKind.Word, true),
        InputKind.MoveToLineStart => (NavKind.LineEdge, false),
        InputKind.MoveToLineEnd => (NavKind.LineEdge, true),
        InputKind.MoveToDocStart => (NavKind.TextEdge, false),
        InputKind.MoveToDocEnd => (NavKind.TextEdge, true),
        InputKind.MoveLineUp or InputKind.MoveUp => (NavKind.LineUp, false),
        InputKind.MoveLineDown or InputKind.MoveDown => (NavKind.LineDown, true),
        _ => null,
    };

    private static (NavKind Kind, bool Forward)? ClassifySelect(InputKind kind) => kind switch
    {
        InputKind.SelectLeft => (NavKind.Char, false),
        InputKind.SelectRight => (NavKind.Char, true),
        InputKind.SelectWordLeft => (NavKind.Word, false),
        InputKind.SelectWordRight => (NavKind.Word, true),
        InputKind.SelectToLineStart => (NavKind.LineEdge, false),
        InputKind.SelectToLineEnd => (NavKind.LineEdge, true),
        InputKind.SelectToDocStart => (NavKind.TextEdge, false),
        InputKind.SelectToDocEnd => (NavKind.TextEdge, true),
        InputKind.SelectLineUp => (NavKind.LineUp, false),
        InputKind.SelectLineDown => (NavKind.LineDown, true),
        _ => null,
    };

    private static (bool Backward, bool Word)? ClassifyDelete(InputKind kind) => kind switch
    {
        InputKind.DeleteBackward => (true, false),
        InputKind.DeleteForward => (false, false),
        InputKind.DeleteWordBackward => (true, true),
        InputKind.DeleteWordForward => (false, true),
        _ => null,
    };

    private static void DoNav(EditorState editor, InputKind kind)
    {
        switch (kind)
        {
            case InputKind.MoveLeft: editor.MoveLeft(); break;
            case InputKind.MoveRight: editor.MoveRight(); break;
            case InputKind.MoveWordLeft: editor.MoveWordLeft(); break;
            case InputKind.MoveWordRight: editor.MoveWordRight(); break;
            case InputKind.MoveToLineStart: editor.MoveToLineStart(); break;
            case InputKind.MoveToLineEnd: editor.MoveToLineEnd(); break;
            case InputKind.MoveToDocStart: editor.MoveToDocStart(); break;
            case InputKind.MoveToDocEnd: editor.MoveToDocEnd(); break;
            case InputKind.MoveLineUp or InputKind.MoveUp: editor.MoveLineUp(); break;
            case InputKind.MoveLineDown or InputKind.MoveDown: editor.MoveLineDown(); break;
        }
    }

    private static void DoSelect(EditorState editor, InputKind kind)
    {
        switch (kind)
        {
            case InputKind.SelectLeft: editor.SelectLeft(); break;
            case InputKind.SelectRight: editor.SelectRight(); break;
            case InputKind.SelectWordLeft: editor.SelectWordLeft(); break;
            case InputKind.SelectWordRight: editor.SelectWordRight(); break;
            case InputKind.SelectToLineStart: editor.SelectToLineStart(); break;
            case InputKind.SelectToLineEnd: editor.SelectToLineEnd(); break;
            case InputKind.SelectToDocStart: editor.SelectToDocStart(); break;
            case InputKind.SelectToDocEnd: editor.SelectToDocEnd(); break;
            case InputKind.SelectLineUp: editor.SelectLineUp(); break;
            case InputKind.SelectLineDown: editor.SelectLineDown(); break;
        }
    }

    /// <summary>Handle input for a focused edit box. Reads and writes the
    /// editor state directly; sets Changed on the result when text is
    /// modified. nowMs is the engine clock, which the undo history reads
    /// for the typing-sequence timeout.</summary>
    public static Result Handle(
        Widget widget, in InputEvent input, EditorState editor, IClipboard clipboard,
        ulong nowMs = 0)
    {
        editor.History.Now = nowMs;
        var prevCursor = editor.Cursor;
        var prevSelection = editor.Selection;
        var hadSelection = editor.HasSelection;
        var wasEmpty = editor.IsEmpty;

        // ── Navigation (non-shift) ──
        if (ClassifyNav(input.Kind) is (var navKind, var forward))
        {
            DoNav(editor, input.Kind);

            var cursorMoved = editor.Cursor != prevCursor
                || (hadSelection && !editor.HasSelection);

            if (wasEmpty)
                return Result.Noop(widget, EditNoopKind.NoText);

            var result = Result.JustConsumed();
            if (cursorMoved)
            {
                // Right arrow reaching the end says so; Ctrl+End does
                // not - the last line is where it was always going, and
                // "Bottom" is kept for the press that had nowhere to go.
                var atEnd = navKind is NavKind.Char
                    && editor.Cursor >= editor.Length
                    && prevCursor < editor.Length;
                result.Events.Add(new AccessibilityEvent.TextNav(
                    widget,
                    RawGraphemeAtCursor(editor),
                    NavContext(editor, navKind),
                    ToGranularity(navKind),
                    atEnd ? Boundary.Bottom : null) { Indent = NavIndent(editor, navKind) });
            }
            else
            {
                result.Events.Add(new AccessibilityEvent.TextNav(
                    widget,
                    RawGraphemeAtCursor(editor),
                    NavContext(editor, navKind),
                    ToGranularity(navKind),
                    forward ? Boundary.Bottom : Boundary.Top) { Indent = NavIndent(editor, navKind) });
            }
            return result;
        }

        // ── Selection (shift+nav) ──
        if (ClassifySelect(input.Kind) is (var selKind, var selForward))
        {
            var anchor = prevSelection is (var a, _) ? a : prevCursor;

            DoSelect(editor, input.Kind);

            // A selection of whole lines, begun past the indentation of
            // the first, starts before where the cursor was.
            if (!hadSelection && editor.Selection is (var begun, _))
                anchor = prevCursor = begun;

            var cursorMoved = editor.Cursor != prevCursor;

            if (wasEmpty)
                return Result.Noop(widget, EditNoopKind.NothingToSelect);

            if (cursorMoved)
            {
                var result = Result.JustConsumed();
                var prevDist = Math.Abs(prevCursor - anchor);
                var newDist = Math.Abs(editor.Cursor - anchor);
                var isUnselecting = newDist < prevDist;

                var selStart = Math.Min(prevCursor, editor.Cursor);
                var selEnd = Math.Max(prevCursor, editor.Cursor);
                var deltaLen = selEnd - selStart;
                if (deltaLen == 0)
                {
                    // A selection step that didn't change content — speak
                    // the cursor char like a regular Char nav.
                    result.Events.Add(new AccessibilityEvent.TextNav(
                        widget,
                        RawGraphemeAtCursor(editor),
                        CursorSpeakChar(editor, false),
                        NavGranularity.Char,
                        null));
                    return result;
                }
                var delta = deltaLen > SpeechRenderer.SpeakLimit
                    ? $"{deltaLen} characters"
                    : editor.Spoken(editor.SliceToString(selStart, selEnd));
                result.Events.Add(new AccessibilityEvent.Selection(
                    widget, delta,
                    isUnselecting ? SelectionKind.Unselected : SelectionKind.Selected)
                {
                    Indent = selKind is NavKind.Char or NavKind.Word
                        ? null
                        : SelectionIndent(editor, selStart, selEnd),
                });
                return result;
            }

            return Result.Noop(
                widget,
                selForward ? EditNoopKind.SelectedToBottom : EditNoopKind.SelectedToTop,
                NavContext(editor, selKind),
                NavIndent(editor, selKind));
        }

        // ── Select All ──
        if (input.Kind == InputKind.SelectAll)
        {
            editor.SelectAll();
            if (wasEmpty)
                return Result.Noop(widget, EditNoopKind.NothingToSelect);
            var length = editor.Length;
            var delta = length > SpeechRenderer.SpeakLimit
                ? $"{length} characters"
                : editor.Spoken(editor.Text());
            var result = Result.JustConsumed();
            result.Events.Add(new AccessibilityEvent.Selection(widget, delta, SelectionKind.All)
            {
                Indent = SelectionIndent(editor, 0, length),
            });
            return result;
        }

        // ── Editing: TypeChar ──
        if (input.Kind == InputKind.TypeChar)
        {
            if (editor.ReadOnly)
            {
                // Nothing was inserted, so there is nothing to echo — a
                // read-only editor swallows typing silently.
                return Result.JustConsumed();
            }
            if (!Rune.IsValid((int)input.Ch))
                return Result.JustConsumed();
            var text = char.ConvertFromUtf32((int)input.Ch);
            var hadSel = editor.HasSelection;
            editor.InsertRuneText(text);

            var result = new Result { Consumed = true, Changed = true };
            if (hadSel)
                result.Events.Add(new AccessibilityEvent.Selection(widget, "", SelectionKind.Cleared));

            // A password field echoes a star per character and never a
            // completed word: a word of stars says only its length.
            var lastWord = !editor.Masked && text.Length == 1 && IsWordSeparator(text[0])
                && FirstSeparatorInRun(editor.Rope, editor.Cursor)
                ? CompletedWord(editor.Rope, editor.Cursor)
                : null;

            result.Events.Add(new AccessibilityEvent.Typing(
                widget, editor.Spoken(text), lastWord, TypingKind.Insert));
            return result;
        }

        // ── Editing: Enter ──
        if (input.Kind == InputKind.Activate)
        {
            // Single-line or read-only: don't consume — let the layer's
            // primary widget handle it.
            if (!editor.Multiline || editor.ReadOnly)
                return Result.Ignored();
            var hadSel = editor.HasSelection;
            editor.InsertNewline();

            var result = new Result { Consumed = true, Changed = true };
            if (hadSel)
                result.Events.Add(new AccessibilityEvent.Selection(widget, "", SelectionKind.Cleared));

            var lastWord = !editor.Masked && FirstSeparatorInRun(editor.Rope, editor.Cursor)
                ? CompletedWord(editor.Rope, editor.Cursor)
                : null;

            result.Events.Add(new AccessibilityEvent.Typing(widget, "\n", lastWord, TypingKind.Insert));
            return result;
        }

        // ── Editing: Delete/Backspace ──
        if (ClassifyDelete(input.Kind) is (var backward, var word))
        {
            if (editor.ReadOnly)
                return Result.JustConsumed();
            if (hadSelection)
            {
                editor.DeleteSelectionSilent();
                var cleared = new Result { Consumed = true, Changed = true };
                cleared.Events.Add(new AccessibilityEvent.Selection(widget, "", SelectionKind.Cleared));
                return cleared;
            }
            var canDelete = backward ? editor.Cursor > 0 : editor.Cursor < editor.Length;
            if (!canDelete)
                return Result.Noop(widget, EditNoopKind.NothingToDelete);

            var deleted = (word, backward) switch
            {
                (true, true) => editor.DeleteWordBackward(),
                (true, false) => editor.DeleteWordForward(),
                (false, true) => editor.DeleteBackward(),
                (false, false) => editor.DeleteForward(),
            };
            if (deleted is not string deletedText)
                return Result.JustConsumed();

            var result = new Result { Consumed = true, Changed = true };
            // For char deletes the editor returns the deleted grapheme in
            // spoken form ("dot", "cap A"); it rides in the grapheme field
            // and the renderer's SpeakChar passes multi-char strings through.
            if (word)
                result.Events.Add(new AccessibilityEvent.Typing(widget, "", deletedText, TypingKind.DeleteWord));
            else
                result.Events.Add(new AccessibilityEvent.Typing(widget, deletedText, null, TypingKind.Delete));
            return result;
        }

        // ── Clipboard ──
        // A password field refuses copy and cut - the Windows
        // convention, since the clipboard is readable by anything -
        // and still takes a paste.
        switch (input.Kind)
        {
            case InputKind.Copy:
            {
                if (!hadSelection || editor.Masked)
                    return Result.JustConsumed();
                var (clip, _) = editor.Copy();
                if (clip.Length != 0)
                    clipboard.Write(clip);
                var result = Result.JustConsumed();
                result.Events.Add(new AccessibilityEvent.Clipboard(widget, ClipboardOp.Copy));
                return result;
            }
            case InputKind.Cut:
            {
                if (editor.ReadOnly || !hadSelection || editor.Masked)
                    return Result.JustConsumed();
                var (clip, _) = editor.Cut();
                if (clip.Length != 0)
                    clipboard.Write(clip);
                var result = new Result { Consumed = true, Changed = true };
                result.Events.Add(new AccessibilityEvent.Clipboard(widget, ClipboardOp.Cut));
                return result;
            }
            case InputKind.Paste:
            {
                if (editor.ReadOnly)
                    return Result.JustConsumed();
                var text = clipboard.Read() ?? "";
                if (text.Length == 0)
                    return Result.JustConsumed();
                editor.Paste(text);
                var result = new Result { Consumed = true, Changed = true };
                result.Events.Add(new AccessibilityEvent.Clipboard(widget, ClipboardOp.Paste));
                return result;
            }
            case InputKind.Undo:
            case InputKind.Redo:
            {
                // Read-only swallows undo like it swallows typing.
                if (editor.ReadOnly)
                    return Result.JustConsumed();
                var redo = input.Kind == InputKind.Redo;
                if (!(redo ? editor.Redo() : editor.Undo()))
                {
                    return Result.Noop(widget,
                        redo ? EditNoopKind.NothingToRedo : EditNoopKind.NothingToUndo);
                }
                var result = new Result { Consumed = true, Changed = true };
                var selected = SelectedText(editor);
                result.Events.Add(new AccessibilityEvent.UndoRedo(
                    widget, selected ?? editor.CurrentLine(), selected is not null, redo)
                {
                    Indent = selected is null ? editor.HearIndent(editor.Cursor) : null,
                });
                return result;
            }
            default:
                return Result.Ignored();
        }
    }

    /// <summary>The selection in spoken form — the text, or "N
    /// characters" past the speak limit — or null when nothing is
    /// selected.</summary>
    public static string? SelectedText(EditorState editor)
    {
        if (!editor.HasSelection)
            return null;
        var (anchor, cursor) = editor.Selection!.Value;
        var start = Math.Min(anchor, cursor);
        var end = Math.Max(anchor, cursor);
        var length = end - start;
        return length >= SpeechRenderer.SpeakLimit
            ? $"{length} characters"
            : editor.Spoken(editor.Rope.Substring(start, end));
    }
}
