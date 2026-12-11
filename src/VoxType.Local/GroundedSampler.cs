using LLama.Native;
using LLama.Sampling;
using VoxType.Core.Transcription;

namespace VoxType.Local;

/// <summary>
/// Greedy decoding under <see cref="GroundedText"/>: of the model's likeliest tokens, the first that keeps every word one
/// the speaker said (or a screen or dictionary term, a digit, formatting). When none of them fits, writing ends.
/// Dhun Bench v2: same accuracy as plain greedy, and runaway generations stop sooner.
/// </summary>
/// <param name="stop">The model's end-of-text token, returned when nothing fits. It has to be one the executor stops on: an
/// end marker it doesn't (Qwen3's &lt;|endoftext|&gt; in an instruct model) keeps it generating to its token limit.</param>
public sealed class GroundedSampler(string[] pieces, IReadOnlySet<int> ends, GroundedText allowed, int stop) : ISamplingPipeline
{
    private const int Candidates = 64;
    private readonly int[] _top = new int[Candidates];
    private readonly float[] _scores = new float[Candidates];
    private string _partial = "";

    public LLamaToken Sample(SafeLLamaContextHandle ctx, int index)
    {
        var logits = ctx.GetLogitsIth(index);
        var count = 0;
        for (var token = 0; token < logits.Length; token++)
        {
            var score = logits[token];
            if (count == Candidates && score <= _scores[Candidates - 1]) continue;
            var at = count < Candidates ? count++ : Candidates - 1;
            while (at > 0 && _scores[at - 1] < score)
            {
                _scores[at] = _scores[at - 1];
                _top[at] = _top[at - 1];
                at--;
            }
            _scores[at] = score;
            _top[at] = token;
        }
        // The executor keeps what this returns without calling Accept (LLamaSharp 0.30), so the open word is tracked here.
        for (var i = 0; i < count; i++)
        {
            var token = _top[i];
            if (ends.Contains(token))
            {
                if (allowed.Complete(_partial)) return (LLamaToken)token;
            }
            else if (allowed.Fits(_partial, pieces[token], out var next))
            {
                _partial = next;
                return (LLamaToken)token;
            }
        }
        return (LLamaToken)stop;
    }

    public void Accept(LLamaToken token)
    {
    }

    public void Apply(SafeLLamaContextHandle ctx, LLamaTokenDataArray data)
    {
    }

    public void Reset() => _partial = "";

    public void Dispose()
    {
    }
}
