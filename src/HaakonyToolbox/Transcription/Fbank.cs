namespace HaakonyToolbox.Transcription;

/// <summary>
/// Kaldi-style log mel filterbank features, as WeSpeaker computes them at inference
/// (torchaudio.compliance.kaldi.fbank defaults: 25 ms frames every 10 ms, DC removal, pre-emphasis
/// 0.97, Povey window, 512-point FFT, 80 mel bands from 20 Hz to 8 kHz, no dither), followed by
/// per-utterance mean normalisation.
/// </summary>
internal static class Fbank
{
    public const int Bins = 80;
    private const int Rate = Resampler.TargetRate;
    private const int FrameLength = 400; // 25 ms
    private const int FrameShift = 160;  // 10 ms
    private const int FftSize = 512;
    private static readonly float[] Window = PoveyWindow();
    private static readonly (int First, float[] Weights)[] MelBanks = BuildMelBanks();

    /// <summary>Features as [frames × 80], row-major; empty when there's less than one frame.</summary>
    public static float[] Compute(ReadOnlySpan<float> samples, out int frames, bool normalize = true)
    {
        frames = samples.Length < FrameLength ? 0 : 1 + (samples.Length - FrameLength) / FrameShift;
        var features = new float[frames * Bins];
        var frame = new double[FrameLength];
        var re = new double[FftSize];
        var im = new double[FftSize];
        var power = new double[FftSize / 2 + 1];

        for (int f = 0; f < frames; f++)
        {
            var src = samples.Slice(f * FrameShift, FrameLength);
            double mean = 0;
            for (int i = 0; i < FrameLength; i++)
            {
                frame[i] = src[i] * 32768.0; // Kaldi works on 16-bit sample values
                mean += frame[i];
            }
            mean /= FrameLength;
            for (int i = 0; i < FrameLength; i++) frame[i] -= mean;
            for (int i = FrameLength - 1; i > 0; i--) frame[i] -= 0.97 * frame[i - 1];
            frame[0] -= 0.97 * frame[0];

            Array.Clear(re);
            Array.Clear(im);
            for (int i = 0; i < FrameLength; i++) re[i] = frame[i] * Window[i];
            Fft(re, im);
            for (int k = 0; k <= FftSize / 2; k++) power[k] = re[k] * re[k] + im[k] * im[k];

            for (int m = 0; m < Bins; m++)
            {
                var (first, weights) = MelBanks[m];
                double energy = 0;
                for (int j = 0; j < weights.Length; j++) energy += weights[j] * power[first + j];
                features[f * Bins + m] = (float)Math.Log(Math.Max(energy, 1.1920928955078125e-07));
            }
        }

        // Mean normalisation per band over the utterance.
        for (int m = 0; m < Bins && frames > 0 && normalize; m++)
        {
            double sum = 0;
            for (int f = 0; f < frames; f++) sum += features[f * Bins + m];
            float avg = (float)(sum / frames);
            for (int f = 0; f < frames; f++) features[f * Bins + m] -= avg;
        }
        return features;
    }

    private static float[] PoveyWindow()
    {
        var w = new float[FrameLength];
        for (int i = 0; i < FrameLength; i++)
            w[i] = (float)Math.Pow(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FrameLength - 1)), 0.85);
        return w;
    }

    private static double Mel(double hz) => 1127.0 * Math.Log(1 + hz / 700.0);

    /// <summary>Triangular filters, equally spaced on the mel scale, over FFT bins 0..255 (Kaldi skips the Nyquist bin).</summary>
    private static (int, float[])[] BuildMelBanks()
    {
        double low = Mel(20), high = Mel(Rate / 2.0);
        double delta = (high - low) / (Bins + 1);
        var banks = new (int, float[])[Bins];
        for (int m = 0; m < Bins; m++)
        {
            double left = low + m * delta, center = left + delta, right = center + delta;
            var weights = new List<float>();
            int first = -1;
            for (int k = 0; k < FftSize / 2; k++)
            {
                double mel = Mel(k * (double)Rate / FftSize);
                double w = mel > left && mel < right ? (mel <= center ? (mel - left) / (center - left) : (right - mel) / (right - center)) : 0;
                if (w > 0)
                {
                    if (first < 0) first = k;
                    while (first + weights.Count < k) weights.Add(0); // keep it contiguous
                    weights.Add((float)w);
                }
            }
            banks[m] = (Math.Max(0, first), weights.ToArray());
        }
        return banks;
    }

    /// <summary>In-place iterative radix-2 FFT.</summary>
    internal static void Fft(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double angle = -2 * Math.PI / len;
            double wr = Math.Cos(angle), wi = Math.Sin(angle);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = a + len / 2;
                    double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                    (cr, ci) = (cr * wr - ci * wi, cr * wi + ci * wr);
                }
            }
        }
    }
}
