using System.Text.Json.Nodes;

namespace ModelRouter;

public static class Media
{
    /// <summary>True when any message carries image/video content parts.
    /// Mirrors Python has_media.</summary>
    public static bool Has(JsonNode? root)
    {
        if (root is not JsonObject rootObj)
            return false;
        if (rootObj["contents"] is JsonArray contents && GeminiHasMedia(contents))
            return true;
        if (rootObj["messages"] is not JsonArray msgArr)
            return false;
        foreach (var msg in msgArr)
        {
            if (msg is not JsonObject m)
                continue;
            if (m["content"] is not JsonArray arr)
                continue;
            foreach (var part in arr)
            {
                if (part is not JsonObject p)
                    continue;
                if (p["type"]?.GetValue<string>() is "image_url" or "input_image"
                    or "image" or "video_url" or "input_video")
                {
                    return true;
                }
                if (p["source"] is JsonObject src
                    && (src["media_type"]?.GetValue<string>() ?? "").StartsWith("image/"))
                {
                    return true;
                }
            }
        }
        return false;
    }

    // Gemini generateContent puts media inside contents[].parts[] as
    // inlineData/fileData rather than OpenAI content parts.
    private static bool GeminiHasMedia(JsonArray contents)
    {
        foreach (var content in contents)
        {
            if (content is not JsonObject c) continue;
            if (c["parts"] is not JsonArray parts) continue;
            foreach (var part in parts)
            {
                if (part is not JsonObject p) continue;
                if (GeminiMedia(p, "inlineData") || GeminiMedia(p, "fileData")
                    || GeminiMedia(p, "inline_data") || GeminiMedia(p, "file_data"))
                    return true;
            }
        }
        return false;
    }

    private static bool GeminiMedia(JsonObject part, string name)
    {
        if (part[name] is not JsonObject media) return false;
        string mime = Mime(media, "mimeType") ?? Mime(media, "mime_type") ?? "";
        return mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            || mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Mime(JsonObject obj, string name)
        => obj[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
