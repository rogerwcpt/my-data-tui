using System.Globalization;
using System.Text;

namespace MyDb.Completion.Lsp;

/// <summary>
/// LSP JSON-RPC 2.0 Content-Length message framing over arbitrary streams.
/// </summary>
public static class LspMessageFraming
{
    public static async Task WriteMessageAsync(
        Stream stream,
        ReadOnlyMemory<byte> utf8Payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        string header = $"Content-Length: {utf8Payload.Length}\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(utf8Payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<byte[]?> ReadMessageAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        int contentLength = -1;
        List<byte> lineBuf = new(64);
        byte[] single = new byte[1];

        while (true)
        {
            lineBuf.Clear();
            while (true)
            {
                int read = await stream.ReadAsync(single.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }

                byte b = single[0];
                if (b == (byte)'\n')
                {
                    break;
                }

                if (b != (byte)'\r')
                {
                    lineBuf.Add(b);
                }
            }

            if (lineBuf.Count == 0)
            {
                if (contentLength >= 0)
                {
                    break;
                }

                continue;
            }

            string headerLine = Encoding.ASCII.GetString(lineBuf.ToArray());
            const string prefix = "Content-Length:";
            if (headerLine.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string numStr = headerLine[prefix.Length..].Trim();
                if (int.TryParse(numStr, CultureInfo.InvariantCulture, out int parsed) && parsed >= 0)
                {
                    contentLength = parsed;
                }
            }
        }

        if (contentLength == 0)
        {
            return [];
        }

        byte[] payload = new byte[contentLength];
        int totalRead = 0;
        while (totalRead < contentLength)
        {
            int n = await stream.ReadAsync(
                payload.AsMemory(totalRead, contentLength - totalRead),
                cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                return null;
            }

            totalRead += n;
        }

        return payload;
    }
}
