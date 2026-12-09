using System.IO.Compression;
using System.Text;

namespace sblngavnav6.TelegramExtensions.Core;

public static class TelegramWidget
{
    public const int MaxHtmlBytes = 32768;
    public const int MaxCompressedHtmlBytes = 4096;
    public const int MaxDataBytes = 1024;

    public static int MeasureZlibBytes(string html)
    {
        var bytes = Encoding.UTF8.GetBytes(html);
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
            zlib.Write(bytes);
        return (int)packed.Length;
    }

    public static void ValidateHtml(string html)
    {
        if (string.IsNullOrEmpty(html))
            throw new InvalidOperationException("Widget HTML cannot be empty.");
        if (html.Contains("<!--", StringComparison.Ordinal))
            throw new InvalidOperationException("Widget HTML cannot contain HTML comments.");
        if (Encoding.UTF8.GetByteCount(html) > MaxHtmlBytes)
            throw new InvalidOperationException($"Widget HTML exceeds {MaxHtmlBytes} UTF-8 bytes.");
        if (MeasureZlibBytes(html) > MaxCompressedHtmlBytes)
            throw new InvalidOperationException($"Widget HTML exceeds {MaxCompressedHtmlBytes} compressed bytes.");
    }

    public static string LoadRawTemplate(string resourceName)
    {
        using var input = typeof(TelegramWidget).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Widget template resource '{resourceName}' is missing.");
        using var reader = new StreamReader(input, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public static string LoadTemplate(string resourceName)
    {
        var html = LoadRawTemplate(resourceName);
        ValidateHtml(html);
        return html;
    }

    public static void EnsureDataLimit(string? chatData)
    {
        if (chatData is null) return;
        var bytes = Encoding.UTF8.GetByteCount(chatData);
        if (bytes > MaxDataBytes)
            throw new ArgumentOutOfRangeException(nameof(chatData), bytes, $"Widget chat_data exceeds {MaxDataBytes} UTF-8 bytes.");
    }
}
