using System.Text;

namespace ModelRouter.Configuration;

public static class StaticModels
{
    // Idle: advertise the catalog so pickers work cold (python STATIC_MODELS).
    // Generated from ModelCatalog so the ids and context windows can never drift
    // from what the router actually serves. Vision follows reality: the vision
    // tiers boot mmproj by default, and every qwen4 tier can load it lazily.
    // Built by hand (not System.Text.Json) to stay AOT/trimming-safe.
    public static readonly string Json = Build();

    private static string Build()
    {
        var sb = new StringBuilder("{\"object\": \"list\", \"data\": [");
        bool first = true;
        foreach (var s in ModelCatalog.All)
        {
            if (!first) sb.Append(", ");
            first = false;
            bool vision = s.Family == ModelCatalog.Qwen4 || s.VisionDefault;
            // The mmproj decodes video for every muse-glimmer tier (muse-glimmer
            // is the only family whose projector has a video path).
            bool video = s.Family == ModelCatalog.MuseGlimmer;
            sb.Append("{\"id\": \"").Append(s.Id)
              .Append("\", \"object\": \"model\", \"owned_by\": \"").Append(s.Owner)
              .Append("\", \"name\": \"").Append(s.Id)
              .Append("\", \"context_window\": ").Append(s.Window)
              .Append(", \"max_model_len\": ").Append(s.Window)
              .Append(", \"modalities\": {\"vision\": ").Append(vision ? "true" : "false")
              .Append(", \"video\": ").Append(video ? "true" : "false")
              .Append("}}");
        }
        sb.Append("]}");
        return sb.ToString();
    }
}