using System.Runtime.InteropServices;

namespace ARI.Plugins.Discord;

/// <summary>
/// Encodes 20 ms frames of 48 kHz stereo 16-bit PCM to Opus for <c>IAudioClient.CreateOpusStream</c>.
/// <para>Discord.Net's own PCM stream can't be used on Apple Silicon: it configures its encoder through
/// <c>opus_encoder_ctl</c>, a variadic C function, as if it weren't variadic. On arm64 macOS variadic arguments go on
/// the stack rather than in registers, so every setting arrives as garbage and fails with BadArg, and no audio is ever
/// sent. Creating and encoding are ordinary calls and work everywhere, and Opus's defaults suit speech, so this encoder
/// never calls ctl at all.</para>
/// </summary>
internal sealed class OpusFrameEncoder : IDisposable
{
    internal const int SampleRate      = 48000;
    internal const int Channels        = 2;
    internal const int FrameSamples    = SampleRate / 50;                   // 20 ms per channel
    internal const int FrameBytes      = FrameSamples * Channels * 2;       // 3840
    private  const int ApplicationVoip = 2048;
    private  const int MaxPacketBytes  = 4000;

    [DllImport("opus", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr opus_encoder_create(int fs, int channels, int application, out int error);
    [DllImport("opus", CallingConvention = CallingConvention.Cdecl)]
    private static extern int opus_encode(IntPtr st, byte[] pcm, int frameSize, byte[] data, int maxDataBytes);
    [DllImport("opus", CallingConvention = CallingConvention.Cdecl)]
    private static extern void opus_encoder_destroy(IntPtr st);

    private readonly IntPtr encoder;
    private readonly byte[] packet = new byte[MaxPacketBytes];

    internal OpusFrameEncoder()
    {
        encoder = opus_encoder_create(SampleRate, Channels, ApplicationVoip, out int error);
        if (error != 0 || encoder == IntPtr.Zero) throw new InvalidOperationException($"opus_encoder_create failed ({error}).");
    }

    /// <summary>Encodes one 20 ms frame (exactly <see cref="FrameBytes"/> bytes) and returns the Opus packet.</summary>
    internal ReadOnlyMemory<byte> Encode(byte[] frame)
    {
        int n = opus_encode(encoder, frame, FrameSamples, packet, packet.Length);
        if (n < 0) throw new InvalidOperationException($"opus_encode failed ({n}).");
        return packet.AsMemory(0, n);
    }

    public void Dispose() => opus_encoder_destroy(encoder);
}
