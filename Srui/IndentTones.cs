using Srui.Audio;

namespace Srui;

/// <summary>The reader that plays indentation: when a tick carries an
/// editor line whose indentation is news, and the verbosity asks for
/// tones (<see cref="SpeechVerbosity.Indent"/>), one short quiet note
/// whose pitch is the indentation - 220 Hz for none, a quarter tone up
/// for each space and four for each tab, as far as four octaves. The
/// note is a pulse wave through a lowpass that follows the pitch half
/// way, and dies away over a tenth of a second. A new note takes over
/// from one still sounding. Windowed apps and hosts carry one already;
/// attach another only to a headless app with a voice of its own. The
/// audio device is not opened until the first note.</summary>
public sealed class IndentTones : IReader
{
    private const double BaseHz = 220;
    private const int MaxQuarterTones = 4 * 24;
    private const double Seconds = 0.1;
    private const double AttackSeconds = 0.001;
    private const float Peak = 0.2f;
    private const double PulseWidth = 0.25;
    private const int Harmonics = 24;
    private const double CutoffHz = 660;             // at the base pitch
    private const double KeyTracking = 0.5;

    private readonly Func<SoundManager> _audio;
    private readonly SpeechVerbosity _verbosity;

    // Two voices, so the outgoing note can fade in the moment the
    // incoming one starts: cut dead, it would click.
    private SoundManager? _manager;
    private readonly Sound?[] _voices = new Sound?[2];
    private Note? _sounding;
    private int _next;

    // The rendered notes, by quarter tones, at one device rate.
    private readonly Dictionary<int, float[]> _notes = new();
    private uint _rate;

    /// <summary>A tone reader playing through a manager, which is asked
    /// for at the first note, under a live verbosity.</summary>
    public IndentTones(Func<SoundManager> audio, SpeechVerbosity verbosity)
    {
        _audio = audio;
        _verbosity = verbosity;
    }

    /// <inheritdoc/>
    public void OnTick(IReadOnlyList<AccessibilityEvent> events)
    {
        if (_verbosity.Indent is not (IndentReading.Tones or IndentReading.SpeechAndTones))
            return;
        Indentation? news = null;
        foreach (var e in events)
            news = NewsIn(e) ?? news;
        if (news is { } indent)
            Play(indent);
    }

    /// <summary>The indentation an event reports, or null.</summary>
    internal static Indentation? NewsIn(AccessibilityEvent e) => e switch
    {
        AccessibilityEvent.TextNav nav => nav.Indent,
        AccessibilityEvent.Selection selection => selection.Indent,
        AccessibilityEvent.UndoRedo undo => undo.Indent,
        AccessibilityEvent.EditNoop noop => noop.Indent,
        AccessibilityEvent.Announce announce => announce.Indent,
        AccessibilityEvent.FieldValue { Value: Indentation indent } value
            when ReferenceEquals(value.Field, Fields.Indent) => indent,
        _ => null,
    };

    private void Play(Indentation indent)
    {
        try
        {
            var manager = _audio();
            if (!ReferenceEquals(manager, _manager))
            {
                _manager = manager;
                Array.Clear(_voices);
                _sounding = null;
            }
            if (_rate != manager.SampleRate)
            {
                _rate = manager.SampleRate;
                _notes.Clear();
            }
            var quarterTones = QuarterTones(indent);
            if (!_notes.TryGetValue(quarterTones, out var samples))
                _notes[quarterTones] = samples = Render(quarterTones, _rate);
            var note = new Note(samples, _rate);
            var voice = _voices[_next] ??= manager.CreateSound();
            _next = 1 - _next;
            voice.LoadPull(note);
            _sounding?.Release();
            _sounding = note;
            voice.Play();
        }
        catch (AudioException)
        {
            // No device, or one that went away: the note is lost and
            // the editor goes on.
        }
    }

    /// <summary>Quarter tones above the base pitch.</summary>
    internal static int QuarterTones(Indentation indent) => Math.Min(indent.Width, MaxQuarterTones);

    /// <summary>The pitch of a note.</summary>
    internal static double Frequency(int quarterTones) => BaseHz * Math.Pow(2, quarterTones / 24.0);

    /// <summary>One note, mono. The pulse is summed from its harmonics,
    /// each at the level the lowpass leaves it, so nothing aliases.</summary>
    internal static float[] Render(int quarterTones, uint rate) => Render(Frequency(quarterTones), rate);

    /// <summary>The same note at any pitch, to play through a
    /// <see cref="Sound"/> (<see cref="Sound.LoadPull"/>) for
    /// something other than indentation.</summary>
    public static PullAudioSource Tone(double hz, uint rate) => new Note(Render(hz, rate), rate);

    private static float[] Render(double hz, uint rate)
    {
        var cutoff = CutoffHz * Math.Pow(hz / BaseHz, KeyTracking);
        var wave = new double[(int)(Seconds * rate)];
        for (var n = 1; n <= Harmonics && n * hz < rate * 0.45; n++)
        {
            var level = Math.Sin(n * Math.PI * PulseWidth) / n
                / Math.Sqrt(1 + Math.Pow(n * hz / cutoff, 4));
            var step = 2 * Math.PI * n * hz / rate;
            for (var i = 0; i < wave.Length; i++)
                wave[i] += level * Math.Cos(step * i);
        }
        var loudest = 0.0;
        foreach (var sample in wave)
            loudest = Math.Max(loudest, Math.Abs(sample));
        var note = new float[wave.Length];
        for (var i = 0; i < note.Length; i++)
            note[i] = (float)(wave[i] / loudest * Peak * Envelope((double)i / rate));
        return note;
    }

    /// <summary>The level of a note at a time into it: a short rise,
    /// so it starts without a click, under a quadratic fall.</summary>
    internal static double Envelope(double seconds)
    {
        var left = Math.Max(0, 1 - seconds / Seconds);
        return left * left * Math.Min(1, seconds / AttackSeconds);
    }

    /// <summary>A note being played: its samples, and a quick fade to
    /// the end once released.</summary>
    internal sealed class Note : PullAudioSource
    {
        private const double ReleaseSeconds = 0.002;

        private readonly float[] _samples;
        private readonly float _fadeStep;
        private int _at;
        private float _fade = 1;
        private volatile bool _released;

        public Note(float[] samples, uint rate) : base(1, rate, (ulong)samples.Length)
        {
            _samples = samples;
            _fadeStep = (float)(1 / (ReleaseSeconds * rate));
        }

        public void Release() => _released = true;

        public override ulong Read(Span<float> buffer, ulong frameCount)
        {
            var count = (int)Math.Min(frameCount, (ulong)(_samples.Length - _at));
            var released = _released;
            for (var i = 0; i < count; i++)
            {
                if (released && (_fade -= _fadeStep) <= 0)
                {
                    _at = _samples.Length;
                    return (ulong)i;
                }
                buffer[i] = _samples[_at++] * _fade;
            }
            return (ulong)count;
        }

        public override bool Seek(ulong frameIndex)
        {
            if (frameIndex > (ulong)_samples.Length)
                return false;
            _at = (int)frameIndex;
            return true;
        }
    }
}
