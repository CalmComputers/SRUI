using Srui.Testing;
using Xunit;

namespace Srui.Tests;

/// <summary>Indentation as lines are read: which readings carry it,
/// what counts as a change, the words, and the notes.</summary>
public class IndentTests
{
    private static (TestApp Ui, EditBox Box) Open(
        string text, IndentReading reading = IndentReading.Speech, bool multiline = true)
    {
        EditBox? box = null;
        var ui = new TestApp(app =>
        {
            box = new EditBox(app, "Code", text, multiline) { SelectAllOnFocus = false };
            _ = new Button(app, "Next");
        });
        ui.App.SpeechVerbosity.Indent = reading;
        ui.Drain();
        return (ui, box!);
    }

    [Fact]
    public void SpacesAreCountedAsTheyChange()
    {
        var (ui, _) = Open("zero\n level 1\n  level 2\n   level 3\n   same\nout");
        using (ui)
        {
            ui.Press("down"); ui.Expect("space level 1");
            ui.Press("down"); ui.Expect("2 space level 2");
            ui.Press("down"); ui.Expect("3 space level 3");
            ui.Press("down"); ui.Expect("   same");
            ui.Press("down"); ui.Expect("no space out");
            ui.Press("up"); ui.Expect("3 space same");
        }
    }

    [Fact]
    public void TabsAreCountedAsTabs()
    {
        var (ui, _) = Open("zero\n\tone\n\t\ttwo\nout");
        using (ui)
        {
            ui.Press("down"); ui.Expect("tab one");
            ui.Press("down"); ui.Expect("2 tab two");
            ui.Press("down"); ui.Expect("no tab out");
        }
    }

    [Theory]
    [InlineData("", 0, IndentUnit.Space)]
    [InlineData("x  ", 0, IndentUnit.Space)]
    [InlineData("  x", 2, IndentUnit.Space)]
    [InlineData("\t\tx", 2, IndentUnit.Tab)]
    [InlineData("\t x", 5, IndentUnit.Space)]
    [InlineData("  \t\tx", 10, IndentUnit.Space)]
    public void MixedIndentationIsSpaces(string line, int count, IndentUnit unit) =>
        Assert.Equal(new Indentation(count, unit), Indentation.Of(line));

    [Fact]
    public void AChangeOfUnitIsAChangeAtTheSameWidth()
    {
        var (ui, _) = Open("    four\n\ttab\n    four");
        using (ui)
        {
            ui.Press("up"); ui.Expect("Top,     four");
            ui.Press("down"); ui.Expect("tab tab");
            ui.Press("down"); ui.Expect("4 space four");
        }
    }

    [Fact]
    public void AnEmptyLineIsAStepOut()
    {
        var (ui, _) = Open("\tone\n\n\ttwo\n\t\t\nout");
        using (ui)
        {
            ui.Press("down"); ui.Expect("no tab blank");
            ui.Press("down"); ui.Expect("tab two");
            // Whitespace alone is an indentation.
            ui.Press("down"); ui.Expect("2 tab");
            ui.Press("down"); ui.Expect("no tab out");
        }
    }

    [Fact]
    public void WhitespaceAloneIsBlankInABoxOfCode()
    {
        var (ui, box) = Open("\tone\n\t\t\n\t\t\n  \nout\n \t");
        using (ui)
        {
            box.SkipIndentation = true;
            ui.Press("down"); ui.Expect("2 tab blank");
            ui.Press("down"); ui.Expect("blank");
            ui.Press("down"); ui.Expect("2 space blank");
            ui.Press("down"); ui.Expect("no space out");
            ui.Press("ctrl+end"); ui.Expect("5 space blank");
            ui.Press("down"); ui.Expect("Bottom, blank");
            // By character it is still what it is.
            ui.Press("home"); ui.Expect("space");

            // The same through the fields.
            ui.Press("tab");
            ui.Press("shift+tab"); ui.Expect("Code edit multi line 5 space blank");
            ui.App.SpeechVerbosity.Indent = IndentReading.Off;
            ui.Input(InputKind.SpeakFocus); ui.Expect("Code edit multi line blank");
            ui.Press("up"); ui.Expect("out");
            ui.Press("up"); ui.Expect("blank");
            Assert.Equal("  ", box.Value);
        }
    }

    [Fact]
    public void WhitespaceAloneIsItselfInProse()
    {
        var (ui, _) = Open("one\n\t\t", IndentReading.Off);
        using (ui)
        {
            ui.Press("down"); ui.Expect("\t\t");
        }
    }

    [Fact]
    public void OnlyWholeLinesCarryIt()
    {
        var (ui, _) = Open("zero\n\tone two\n\t\tlast");
        using (ui)
        {
            ui.Press("end"); ui.Press("right"); ui.Expect("tab");
            ui.Press("ctrl+right"); ui.Expect("one");
            ui.Press("home"); ui.Expect("tab");
            // None of that was the line: its indentation is still news.
            ui.Press("up"); ui.Expect("zero");
            ui.Press("ctrl+end"); ui.Expect("2 tab last");
            ui.Press("ctrl+home"); ui.Expect("no tab zero");
            ui.Press("ctrl+end"); ui.Expect("2 tab last");
        }
    }

    [Fact]
    public void AnEdgeComesFirst()
    {
        var (ui, box) = Open("zero\nlast");
        using (ui)
        {
            ui.Press("down"); ui.Expect("last");
            box.ReplaceRange(5, 5, "\t");
            ui.Press("down"); ui.Expect("Bottom, tab last");
            ui.Press("down"); ui.Expect("Bottom, \tlast");
            box.ReplaceRange(5, 6, "");
            ui.Press("end");
            ui.Press("shift+down"); ui.Expect("Already selected to bottom, no tab last");
        }
    }

    [Fact]
    public void ASelectionCarriesItsFirstLinesWhenThatIsWhole()
    {
        var (ui, _) = Open("\tone\n\t\ttwo\n\t\tthree\nout");
        using (ui)
        {
            ui.App.SpeechVerbosity.Indent = IndentReading.Speech;
            ui.Press("down"); ui.Expect("2 tab two");
            ui.Press("shift+down"); ui.Expect("\t\ttwo\n selected");
            ui.Press("ctrl+home"); ui.Expect("tab one");
            ui.Press("down"); ui.Expect("2 tab two");
            ui.Press("ctrl+home"); ui.Expect("tab one");
            ui.Press("right");
            // From inside the line, no line is read whole.
            ui.Press("shift+down"); ui.Expect("one\n\t selected");
            ui.Press("ctrl+a"); ui.Expect("\tone\n\t\ttwo\n\t\tthree\nout selected");
            ui.Press("ctrl+end"); ui.Expect("no tab out");
            ui.Press("ctrl+a"); ui.Expect("tab one\n\t\ttwo\n\t\tthree\nout selected");
        }
    }

    [Fact]
    public void ArrivingMeasuresFromNone()
    {
        var (ui, _) = Open("\tone\nout");
        using (ui)
        {
            ui.Press("tab"); ui.Expect("Next button");
            ui.Press("shift+tab"); ui.Expect("Code edit multi line tab one");
            ui.Input(InputKind.SpeakFocus); ui.Expect("Code edit multi line tab one");
            ui.Press("down"); ui.Expect("no tab out");
            ui.Press("tab");
            ui.Press("shift+tab"); ui.Expect("Code edit multi line out");
        }
    }

    [Fact]
    public void AProgramsMoveAndUndoCarryIt()
    {
        var (ui, box) = Open("zero\n\tone");
        using (ui)
        {
            box.CursorPosition = 6;
            ui.Expect("tab one");
            ui.Press("backspace");
            ui.Press("ctrl+z"); ui.Expect("\tone");
            ui.Press("up"); ui.Expect("no tab zero");
            ui.Press("ctrl+y"); ui.Expect("one");
            ui.Press("ctrl+z"); ui.Expect("tab one");
        }
    }

    [Fact]
    public void AProgramThatSaidItIsNotRepeated()
    {
        var (ui, box) = Open("zero\n\tone");
        using (ui)
        {
            box.HeardIndent = new Indentation(1, IndentUnit.Tab);
            ui.Press("down"); ui.Expect("\tone");
        }
    }

    [Fact]
    public void AnAnnouncementOfOneIsPlayedAndNotWordedAgain()
    {
        var (ui, box) = Open("zero");
        using (ui)
        {
            var said = new AccessibilityEvent.Announce("2 tabs", box) { Indent = new Indentation(2, IndentUnit.Tab) };
            Assert.Equal(new Indentation(2, IndentUnit.Tab), IndentTones.NewsIn(said));
            Assert.Equal(["2 tabs"], SpeechRenderer.Default.RenderTick([said], ui.App.SpeechVerbosity));
        }
    }

    [Theory]
    [InlineData(IndentReading.Off)]
    [InlineData(IndentReading.Tones)]
    public void TheWordsFollowTheSettingAndTheFactDoesNot(IndentReading reading)
    {
        var (ui, _) = Open("zero\n\tone", reading);
        using (ui)
        {
            ui.Press("down");
            Assert.Equal(new Indentation(1, IndentUnit.Tab),
                Assert.Single(ui.Reader.Events.OfType<AccessibilityEvent.TextNav>()).Indent);
            ui.Expect("\tone");
        }
    }

    [Fact]
    public void SingleLineAndPasswordBoxesHaveNone()
    {
        var (ui, _) = Open("  one", multiline: false);
        using (ui)
        {
            ui.Press("ctrl+end"); ui.Expect("  one");
        }
        var (masked, box) = Open("zero\n  one");
        using (masked)
        {
            box.Password = true;
            masked.Press("down"); masked.Expect("*****");
        }
    }

    [Fact]
    public void ANoteRisesAQuarterToneASpaceAndFourATab()
    {
        Assert.Equal(220, IndentTones.Frequency(0), 6);
        Assert.Equal(440, IndentTones.Frequency(24), 6);
        Assert.Equal(1, IndentTones.QuarterTones(new Indentation(1, IndentUnit.Space)));
        Assert.Equal(4, IndentTones.QuarterTones(new Indentation(1, IndentUnit.Tab)));
        Assert.Equal(96, IndentTones.QuarterTones(new Indentation(500, IndentUnit.Space)));
        Assert.Equal(0.81, IndentTones.Envelope(0.01), 6);
        Assert.Equal(0, IndentTones.Envelope(0.1), 6);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(96)]
    public void ANoteIsShortAndQuietAndStartsAndEndsAtNothing(int quarterTones)
    {
        var note = IndentTones.Render(quarterTones, 48000);
        Assert.Equal(4800, note.Length);
        Assert.Equal(0f, note[0]);
        Assert.InRange(note[^1], -0.0001f, 0.0001f);
        Assert.All(note, sample => Assert.InRange(sample, -0.2f, 0.2f));
        Assert.True(note.Max(Math.Abs) > 0.1f);
    }

    [Fact]
    public void AReleasedNoteFadesOutAndEnds()
    {
        var samples = new float[4800];
        Array.Fill(samples, 1f);
        using var note = new IndentTones.Note(samples, 48000);
        var buffer = new float[480];
        Assert.Equal(480ul, note.Read(buffer, 480));
        Assert.All(buffer, sample => Assert.Equal(1f, sample));
        note.Release();
        var played = (int)note.Read(buffer, 480);
        Assert.InRange(played, 90, 97);          // 2 ms
        for (var i = 1; i < played; i++)
            Assert.True(buffer[i] < buffer[i - 1]);
        Assert.Equal(0ul, note.Read(buffer, 480));
    }
}
