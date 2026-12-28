using System.Diagnostics;
using Srui.Audio;
using Srui.Core;

namespace Srui;

/// <summary>
/// The application shell: owns the engine, the readers, and (unless
/// headless) the window and speech output, and runs the event loop.
/// Widgets are created with the app (or another widget) as their
/// container; call <see cref="Run"/> when the tree is built. A headless
/// app (<see cref="Headless"/>) has no window and no voice — the host (a
/// test, or a platform embedding) pushes inputs through
/// <see cref="HandleInput"/> and drives <see cref="DispatchEvents"/> and
/// <see cref="SetNow"/> itself, or lets <see cref="Tick"/> package the
/// real-time iteration.
/// </summary>
public sealed class SruiApp : IWidgetContainer, IDisposable
{
    internal CoreUi Engine { get; } = new();

    /// <summary>The SDL window and event pump; null when headless.</summary>
    public SdlHost? Host { get; }

    private readonly SpeechReader? _speechReader;

    /// <summary>The Prism speech output behind the default speech reader;
    /// null when headless.</summary>
    public Speech? Voice => _speechReader?.Voice;

    /// <summary>The speech reader's verbosity — mutate its fields to
    /// trim announcements live. The default reader's for a windowed
    /// app, the host's shared one for an app under a MultiAppHost (one
    /// stream, one verbosity); a standalone headless app owns one of
    /// its own, so a setting applied to it reaches whatever reader a
    /// test attaches.</summary>
    public SpeechVerbosity SpeechVerbosity =>
        _speechReader?.Verbosity ?? VerbositySource?.Invoke() ?? _headlessVerbosity;

    private readonly SpeechVerbosity _headlessVerbosity = new();

    /// <summary>Where <see cref="SpeechVerbosity"/> comes from when a
    /// host owns the speech reader (MultiAppHost).</summary>
    internal Func<SpeechVerbosity?>? VerbositySource { get; set; }

    private SoundManager? _audio;
    private bool _sharedAudio;
    private uint _audioPeriodFrames;

    /// <summary>Where <see cref="Audio"/> comes from when a host shares
    /// one manager across several apps (MultiAppHost). A manager from
    /// here is host-owned: the app neither ticks nor disposes it.</summary>
    internal Func<SoundManager>? AudioSource { get; set; }

    /// <summary>Whether this app is the one the user is currently in.
    /// A standalone app is always foreground; a host running several
    /// apps (MultiAppHost) maintains the flag on every switch. The
    /// engine ignores it — it exists for app code to branch on, e.g.
    /// routing a notification to an earcon instead of speech while
    /// backgrounded.</summary>
    public bool IsForeground { get; set; } = true;

    /// <summary>Host-installed key reservations, consulted by
    /// <see cref="ReservedReasonFor"/> after the framework's own. A
    /// multi-app host claims its switching combos here; a standalone
    /// app has none.</summary>
    public Func<KeyCombo, string?>? HostReservations { get; set; }

    /// <summary>The spoken reason a combo cannot be bound in this app,
    /// or null when it is bindable: the framework's categorical
    /// reservations (<see cref="KeyCombo.ReservedReason"/>) plus
    /// whatever the host reserved (<see cref="HostReservations"/>).
    /// Bind dialogs consult this, not KeyCombo.ReservedReason directly,
    /// so an app refuses its host's combos too — evaluated live, so a
    /// reconfigured host combo moves the refusal with it.</summary>
    public string? ReservedReasonFor(KeyCombo combo) =>
        combo.ReservedReasonUnder(KeyboardConvention) ?? HostReservations?.Invoke(combo);

    /// <summary>The keyboard convention this app's combos follow: how
    /// they are spoken (shortcuts, the shortcut field), which are reserved,
    /// and how keys map to logical input. A windowed app takes its host's
    /// (<see cref="SdlHost.Convention"/>: Mac on macOS, where a combo's Ctrl
    /// is the Command key); a headless app defaults to Windows and may be
    /// set, as a test of the Mac behavior does.</summary>
    public KeyboardConvention KeyboardConvention { get; set; }

    /// <summary>The audio device period in frames. The getter returns
    /// the period the device actually granted, creating the app-owned
    /// manager on first use exactly like <see cref="Audio"/>. The
    /// setter requests a new period: 0 selects the 128-frame
    /// low-latency default (~2.7ms at 48kHz); heavy scenes (hundreds
    /// of voices, many HRTF positions) buy mixing headroom with e.g.
    /// 512. Setting it while the manager exists reconfigures it in
    /// place (<see cref="SoundManager.Reconfigure"/>): every sound and
    /// group survives with its state — source, position, effects,
    /// transport, playback cursor — replayed against the new device,
    /// but output gaps briefly while the device restarts, so change it
    /// at silence-tolerant moments (startup, menus, an options apply).
    /// Re-assigning the current request is a no-op. Under a multi-app
    /// host there is one shared device: setting this reconfigures it
    /// for every app.</summary>
    public uint AudioPeriodFrames
    {
        get => Audio.DevicePeriodFrames;
        set
        {
            if (value == _audioPeriodFrames)
                return;
            _audioPeriodFrames = value;
            _audio?.Reconfigure(value);
        }
    }

    /// <summary>The audio device sample rate in Hz, creating the
    /// app-owned manager on first use exactly like
    /// <see cref="Audio"/>.</summary>
    public uint AudioSampleRate => Audio.SampleRate;

    /// <summary>Game audio, created on first use and owned by the app.
    /// The event loop advances its automation (pitch tweens,
    /// spatialization) every iteration — <see cref="LoopWaitMs"/> at
    /// idle — so SoundManager.Tick never needs manual driving here.
    /// Consumers without an SruiApp use Srui.Audio standalone and tick
    /// their own loop. Under a multi-app host the manager is the host's
    /// shared one, ticked and disposed by the host.</summary>
    public SoundManager Audio => _audio ??= CreateAudio();

    private SoundManager CreateAudio()
    {
        if (AudioSource is { } source)
        {
            _sharedAudio = true;
            return source();
        }
        return new SoundManager(_audioPeriodFrames);
    }

    /// <summary>Called with input nothing consumed — the place for
    /// host-side key bindings. Return true when handled.</summary>
    public Func<InputEvent, bool>? UnhandledInput { get; set; }

    /// <summary>Called with physical key transitions (press, repeat,
    /// release) the focused widget's BindKey handlers didn't claim —
    /// the place for focus-independent game input. Return true when
    /// handled.</summary>
    public Func<KeyInput, bool>? UnhandledKey { get; set; }

    /// <summary>Runs before any claim on a logical input — ahead of the
    /// focused widget, framework navigation, shortcuts, dialog
    /// dismissal, and <see cref="UnhandledInput"/>. Return true to
    /// consume the input: nothing else sees it. The freeze seam — an
    /// app that must refuse interaction wholesale (a cutscene, a
    /// blocking animation) gates here instead of disabling every
    /// widget, keeping focus and screens exactly where they stand. The
    /// filter sees every logical input, dialog layers included; one
    /// that should stand down behind an open dialog checks
    /// <see cref="HasOpenDialog"/> itself. Only the logical stream is
    /// filtered: physical key transitions (<see cref="Widget.BindKey"/>,
    /// <see cref="UnhandledKey"/>) and the any-key speech interrupt
    /// flow regardless.</summary>
    public Func<InputEvent, bool>? InputFilter { get; set; }

    /// <summary>The window lost keyboard focus. Held-key releases will
    /// not arrive; zero any held-key state here.</summary>
    public Action? FocusLost { get; set; }

    /// <summary>A clean Alt tap (commonly a menu or palette).</summary>
    public Action? AltTap { get; set; }

    private readonly List<IReader> _readers = new();
    private readonly Dictionary<ulong, Ticker> _tickers = new();
    private readonly Stack<Dialog> _dialogs = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _quit;
    /// <summary>Set when a dialog opens mid-batch: the rest of the
    /// current pump batch's logical inputs were aimed at the layer that
    /// just lost focus (most commonly the TextInput half of the
    /// keystroke that opened the dialog) and must not leak into it.</summary>
    private bool _flushBatchInput;
    /// <summary>Keys currently held, by flat code. When a dialog opens,
    /// each gets a synthetic Release to the outgoing focus owner: the
    /// real KEY_UP will arrive while the dialog holds focus and would
    /// never reach the layer that saw the Press.</summary>
    private readonly HashSet<uint> _heldKeys = new();

    SruiApp IWidgetContainer.App => this;

    /// <summary>A windowed app: SDL window, system clipboard, and a
    /// speech reader over Prism (the running screen reader, or platform
    /// TTS) installed out of the box.</summary>
    public SruiApp(string title, uint width = 400, uint height = 300)
        : this()
    {
        Host = new SdlHost(title, width, height);
        Host.ProvideClipboard(this);
        KeyboardConvention = Host.Convention;
        _speechReader = new SpeechReader();
        _readers.Add(_speechReader);
        _readers.Add(new IndentTones(() => Audio, _speechReader.Verbosity));
    }

    private SruiApp()
    {
        // The engine consults the live verbosity (the layer-restore
        // mode gates event emission), resolved through the same chain
        // as SpeechVerbosity so a host's shared instance reaches it.
        Engine.VerbositySource = () => SpeechVerbosity;
    }

    /// <summary>An app with no window, no clipboard, and no voice: the
    /// engine and widget layer only. For tests and custom hosts — attach
    /// readers, push inputs, and drive the clock and the drain yourself
    /// (deterministically via <see cref="SetNow"/>/<see cref="DispatchEvents"/>,
    /// or on real time via <see cref="Tick"/>).</summary>
    public static SruiApp Headless() => new();

    /// <summary>Install a platform clipboard (headless hosts; a windowed
    /// app already carries the system clipboard).</summary>
    public void SetClipboard(IClipboard clipboard) => Engine.SetClipboard(clipboard);

    /// <summary>The clipboard in use, for a widget that handles a paste
    /// itself rather than leaving it to an edit box.</summary>
    public IClipboard Clipboard => Engine.Clipboard;

    public void Dispose()
    {
        if (!_sharedAudio)
            _audio?.Dispose();
        _speechReader?.Dispose();
        Host?.Dispose();
    }

    // ── Readers ──

    /// <summary>Attach a reader: it receives every tick's events,
    /// alongside the default speech reader.</summary>
    public void AddReader(IReader reader) => _readers.Add(reader);

    /// <summary>Detach a reader. True when it was attached.</summary>
    public bool RemoveReader(IReader reader) => _readers.Remove(reader);

    /// <summary>Tell every reader the user acted: speech silences,
    /// readers without a notion of interruption ignore it.</summary>
    public void Interrupt()
    {
        foreach (var reader in _readers)
            reader.OnInterrupt();
    }

    // ── Dialogs ──

    /// <summary>Whether a modal dialog is open — hosts pause simulations
    /// behind the dialog stack with this.</summary>
    public bool HasOpenDialog => _dialogs.Count > 0;

    /// <summary>Open a modal dialog: a fresh layer that widgets are then
    /// created into. Focus it and call AnnounceOpened when built (the
    /// canned dialogs in SruiDialogs do all of this).</summary>
    public Dialog OpenDialog()
    {
        SealLayerInput();
        var dialog = new Dialog(this);
        _dialogs.Push(dialog);
        return dialog;
    }

    /// <summary>Cut the outgoing layer's input off before focus moves
    /// across a dialog boundary: release every held key into it (its
    /// Release bindings fire now or never — Release bindings match the
    /// bare key, so Mods.None is exact), and drop the rest of the
    /// current input batch so logical inputs aimed at it cannot land
    /// in the incoming layer.</summary>
    private void SealLayerInput()
    {
        foreach (var key in _heldKeys.ToArray())
            HandleKey(new KeyInput(key, Mods.None, KeyPhase.Release));
        _flushBatchInput = true;
    }

    internal void CloseDialog(Dialog dialog, bool nested)
    {
        if (!_dialogs.Contains(dialog))
            return;
        // A buried dialog defers by default: its result delivery
        // opened UI of its own, which the close must not take down.
        // It is condemned, and collapses when the cascade reaches it.
        if (!ReferenceEquals(_dialogs.Peek(), dialog) && !nested)
        {
            dialog.Condemned = true;
            return;
        }
        // The closing layer gets the same seal the opening one did:
        // held keys release into the dialog, and the rest of the batch
        // must not leak into the layer being revealed.
        SealLayerInput();
        // Collect top-down: everything above the target (nested takes
        // live dialogs with it; without nested the target is the top),
        // the target, then every condemned dialog the collapse newly
        // reveals - the cascade.
        var doomed = new List<Dialog>();
        var reachedTarget = false;
        foreach (var entry in _dialogs)
        {
            if (reachedTarget && !entry.Condemned)
                break;
            doomed.Add(entry);
            if (ReferenceEquals(entry, dialog))
                reachedTarget = true;
        }
        // Only the last pop announces: its layer snapshot is the state
        // the user last heard before the whole excursion began, and the
        // intermediate layers were never the user's ground.
        for (var i = 0; i < doomed.Count; i++)
        {
            _dialogs.Pop();
            Engine.PopLayer(announce: i == doomed.Count - 1);
            doomed[i].Collapse();
        }
    }

    // ── Deferral ──

    /// <summary>Run a callback at this tick's drain, after the handler
    /// that posted it has returned - the app-level form of a widget's
    /// Post. For a result that must never arrive inside the call that
    /// asked for it, so no caller comes to depend on the fast
    /// path.</summary>
    public void Post(Action callback) => Engine.Emit(new CoreEvent.Callback(callback));

    // ── Tickers ──

    /// <summary>Start a periodic ticker; subscribe to its Tick event.
    /// Resolution is the SetNow cadence — in a windowed app, the event
    /// loop (<see cref="LoopWaitMs"/> at idle).</summary>
    public Ticker StartTicker(uint intervalMs)
    {
        var ticker = new Ticker(this, Engine.AddTicker(intervalMs));
        _tickers[ticker.Id] = ticker;
        return ticker;
    }

    internal void StopTicker(Ticker ticker)
    {
        _tickers.Remove(ticker.Id);
        Engine.RemoveTicker(ticker.Id);
    }

    // ── Layer defaults, announcements ──

    /// <summary>Enter anywhere presses this widget (unless the focused
    /// widget claims Enter itself).</summary>
    public void SetPrimary(Widget widget) => Engine.SetPrimary(widget.Node);

    /// <summary>Escape anywhere presses this widget.</summary>
    public void SetCancel(Widget widget) => Engine.SetCancel(widget.Node);

    /// <summary>Queue a free-form app-level announcement. It speaks in
    /// the order announced, before the tick's state, whatever widget
    /// focus settles on. There is deliberately no urgent variant: a
    /// physical keypress already silences speech, and cutting speech
    /// off from a timer is bad screen-reader manners — use an earcon
    /// for asynchronous urgency.</summary>
    public void Announce(string text) => Engine.Announce(text);

    /// <summary>Have the tick end read the focused widget in full, with
    /// its context labels (preceding Label siblings) — the dialog-open
    /// announcement.</summary>
    public void ReannounceWithContext() => Engine.RequestReread(withContextLabels: true);

    /// <summary>Hold the state reading: from this tick until the hold
    /// ends, the focus arrivals and cursor landings the program's
    /// changes produce are not described, and are then heard as one
    /// reading — the difference between what the user last heard and
    /// what is under the cursor when the hold ends. Announcements keep
    /// flowing, so a story told over time (a game narrating an action
    /// across several ticker ticks) is heard whole before the landing
    /// its first tick produced. The hold ends on
    /// <see cref="ReleaseReading"/>, when a dialog opens or closes, or
    /// on a tick the user caused that would read something of its own
    /// — a cursor or focus move, a changed field, an edge, a speak-focus
    /// — which then reads where the user is; a keypress that reads
    /// nothing (an unbound key, a global command that only announces)
    /// leaves the hold standing. The tick this is called in is withheld
    /// whatever else it did.</summary>
    public void HoldReading() => Engine.HoldReading();

    /// <summary>End a held reading (<see cref="HoldReading"/>): the next
    /// tick end reads the withheld change. Idempotent.</summary>
    public void ReleaseReading() => Engine.ReleaseReading();

    /// <summary>Leave this tick's reading unsaid: what focus settles on
    /// counts as heard, and only the tick's announcements are delivered —
    /// for a change an announcement already told whole. Unlike
    /// <see cref="Widget.Suppress"/>, it keeps out an arrival and an item
    /// the cursor landed on too. For this tick alone.</summary>
    public void Quiet() => Engine.Quiet();

    /// <summary>Whether a held reading (<see cref="HoldReading"/>) is
    /// standing.</summary>
    public bool ReadingHeld => Engine.ReadingHeld;

    /// <summary>Focus the first focusable widget if nothing is focused.</summary>
    public bool EnsureFocus() => Engine.EnsureFocus();

    /// <summary>The widget owning focus, or null before any focus
    /// exists — the seam for app-level surfaces (a command palette)
    /// that gather from whatever the user is on.</summary>
    public Widget? FocusedWidget => Engine.OwnerOf(Engine.Focus);

    // ── Driving the engine (Run does this; headless hosts do it themselves) ──

    /// <summary>Advance the engine clock (monotonic milliseconds):
    /// typeahead timeouts are observed and tickers fire from here.
    /// <see cref="Run"/> feeds it from its own stopwatch every iteration;
    /// call it yourself only when driving a headless app.</summary>
    public void SetNow(ulong milliseconds) => Engine.SetNow(milliseconds);

    /// <summary>The engine clock, monotonic milliseconds — the value
    /// the last <see cref="SetNow"/> supplied, which the windowed event
    /// loop refreshes every iteration (<see cref="LoopWaitMs"/> at
    /// idle). Frame-coherent: reads
    /// between two loop iterations all see the same value, the one the
    /// engine's tickers and typeahead saw; game logic usually wants
    /// exactly that. For finer-than-loop timing use
    /// <see cref="PreciseNow"/>.</summary>
    public ulong Now => Engine.Now;

    /// <summary>A live monotonic reading of the clock behind
    /// <see cref="Now"/>, sub-microsecond, advancing between loop
    /// iterations — for timing finer than the event-loop cadence. On a
    /// headless app this returns the engine clock instead, so
    /// SetNow-driven tests stay deterministic.</summary>
    public TimeSpan PreciseNow =>
        Host == null ? TimeSpan.FromMilliseconds(Engine.Now) : _clock.Elapsed;

    /// <summary>Dispatch one logical input through the claim order:
    /// the <see cref="InputFilter"/> gate, focused widget, framework
    /// navigation and layer defaults, widget shortcuts, then dialog
    /// dismissal and the UnhandledInput hook. False when nothing
    /// consumed it. Queued output is not delivered until
    /// <see cref="DispatchEvents"/> runs.</summary>
    public bool HandleInput(in InputEvent input)
    {
        if (InputFilter?.Invoke(input) == true)
            return true;
        if (Engine.HandleInput(input))
            return true;
        // Escape closes an open dialog with no explicit cancel widget.
        if (input.Kind == InputKind.Dismiss && _dialogs.Count > 0)
        {
            _dialogs.Peek().Dismiss();
            return true;
        }
        return UnhandledInput?.Invoke(input) == true;
    }

    /// <summary>Dispatch one physical key transition: the focused
    /// widget's BindKey handlers first (inert while it is disabled),
    /// then the UnhandledKey hook. False when nothing claimed it.</summary>
    public bool HandleKey(in KeyInput key)
    {
        if (key.Phase == KeyPhase.Release)
        {
            // A release whose hold was already sealed away (dialog
            // boundary) or forgotten (window focus loss) belongs to a
            // layer that no longer has focus; it must not fire the
            // revealed layer's Release bindings.
            if (!_heldKeys.Remove(key.Key))
                return false;
        }
        else
        {
            _heldKeys.Add(key.Key);
        }
        if (Engine.ActiveFocusOwner()?.TryHandleKey(key) == true)
        {
            Engine.NoteUserInput();              // a binding of the user's own, for the held reading
            return true;
        }
        return UnhandledKey?.Invoke(key) == true;
    }

    private readonly List<AccessibilityEvent> _tick = new();

    /// <summary>End the pending tick — whatever was dispatched or
    /// mutated since the last one — then run each ticker due since the
    /// clock last moved as a tick of its own. Every tick drains the
    /// engine until quiescent, delivering widget notifications to
    /// their objects (handlers may queue more output, delivered in the
    /// same tick), then describes the focused widget against what the
    /// user last heard and hands every reader the tick's events in one
    /// list — announcements and action events in order, the settled
    /// state after them. The explicit call always describes the
    /// pending tick; the event loop skips the description on a tick
    /// where nothing happened.</summary>
    public void DispatchEvents()
    {
        EndTick(force: true);
        RunDueTickers();
    }

    /// <summary>End one tick: drain to quiescence, describe, deliver.
    /// Unforced, a clean engine with nothing queued ends in silence
    /// and allocates nothing.</summary>
    internal void EndTick(bool force)
    {
        while (true)
        {
            var batch = Engine.DrainEvents();
            if (batch.Count == 0)
                break;
            foreach (var ev in batch)
                Dispatch(ev);
        }
        if (!force && !Engine.Dirty && _tick.Count == 0)
            return;
        Engine.EndTick(_tick);
        if (_tick.Count == 0)
            return;
        foreach (var reader in _readers)
            reader.OnTick(_tick);
        _tick.Clear();
    }

    /// <summary>Each due ticker is a cause of its own: its handler
    /// runs and its tick ends before the next ticker's handler runs,
    /// so what one ticker changed is heard as its own reading, never
    /// folded into another's or into the input's that shared the loop
    /// iteration.</summary>
    private void RunDueTickers()
    {
        while (Engine.TakeDueTicker(out var id))
        {
            _tickers.GetValueOrDefault(id)?.OnTick();
            EndTick(force: false);
        }
    }

    private void Dispatch(CoreEvent ev)
    {
        switch (ev)
        {
            case CoreEvent.Acc(var acc):
                _tick.Add(acc);
                break;
            case CoreEvent.Activated(var node):
                Engine.OwnerOf(node)?.InvokeActivated();
                break;
            case CoreEvent.Callback(var invoke):
                invoke();
                break;
        }
    }

    // ── The loop ──

    /// <summary>How long one idle event-loop iteration waits for input,
    /// in milliseconds (default 2). Input interrupts the wait
    /// immediately, so this bounds only idle latency: the cadence at
    /// which tickers fire, audio automation advances, and
    /// <see cref="Now"/> refreshes. Smaller buys finer timing for more
    /// wakeups; 0 busy-polls. Takes effect on the next
    /// iteration.</summary>
    public uint LoopWaitMs { get; set; } = 2;

    /// <summary>Stop the event loop after the current iteration:
    /// <see cref="Run"/> returns, and a host driving <see cref="Tick"/>
    /// itself sees it return false.</summary>
    public void Quit() => _quit = true;

    /// <summary>One event-loop iteration: advance the engine clock from
    /// the app's own stopwatch, advance audio automation, pump and
    /// dispatch window input (blocking up to <see cref="LoopWaitMs"/>;
    /// a headless app has no pump and returns without waiting), then
    /// drain queued events to the readers. Returns false once the
    /// window has closed or <see cref="Quit"/> was called.
    /// <see cref="Run"/> is exactly this in a loop; call Tick yourself
    /// to interleave several apps in one host loop — call
    /// <see cref="EnsureFocus"/> once per app when its tree is built,
    /// and let at most one app own a window (SDL's event queue is
    /// process-global): the rest run headless and take input the host
    /// forwards through <see cref="HandleInput"/>/<see cref="HandleKey"/>.
    /// A tick-driven app runs on real time — don't mix Tick with manual
    /// <see cref="SetNow"/>, which it would overwrite.</summary>
    public bool Tick()
    {
        // Every iteration, not just on input: tickers fire from here,
        // and audio automation advances at the tick cadence. A shared
        // manager is the host's to tick, once for all apps.
        Engine.SetNow((ulong)_clock.ElapsedMilliseconds);
        return TickBody();
    }

    /// <summary>The headless half of <see cref="Tick"/> at a clock the
    /// caller owns: the engine clock moves to <paramref name="now"/>
    /// (tickers and timeouts fire), queued events drain to the readers,
    /// and the result says whether <see cref="Quit"/> was called. For a
    /// host that stamps one clock across every app it runs, and for
    /// tests that advance time by hand. A windowed app's pump is the
    /// part this skips, so it is the hosted, headless app's whole
    /// iteration.</summary>
    public bool TickAt(ulong now)
    {
        Engine.SetNow(now);
        return TickBody();
    }

    private bool TickBody()
    {
        if (!_sharedAudio)
            _audio?.Tick();
        if (Host is SdlHost host)
        {
            _flushBatchInput = false;
            foreach (var hostEvent in host.Pump(LoopWaitMs))
            {
                switch (hostEvent)
                {
                    case HostEvent.Quit:
                        _quit = true;
                        break;
                    case HostEvent.KeyDown:
                        Interrupt();
                        break;
                    case HostEvent.AltTap:
                        AltTap?.Invoke();
                        break;
                    case HostEvent.Key(var keyInput):
                        // Physical transitions always flow; a dialog
                        // opening force-releases held keys itself.
                        HandleKey(keyInput);
                        EndTick(force: false);
                        break;
                    case HostEvent.FocusLost:
                        // Releases will never arrive; forget the holds
                        // rather than synthesize releases later.
                        _heldKeys.Clear();
                        FocusLost?.Invoke();
                        break;
                    case HostEvent.Input(var input):
                        // A dialog opened earlier in this batch: the
                        // remaining logical inputs — the TextInput half
                        // of the keystroke that opened it, or typing
                        // aimed at the old layer — must not land in it.
                        if (!_flushBatchInput)
                        {
                            // One input, one tick: two keys that share
                            // a pump batch read exactly as two that
                            // arrived an iteration apart.
                            HandleInput(input);
                            EndTick(force: false);
                        }
                        break;
                }
            }
        }
        // Whatever else the iteration did (a host hook, program code
        // between iterations), then the tickers due at this clock,
        // each as a tick of its own.
        EndTick(force: false);
        RunDueTickers();
        return !_quit;
    }

    /// <summary>Run until <see cref="Quit"/> or the window closes.
    /// Requires a windowed app; a headless app is driven by its host —
    /// <see cref="Tick"/> per iteration, or HandleInput/DispatchEvents/
    /// SetNow directly.</summary>
    public void Run()
    {
        if (Host is null)
            throw new InvalidOperationException(
                "a headless app has no event loop; drive it yourself — Tick per iteration, or HandleInput/DispatchEvents/SetNow directly");
        Engine.EnsureFocus();
        _quit = false;
        while (Tick())
        {
        }
    }
}
