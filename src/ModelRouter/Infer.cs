namespace ModelRouter;

// Pure profile-inference from a running backend's argv (llama --alias /
// shape heuristics). Mirrors python infer_profile. NInfer was dropped from
// main, so no --max-context tier lives here anymore.
public static class Infer
{
    public static string? InferProfile(string? args)
    {
        if (string.IsNullOrWhiteSpace(args))
            return null;
        string[] toks = args.Split(' ', System.StringSplitOptions.RemoveEmptyEntries);

        // llama.cpp: the routing name rides on --alias (its entrypoint, not an
        // arg, is what runs llama-server). The alias is the model id (or a
        // legacy alias), so resolve it exactly and only fall through to the
        // shape heuristics for a container that predates both.
        for (int i = 0; i < toks.Length; i++)
        {
            string t = toks[i];
            if (t == "--alias" && i + 1 < toks.Length)
            {
                string? id = ModelParser.TryResolveId(toks[i + 1]);
                if (id is not null) return id;
            }
            else if (t.StartsWith("--alias="))
            {
                int eq = t.IndexOf('=');
                string? id = ModelParser.TryResolveId(t[(eq + 1)..]);
                if (id is not null) return id;
            }
        }

        // llama.cpp without a recognizable alias: fall back to shape heuristics.
        if (args.Contains("Ternary-Bonsai"))
        {
            const string b = "bonsai-2.5:PTQ1_0-mtp:";
            if (args.Contains("--parallel 8"))
                return b + "8x64k";
            if (args.Contains("--parallel 4"))
                return b + "4x128k";
            if (args.Contains("--parallel 6"))
                return args.Contains("-c 393216") || args.Contains("--ctx-size 393216")
                    ? b + "6x64k" : b + "6x128k";
            if (args.Contains("--parallel 5"))
                return b + "5x128k";
            if (args.Contains("--parallel 3"))
                return args.Contains("-c 614400") || args.Contains("--ctx-size 614400")
                    ? b + "3x200k" : b + "3x256k";
            if (args.Contains("--parallel 2"))
                return args.Contains("-c 524288") || args.Contains("--ctx-size 524288")
                    ? b + "2x256k"
                    : args.Contains("-c 409600") || args.Contains("--ctx-size 409600")
                        ? b + "2x200k" : b + "2x128k";
            if (args.Contains("mmproj"))
                return b + "1x64k-vision";
            return b + "1x256k";
        }

        const string q = "qwen3.8:IQ3_S-gsq-rco:";
        if (args.Contains("--parallel 8"))
            return q + "4x64k";
        if (args.Contains("--parallel 4"))
            return q + "4x64k";
        if (args.Contains("--parallel 2"))
            return args.Contains("262144") ? q + "2x128k" : q + "2x96k";
        if (args.Contains("-c 262144") || args.Contains("--ctx-size 262144"))
            return q + "1x256k";
        if (args.Contains("mtp.gguf"))
            return q + "1x64k";
        if (args.Contains("mmproj"))
            return q + "1x64k-vision";
        if (args.Contains("-m "))
            return q + "1x96k";
        return null;
    }
}