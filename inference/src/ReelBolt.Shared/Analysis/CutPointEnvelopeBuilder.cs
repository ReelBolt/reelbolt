namespace ReelBolt.Shared.Analysis;

/// <summary>
/// Builds the 10 ms energy envelope from 16-bit little-endian mono PCM, one chunk at a time, so a long file never sits in memory
/// as samples. Each hop is the mean square of its 160 samples at 16 kHz, smoothed 1-2-1 with its neighbours, in dBFS floored at -80.
/// </summary>
public sealed class CutPointEnvelopeBuilder(int sampleRate = CutPointEnvelopeBuilder.SampleRate)
{
    public const int SampleRate = 16000;
    public const double HopSec = 0.010;
    public const float FloorDb = -80f;

    private readonly int _hopSamples = (int)Math.Round(sampleRate * HopSec);
    private readonly List<double> _blocks = [];
    private double _sum;
    private int _inBlock;
    private byte _carry;
    private bool _hasCarry;

    public int Hops => _blocks.Count;

    public void Append(ReadOnlySpan<byte> pcm)
    {
        int i = 0;
        if (_hasCarry && pcm.Length > 0)
        {
            Add((short)(_carry | (pcm[0] << 8)));
            _hasCarry = false;
            i = 1;
        }

        for (; i + 1 < pcm.Length; i += 2)
        {
            Add((short)(pcm[i] | (pcm[i + 1] << 8)));
        }

        if (i < pcm.Length)
        {
            _carry = pcm[i];
            _hasCarry = true;
        }
    }

    public CutPointEnvelope Complete()
    {
        List<double> blocks = [.. _blocks];
        if (_inBlock > 0)
        {
            blocks.Add(_sum / _inBlock);
        }

        float[] db = new float[blocks.Count];
        for (int i = 0; i < blocks.Count; i++)
        {
            double previous = i > 0 ? blocks[i - 1] : blocks[i];
            double next = i + 1 < blocks.Count ? blocks[i + 1] : blocks[i];
            double energy = (0.25 * previous) + (0.5 * blocks[i]) + (0.25 * next);
            double normalised = energy / (32768.0 * 32768.0);
            db[i] = normalised <= 0 ? FloorDb : (float)Math.Max(FloorDb, 10 * Math.Log10(normalised));
        }

        return new CutPointEnvelope(HopSec, db);
    }

    private void Add(short sample)
    {
        _sum += (double)sample * sample;
        if (++_inBlock == _hopSamples)
        {
            _blocks.Add(_sum / _inBlock);
            _sum = 0;
            _inBlock = 0;
        }
    }
}
