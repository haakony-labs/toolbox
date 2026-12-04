namespace HaakonyToolbox.Transcription;

/// <summary>
/// Streaming mono resampler, to Whisper's 16 kHz by default (48 kHz for screen recordings). When downsampling it first low-pass filters
/// (windowed-sinc FIR, cutoff just under 8 kHz) so higher frequencies don't fold back into the
/// speech band, then interpolates linearly between the filtered samples.
/// </summary>
internal sealed class Resampler
{
    public const int TargetRate = 16_000;
    private const int Taps = 63;

    private readonly double _step;     // input samples per output sample
    private readonly float[]? _filter;
    private readonly float[] _history = new float[Taps - 1];
    private readonly List<float> _pending = [];
    private double _position;          // index into _pending of the next output sample

    public Resampler(int inputRate, int outputRate = TargetRate)
    {
        if (inputRate <= 0) throw new ArgumentOutOfRangeException(nameof(inputRate));
        if (outputRate <= 0) throw new ArgumentOutOfRangeException(nameof(outputRate));
        InputRate = inputRate;
        OutputRate = outputRate;
        _step = inputRate / (double)outputRate;
        // Cut just under the new Nyquist frequency (7.2 kHz for 16 kHz output).
        if (inputRate > outputRate) _filter = LowPass(0.45 * outputRate / inputRate);
    }

    public int InputRate { get; }
    public int OutputRate { get; }

    public float[] Process(ReadOnlySpan<float> input)
    {
        if (InputRate == OutputRate) return input.ToArray();

        if (_filter == null)
            foreach (float s in input) _pending.Add(s);
        else
            Filter(input);

        var output = new List<float>((int)(input.Length / _step) + 2);
        while (_position + 1 < _pending.Count)
        {
            int i = (int)_position;
            float frac = (float)(_position - i);
            output.Add(_pending[i] + (_pending[i + 1] - _pending[i]) * frac);
            _position += _step;
        }
        int consumed = Math.Min((int)_position, _pending.Count);
        _pending.RemoveRange(0, consumed);
        _position -= consumed;
        return [.. output];
    }

    private void Filter(ReadOnlySpan<float> input)
    {
        var filter = _filter!;
        int historyLength = _history.Length;
        for (int n = 0; n < input.Length; n++)
        {
            // y[n] = sum filter[k] * x[n-k], with x before this block taken from _history
            double acc = 0;
            for (int k = 0; k < filter.Length; k++)
            {
                int index = n - k;
                float x = index >= 0 ? input[index] : _history[historyLength + index];
                acc += filter[k] * x;
            }
            _pending.Add((float)acc);
        }
        // keep the last Taps-1 inputs for the next block
        if (input.Length >= historyLength)
        {
            input[^historyLength..].CopyTo(_history);
        }
        else
        {
            Array.Copy(_history, input.Length, _history, 0, historyLength - input.Length);
            input.CopyTo(_history.AsSpan(historyLength - input.Length));
        }
    }

    /// <summary>Blackman-windowed sinc low-pass; <paramref name="cutoff"/> is a fraction of the sample rate.</summary>
    internal static float[] LowPass(double cutoff)
    {
        var taps = new float[Taps];
        int middle = Taps / 2;
        double sum = 0;
        for (int i = 0; i < Taps; i++)
        {
            int m = i - middle;
            double sinc = m == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * m) / (Math.PI * m);
            double window = 0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (Taps - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (Taps - 1));
            taps[i] = (float)(sinc * window);
            sum += taps[i];
        }
        for (int i = 0; i < Taps; i++) taps[i] = (float)(taps[i] / sum); // unity gain at DC
        return taps;
    }
}
