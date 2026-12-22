using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ppiep.Core;

internal static class JsonCanonical
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

        public static byte[] Serialize(JsonNode node)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            node.WriteTo(writer);
        }
        var body = stream.ToArray();
        var result = new byte[body.Length + 1];
        body.CopyTo(result, 0);
        result[body.Length] = (byte)'\n';
        return result;
    }
}
