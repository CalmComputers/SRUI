using System.Diagnostics;
using Srui.Audio;

namespace Srui;

/// <summary>How much an app switch says. The grades map to how the
/// user got there: a cycle combo needs the destination named, a pick
/// from a task list already named it, and a programmatic restore may
/// want to say something else entirely.</summary>
public enum SwitchAnnouncement
{
    /// <summary>The app's name, then its focused widget with context —
    /// the window-switch announcement. What the switching combos use.</summary>
    NameAndFocus,

    /// <summary>Only the focused widget with context. For activations
    /// where the user just chose the app by name — a task list, a
    /// launcher — and repeating it would be noise.</summary>
    FocusOnly,

    /// <summary>Nothing is queued; the caller speaks, or nothing does.
    /// The first time an app ever gains focus, establishing that focus
    /// still announces the focused widget — truly silent switches are
    /// to apps already visited.</summary>
    Silent,
}

/// <summary>
/// One window, several apps: owns the single SDL window, a shared
/// speech reader, and a shared sound manager, and multiplexes them
/// across any number of hosted <see cref="SruiApp"/> instances. Apps
/// are created through <see cref="Add"/> and built normally; exactly
/// one is active at a time — it receives all input and speaks freely,
/// while the others keep running (tickers, messages, state) muted.
/// Switching is user-driven (<see cref="NextAppCombo"/>, default
/// ctrl+tab) or programmatic (<see cref="Activate"/>), and speaks the
/// app's name followed by its focused widget with context, like
/// switching windows. A headless host (<see cref="Headless"/>) has no
/// window and no voice: attach readers and drive
/// <see cref="HandleInput"/>/<see cref="DispatchEvents"/> yourself.
/// </summary>
public sealed class MultiAppHost : IDisposable
{
    /// <summary>The SDL window and event pump; null when headless.</summary>
    public SdlHost? Host { get; }

    /// <summary>System-wide hotkey registration against the window;
    /// null when headless. A press arrives through
    /// <see cref="HotkeyPressed"/>.</summary>
    public ISystemHotkeys? SystemHotkeys => Host;

    /// <summary>Bring the window to the front (see
    /// <see cref="SdlHost.RaiseWindow"/>); nothing when headless.</summary>
    public void RaiseWindow() => Host?.RaiseWindow();

    /// <summary>The window's icon in the notification area and the
    /// hiding that goes with it; null when headless. Activating the
    /// icon arrives through <see cref="TrayActivated"/>, a choice from
    /// its menu through <see cref="TrayCommand"/>.</summary>
    public ISystemTray? SystemTray => Host;

    private readonly SpeechReader? _speechReader;
    private readonly List<IReader> _readers = new();
    private readonly List<HostedApp> _apps = new();
    private readonly List<HostedApp> _recent = new();
    private HostedApp? _active;
    private SoundManager? _audio;
    private uint _audioPeriodFrames;
    private bool _quit;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private ulong _now;

    /// <summary>A windowed host: SDL window and a speech reader over
    /// Prism, shared by every app it will run.</summary>
    public MultiAppHost(string title, uint width = 400, uint height = 300)
    {
        Host = new SdlHost(title, width, height);
        Host.SessionEnding = () => SessionEnding?.Invoke();
        KeyboardConvention = Host.Convention;
        if (KeyboardConvention == KeyboardConvention.Mac)
        {
            // macOS claims Command+Tab (Ctrl+Tab under the Mac convention)
            // for its own app switcher, so it never reaches a window;
            // Command+` is the macOS way to cycle within an app.
            NextAppCombo = KeyCombo.WithCtrl(Key.Char('`'));
            PreviousAppCombo = KeyCombo.CtrlShift(Key.Char('`'));
        }
        _speechReader = new SpeechReader();
        _readers.Add(_speechReader);
        _readers.Add(new IndentTones(() => Audio, _speechReader.Verbosity));
    }

    private MultiAppHost()
    {
    }

    /// <summary>A host with no window and no voice, for tests and
    /// custom embeddings: attach readers, push inputs, and drain
    /// yourself.</summary>
    public static MultiAppHost Headless() => new();

    /// <summary>The Prism speech output behind the shared speech
    /// reader; null when headless.</summary>
    public Speech? Voice => _speechReader?.Voice;

    /// <summary>The shared speech reader's verbosity — one stream, so
    /// one setting, which every hosted app's
    /// <see cref="SruiApp.SpeechVerbosity"/> resolves to. A headless
    /// host owns one of its own, so a setting applied to it reaches
    /// whatever reader a test attaches.</summary>
    public SpeechVerbosity Verbosity => _speechReader?.Verbosity ?? _headlessVerbosity;

    private readonly SpeechVerbosity _headlessVerbosity = new();

    public void Dispose()
    {
        foreach (var hosted in _apps)
            hosted.App.Dispose();
        _audio?.Dispose();
        _speechReader?.Dispose();
        Host?.Dispose();
    }

    // ── Apps ──

    /// <summary>The hosted apps, in the order they were added.</summary>
    public IReadOnlyList<HostedApp> Apps => _apps;

    /// <summary>The hosted apps, most recently used first: what the
    /// switching combos walk. An app moves to the front when it is
    /// activated on purpose (<see cref="Activate"/>), or when it takes
    /// its first input after a switching combo landed on it - passing
    /// through an app on the way somewhere else is not using it. A new
    /// app starts at the back.</summary>
    public IReadOnlyList<HostedApp> RecentApps => _recent;

    /// <summary>Advances whenever <see cref="RecentApps"/> changes
    /// order or membership, for a task list that orders by recency
    /// and polls.</summary>
    public long RecencyVersion { get; private set; }

    /// <summary>The app currently receiving input and speech; null
    /// until the first activation (<see cref="Run"/> activates the
    /// first app if the host program has not chosen one).</summary>
    public HostedApp? Active => _active;

    /// <summary>The set of hosted apps changed: one was added, or one
    /// closed. A task-list UI refreshes from <see cref="Apps"/> here.
    /// A subscriber the host outlives — an app's handler — must
    /// unsubscribe on its own close, or the host keeps the app alive;
    /// <see cref="AppsVersion"/> is the poll-friendly alternative.</summary>
    public event Action? AppsChanged;

    /// <summary>Advances every time the set of hosted apps changes: one
    /// was added, or one closed. For a task-list UI that polls from
    /// its own ticker — remember the value, refresh when it differs —
    /// so it holds no handler in the host and needs no unsubscribe.
    /// Counts changes, so two that cancel out within one poll still
    /// read as a change.</summary>
    public long AppsVersion { get; private set; }

    /// <summary>One loop iteration finished: input routed, the shared
    /// audio advanced, messages delivered, every app ticked. The host
    /// program's own per-iteration work — a shell polling the things
    /// it owns on behalf of apps that are not running.</summary>
    public Action? Ticked { get; set; }

    /// <summary>Create a hosted app: a headless <see cref="SruiApp"/>
    /// pre-wired to the shared window services — system clipboard, the
    /// shared speech reader (muted while the app is in the background),
    /// the shared sound manager (its <c>Audio</c> resolves to
    /// <see cref="Audio"/>), and the host's key reservations. Build
    /// widgets into <c>.App</c> as usual; apps may be added at any
    /// point, including from a running app's handlers. Adding does not
    /// activate: the app starts in the background.</summary>
    public HostedApp Add(string name)
    {
        var app = SruiApp.Headless();
        app.IsForeground = false;
        app.AudioSource = () => Audio;
        app.VerbositySource = () => Verbosity;
        app.HostReservations = SwitchReservation;
        app.KeyboardConvention = KeyboardConvention;
        Host?.ProvideClipboard(app);
        var hosted = new HostedApp(this, name, app);
        // Every app runs on the host's one clock from the moment it
        // joins: a ticker it starts now measures from now, not from 0.
        app.SetNow(_now);
        app.AddReader(new Forwarder(hosted));
        _apps.Add(hosted);
        _recent.Add(hosted);
        RecencyVersion++;
        AppsVersion++;
        AppsChanged?.Invoke();
        return hosted;
    }

    internal void CloseApp(HostedApp hosted)
    {
        var index = _apps.IndexOf(hosted);
        if (index < 0)
            return;
        _apps.RemoveAt(index);
        _recent.Remove(hosted);
        RecencyVersion++;
        if (ReferenceEquals(_active, hosted))
        {
            _active = null;
            hosted.App.IsForeground = false;
            // Land where the user was working before, the most recently
            // used app left; announced like any switch. An app excluded
            // from cycling - a launcher - is reached on purpose, and
            // closing something is not that: it is passed over, even
            // when it is the more recent (everything is started from
            // it), and is where the user lands only when nothing else
            // is open.
            if (_recent.Count > 0)
                Activate(_recent.FirstOrDefault(app => !app.ExcludedFromCycling) ?? _recent[0]);
        }
        hosted.App.Dispose();
        hosted.RaiseClosed();
        AppsVersion++;
        AppsChanged?.Invoke();
    }

    /// <summary>Make an app the active one: the previous app is
    /// backgrounded (its <see cref="SruiApp.FocusLost"/> runs, so
    /// held-key state zeroes), and the new one takes over input and
    /// speech. What the switch says is the caller's choice
    /// (<see cref="SwitchAnnouncement"/>): the full name-then-focus
    /// announcement by default, focus alone for a task-list pick,
    /// or nothing. Activating the active app just re-announces it
    /// at the same grade. The app becomes the most recently used
    /// (<see cref="RecentApps"/>): an activation is a choice.</summary>
    public void Activate(
        HostedApp hosted, SwitchAnnouncement announcement = SwitchAnnouncement.NameAndFocus)
    {
        Switch(hosted, announcement);
        Commit();
    }

    private void Switch(HostedApp hosted, SwitchAnnouncement announcement)
    {
        if (!ReferenceEquals(hosted.Owner, this))
            throw new ArgumentException("the app belongs to a different host");
        if (hosted.IsClosed)
            throw new InvalidOperationException("the app is closed");
        if (!ReferenceEquals(_active, hosted))
        {
            if (_active is { } previous)
            {
                previous.App.IsForeground = false;
                previous.App.FocusLost?.Invoke();
                previous.RaiseDeactivated();
            }
            _active = hosted;
            hosted.App.IsForeground = true;
        }
        hosted.App.EnsureFocus();
        if (announcement == SwitchAnnouncement.NameAndFocus)
            hosted.App.Announce(hosted.Name);
        if (announcement != SwitchAnnouncement.Silent)
            hosted.App.ReannounceWithContext();
        hosted.LastSwitch = announcement;
        hosted.RaiseActivated();
    }

    /// <summary>The active app is the one in use: to the front of the
    /// recency order, which ends any walk the switching combos were
    /// on.</summary>
    private void Commit()
    {
        if (_active is not { } active || _recent.Count == 0 || ReferenceEquals(_recent[0], active))
            return;
        _recent.Remove(active);
        _recent.Insert(0, active);
        RecencyVersion++;
    }

    // ── Readers ──

    /// <summary>Attach a reader to the shared stream: it hears the
    /// active app in full and, from background apps, only the
    /// announcements of those with
    /// <see cref="HostedApp.AnnouncesInBackground"/> set. Per-app
    /// readers (attached to a hosted <see cref="SruiApp"/> directly)
    /// bypass this policy and hear their app unfiltered.</summary>
    public void AddReader(IReader reader) => _readers.Add(reader);

    /// <summary>Detach a shared reader. True when it was attached.</summary>
    public bool RemoveReader(IReader reader) => _readers.Remove(reader);

    /// <summary>Tell the shared readers the user acted (there is one
    /// voice, so one silence). The windowed loop calls this on every
    /// key-down.</summary>
    public void Interrupt()
    {
        foreach (var reader in _readers)
            reader.OnInterrupt();
        _active?.App.Interrupt();
    }

    // ── Audio ──

    /// <summary>The shared sound manager, created on first use — by
    /// the host or by any hosted app touching its <c>Audio</c>. One
    /// device for the whole program, ticked once per loop
    /// iteration.</summary>
    public SoundManager Audio => _audio ??= new SoundManager(_audioPeriodFrames);

    /// <summary>The shared audio device period in frames, as
    /// <see cref="SruiApp.AudioPeriodFrames"/>: the getter reads the
    /// granted period, the setter reconfigures the device in place —
    /// for every app at once.</summary>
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

    // ── Host hooks ──

    /// <summary>Input nothing consumed — not the active app, nor its
    /// own UnhandledInput. Return true when handled.</summary>
    public Func<InputEvent, bool>? UnhandledInput { get; set; }

    /// <summary>Physical key transitions the active app declined.
    /// Return true when handled.</summary>
    public Func<KeyInput, bool>? UnhandledKey { get; set; }

    /// <summary>The window lost keyboard focus. The active app's own
    /// <see cref="SruiApp.FocusLost"/> has already run.</summary>
    public Action? FocusLost { get; set; }

    /// <summary>A clean Alt tap. When unset, the active app's own
    /// <see cref="SruiApp.AltTap"/> runs instead.</summary>
    public Action? AltTap { get; set; }

    /// <summary>A system-wide hotkey fired, by the id it was registered
    /// under (<see cref="SystemHotkeys"/>). Runs on the app thread
    /// during the pump, whether or not the window has focus; the
    /// handler decides what to run and whether to
    /// <see cref="RaiseWindow"/>.</summary>
    public Action<int>? HotkeyPressed { get; set; }

    /// <summary>The notification-area icon was activated - Enter or
    /// Space on it, or a click. Runs on the app thread during the pump,
    /// usually with the window hidden or in the background; showing it
    /// (<see cref="ISystemTray.ShowWindow"/>) is the handler's call.</summary>
    public Action? TrayActivated { get; set; }

    /// <summary>An item of the notification-area icon's menu was
    /// chosen, by the id it was shown under.</summary>
    public Action<int>? TrayCommand { get; set; }

    /// <summary>The operating system's session is ending - shutdown,
    /// restart, sign out - and the process ends when the handler
    /// returns. Nothing can be asked of the user and nothing refuses:
    /// the handler saves what there is to save. Runs on the app
    /// thread, from inside the pump.</summary>
    public Action? SessionEnding { get; set; }

    /// <summary>An app's own code threw - a widget handler, a message
    /// handler, a ticker - while the host was delivering input, a key,
    /// messages, or a tick to it. The host decides what becomes of the
    /// app: close it, report it, both. Unset, the exception propagates
    /// out of the host as any unhandled exception would, which is
    /// right for a single-app program and wrong for a shell hosting
    /// many.</summary>
    public Action<HostedApp, Exception>? AppFailed { get; set; }

    // ── Switching combos ──

    /// <summary>The keyboard convention of this host and every app it
    /// runs (<see cref="SruiApp.KeyboardConvention"/>): the window's
    /// platform convention, Windows for a headless host unless set before
    /// apps are added.</summary>
    public KeyboardConvention KeyboardConvention { get; set; }

    /// <summary>Cycle to the next app (default ctrl+tab; on a macOS window,
    /// ctrl+` under the Mac convention, which is Command+`, since macOS
    /// keeps Command+Tab for itself): down the recency order
    /// (<see cref="RecentApps"/>), which a walk does not change, so
    /// pressing it again goes on to the one after. Checked
    /// before the active app sees the input, so no app can trap the
    /// user. Apps with <see cref="HostedApp.ExcludedFromCycling"/> are
    /// never a destination. Reserved in every hosted app: their
    /// <see cref="SruiApp.ReservedReasonFor"/> refuses the current
    /// value with a spoken reason. Null disables.</summary>
    public KeyCombo? NextAppCombo { get; set; } = KeyCombo.WithCtrl(Key.Tab);

    /// <summary>Cycle to the previous app (default ctrl+shift+tab; on a
    /// macOS window, Command+Shift+`): up the recency order, from the
    /// least recently used. Null disables.</summary>
    public KeyCombo? PreviousAppCombo { get; set; } = KeyCombo.CtrlShift(Key.Tab);

    private string? SwitchReservation(KeyCombo combo)
    {
        if (combo == NextAppCombo || combo == PreviousAppCombo)
            return $"{combo.DisplayName(KeyboardConvention)} is reserved for switching apps";
        return null;
    }

    private void Cycle(int direction)
    {
        // Excluded apps are never a destination, and with nowhere to
        // go, switching is silent — re-activating the only candidate
        // would just re-announce it.
        // The walk is through the recency order as it stands: landing
        // does not reorder it (Switch, not Activate), so the next press
        // goes on from here, and only the app the user then does
        // something in moves to the front.
        var count = _recent.Count;
        if (count == 0)
            return;
        var index = _active is { } active ? _recent.IndexOf(active) : direction > 0 ? -1 : 0;
        for (var step = 0; step < count; step++)
        {
            index = (index + direction + count) % count;
            var candidate = _recent[index];
            if (candidate.ExcludedFromCycling || ReferenceEquals(candidate, _active))
                continue;
            Switch(candidate, SwitchAnnouncement.NameAndFocus);
            return;
        }
    }

    // ── Driving (Run does this; headless hosts do it themselves) ──

    /// <summary>Dispatch one logical input: the switching combos
    /// first, then the active app's whole claim order, then
    /// <see cref="UnhandledInput"/>. False when nothing consumed it.</summary>
    public bool HandleInput(in InputEvent input)
    {
        if (NextAppCombo is { } next && input.Is(next))
        {
            Cycle(1);
            return true;
        }
        if (PreviousAppCombo is { } previous && input.Is(previous))
        {
            Cycle(-1);
            return true;
        }
        // Anything but the switching combos is using the app the user
        // is in, ending a walk there. Speak Focus is not: the window
        // regaining focus sends one by itself.
        if (input.Kind != InputKind.SpeakFocus)
            Commit();
        if (_active is { } active)
        {
            try
            {
                if (active.App.HandleInput(input))
                    return true;
            }
            catch (Exception e) when (AppFailed is { } failed)
            {
                failed(active, e);
                return true;
            }
        }
        return UnhandledInput?.Invoke(input) == true;
    }

    /// <summary>Dispatch one physical key transition to the active
    /// app, then <see cref="UnhandledKey"/>. False when nothing
    /// claimed it.</summary>
    public bool HandleKey(in KeyInput key)
    {
        if (_active is { } active)
        {
            try
            {
                if (active.App.HandleKey(key))
                    return true;
            }
            catch (Exception e) when (AppFailed is { } failed)
            {
                failed(active, e);
                return true;
            }
        }
        return UnhandledKey?.Invoke(key) == true;
    }

    /// <summary>One app's share of the loop, under <see cref="AppFailed"/>
    /// when it is set. Static lambdas only: the idle loop allocates
    /// nothing.</summary>
    private void Guarded(HostedApp hosted, Action<HostedApp> work)
    {
        if (AppFailed is not { } failed)
        {
            work(hosted);
            return;
        }
        try
        {
            work(hosted);
        }
        catch (Exception e)
        {
            failed(hosted, e);
        }
    }

    /// <summary>As <see cref="Guarded(HostedApp, Action{HostedApp})"/>,
    /// with a value threaded through so the lambda can stay static.</summary>
    private void Guarded<T>(HostedApp hosted, T state, Action<HostedApp, T> work)
    {
        if (AppFailed is not { } failed)
        {
            work(hosted, state);
            return;
        }
        try
        {
            work(hosted, state);
        }
        catch (Exception e)
        {
            failed(hosted, e);
        }
    }

    /// <summary>Deliver queued messages to their apps, then drain every
    /// app's events to its readers — the deterministic drain for
    /// headless hosts; <see cref="Tick"/> does this every iteration.</summary>
    public void DispatchEvents()
    {
        // By index, not foreach: a handler may Add or Close an app
        // mid-drain. A shifted slot at worst skips one app until the
        // next drain.
        for (var i = 0; i < _apps.Count; i++)
            Guarded(_apps[i], static hosted => hosted.DeliverMessages());
        for (var i = 0; i < _apps.Count; i++)
            Guarded(_apps[i], static hosted => hosted.App.DispatchEvents());
    }

    // ── The loop ──

    /// <summary>How long one idle iteration waits for input, in
    /// milliseconds (default 2), as <see cref="SruiApp.LoopWaitMs"/>.</summary>
    public uint LoopWaitMs { get; set; } = 2;

    /// <summary>Stop the loop after the current iteration.</summary>
    public void Quit() => _quit = true;

    /// <summary>Consulted before honoring a window-close - the close
    /// button, the taskbar, Alt+F4 with nothing else held - or any
    /// <see cref="RequestQuit"/>. Return false to keep running — the
    /// handler owns whatever the user must resolve first (unsaved
    /// changes, a confirmation). Null means quit unconditionally.</summary>
    public Func<bool>? QuitRequested { get; set; }

    /// <summary>The guarded quit path: asks <see cref="QuitRequested"/>
    /// and stops the loop only on consent, returning whether the quit
    /// is going ahead. The window's close button routes here.</summary>
    public bool RequestQuit()
    {
        if (QuitRequested is { } requested && !requested())
            return false;
        _quit = true;
        return true;
    }

    /// <summary>The host's clock in milliseconds: what the last
    /// <see cref="Tick"/> read from its stopwatch, or what the last
    /// <see cref="TickAt"/> was given. Every hosted app's
    /// <see cref="SruiApp.Now"/> is this.</summary>
    public ulong Now => _now;

    /// <summary>One loop iteration: pump and route window input, then
    /// <see cref="TickAt"/> at the stopwatch. Returns false once the
    /// window has closed or <see cref="Quit"/> was called.</summary>
    public bool Tick()
    {
        Pump();
        return TickAt((ulong)_clock.ElapsedMilliseconds);
    }

    /// <summary>One loop iteration at a clock the caller owns, with no
    /// window pump: the shared audio advances, queued messages are
    /// delivered, every hosted app's clock moves to
    /// <paramref name="now"/> (its tickers fire) and its events drain,
    /// then <see cref="Ticked"/> runs. A hosted app's own Quit closes
    /// that app (<see cref="HostedApp.Close"/>) instead of stopping the
    /// host — an app's exit path works the same standalone and hosted.
    /// This is how a headless host is driven deterministically: time
    /// is whatever the caller says it is.</summary>
    public bool TickAt(ulong now)
    {
        _now = now;
        _audio?.Tick();
        // By index, not foreach: handlers may Add or Close apps
        // mid-iteration (see DispatchEvents).
        for (var i = 0; i < _apps.Count; i++)
            Guarded(_apps[i], static hosted => hosted.DeliverMessages());
        for (var i = 0; i < _apps.Count; i++)
            Guarded(_apps[i], now, static (hosted, now) =>
            {
                if (!hosted.App.TickAt(now))
                    hosted.Close();
            });
        Ticked?.Invoke();
        return !_quit;
    }

    private void Pump()
    {
        if (Host is { } host)
        {
            foreach (var hostEvent in host.Pump(LoopWaitMs))
            {
                switch (hostEvent)
                {
                    case HostEvent.Quit:
                        RequestQuit();
                        break;
                    case HostEvent.KeyDown:
                        Interrupt();
                        break;
                    case HostEvent.AltTap:
                        if (AltTap is { } altTap)
                            altTap();
                        else
                            _active?.App.AltTap?.Invoke();
                        break;
                    case HostEvent.Key(var keyInput):
                        HandleKey(keyInput);
                        EndActiveTick();
                        break;
                    case HostEvent.FocusLost:
                        _active?.App.FocusLost?.Invoke();
                        FocusLost?.Invoke();
                        break;
                    case HostEvent.Hotkey(var id):
                        HotkeyPressed?.Invoke(id);
                        EndActiveTick();
                        break;
                    case HostEvent.TrayActivated:
                        TrayActivated?.Invoke();
                        EndActiveTick();
                        break;
                    case HostEvent.TrayCommand(var id):
                        TrayCommand?.Invoke(id);
                        EndActiveTick();
                        break;
                    case HostEvent.Input(var input):
                        HandleInput(input);
                        EndActiveTick();
                        break;
                }
            }
        }
    }

    /// <summary>One input, one tick, as in a single app's loop: the
    /// active app's pending tick ends now, so the reading for this
    /// input is its own, and any switch the input caused is heard
    /// before the next input lands in the app it switched to.</summary>
    private void EndActiveTick()
    {
        if (_active is { } active)
            Guarded(active, static hosted => hosted.App.EndTick(force: false));
    }

    /// <summary>Run until <see cref="Quit"/> or the window closes,
    /// activating the first app if none is active yet. Requires a
    /// windowed host.</summary>
    public void Run()
    {
        if (Host is null)
            throw new InvalidOperationException(
                "a headless host has no event loop; drive it yourself — Tick per iteration, or HandleInput/DispatchEvents directly");
        if (_active is null && _apps.Count > 0)
            Activate(_apps[0]);
        _quit = false;
        while (Tick())
        {
        }
    }

    /// <summary>The shared-reader policy: the active app passes
    /// everything; a background app passes only announcements, and
    /// only when it opted in.</summary>
    private sealed class Forwarder : IReader
    {
        private readonly HostedApp _hosted;

        public Forwarder(HostedApp hosted) => _hosted = hosted;

        public void OnTick(IReadOnlyList<AccessibilityEvent> events)
        {
            IReadOnlyList<AccessibilityEvent> forwarded;
            if (_hosted.IsActive)
                forwarded = events;
            else if (_hosted.AnnouncesInBackground)
            {
                var announces = new List<AccessibilityEvent>();
                foreach (var e in events)
                    if (e is AccessibilityEvent.Announce)
                        announces.Add(e);
                if (announces.Count == 0)
                    return;
                forwarded = announces;
            }
            else
                return;
            foreach (var reader in _hosted.Owner._readers)
                reader.OnTick(forwarded);
        }

        // Interrupts flow host → apps (the host broadcasts to the
        // shared readers itself), never apps → host.
        public void OnInterrupt()
        {
        }
    }
}

/// <summary>One app under a <see cref="MultiAppHost"/>: the app itself,
/// its spoken name, its background-speech policy, and a mailbox for
/// messages from the rest of the program.</summary>
public sealed class HostedApp
{
    internal MultiAppHost Owner { get; }

    /// <summary>The name switching announces. Read at announcement
    /// time, so a rename (an editor adopting its document's name, a
    /// player showing its track) speaks from the next switch on; the
    /// change itself is silent. A task list whose items read it as
    /// their line needs no sync call either.</summary>
    public string Name { get; set; }

    /// <summary>The app: build widgets into it as usual.</summary>
    public SruiApp App { get; }

    private List<object> _mailbox = new();
    private bool _closed;

    internal HostedApp(MultiAppHost owner, string name, SruiApp app)
    {
        Owner = owner;
        Name = name;
        App = app;
    }

    /// <summary>Whether this is the app the user is in.</summary>
    public bool IsActive => ReferenceEquals(Owner.Active, this);

    /// <summary>The switching combos never land here; the app is still
    /// reachable through <see cref="MultiAppHost.Activate"/> and
    /// anything that calls it — a task list, a shell's own combo. For
    /// an app the user goes to on purpose rather than passes through,
    /// like a shell's launcher.</summary>
    public bool ExcludedFromCycling { get; set; }

    /// <summary>Whether <see cref="Close"/> has run (directly, or via
    /// the app's own Quit).</summary>
    public bool IsClosed => _closed;

    /// <summary>Close the app: it leaves the host's list (switching
    /// skips it, messages to it drop), its <see cref="SruiApp"/> is
    /// disposed, and — when it was the active app — its neighbor is
    /// activated and announced. Closing a background app is silent.
    /// Idempotent. Like any operation reaching beyond a widget's own
    /// state, call it at drain time (an Activated handler, or Post);
    /// an app closing itself may equivalently call its own Quit, which
    /// the host turns into Close on the next tick.</summary>
    public void Close()
    {
        if (_closed)
            return;
        _closed = true;
        Owner.CloseApp(this);
    }

    /// <summary>The app closed and left the host. A task-list UI can
    /// also watch <see cref="MultiAppHost.AppsChanged"/>.</summary>
    public event Action? Closed;

    internal void RaiseClosed() => Closed?.Invoke();

    /// <summary>Let this app's announcements (<see cref="SruiApp.Announce"/>
    /// and widget-emitted announce events — nothing else) through the
    /// shared reader while backgrounded. Off by default: a background
    /// app is silent, and asynchronous urgency belongs to earcons.</summary>
    public bool AnnouncesInBackground { get; set; }

    /// <summary>The app became the active one. The announcement is
    /// queued and not yet read, so a handler may still trim it: with
    /// <see cref="LastSwitch"/> saying the name was spoken, a widget
    /// named for what the name already said suppresses its own.</summary>
    public event Action? Activated;

    /// <summary>How much the most recent activation said - set before
    /// <see cref="Activated"/> is raised.</summary>
    public SwitchAnnouncement LastSwitch { get; internal set; }

    /// <summary>The app was backgrounded; its FocusLost has run.</summary>
    public event Action? Deactivated;

    /// <summary>A message from <see cref="Send"/>, delivered at drain
    /// time — outside input dispatch, same thread — whether or not the
    /// app is active. Pattern-match on the message type.</summary>
    public event Action<object>? MessageReceived;

    /// <summary>Queue a message for this app; any part of the program
    /// (typically another app's handler) may call it. Delivered on the
    /// host's next tick or <see cref="MultiAppHost.DispatchEvents"/>;
    /// a message sent from a delivery handler waits for the next one.
    /// A message to a closed app is dropped silently, so senders need
    /// no lifetime bookkeeping.</summary>
    public void Send(object message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (_closed)
            return;
        _mailbox.Add(message);
    }

    internal void RaiseActivated() => Activated?.Invoke();

    internal void RaiseDeactivated() => Deactivated?.Invoke();

    internal void DeliverMessages()
    {
        if (_mailbox.Count == 0)
            return;
        // Swap before delivering: a handler that sends to its own app
        // queues for the next drain instead of looping this one.
        var batch = _mailbox;
        _mailbox = new List<object>();
        foreach (var message in batch)
            MessageReceived?.Invoke(message);
    }
}
