using System.Text.Json.Nodes;

namespace ModelRouter;

public static class Routing
{
    public sealed record RouteRequest(string Profile, string? Effort, bool WantMmproj, List<string> Notes);

    // The requested tier is authoritative: it encodes how many slots (agents)
    // and how much VRAM the caller budgeted. The router never substitutes a
    // different resident tier; a tier change is a backend swap (see
    // BackendManager.EnsureBackendAsync).

    // Encoder (mmproj) state is sticky: resident encoder also serves text.
    // Mirrors python same_backend.
    public static bool SameBackend(string? curName, bool curMmproj, string profile, bool wantMmproj)
        => curName == profile && (curMmproj || !wantMmproj);

    // Returns (profile, suffix_effort, want_mmproj, notes). Media on a
    // vision-capable tier wants mmproj on that SAME tier (lazy upgrade), never a
    // tier switch: those backends carry the encoder.
    public static RouteRequest For(JsonNode? root)
    {
        string model = root is JsonObject o && o["model"] is JsonValue v
            && v.TryGetValue<string>(out var s) ? s : "";
        var mp = ModelParser.Parse(model);
        var notes = new List<string>();
        bool wantMmproj = mp.Profile is "gguf-vision" or "bonsai-vision";
        if (Media.Has(root) && Profiles.VisionCapable.Contains(mp.Profile))
        {
            wantMmproj = true;
            notes.Add("media wants mmproj");
        }
        return new RouteRequest(mp.Profile, mp.Effort, wantMmproj, notes);
    }
}
