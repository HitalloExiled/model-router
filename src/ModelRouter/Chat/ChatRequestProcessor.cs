using System.Text;
using System.Text.Json.Nodes;
using ModelRouter.Http;

namespace ModelRouter.Chat;

public sealed record ChatPlan(string? Profile, bool WantMmproj, byte[] Body, string? Effort = null);

public sealed class ChatRequestProcessor
{
    public async Task<ChatPlan> ProcessAsync(string path, HttpRequest request)
    {
        byte[] body;
        try { body = await RequestBodyReader.ReadAsync(request); }
        catch { body = Array.Empty<byte>(); }
        return Process(path, body);
    }

    // Also used for protocol-translated bodies (Gemini -> chat/completions):
    // routing, effort and media detection only look at the OpenAI wire shape.
    public ChatPlan Process(string path, byte[] body)
    {
        string? profile = null;
        bool wantMmproj = false;
        string? effort = null;
        byte[] forwardBody = body;
        try
        {
            JsonNode? decoded = JsonNode.Parse(body.Length > 0 ? Encoding.UTF8.GetString(body) : "{}");
            var route = Routing.For(decoded);
            bool needVision = Media.Has(decoded);
            profile = route.Profile;
            string? engine = string.IsNullOrEmpty(profile)
                ? null : Engines.Plan(profile).Effective;
            var norm = Effort.Normalize(path, body, route, profile, engine);
            forwardBody = norm.NewBody;
            wantMmproj = route.WantMmproj || norm.WantMmproj;
            effort = norm.Meta.Describe();
            if (needVision && Profiles.VisionCapable.Contains(profile))
                wantMmproj = true;
        }
        catch
        {
            profile = null;
            wantMmproj = false;
            effort = null;
            forwardBody = body;
        }
        return new ChatPlan(profile, wantMmproj, forwardBody, effort);
    }
}
