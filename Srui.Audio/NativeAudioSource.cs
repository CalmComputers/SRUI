namespace Srui.Audio;

/// <summary>
/// A source fed by native code: the audio thread calls the two
/// functions given, straight from the engine, and no managed code runs
/// there, so a garbage collection never holds the sound up. For a
/// native library that renders sound of its own - a synthesiser, a
/// mixing engine - and wants it heard through the shared device.
/// <para>
/// <c>read</c> is <c>uint64_t read(void* user, float* frames, uint64_t
/// frameCount)</c>: it fills interleaved f32 frames and returns how
/// many, 0 ending the stream. <c>seek</c> is <c>uint32_t seek(void*
/// user, uint64_t frameIndex)</c>, nonzero for success; a live source
/// answers nonzero and does nothing. Both are cdecl. The caller keeps
/// the library loaded, and <c>user</c> alive, until the sound that was
/// given this source has been disposed.
/// </para>
/// </summary>
public sealed class NativeAudioSource : PullAudioSource
{
    private readonly IntPtr _read;
    private readonly IntPtr _seek;
    private readonly IntPtr _user;

    public NativeAudioSource(uint channels, uint sampleRate, IntPtr read, IntPtr seek, IntPtr user)
        : base(channels, sampleRate, 0)
    {
        if (read == IntPtr.Zero || seek == IntPtr.Zero)
            throw new ArgumentNullException(read == IntPtr.Zero ? nameof(read) : nameof(seek));
        _read = read;
        _seek = seek;
        _user = user;
    }

    private protected override unsafe IntPtr CreateNative() =>
        NativeMethods.cosmos_pull_ds_create(
            Channels, SampleRate, LengthFrames,
            (delegate* unmanaged[Cdecl]<IntPtr, float*, ulong, ulong>)_read,
            (delegate* unmanaged[Cdecl]<IntPtr, ulong, uint>)_seek,
            _user);

    /// <summary>Never called: the engine reads through the native
    /// function. Silence, for a caller driving the source by hand.</summary>
    public override ulong Read(Span<float> buffer, ulong frameCount)
    {
        buffer.Clear();
        return frameCount;
    }

    public override bool Seek(ulong frameIndex) => true;
}
