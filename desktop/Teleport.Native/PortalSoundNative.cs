using System.Runtime.InteropServices;

namespace Teleport.Native;

public enum PortalSoundKind
{
    Send,
    Receive,
    PairRequest,
    Error
}

/// <summary>
/// Synthesizes crisp, subtle in-memory PCM WAV chimes for Teleport events
/// and plays them asynchronously via WinMM (`PlaySoundW`). Zero external audio files required.
/// </summary>
public static class PortalSoundNative
{
    private const uint SND_ASYNC = 0x0001;
    private const uint SND_NODEFAULT = 0x0002;
    private const uint SND_MEMORY = 0x0004;

    private static readonly Lazy<byte[]> SendWav = new(() => BuildChime((520, 0.055, 0.14), (740, 0.075, 0.10)));
    private static readonly Lazy<byte[]> ReceiveWav = new(() => BuildChime((587, 0.070, 0.14), (880, 0.115, 0.12)));
    private static readonly Lazy<byte[]> PairWav = new(() => BuildChime((440, 0.080, 0.12), (659, 0.080, 0.12), (880, 0.120, 0.10)));
    private static readonly Lazy<byte[]> ErrorWav = new(() => BuildChime((300, 0.090, 0.14), (220, 0.120, 0.12)));

    // Keep reference to active pinned WAV buffer while async playback runs.
    private static byte[]? _activeBuffer;

    [DllImport("winmm.dll", SetLastError = true)]
    private static extern bool PlaySoundW(byte[] pszSound, IntPtr hmod, uint fdwSound);

    public static void Play(PortalSoundKind kind)
    {
        try
        {
            byte[] wav = kind switch
            {
                PortalSoundKind.Send => SendWav.Value,
                PortalSoundKind.Receive => ReceiveWav.Value,
                PortalSoundKind.PairRequest => PairWav.Value,
                PortalSoundKind.Error => ErrorWav.Value,
                _ => ReceiveWav.Value
            };
            _activeBuffer = wav;
            _ = PlaySoundW(wav, IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
        }
        catch
        {
            // Audio failures should never disrupt transfers.
        }
    }

    private static byte[] BuildChime(params (double FreqHz, double DurationSec, double Volume)[] tones)
    {
        const int sampleRate = 22050;
        var samples = new List<short>();

        foreach (var (freq, dur, vol) in tones)
        {
            int count = (int)(sampleRate * dur);
            for (int i = 0; i < count; i++)
            {
                double t = (double)i / sampleRate;
                double progress = (double)i / count;
                // Smooth attack + exponential decay envelope
                double env = Math.Min(1.0, i / 120.0) * Math.Exp(-3.2 * progress);
                double wave = Math.Sin(2.0 * Math.PI * freq * t);
                double val = wave * env * vol * short.MaxValue;
                samples.Add((short)Math.Clamp(val, short.MinValue, short.MaxValue));
            }
        }

        int dataBytes = samples.Count * 2;
        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms);

        // Standard RIFF/WAVE header
        bw.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
        bw.Write(36 + dataBytes);
        bw.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E' });
        bw.Write(new[] { (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
        bw.Write(16); // PCM chunk size
        bw.Write((short)1); // AudioFormat = PCM
        bw.Write((short)1); // Mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
        bw.Write(dataBytes);
        foreach (short s in samples)
        {
            bw.Write(s);
        }
        return ms.ToArray();
    }
}
