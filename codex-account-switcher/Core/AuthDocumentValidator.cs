using System.Text;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

public static class AuthDocumentValidator
{
    public const int MaximumAuthDocumentLength = 4 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static void Validate(ReadOnlySpan<byte> authDocument)
    {
        if (authDocument.IsEmpty || authDocument.Length > MaximumAuthDocumentLength)
        {
            throw new InvalidDataException("auth.json пуст или имеет недопустимый размер.");
        }

        try
        {
            // JsonDocument can defer decoding a string until its value is read.
            StrictUtf8.GetCharCount(authDocument);
            using var document = JsonDocument.Parse(authDocument.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("auth.json должен содержать JSON-объект.");
            }
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
        {
            throw new InvalidDataException("auth.json поврежден или имеет неожиданный формат.", ex);
        }
    }
}
