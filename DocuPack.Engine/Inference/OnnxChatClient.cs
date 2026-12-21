using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.ML.OnnxRuntimeGenAI;

namespace DocuPack.Engine.Inference;

/// <summary>
/// Executes Small Language Models (e.g., Phi-3.5-mini-instruct INT4) directly in-process
/// using Microsoft.ML.OnnxRuntimeGenAI.
/// </summary>
public sealed class OnnxChatClient : IChatClient, IDisposable
{
    private readonly Model _model;
    private readonly Tokenizer _tokenizer;
    private readonly ChatClientMetadata _metadata;

    public OnnxChatClient(string modelDirectory)
    {
        if (!Directory.Exists(modelDirectory))
        {
            throw new DirectoryNotFoundException($"ONNX model directory not found: {modelDirectory}");
        }

        _model = new Model(modelDirectory);
        _tokenizer = new Tokenizer(_model);
        _metadata = new ChatClientMetadata("OnnxRuntimeGenAI", new Uri($"file://{modelDirectory}"));
    }

    public ChatClientMetadata Metadata => _metadata;

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var sb = new StringBuilder();

        await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            sb.Append(update.Text);
        }

        return new ChatResponse(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, sb.ToString()));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string prompt = FormatPrompt(messages);

        // 1. Encode prompt using the model's tokenizer
        using var sequences = _tokenizer.Encode(prompt);

        // 2. Configure search parameters (length, temperature, top_p)
        using var generatorParams = new GeneratorParams(_model);
        generatorParams.SetSearchOption("max_length", (int)(options?.MaxOutputTokens ?? 1024) + sequences[0].Length);

        if (options?.Temperature.HasValue == true)
        {
            generatorParams.SetSearchOption("temperature", options.Temperature.Value);
        }

        if (options?.TopP.HasValue == true)
        {
            generatorParams.SetSearchOption("top_p", options.TopP.Value);
        }

        // 3. Create Generator and attach the token sequences directly
        using var generator = new Generator(_model, generatorParams);
        generator.AppendTokenSequences(sequences);

        using var tokenizerStream = _tokenizer.CreateStream();

        // 4. Token generation loop
        while (!generator.IsDone() && !cancellationToken.IsCancellationRequested)
        {
            // Yield execution to preserve cooperative async looping
            await Task.Yield();

            // Computes logits and predicts next token internally
            generator.GenerateNextToken();

            // Retrieve the last generated token in the active sequence
            var sequence = generator.GetSequence(0);
            int nextToken = sequence[^1];
            string chunk = tokenizerStream.Decode(nextToken);

            if (!string.IsNullOrEmpty(chunk))
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, chunk);
            }
        }
    }

    private static string FormatPrompt(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages)
    {
        var sb = new StringBuilder();

        foreach (var msg in messages)
        {
            string role = msg.Role == ChatRole.System ? "system" :
                          msg.Role == ChatRole.User ? "user" : "assistant";

            sb.Append($"<|{role}|>\n{msg.Text}<|end|>\n");
        }

        sb.Append("<|assistant|>\n");
        return sb.ToString();
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
        _tokenizer.Dispose();
        _model.Dispose();
    }
}