using System.Text;

namespace DocuPack.Core.Text;

/// <summary>
/// Splits continuous text into overlapping windows suitable for embedding generation and hybrid search.
/// </summary>
public static class TextChunker
{
    public static IReadOnlyList<string> SplitByCharacters(string text, int chunkSize = 400, int overlap = 80)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        text = text.Replace("\r\n", "\n").Replace('\r', '\n');

        if (text.Length <= chunkSize)
            return [text.Trim()];

        var chunks = new List<string>();
        int step = Math.Max(1, chunkSize - overlap);
        int position = 0;

        while (position < text.Length)
        {
            int length = Math.Min(chunkSize, text.Length - position);
            string chunk = text.Substring(position, length).Trim();

            if (!string.IsNullOrWhiteSpace(chunk))
            {
                chunks.Add(chunk);
            }

            position += step;
        }

        return chunks;
    }
}