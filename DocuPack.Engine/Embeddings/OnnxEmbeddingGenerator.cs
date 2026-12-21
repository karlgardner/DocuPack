using System.Numerics.Tensors;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace DocuPack.Engine.Embeddings;

/// <summary>
/// Generates text embeddings in-process using an ONNX embedding model (e.g., bge-small or all-MiniLM)
/// and Microsoft.ML.Tokenizers v2.x with robust Unicode sanitization.
/// </summary>
public sealed class OnnxEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>, IDisposable
{
    private readonly InferenceSession _session;
    private readonly BertTokenizer _tokenizer;
    private readonly EmbeddingGeneratorMetadata _metadata;

    public OnnxEmbeddingGenerator(string modelPath, string vocabPath)
    {
        var sessionOptions = new SessionOptions();
        try
        {
            sessionOptions.AppendExecutionProvider_DML(0);
        }
        catch
        {
            // Fallback to CPU execution
        }

        _session = new InferenceSession(modelPath, sessionOptions);
        _tokenizer = BertTokenizer.Create(vocabPath);
        _metadata = new EmbeddingGeneratorMetadata("OnnxRuntimeEmbeddings", new Uri($"file://{modelPath}"));
    }

    public EmbeddingGeneratorMetadata Metadata => _metadata;

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var result = new GeneratedEmbeddings<Embedding<float>>();

        foreach (var rawText in values)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 1. Sanitize text to remove orphaned surrogates or illegal Unicode code points
            string cleanText = SanitizeUnicode(rawText);
            if (string.IsNullOrWhiteSpace(cleanText))
            {
                cleanText = " ";
            }

            // 2. Tokenize sanitized string
            IReadOnlyList<int> tokenIds = _tokenizer.EncodeToIds(cleanText);
            int seqLen = Math.Min(tokenIds.Count, 512);

            long[] inputIds = new long[seqLen];
            long[] attentionMask = new long[seqLen];
            long[] tokenTypeIds = new long[seqLen];

            for (int i = 0; i < seqLen; i++)
            {
                inputIds[i] = tokenIds[i];
                attentionMask[i] = 1;
                tokenTypeIds[i] = 0;
            }

            var dimensions = new[] { 1, seqLen };
            var inputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(inputIds, dimensions)),
                NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(attentionMask, dimensions)),
                NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(tokenTypeIds, dimensions))
            };

            using var outputs = _session.Run(inputs);
            var outputTensor = outputs.First().AsTensor<float>();

            int hiddenDim = outputTensor.Dimensions[2];
            float[] embedding = new float[hiddenDim];

            // Mean pooling over token sequence
            for (int t = 0; t < seqLen; t++)
            {
                for (int d = 0; d < hiddenDim; d++)
                {
                    embedding[d] += outputTensor[0, t, d];
                }
            }

            for (int d = 0; d < hiddenDim; d++)
            {
                embedding[d] /= seqLen;
            }

            // SIMD Cosine Normalization
            float norm = TensorPrimitives.Norm(embedding.AsSpan());
            if (norm > 0)
            {
                for (int d = 0; d < hiddenDim; d++)
                {
                    embedding[d] /= norm;
                }
            }

            result.Add(new Embedding<float>(embedding));
        }

        return Task.FromResult(result);
    }

    /// <summary>
    /// Filters out illegal Unicode code points, solitary surrogate characters,
    /// and control bytes that trigger ArgumentException in ICU normalization.
    /// </summary>
    private static string SanitizeUnicode(string input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        var sb = new StringBuilder(input.Length);

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];

            if (char.IsHighSurrogate(c))
            {
                // Verify the next char is a valid low surrogate pair
                if (i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]))
                {
                    sb.Append(c);
                    sb.Append(input[++i]);
                }
                // Else: lone high surrogate dropped
            }
            else if (char.IsLowSurrogate(c))
            {
                // Lone low surrogate dropped
            }
            else if (!char.IsControl(c) || c == '\n' || c == '\r' || c == '\t')
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
        _session.Dispose();
    }
}