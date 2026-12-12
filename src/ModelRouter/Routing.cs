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
    // Mirrors python same_backend. The engine is part of the identity: the
    // same profile served by a different runtime is a different backend.
    public static bool SameBackend(string? curName, bool curMmproj, string? curEngine,
        string profile, bool wantMmproj, string engine)
        => curName == profile && curEngine == engine && (curMmproj || !wantMmproj);

    // Keep the encoder across a tier change of the same family. Without this,
    // a tier switch made by a text-only request boots the new tier without
    // mmproj and the next screenshot pays another cold text->vision swap
    // (measured 2026-12-08: 36 s swap + full 95k re-prefill, session
    // ses_db9f3d6bcffeza20gMtxmscFoc). Set MODEL_ROUTER_MMPROJ_STICKY=0 to
    // drop the encoder on a tier change instead.
    private static readonly bool MmprojSticky =
        (Environment.GetEnvironmentVariable("MODEL_ROUTER_MMPROJ_STICKY") ?? "1") != "0";

    public static bool StartMmproj(bool curMmproj, string? curProfile, string profile, bool wantMmproj)
        => wantMmproj || (MmprojSticky && curMmproj
            && Profiles.Family(curProfile) is { } curFamily
            && curFamily == Profiles.Family(profile)
            && Profiles.VisionCapable.Contains(profile));

    // A text->vision swap on the SAME tier cannot restore the text slot: the
    // slot key embeds mmproj. Saving it first only burns seconds and GiB
    // right before the stop. A real tier change still saves, because that
    // slot is keyed per tier and a later return to it stays warm.
    public static bool SaveSlotsOnSwap(string? curProfile, bool curMmproj, string profile, bool wantMmproj)
        => !(curProfile == profile && !curMmproj && wantMmproj);

    // Returns (profile, suffix_effort, want_mmproj, notes). Media on a
    // vision-capable tier wants mmproj on that SAME tier (lazy upgrade), never a
    // tier switch: those backends carry the encoder.
    public static RouteRequest For(JsonNode? root)
    {
        string model = root is JsonObject o && o["model"] is JsonValue v
            && v.TryGetValue<string>(out var s) ? s : "";
        var mp = ModelParser.Parse(model);
        var notes = new List<string>();
        bool wantMmproj = Profiles.IsVisionDefault(mp.Profile);
        if (Media.Has(root) && Profiles.VisionCapable.Contains(mp.Profile))
        {
            wantMmproj = true;
            notes.Add("media wants mmproj");
        }
        return new RouteRequest(mp.Profile, mp.Effort, wantMmproj, notes);
    }
}
