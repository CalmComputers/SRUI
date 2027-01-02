using Srui;
using Xunit;

namespace Srui.Tests;

/// <summary>Widget.KeyHelp: the "with help" state, the F1 status dialog,
/// and the key reservation that rides along.</summary>
public class KeyHelpTests
{
    [Fact]
    public void HelpAppearsInFocusAnnouncement()
    {
        using var ui = new TestApp();
        var button = new Button(ui.App, "Roll") { KeyHelp = "R rolls twice." };
        button.Focus();
        Assert.Equal(new[] { "Roll button with help" }, ui.Spoken());
    }

    [Fact]
    public void TogglingHelpWhileFocusedSpeaksTheTransition()
    {
        using var ui = new TestApp();
        var button = new Button(ui.App, "Roll");
        button.Focus();
        ui.Drain();

        button.KeyHelp = "R rolls twice.";
        Assert.Equal(new[] { "with help" }, ui.Spoken());

        // Text replacement while present stays silent.
        button.KeyHelp = "R rolls three times.";
        Assert.Empty(ui.Spoken());

        button.KeyHelp = null;
        Assert.Equal(new[] { "help removed" }, ui.Spoken());
    }

    [Fact]
    public void AnnounceHelpFalseDropsTheSpokenStateOnly()
    {
        using var ui = new TestApp();
        var list = new ListBox(ui.App, "To-do", ["a"])
        {
            AnnounceHelp = false,
            KeyHelp = "Space marks done.",
        };
        list.Focus();
        Assert.Equal(new[] { "To-do list a" }, ui.Spoken());

        // F1 and its reservation survive the opt-out.
        Assert.True(list.ReservesKey(KeyCombo.Plain(Key.F(1))));
        Assert.True(ui.Raw(KeyCombo.Plain(Key.F(1))));
        Assert.Contains(ui.Spoken(), s => s.Contains("Space marks done."));
    }

    [Fact]
    public void AnnounceHelpOrderIsIrrelevantAndReenablingRestoresTheState()
    {
        using var ui = new TestApp();
        // Opt-out after the help text lands: same silence.
        var button = new Button(ui.App, "Roll") { KeyHelp = "R rolls twice." };
        button.AnnounceHelp = false;
        button.Focus();
        Assert.Equal(new[] { "Roll button" }, ui.Spoken());

        // Re-enabling on the focused widget speaks the transition,
        // the ordinary state-flag contract.
        button.AnnounceHelp = true;
        Assert.Equal(new[] { "with help" }, ui.Spoken());
    }

    [Fact]
    public void F1OpensAReviewableHelpDialogAndEscapeReturns()
    {
        using var ui = new TestApp();
        var list = new ListBox(ui.App, "To-do", ["a"]) { KeyHelp = "Space marks done." };
        list.Focus();

        Assert.True(ui.Raw(KeyCombo.Plain(Key.F(1))));
        var spoken = ui.Spoken();
        Assert.Contains(spoken, s => s.Contains("Help") && s.Contains("Space marks done."));

        // Escape closes the dialog and focus returns to the list.
        ui.Input(InputKind.Dismiss);
        Assert.True(list.IsFocused);
    }

    [Fact]
    public void F1FallsThroughWithoutHelp()
    {
        using var ui = new TestApp();
        var button = new Button(ui.App, "Roll");
        button.Focus();
        Assert.False(ui.Raw(KeyCombo.Plain(Key.F(1))));
    }

    [Fact]
    public void WidgetOwnInputBeatsTheHelpBinding()
    {
        using var ui = new TestApp();
        var widget = new F1Eater(ui.App) { KeyHelp = "Still shown." };
        widget.Focus();

        Assert.True(ui.Raw(KeyCombo.Plain(Key.F(1))));
        Assert.Equal(new[] { "ate F1" }, ui.Spoken());
        // Shift+F1 is still the help.
        Assert.True(ui.Raw(KeyCombo.WithShift(Key.F(1))));
        Assert.Contains(ui.Spoken(), s => s.Contains("Still shown."));
    }

    [Fact]
    public void HelpReservesF1AcrossWidgetKinds()
    {
        using var ui = new TestApp();
        var f1 = KeyCombo.Plain(Key.F(1));

        var button = new Button(ui.App, "Roll");
        Assert.False(button.ReservesKey(f1));
        button.KeyHelp = "R rolls twice.";
        Assert.True(button.ReservesKey(f1));
        Assert.True(button.ReservesKey(KeyCombo.WithShift(Key.F(1))));
        Assert.False(button.ReservesKey(KeyCombo.Plain(Key.F(2))));

        // The built-in overrides keep the base call.
        var edit = new EditBox(ui.App, "Notes") { KeyHelp = "Up recalls history." };
        Assert.True(edit.ReservesKey(f1));
    }

    private sealed class F1Eater : CustomWidget
    {
        public F1Eater(IWidgetContainer parent) : base(parent, "Eater") { }

        protected override bool OnInput(in InputEvent input)
        {
            if (input.Is(Key.F(1)))
            {
                Announce("ate F1");
                return true;
            }
            return base.OnInput(input);
        }
    }
}
