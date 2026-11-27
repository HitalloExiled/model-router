using System.Text;
using System.Text.Json.Nodes;
using ModelRouter.Http;

namespace ModelRouter.Chat;

public sealed record ChatPlan(string? Profile, bool WantMmproj, byte[] Body);

public sealed class ChatRequestProcessor
{
    public async Task<ChatPlan> ProcessAsync(string path, HttpRequest request)
    {
        byte[] body;
        try { body = await RequestBodyReader.ReadAsync(request); }
        catch { body = Array.Empty<byte>(); }

        string? profile = null;
        bool wantMmproj = false;
        byte[] forwardBody = body;
        try
        {
            JsonNode? decoded = JsonNode.Parse(body.Length > 0 ? Encoding.UTF8.GetString(body) : "{}");
            var route = Routing.For(decoded);
            bool needVision = Media.Has(decoded);
            profile = route.Profile;
            var norm = Effort.Normalize(path, body, route, profile);
            forwardBody = norm.NewBody;
            wantMmproj = route.WantMmproj || norm.WantMmproj;
            if (needVision && Profiles.VisionCapable.Contains(profile))
                wantMmproj = true;
        }
        catch
        {
            profile = null;
            wantMmproj = false;
            forwardBody = body;
        }
        return new ChatPlan(profile, wantMmproj, forwardBody);
    }
}
